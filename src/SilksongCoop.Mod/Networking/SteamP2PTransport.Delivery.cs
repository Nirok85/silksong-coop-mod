using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using SilksongCoop.Core.Networking;
using Steamworks;

namespace SilksongCoop.Mod.Networking
{
    public partial class SteamP2PTransport
    {
        #region Data Transmission

        /// <summary>
        /// Sends data to all connected peers: the primary peer plus notified additional
        /// lobby members. Returns true only when at least one target exists and every
        /// target accepted the payload.
        /// </summary>
        public bool Broadcast(byte[] data, int offset, int length, DeliveryMethod method, byte channel)
        {
            if (!IsSteamAvailable) return false;
            if (data == null || offset < 0 || length < 0 || offset > data.Length - length) return false;

            // Iterate the primary and additional peers directly: building a ConnectedPeers
            // list here allocated on every broadcast tick.
            bool hasTargets = false;
            bool accepted = true;
            if (IsConnected && _remoteSteamId != CSteamID.Nil)
            {
                hasTargets = true;
                accepted &= SendToPeer(_remoteSteamId, data, offset, length, method, channel);
            }

            foreach (var pair in _additionalPeers)
            {
                if (pair.Value.Notified)
                {
                    hasTargets = true;
                    accepted &= SendToPeer(pair.Value.SteamId, data, offset, length, method, channel);
                }
            }
            return hasTargets && accepted;
        }

        /// <summary>Current Steam transport holds one primary peer plus additional lobby members.</summary>
        public int MaxRemotePeers => Math.Max(0, _maxPlayers - 1);

        /// <summary>Steam clients connect directly; no host relay is needed.</summary>
        public bool SupportsHostRelay => false;

        /// <summary>
        /// Sends data to a remote peer via Steam P2P.
        /// </summary>
        /// <param name="target">Target peer: the primary peer or a registered additional peer.</param>
        /// <param name="data">Data buffer to send.</param>
        /// <param name="offset">Offset within the buffer.</param>
        /// <param name="length">Number of bytes to send.</param>
        /// <param name="method">Delivery method (reliable or unreliable).</param>
        /// <param name="channel">Channel index (0–255).</param>
        public bool Send(NetworkPeerId target, byte[] data, int offset, int length, DeliveryMethod method, byte channel)
        {
            if (!IsSteamAvailable) return false;
            if (data == null || offset < 0 || length < 0 || offset > data.Length - length) return false;

            CSteamID targetId;
            if (_remoteSteamId != CSteamID.Nil && target.Value == _remoteSteamId.m_SteamID && IsConnected)
            {
                targetId = _remoteSteamId;
            }
            else if (_additionalPeers.TryGetValue(target.Value, out var additional) && additional.Notified)
            {
                targetId = additional.SteamId;
            }
            else
            {
                return false;
            }

            return SendToPeer(targetId, data, offset, length, method, channel);
        }

        /// <summary>
        /// Frames and sends one payload to a resolved Steam peer. Callers must already have
        /// validated the target; all framing and protocol-prefix behavior lives here.
        /// </summary>
        private bool SendToPeer(CSteamID targetId, byte[] data, int offset, int length, DeliveryMethod method, byte channel)
        {
            // Both callers validate availability and the source buffer before entering
            // this per-peer helper; do not call SteamAPI.IsSteamRunning() once per peer.
            if (data == null || offset < 0 || length < 0 || offset > data.Length - length) return false;

            if (_failedReliablePeers.ContainsKey(targetId)) return false;

            bool reliable = method == DeliveryMethod.ReliableOrdered ||
                            method == DeliveryMethod.ReliableUnordered;
            if (!reliable)
                return TrySendToPeer(targetId, data, offset, length, channel, EP2PSend.k_EP2PSendUnreliableNoDelay);

            _pendingReliable.TryGetValue(targetId, out var queue);
            if ((queue == null || queue.Count == 0) &&
                TrySendToPeer(targetId, data, offset, length, channel, EP2PSend.k_EP2PSendReliable))
                return true;

            if (queue == null)
                _pendingReliable.Add(targetId, queue = new Queue<PendingSend>());

            if (queue.Count >= MaxPendingReliable)
            {
                Logger?.LogWarning("[Steam] Peer reliable queue exhausted; disconnecting the peer.");
                _failedReliablePeers.TryAdd(targetId, DisconnectReason.ConnectionFailed);
                return false;
            }

            queue.Enqueue(new PendingSend(targetId, data.AsSpan(offset, length).ToArray(), channel, _sessionGeneration, NowMs()));
            return true;
        }

