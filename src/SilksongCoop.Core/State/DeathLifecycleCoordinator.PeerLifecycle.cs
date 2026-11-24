using System;
using System.Collections.Generic;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;

namespace SilksongCoop.Core.State
{
    public partial class DeathLifecycleCoordinator
    {
        /// <summary>Captures actual local life state for one peer's readiness handshake.</summary>
        public DeathLifecyclePacket CreateLifecycleSnapshot(float localX = 0f, float localY = 0f)
        {
            lock (_lock)
            {
                bool dead = _currentState != DeathState.Alive;
                return new DeathLifecyclePacket
                {
                    Header = new PacketHeader(PacketType.PlayerDeath, 4, 0, NetworkClock.NowMs),
                    EventType = DeathEventType.LifecycleSnapshot,
                    FallenPlayerIndex = dead ? (byte)1 : (byte)0,
                    CoordinateX = dead ? _localDeathPosition.X : localX,
                    CoordinateY = dead ? _localDeathPosition.Y : localY,
                    RemainingSeconds = dead ? _remainingSpectatorTime : 0f,
                    Epoch = _currentEpoch
                };
            }
        }

        private static bool IsOlderEpoch(uint candidate, uint reference) =>
            unchecked((int)(candidate - reference)) < 0;

        private void AdoptHigherEpoch(uint epoch)
        {
            lock (_lock)
            {
                if (unchecked((int)(epoch - _currentEpoch)) <= 0) return;
                _currentEpoch = epoch;
                if (_currentState != DeathState.Alive)
                    _adoptedEpochDuringRespawn = true;
            }
        }


        /// <summary>
        /// BUG-A4: resynchronizes the death epoch for a newly established session. The epoch
        /// was never transmitted over the wire, so a client reconnecting to a host that had
        /// already survived bench wipes carried a stale epoch and every incoming death
        /// packet was silently dropped — both players then waited for a revive that could
        /// never arrive. Both peers reset to epoch 1 at connect, keeping them in lockstep.
        /// </summary>
        public void SynchronizeEpochForNewSession()
        {
            lock (_lock)
            {
                _currentState = DeathState.Alive;
                _isPartnerAlive = true;
                _remainingSpectatorTime = 0f;
                _currentEpoch = 1;
                _adoptedEpochDuringRespawn = false;
                _lastPartnerPosition = (0f, 0f);
                _reviveTargetPeer = null;
                _reviveTargetPosition = (0f, 0f);
                _localDeathPosition = (0f, 0f);
                _partners.Clear();
                _peerEpochs.Clear();
                _explicitPeers.Clear();
                _sameScenePeers.Clear();
                _pendingSoloBenchRespawn = false;
            }
        }

        /// <summary>
        /// Handles incoming death lifecycle packets from the remote peer.
        /// </summary>
        /// <param name="sender">The peer that sent the packet.</param>
        /// <param name="packet">The death lifecycle packet to process.</param>
        public void HandleDeathPacket(NetworkPeerId sender, DeathLifecyclePacket packet)
        {
            try
            {
                if (packet.EventType == DeathEventType.EpochSync)
                {
                    AdoptHigherEpoch(packet.Epoch);
                    return;
                }

                if (packet.EventType == DeathEventType.LifecycleSnapshot)
                {
                    if (packet.FallenPlayerIndex > 1) return;
                    lock (_lock)
                    {
                        if (_peerEpochs.TryGetValue(sender, out uint previous) &&
                            IsOlderEpoch(packet.Epoch, previous)) return;
                        _peerEpochs[sender] = packet.Epoch;
                    }
                    AdoptHigherEpoch(packet.Epoch);
                    if (packet.FallenPlayerIndex == 0)
                    {
                        // Unlike a revive request, a snapshot reports a completed remote
                        // recovery even while the local player is still reloading.
                        lock (_lock)
                        {
                            var partner = GetOrCreatePartnerLocked(sender);
                            partner.Alive = true;
                            partner.X = packet.CoordinateX;
                            partner.Y = packet.CoordinateY;
                            _isPartnerAlive = true;
                            if (_partners.Count == 1)
                                _lastPartnerPosition = (packet.CoordinateX, packet.CoordinateY);
                        }
                    }
                    else
                        OnRemotePartnerDied(sender, packet.CoordinateX, packet.CoordinateY);
                    return;
                }

                // A handshake establishes the sender's own epoch. A late joiner may
                // legitimately be behind the local session; only that sender's older
                // packets are stale. Legacy callers without a snapshot retain the
                // global epoch guard until the initial lifecycle state is known.
                lock (_lock)
                {
                    uint previous = _peerEpochs.TryGetValue(sender, out uint known)
                        ? known : _currentEpoch;
                    if (IsOlderEpoch(packet.Epoch, previous)) return;
                    _peerEpochs[sender] = packet.Epoch;
                }
                AdoptHigherEpoch(packet.Epoch);

                switch (packet.EventType)
                {
                    case DeathEventType.SoloDeathOccurred:
                        // Epoch validation above is the authoritative stale-packet filter.
                        // The old five-second "post bench" window also discarded genuine
                        // deaths that happened right after a respawn, so it is gone.
                        OnRemotePartnerDied(sender, packet.CoordinateX, packet.CoordinateY);
                        break;

                    case DeathEventType.PartnerReviveTrigger:
                        if (CurrentState == DeathState.TeamWipe)
                        {
                            // Stale revive packet during team wipe: do not mark partner alive
                            break;
                        }
                        OnRemotePartnerRevived(sender, packet.CoordinateX, packet.CoordinateY);
                        break;

                    case DeathEventType.TeamWipeOccurred:
                        bool alreadyWiping;
                        lock (_lock)
                        {
                            alreadyWiping = _currentState == DeathState.TeamWipe;
                            _currentState = DeathState.TeamWipe;
                            _reviveTargetPeer = null;
                            _pendingSoloBenchRespawn = false;

                            // A team wipe means the sender saw no living partner left, so
                            // every registered peer is down (each of them sends its own
                            // death packet too, but this keeps a 3+ session consistent even
                            // if one of those packets is delayed or lost). This also runs
                            // during a local solo bench reload: the last living partner may
                            // die while we are reloading and must not be left "alive".
                            foreach (var partner in _partners.Values)
                            {
                                partner.Alive = false;
                            }
                            GetOrCreatePartnerLocked(sender).Alive = false;
                            _isPartnerAlive = false;
                        }

                        if (!alreadyWiping)
                        {
                            OnTeamWipeTriggered?.Invoke();
                        }
                        break;

                    case DeathEventType.BenchCheckpointUpdate:
                    case DeathEventType.SoloBenchRespawn:
                        // Recovery confirms only the sender's life state. Reject an
                        // older epoch before reaching this branch, including stale
                        // recovery packets arriving after a later death cycle.
                        lock (_lock)
                        {
                            GetOrCreatePartnerLocked(sender).Alive = true;
                            _isPartnerAlive = true;
                        }
                        break;
                }
            }
            catch (Exception ex)
            {
                Log($"[DeathLifecycleCoordinator] HandleDeathPacket error: {ex.Message}");
            }
        }
    }
}
