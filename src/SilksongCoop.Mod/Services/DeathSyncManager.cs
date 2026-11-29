using System;
using System.Collections.Generic;
using SilksongCoop.Core.Events;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using SilksongCoop.Core.State;
using SilksongCoop.Mod.State;
using UnityEngine;

namespace SilksongCoop.Mod.Services
{
    /// <summary>
    /// Bridges DeathLifecycleCoordinator with transport and game state.
    /// </summary>
    public class DeathSyncManager : ISyncOrchestrator, IDisposable
    {
        private readonly ISessionService _sessionService;
        private readonly ITransportService _transportService;
        private readonly IReviveGameplayActions _gameplay;
        private readonly DeathLifecycleCoordinator _deathCoordinator;
        private readonly Func<NetworkPeerId, bool> _hasQueuedLifecycle;
        private readonly Action<DisconnectReason> _disconnect;
        private readonly Dictionary<NetworkPeerId, PendingTransitions> _pending = new();

        private sealed class PendingTransitions
        {
            public readonly Queue<DeathLifecyclePacket> Packets = new();
            public float RetryAt;
        }

        public INetworkDiagnostics? Diagnostics { get; set; }

        public DeathSyncManager(
            ISessionService sessionService,
            ITransportService transportService,
            IReviveGameplayActions gameplay,
            DeathLifecycleCoordinator deathCoordinator,
            Func<NetworkPeerId, bool> hasQueuedLifecycle,
            Action<DisconnectReason> disconnect)
        {
            _sessionService = sessionService;
            _transportService = transportService;
            _gameplay = gameplay;
            _deathCoordinator = deathCoordinator;
            _hasQueuedLifecycle = hasQueuedLifecycle;
            _disconnect = disconnect;

            deathCoordinator.OnOutgoingDeathPacket += OnOutgoingDeathPacket;
            deathCoordinator.OnReviveAtPartnerRequested += OnReviveAtPartnerRequested;
            deathCoordinator.OnTeamWipeTriggered += OnTeamWipeTriggered;
        }

        public void Dispose()
        {
            _deathCoordinator.OnOutgoingDeathPacket -= OnOutgoingDeathPacket;
            _deathCoordinator.OnReviveAtPartnerRequested -= OnReviveAtPartnerRequested;
            _deathCoordinator.OnTeamWipeTriggered -= OnTeamWipeTriggered;
        }

        public void Initialize() { }
        public void OnSessionStarted(bool isHost) => _pending.Clear();
        public void OnSessionEnded() => _pending.Clear();
        public void RemovePeer(NetworkPeerId peer) => _pending.Remove(peer);

        public void Update()
        {
            var transport = _transportService.ActiveTransport;
            var session = _sessionService.SessionState;
            if (transport == null || session?.IsConnected != true) return;

            foreach (var peer in session.RemotePeerIds)
                PumpPeer(transport, peer);
        }

        private void OnOutgoingDeathPacket(DeathLifecyclePacket packet)
        {
            var transport = _transportService.ActiveTransport;
            var session = _sessionService.SessionState;
            if (transport == null || session?.IsConnected != true) return;

            foreach (var peer in session.RemotePeerIds)
            {
                // The handshake snapshots the current state when its send is accepted.
                if (!_hasQueuedLifecycle(peer)) continue;
                if (!_pending.TryGetValue(peer, out var pending))
                    _pending.Add(peer, pending = new PendingTransitions());
                if (pending.Packets.Count >= 256)
                {
                    SilksongCoopPlugin.LogWarn("[DeathSyncManager] Death lifecycle queue exhausted.");
                    _disconnect(DisconnectReason.ConnectionFailed);
                    return;
                }
                pending.Packets.Enqueue(packet);
                PumpPeer(transport, peer);
            }
        }

        private void PumpPeer(INetworkTransport transport, NetworkPeerId peer)
        {
            if (!_pending.TryGetValue(peer, out var pending) || Time.unscaledTime < pending.RetryAt) return;
            // Stop at the first refused transition so a newer state cannot overtake it.
            while (pending.Packets.Count > 0)
            {
                if (!PacketSender.SendTo(transport, peer, pending.Packets.Peek(), DeliveryMethod.ReliableOrdered,
                        NetworkChannels.Death, 64, Diagnostics, "[DeathSyncManager]"))
                {
                    pending.RetryAt = Time.unscaledTime + 0.25f;
                    return;
                }
                pending.Packets.Dequeue();
            }
            _pending.Remove(peer);
        }

        private void OnReviveAtPartnerRequested(float x, float y)
        {
            var targetPeer = _deathCoordinator.ReviveTargetPeer;
            bool revived = _gameplay.TryReviveAtPartner(x, y, targetPeer);
            if (!revived && _deathCoordinator.CurrentState == DeathState.RespawningAtPartner)
            {
                // Defensive: the gameplay layer is expected to start its own solo bench
                // fallback. If it ever returns without doing so, never leave the session
                // stuck in RespawningAtPartner without a packet.
                _deathCoordinator.FailReviveAtPartner();
                _deathCoordinator.BeginSoloBenchRespawn();
            }
        }

        private void OnTeamWipeTriggered()
        {
            _gameplay.TriggerTeamWipe();
        }
    }
}
