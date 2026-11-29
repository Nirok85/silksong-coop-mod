using System;
using System.Collections.Generic;
using SilksongCoop.Core.Networking;

namespace SilksongCoop.Core.State
{
    /// <summary>
    /// Defines the role of a peer in the co-op session.
    /// </summary>
    public enum SessionRole
    {
        None,
        Host,
        Client
    }

    /// <summary>
    /// Defines the current status of the co-op session connection.
    /// </summary>
    public enum SessionStatus
    {
        Disconnected,
        Hosting,
        Connecting,
        Connected,
        Spectating,
        TeamWipe
    }

    /// <summary>
    /// Central session state coordinator tracking connection status, role, peer info, and stats.
    /// </summary>
    public class CoopSessionState
    {
        #region Fields

        private readonly object _lock = new object();

        private SessionStatus _status = SessionStatus.Disconnected;
        private SessionRole _role = SessionRole.None;
        private NetworkPeerId? _localPeerId;
        private NetworkPeerId? _remotePeerId;
        private readonly List<NetworkPeerId> _remotePeerIds = new List<NetworkPeerId>();
        // Cached read-only view returned by RemotePeerIds. Rebuilt only when the peer list
        // changes, so every read outside a mutation is allocation-free. The view wraps a
        // private copy so callers cannot mutate the live peer list through a cast.
        private IReadOnlyList<NetworkPeerId> _remotePeerIdsSnapshot = Array.Empty<NetworkPeerId>();
        private string? _currentRoomCode;
        private ulong? _steamLobbyId;
        private const int MaxObservedEntries = 64;
        private readonly List<NetworkPeerId> _observedPeers = new List<NetworkPeerId>();
        private readonly List<ulong> _observedSteamLobbyIds = new List<ulong>();

        private int _roundTripTimeMs;
        private uint _sentPackets;
        private uint _receivedPackets;
        private ulong _sentBytes;
        private ulong _receivedBytes;
        private uint _currentTick;

        public CoopSessionState() => Peers = new PeerRegistry(_lock);

        #endregion

        #region Properties

        public SessionStatus Status
        {
            get { lock (_lock) { return _status; } }
            private set { lock (_lock) { _status = value; } }
        }

        public SessionRole Role
        {
            get { lock (_lock) { return _role; } }
            private set { lock (_lock) { _role = value; } }
        }

        public NetworkPeerId? LocalPeerId
        {
            get { lock (_lock) { return _localPeerId; } }
            set
            {
                lock (_lock)
                {
                    _localPeerId = value;
                    if (value.HasValue) RecordObservedPeerCore(value.Value);
                }
            }
        }

        public NetworkPeerId? RemotePeerId
        {
            get { lock (_lock) { return _remotePeerId; } }
            set
            {
                lock (_lock)
                {
                    ReplaceRemotePeers(value);
                }
                Peers.PublishChanges();
            }
        }

        /// <summary>
        /// All connected remote peers (N-player foundation). For single-peer sessions this
        /// mirrors <see cref="RemotePeerId"/>.
        /// </summary>
        public IReadOnlyList<NetworkPeerId> RemotePeerIds
        {
            get { lock (_lock) { return _remotePeerIdsSnapshot; } }
        }

        /// <summary>
        /// Rebuilds the cached <see cref="RemotePeerIds"/> snapshot. Must be called under
        /// <see cref="_lock"/> after <see cref="_remotePeerIds"/> was mutated.
        /// </summary>
        private void RebuildRemotePeerIdsSnapshot()
        {
            _remotePeerIdsSnapshot = _remotePeerIds.Count == 0
                ? Array.Empty<NetworkPeerId>()
                : Array.AsReadOnly(_remotePeerIds.ToArray());
        }

        /// <summary>
        /// Peer lifecycle registry (Connecting/Authenticated/Ready). Single-peer code can
        /// keep using <see cref="RemotePeerId"/>; new multi-peer code should use this.
        /// </summary>
        public PeerRegistry Peers { get; }

