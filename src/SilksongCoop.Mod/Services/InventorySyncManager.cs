using System;
using System.Collections.Generic;
using SilksongCoop.Mod.State;
using SilksongCoop.Core.Events;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using SilksongCoop.Core.State;
using UnityEngine;

namespace SilksongCoop.Mod.Services
{
    /// <summary>
    /// Bridges InventorySyncService with transport, replacing inline callbacks in the plugin.
    /// </summary>
    public class InventorySyncManager : ISyncOrchestrator, IDisposable
    {
        private const int MaxUnlocksPerPump = 64;
        private const int MaxPendingUnlocksPerPeer = 4096;
        private const float RetryIntervalSeconds = 0.25f;

        private readonly ISessionService _sessionService;
        private readonly ITransportService _transportService;
        private readonly IInventoryGameplayActions _gameplay;
        private readonly IInventorySyncService _inventorySync;
        private readonly Func<NetworkPeerId, bool> _canShare;
        private readonly Dictionary<NetworkPeerId, PendingUnlocks> _pending = new();

        private sealed class PendingUnlocks
        {
            public readonly Queue<ItemUnlockPacket> Packets = new();
            public readonly HashSet<Guid> Transactions = new();
            public float RetryAt;
        }

        public INetworkDiagnostics? Diagnostics { get; set; }

        public InventorySyncManager(ISessionService sessionService, ITransportService transportService, IInventoryGameplayActions gameplay,
            IInventorySyncService inventorySync, Func<NetworkPeerId, bool> canShare)
        {
            _sessionService = sessionService;
            _transportService = transportService;
            _gameplay = gameplay;
            _inventorySync = inventorySync;
            _canShare = canShare;

            // Fires for unlocks received from the partner and must be applied locally.
            if (_inventorySync is InventorySyncService concrete)
            {
                if (_gameplay is Coordinators.InventoryApplicationCoordinator coordinator)
                    concrete.RemotePeerItemResultApplier = coordinator.ApplyRemoteItemUnlockWithResult;
                else
                    concrete.RemoteItemResultApplier = _gameplay.ApplyRemoteItemUnlockWithResult;
                concrete.OutgoingItemUnlockSender = TrySendOrQueueOutgoingPeerItemUnlock;
            }
            else
            {
                _inventorySync.OnOutgoingPeerItemUnlockPacket += OnOutgoingPeerItemUnlock;
                _inventorySync.OnRemoteItemUnlocked += OnRemoteItemUnlocked;
            }
        }

        public void Dispose()
        {
            if (_inventorySync is InventorySyncService concrete)
            {
                concrete.RemoteItemResultApplier = null;
                concrete.RemotePeerItemResultApplier = null;
                concrete.OutgoingItemUnlockSender = null;
            }
            else
            {
                _inventorySync.OnOutgoingPeerItemUnlockPacket -= OnOutgoingPeerItemUnlock;
                _inventorySync.OnRemoteItemUnlocked -= OnRemoteItemUnlocked;
            }
            _pending.Clear();
        }

        private void OnRemoteItemUnlocked(string itemId, ItemCategory category)
            => _gameplay.ApplyRemoteItemUnlock(itemId, category);

        public void Initialize() { }
        public void OnSessionStarted(bool isHost) => _pending.Clear();
        public void OnSessionEnded() => _pending.Clear();
        public void RemovePeer(NetworkPeerId peer) => _pending.Remove(peer);

        public void Update()
        {
            var transport = _transportService.ActiveTransport;
            var session = _sessionService.SessionState;
            if (transport == null || session?.IsConnected != true) return;

            var peers = session.RemotePeerIds;
            for (int i = 0; i < peers.Count; i++)
                PumpPeer(transport, peers[i]);
        }

        private void OnOutgoingPeerItemUnlock(NetworkPeerId? targetPeer, ItemUnlockPacket packet)
            => TrySendOrQueueOutgoingPeerItemUnlock(targetPeer, packet);

        private bool TrySendOrQueueOutgoingPeerItemUnlock(NetworkPeerId? targetPeer, ItemUnlockPacket packet)
        {
            if (RemoteApplyScope.IsActive) return true;
            var transport = _transportService.ActiveTransport;
            var session = _sessionService.SessionState;
            if (transport == null || session?.IsConnected != true) return false;

            if (targetPeer.HasValue)
                return SendOrEnqueue(transport, targetPeer.Value, packet);

            var peers = session.RemotePeerIds;
            if (peers == null || peers.Count == 0)
            {
                return session.RemotePeerId.HasValue && SendOrEnqueue(transport, session.RemotePeerId.Value, packet);
            }

            bool accepted = true;
            for (int i = 0; i < peers.Count; i++)
                accepted &= SendOrEnqueue(transport, peers[i], packet);
            return accepted;
        }

        private bool SendOrEnqueue(INetworkTransport transport, NetworkPeerId peer, ItemUnlockPacket packet)
        {
            // The inventory service retains discoveries for the initial snapshot.
            if (!_canShare(peer)) return true;

            if (_pending.TryGetValue(peer, out var pending) && pending.Packets.Count > 0)
            {
                // Local discovery is a one-time event. Keep it until this peer can accept it.
                if (pending.Transactions.Contains(packet.TransactionId)) return true;
                if (pending.Packets.Count >= MaxPendingUnlocksPerPeer)
                {
                    if (transport is Networking.SteamP2PTransport steam) steam.FailReliablePeer(peer);
                    else _sessionService.Disconnect(DisconnectReason.ConnectionFailed);
                    return false;
                }
                pending.Transactions.Add(packet.TransactionId);
                pending.Packets.Enqueue(packet);
                return true;
            }

            if (PacketSender.SendTo(
                transport, peer, packet, DeliveryMethod.ReliableOrdered, NetworkChannels.Currency,
                512, Diagnostics, "[InventorySyncManager]"))
            {
                _inventorySync.MarkItemKnownByPeer(peer, packet.ItemId);
                return true;
            }

            SilksongCoopPlugin.LogWarn($"[InventorySyncManager] Transport refused item unlock '{packet.ItemId}' to peer {peer.Value}; queued for retry.");
            if (pending == null)
                _pending[peer] = pending = new PendingUnlocks();

            pending.Packets.Enqueue(packet);
            pending.Transactions.Add(packet.TransactionId);
            pending.RetryAt = Time.unscaledTime + RetryIntervalSeconds;
            return true;
        }

        private void PumpPeer(INetworkTransport transport, NetworkPeerId peer)
        {
            if (!_canShare(peer) || !_pending.TryGetValue(peer, out var pending) || Time.unscaledTime < pending.RetryAt) return;

            for (int i = 0; i < MaxUnlocksPerPump && pending.Packets.Count > 0; i++)
            {
                var packet = pending.Packets.Peek();
                if (!PacketSender.SendTo(
                    transport, peer, packet, DeliveryMethod.ReliableOrdered, NetworkChannels.Currency,
                    512, Diagnostics, "[InventorySyncManager]"))
                {
                    pending.RetryAt = Time.unscaledTime + RetryIntervalSeconds;
                    return;
                }

                pending.Packets.Dequeue();
                pending.Transactions.Remove(packet.TransactionId);
                _inventorySync.MarkItemKnownByPeer(peer, packet.ItemId);
            }

            if (pending.Packets.Count == 0) _pending.Remove(peer);
        }
    }
}