        private bool TrySendToPeer(CSteamID targetId, byte[] data, int offset, int length, byte channel, EP2PSend sendType)
        {
            int framedLength = ProtocolPrefixSize + length;
            if (framedLength > _sendBuffer.Length)
                _sendBuffer = new byte[framedLength];

            _protocolPrefix.CopyTo(_sendBuffer, 0);
            Buffer.BlockCopy(data, offset, _sendBuffer, ProtocolPrefixSize, length);

            try
            {
                return SteamNetworking.SendP2PPacket(targetId, _sendBuffer, (uint)framedLength, sendType, channel);
            }
            catch (Exception ex)
            {
                Logger?.LogWarning($"[Steam] SendP2P exception: {ex.Message}");
                return false;
            }
        }

        private void ResetReliableQueues()
        {
            _pendingReliable.Clear();
            _failedReliablePeers.Clear();
        }

        private void RemoveQueuedReliable(CSteamID peer)
        {
            _pendingReliable.Remove(peer);
            _failedReliablePeers.Remove(peer);
        }

        internal int GetReliableBacklog(NetworkPeerId peer) =>
            _pendingReliable.TryGetValue(new CSteamID(peer.Value), out var queue) ? queue.Count : 0;

        internal void FailReliablePeer(NetworkPeerId peer, DisconnectReason reason = DisconnectReason.ConnectionFailed) =>
            _failedReliablePeers[new CSteamID(peer.Value)] = reason;

        private void DisconnectFailedReliablePeers()
        {
            if (_failedReliablePeers.Count == 0) return;
            _failedReliablePeersScratch.Clear();
            _failedReliablePeersScratch.AddRange(_failedReliablePeers.Keys);
            for (int i = 0; i < _failedReliablePeersScratch.Count; i++)
            {
                var peer = _failedReliablePeersScratch[i];
                if (!_failedReliablePeers.Remove(peer, out var reason)) continue;
                if (peer != _remoteSteamId && !_additionalPeers.ContainsKey(peer.m_SteamID)) continue;

                if (peer == _remoteSteamId)
                {
                    ClosePrimaryPeerSession(IsHost && reason == DisconnectReason.ConnectionFailed ? DisconnectReason.Timeout : reason);
                }
                else
                {
                    try { SteamNetworking.CloseP2PSessionWithUser(peer); } catch { /* best-effort */ }
                    NotifyAdditionalPeerDisconnected(peer, reason);
                }
            }
            _failedReliablePeersScratch.Clear();
        }

        private void ClosePrimaryPeerSession(DisconnectReason reason)
        {
            if (!IsHost)
            {
                // Leaving the lobby also invalidates every additional full-mesh
                // peer; clear them before promoting anything to the primary slot.
                ClearAdditionalPeers(reason, notify: true);
                if (_lobbyId != CSteamID.Nil)
                {
                    try { SteamMatchmaking.LeaveLobby(_lobbyId); } catch { /* best-effort */ }
                    _lobbyId = CSteamID.Nil;
                }
            }
            if (_remoteSteamId != CSteamID.Nil)
            {
                try { SteamNetworking.CloseP2PSessionWithUser(_remoteSteamId); } catch { /* best-effort */ }
            }
            NotifyPeerDisconnected(reason);
        }

        private void FlushReliableQueue()
        {
            foreach (var pair in _pendingReliable)
            {
                var queue = pair.Value;
                for (int i = 0; i < 64 && queue.Count > 0; i++)
                {
                    var item = queue.Peek();
                    if (item.Generation == _sessionGeneration &&
                        !TrySendToPeer(item.Peer, item.Data, 0, item.Data.Length, item.Channel, EP2PSend.k_EP2PSendReliable))
                    {
                        if (NowMs() - item.QueuedAtMs >= SteamHeartbeatTimeoutMs)
                        {
                            Logger?.LogWarning("[Steam] Peer reliable queue stalled; disconnecting the peer.");
                            _failedReliablePeers.TryAdd(item.Peer, DisconnectReason.ConnectionFailed);
                        }
                        break;
                    }
                    queue.Dequeue();
                }
            }
        }

        #endregion // Data Transmission
    }
}