        private void ReplaceRemotePeers(NetworkPeerId? peer, bool resetReadiness = false)
        {
            if (!peer.HasValue) Peers.ClearDeferred();
            else
            {
                foreach (var existing in Peers.Peers)
                    if (existing.Peer != peer.Value) Peers.RemoveDeferred(existing.Peer);
            }

            _remotePeerId = peer;
            _remotePeerIds.Clear();
            if (peer.HasValue)
            {
                _remotePeerIds.Add(peer.Value);
                RecordObservedPeerCore(peer.Value);
                var state = !resetReadiness && Peers.TryGet(peer.Value, out var record)
                    ? record.State : PeerState.Authenticated;
                Peers.UpsertDeferred(peer.Value, state);
            }
            RebuildRemotePeerIdsSnapshot();
        }

        public void AddRemotePeer(NetworkPeerId peer)
        {
            lock (_lock)
            {
                bool changed = false;
                int index = _remotePeerIds.FindIndex(existing => existing.Value == peer.Value);
                if (index < 0)
                {
                    _remotePeerIds.Add(peer);
                    changed = true;
                }
                else if (!string.Equals(
                             _remotePeerIds[index].DisplayName,
                             peer.DisplayName,
                             StringComparison.Ordinal))
                {
                    // Same numeric peer id, newer display name (reconnect/persona change).
                    _remotePeerIds[index] = peer;
                    changed = true;
                }

                if (!_remotePeerId.HasValue)
                {
                    _remotePeerId = peer;
                    changed = true;
                }
                else if (_remotePeerId.Value.Value == peer.Value &&
                         !string.Equals(
                             _remotePeerId.Value.DisplayName,
                             peer.DisplayName,
                             StringComparison.Ordinal))
                {
                    _remotePeerId = peer;
                    changed = true;
                }

                if (changed) RebuildRemotePeerIdsSnapshot();
                RecordObservedPeerCore(peer);
                var state = Peers.TryGet(peer, out var record) ? record.State : PeerState.Authenticated;
                Peers.UpsertDeferred(peer, state);
            }
            Peers.PublishChanges();
        }

        public void RemoveRemotePeer(NetworkPeerId peer)
        {
            lock (_lock)
            {
                RecordObservedPeerCore(peer);
                bool changed = _remotePeerIds.Remove(peer);
                if (_remotePeerId.HasValue && _remotePeerId.Value == peer)
                {
                    _remotePeerId = _remotePeerIds.Count > 0 ? _remotePeerIds[0] : (NetworkPeerId?)null;
                    changed = true;
                }
                if (changed) RebuildRemotePeerIdsSnapshot();
                Peers.RemoveDeferred(peer);
            }
            Peers.PublishChanges();
        }

        public void SetRemotePeerState(NetworkPeerId peer, PeerState state)
        {
            lock (_lock)
            {
                if (Peers.TryGet(peer, out var existing) && existing.State != state)
                    Peers.SetStateDeferred(existing.Peer, state);
            }
            Peers.PublishChanges();
        }

        public void ResetRemotePeerReadiness()
        {
            lock (_lock)
            {
                foreach (var existing in Peers.Peers)
                    if (existing.State == PeerState.Ready)
                        Peers.SetStateDeferred(existing.Peer, PeerState.Authenticated);
            }
            Peers.PublishChanges();
        }

        public IReadOnlyList<NetworkPeerId> ObservedPeers
        {
            get
            {
                lock (_lock)
                {
                    return _observedPeers.Count == 0
                        ? Array.Empty<NetworkPeerId>()
                        : Array.AsReadOnly(_observedPeers.ToArray());
                }
            }
        }

        public IReadOnlyList<ulong> ObservedSteamLobbyIds
        {
            get
            {
                lock (_lock)
                {
                    return _observedSteamLobbyIds.Count == 0
                        ? Array.Empty<ulong>()
                        : Array.AsReadOnly(_observedSteamLobbyIds.ToArray());
                }
            }
        }

        public void RecordObservedPeer(NetworkPeerId peer)
        {
            lock (_lock)
            {
                RecordObservedPeerCore(peer);
            }
        }

        private void RecordObservedPeerCore(NetworkPeerId peer)
        {
            if (peer.Value == 0 && string.IsNullOrWhiteSpace(peer.DisplayName)) return;

            for (int i = 0; i < _observedPeers.Count; i++)
            {
                var existing = _observedPeers[i];
                if (existing.Value == peer.Value &&
                    string.Equals(existing.DisplayName, peer.DisplayName, StringComparison.Ordinal))
                {
                    return;
                }
            }

            if (_observedPeers.Count >= MaxObservedEntries)
            {
                _observedPeers.RemoveAt(0);
            }
            _observedPeers.Add(peer);
        }

        public string? CurrentRoomCode
        {
            get { lock (_lock) { return _currentRoomCode; } }
            set { lock (_lock) { _currentRoomCode = value; } }
        }

        public ulong? SteamLobbyId
        {
            get { lock (_lock) { return _steamLobbyId; } }
            set
            {
                lock (_lock)
                {
                    _steamLobbyId = value;
                    if (value.HasValue && value.Value != 0 && !_observedSteamLobbyIds.Contains(value.Value))
                    {
                        if (_observedSteamLobbyIds.Count >= MaxObservedEntries)
                        {
                            _observedSteamLobbyIds.RemoveAt(0);
                        }
                        _observedSteamLobbyIds.Add(value.Value);
                    }
                }
            }
        }

        public int RoundTripTimeMs
        {
            get { lock (_lock) { return _roundTripTimeMs; } }
            set { lock (_lock) { _roundTripTimeMs = value; } }
        }
        public uint SentPackets
        {
            get { lock (_lock) { return _sentPackets; } }
            set { lock (_lock) { _sentPackets = value; } }
        }
        public uint ReceivedPackets
        {
            get { lock (_lock) { return _receivedPackets; } }
            set { lock (_lock) { _receivedPackets = value; } }
        }
        public ulong SentBytes
        {
            get { lock (_lock) { return _sentBytes; } }
            set { lock (_lock) { _sentBytes = value; } }
        }
        public ulong ReceivedBytes
        {
            get { lock (_lock) { return _receivedBytes; } }
            set { lock (_lock) { _receivedBytes = value; } }
        }
        public uint CurrentTick
        {
            get { lock (_lock) { return _currentTick; } }
            set { lock (_lock) { _currentTick = value; } }
        }

        public bool IsHost
        {
            get { lock (_lock) { return Role == SessionRole.Host; } }
        }
        public bool IsClient
        {
            get { lock (_lock) { return Role == SessionRole.Client; } }
        }
        public bool IsConnected
        {
            get
            {
                lock (_lock)
                {
                    return Status == SessionStatus.Connected || Status == SessionStatus.Spectating || Status == SessionStatus.TeamWipe;
                }
            }
        }

        #endregion

        #region Events

        public event Action<SessionStatus, SessionStatus>? OnStatusChanged;
        public event Action<NetworkPeerId>? OnPeerJoined;
        public event Action<NetworkPeerId, DisconnectReason>? OnPeerLeft;

        #endregion

        #region Public Methods

        /// <summary>
        /// Transitions the session to hosting state with the specified local peer and room code.
        /// </summary>
        /// <param name="localId">The local peer identifier.</param>
        /// <param name="roomCode">The room code for the session.</param>
        public void SetHosting(NetworkPeerId localId, string roomCode)
        {
            SessionStatus old;
            lock (_lock)
            {
                old = Status;
                Role = SessionRole.Host;
                LocalPeerId = localId;
                CurrentRoomCode = roomCode;
                Status = SessionStatus.Hosting;
                RecordObservedPeerCore(localId);
                ReplaceRemotePeers(null);
                Peers.EnqueueNotification(() => OnStatusChanged?.Invoke(old, SessionStatus.Hosting));
            }
            Peers.PublishChanges();
        }

        /// <summary>
        /// Transitions the session to connecting state with the specified local peer and target code.
        /// </summary>
        /// <param name="localId">The local peer identifier.</param>
        /// <param name="targetCode">The target room code to connect to.</param>
        public void SetConnecting(NetworkPeerId localId, string targetCode)
        {
            SessionStatus old;
            lock (_lock)
            {
                old = Status;
                Role = SessionRole.Client;
                LocalPeerId = localId;
                CurrentRoomCode = targetCode;
                Status = SessionStatus.Connecting;
                RecordObservedPeerCore(localId);
                ReplaceRemotePeers(null);
                Peers.EnqueueNotification(() => OnStatusChanged?.Invoke(old, SessionStatus.Connecting));
            }
            Peers.PublishChanges();
        }

        /// <summary>
        /// Transitions the session to connected state and registers the remote peer.
        /// </summary>
        /// <param name="remoteId">The remote peer identifier.</param>
        /// <param name="role">
        /// Optional role to (re)assert. A host whose peer timed out keeps listening but its
        /// session state is reset to <see cref="SessionRole.None"/>; restoring the role on the
        /// next connection keeps the UI and reconnect logic from treating it as a client.
        /// </param>
        public void SetConnected(NetworkPeerId remoteId, SessionRole role = SessionRole.None)
        {
            SessionStatus old;
            lock (_lock)
            {
                old = Status;
                if (role != SessionRole.None)
                {
                    Role = role;
                }
                ReplaceRemotePeers(remoteId, resetReadiness: true);
                Status = SessionStatus.Connected;
                Peers.EnqueueNotification(() => OnStatusChanged?.Invoke(old, SessionStatus.Connected));
                Peers.EnqueueNotification(() => OnPeerJoined?.Invoke(remoteId));
            }
            Peers.PublishChanges();
        }

        /// <summary>
        /// Transitions the session to spectating state (typically after death).
        /// </summary>
        public void SetSpectating()
            => SetConnectedStatus(SessionStatus.Spectating);

        /// <summary>
        /// Transitions the session to team wipe state.
        /// </summary>
        public void SetTeamWipe()
            => SetConnectedStatus(SessionStatus.TeamWipe);

        /// <summary>
        /// Returns the session to active connected state from spectating or team wipe.
        /// </summary>
        public void ReturnToActive()
            => SetConnectedStatus(SessionStatus.Connected);

        private void SetConnectedStatus(SessionStatus status)
        {
            lock (_lock)
            {
                if (!IsConnected) return;
                var old = _status;
                _status = status;
                Peers.EnqueueNotification(() => OnStatusChanged?.Invoke(old, status));
            }
            Peers.PublishChanges();
        }

        /// <summary>
        /// Transitions the session to disconnected state and clears peer information.
        /// </summary>
        /// <param name="reason">The reason for disconnection.</param>
        public void SetDisconnected(DisconnectReason reason = DisconnectReason.GracefulDisconnect)
        {
            SessionStatus old;
            NetworkPeerId? remote;
            lock (_lock)
            {
                old = Status;
                remote = RemotePeerId;

                Status = SessionStatus.Disconnected;
                Role = SessionRole.None;
                ReplaceRemotePeers(null);
                CurrentRoomCode = null;
                SteamLobbyId = null;
                Peers.EnqueueNotification(() => OnStatusChanged?.Invoke(old, SessionStatus.Disconnected));
                if (remote.HasValue)
                    Peers.EnqueueNotification(() => OnPeerLeft?.Invoke(remote.Value, reason));
            }
            Peers.PublishChanges();
        }

        /// <summary>
        /// Records a sent packet for statistics tracking.
        /// </summary>
        /// <param name="byteCount">The number of bytes sent.</param>
        public void RecordSent(int byteCount)
        {
            lock (_lock)
            {
                _sentPackets++;
                _sentBytes += (ulong)byteCount;
            }
        }

        /// <summary>
        /// Records a received packet for statistics tracking.
        /// </summary>
        /// <param name="byteCount">The number of bytes received.</param>
        public void RecordReceived(int byteCount)
        {
            lock (_lock)
            {
                _receivedPackets++;
                _receivedBytes += (ulong)byteCount;
            }
        }

        /// <summary>
        /// Advances the current tick counter by one.
        /// </summary>
        public void AdvanceTick()
        {
            lock (_lock)
            {
                _currentTick++;
            }
        }

        #endregion
    }
}
