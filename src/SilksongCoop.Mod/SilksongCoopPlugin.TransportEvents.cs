using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using System.Threading;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using SilksongCoop.Core;
using SilksongCoop.Core.Clones;
using SilksongCoop.Core.DI;
using SilksongCoop.Core.Events;
using SilksongCoop.Core.Localization;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Revive;
using SilksongCoop.Core.State;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using SilksongCoop.Core.Visuals;
using SilksongCoop.Mod.Clones;
using SilksongCoop.Mod.Hooks;
using SilksongCoop.Mod.Networking;
using SilksongCoop.Mod.Revive;
using SilksongCoop.Mod.Services;
using SilksongCoop.Mod.Settings;
using SilksongCoop.Mod.State;
using SilksongCoop.Mod.UI;
using SilksongCoop.Mod.Visuals;
using UnityEngine;

namespace SilksongCoop.Mod
{
    public partial class SilksongCoopPlugin
    {
        #region Transport Event Wiring
        private void BindTransportEvents(INetworkTransport? transport)
        {
            if (transport == null) return;

            transport.OnPeerConnected += peer =>
            {
                try
                {
                    // BUG-07: only the active transport may drive session state — the other
                    // transport is still polled for callbacks and can emit stale events
                    // (e.g. a leftover UDP peer or an old Steam lobby).
                    if (!ReferenceEquals(transport, ActiveTransport)) return;

                    // Reset auto-reconnect state on successful connection
                    _reconnectPending = false;
                    _reconnectAttempts = 0;
                    _reconnectAddress = null;

                    bool firstPeer = SessionState?.IsConnected != true;

                    if (firstPeer)
                    {
                        // Issue #2.2: never inherit a wipe/spectator latch from the previous
                        // session. If the old session ended mid-wipe, this flag stayed set until
                        // the game was restarted and every later team wipe silently no-oped.
                        ReviveCoordinator?.ResetTeamWipeLatch();
                        // Clearing the flag without restoring the hero would leave it with
                        // gravity/colliders/rendering disabled if a reconnect raced the bench
                        // reload. ExitSpectatorMode performs the actual restore.
                        if (Spectator.IsActive) ExitSpectatorMode();
                        InventoryCoordinator?.OnSessionStarted(transport.IsHost);
                        _inventorySyncManager?.OnSessionStarted(transport.IsHost);
                        EnemySync?.ResetSession();
                        InventorySync?.ResetSessionState();
                        QuestStateSync?.ResetSession();
                    }

                    Logger.LogInfo($"[Coop] Peer connected: {peer.Value}");
                    SessionState?.RecordObservedPeer(peer);
                    if (firstPeer)
                    {
                        SessionState?.SetConnected(peer, transport.IsHost ? SessionRole.Host : SessionRole.Client);
                        ResetDesyncTracking();
                    }
                    else
                    {
                        SessionState?.AddRemotePeer(peer);
                    }

                    EventBus?.Publish(new PeerConnectedEvent { PeerId = peer });
                    if (firstPeer)
                    {
                        MenuUI?.Diagnostics?.OnSessionStarted();
                    }
                    MenuUI?.SetStatusMessage(Loc.T("Connected to {0}", peer.DisplayName));

                    if (CloneSpawner == null)
                    {
                        Logger.LogWarning("[Coop] CloneSpawner is null, cannot spawn remote player");
                        return;
                    }

                    bool remoteIsPlayer2 = transport.IsHost;
                    if (firstPeer)
                    {
                        CloneSpawner.ResetAllClones();
                        RefreshLocalVisuals(!transport.IsHost);
                        DeathCoordinator?.SynchronizeEpochForNewSession();
                    }
                    CloneSpawner.SpawnRemotePlayer(peer, remoteIsPlayer2);
                    DeathCoordinator?.RegisterRemotePeer(peer);
                    DeathCoordinator?.SetRemotePeerInSameScene(peer, CloneSpawner.IsRemoteInSameScene(peer));

                }
                catch (Exception ex)
                {
                    Logger.LogError($"[Coop] Exception in OnPeerConnected handler: {ex.Message}\n{ex.StackTrace}");
                }
            };

            transport.OnPeerDisconnected += (peer, reason) =>
            {
                try
                {
                    // BUG-07: ignore disconnect events from a transport that is not active —
                    // otherwise a stale UDP/Steam event would tear down a live session.
                    if (!ReferenceEquals(transport, ActiveTransport)) return;
                    if (SessionState == null || SessionState.Status == SessionStatus.Disconnected) return;

                    Logger.LogInfo($"[Coop] Peer disconnected: {peer.Value}, reason: {reason}");
                    SessionState.RecordObservedPeer(peer);

                    bool wasHost = SessionState.Role == SessionRole.Host;
                    bool wasPrimary = SessionState.RemotePeerId == peer;
                    bool wasLastPeer = SessionState.RemotePeerIds.Count <= 1;

                    // On a client the primary peer is the host; if the host leaves, the
                    // lobby is over even when additional peers are still registered.
                    bool endSession = wasLastPeer || (!wasHost && wasPrimary);

                    _vitalsSyncManager?.OnCurrencyPeerDisconnected(peer);
                    _deathSyncManager?.RemovePeer(peer);
                    _inventorySyncManager?.RemovePeer(peer);
                    _remoteScenes.Remove(peer);
                    HandshakeCoordinator?.ResetPeerState(peer);
                    SessionState.RemoveRemotePeer(peer);
                    CloneSpawner?.DespawnRemotePlayer(peer);
                    VitalsSync?.RemoveRemotePeer(peer);
                    DeathCoordinator?.RemoveRemotePeer(peer);
                    EventBus?.Publish(new PeerDisconnectedEvent { PeerId = peer, Reason = reason });

                    if (!endSession)
                    {
                        // Keep per-peer state consistent when a peer leaves but the session
                        // continues: otherwise a reconnecting peer can have stale scene
                        // sequences/counter state that reject fresh updates.
                        InventorySync?.ResetPeerState(peer);
                        PacketRouter?.ClearPeer(peer);
                        MenuUI?.SetStatusMessage(reason == DisconnectReason.SaveSharingMismatch
                            ? Loc.T("Save sharing settings differ. Choose the same options on each client.")
                            : Loc.T("Player left: {0}", peer.DisplayName));
                        return;
                    }

                    // SetDisconnected() clears CurrentRoomCode and SteamLobbyId, so the
                    // reconnect target must be captured before it runs. A host has
                    // nobody to dial back, so it just keeps listening.
                    string? reconnectTarget = wasHost
                        ? null
                        : (transport == SteamTransport
                            ? SessionState.SteamLobbyId?.ToString()
                            : SessionState.CurrentRoomCode);
                    string? hostRoomCode = wasHost ? SessionState.CurrentRoomCode : null;

                    // CRIT-02: If partner disconnected while local player was spectating/pending revive,
                    // the local player must fall back to a bench respawn to avoid a perma-softlock.
                    // The session is torn down FIRST: while still "connected", TriggerTeamWipe's
                    // PlayerDead coroutine re-enters DeathHooks.PrefixPlayerDead, which sees a
                    // Spectating coordinator and suppresses the bench reload (entering spectator
                    // mode again) — leaving the hero without controls/colliders. After
                    // SetDisconnected the prefix takes the normal "not connected" path.
                    bool recoveringFromSpectator =
                        DeathCoordinator?.CurrentState == DeathState.Spectating ||
                        DeathCoordinator?.CurrentState == DeathState.RespawningAtPartner;

                    SessionState.SetDisconnected(reason);
                    ResetDesyncTracking();
                    _vitalsSyncManager?.OnSessionEnded();
                    _inventorySyncManager?.OnSessionEnded();
                    _deathSyncManager?.OnSessionEnded();
                    EventBus?.Publish(new SessionEndedEvent { Reason = reason });
                    MenuUI?.Diagnostics?.OnSessionEnded();
                    // In a 3+ session the transport may disconnect several peers in one
                    // teardown; drop every clone, not just the first event's peer.
                    CloneSpawner?.ResetAllClones();
                    RefreshLocalVisuals(false);
                    DeathCoordinator?.ClearRemotePeers();

                    // Multi-peer safe: If other peers remain connected in a 3+ session, only reset this peer's state.
                    if (SessionState.RemotePeerIds.Count > 1)
                    {
                        InventorySync?.ResetPeerState(peer);
                        HandshakeCoordinator?.ResetPeerState(peer);
                        PacketRouter?.ClearPeer(peer);
                    }
                    else
                    {
                        InventorySync?.ResetSessionState();
                        HandshakeCoordinator?.ResetPeerReadiness();
                        PacketRouter?.Clear();
                    }
                    EnemySync?.ResetSession();
                    QuestStateSync?.ResetSession();

                    bool isWipeOrRecoveryActive = IsTeamWipeInProgress ||
                        DeathCoordinator?.CurrentState == DeathState.TeamWipe;

                    if (recoveringFromSpectator && !isWipeOrRecoveryActive)
                    {
                        Logger.LogWarning("[Coop] Partner disconnected while in spectator mode. Exiting spectator and respawning at bench.");
                        ExitSpectatorMode();
                        TriggerTeamWipe();
                    }
                    else if (Spectator.IsActive)
                    {
                        ExitSpectatorMode();
                    }

                    // A UDP host keeps its socket bound after a peer timeout (so the guest
                    // can reconnect). Do not leave the UI in "Disconnected" with the room
                    // code hidden: the host is still listening and must be able to share the
                    // same code again. A deliberate Disconnect() reports GracefulDisconnect
                    // and must not re-enter the hosting state.
                    bool stillHosting = wasHost && (reason == DisconnectReason.Timeout ||
                                                   reason == DisconnectReason.PeerDisconnected);
                    if (stillHosting)
                    {
                        SessionState.SetHosting(transport.LocalPeerId, hostRoomCode ?? string.Empty);
                        if (transport is SteamP2PTransport steam && steam.CurrentLobbyId.m_SteamID != 0)
                            SessionState.SteamLobbyId = steam.CurrentLobbyId.m_SteamID;
                        MenuUI?.SetStatusMessage(reason == DisconnectReason.Timeout
                            ? Loc.T("Partner timed out — still hosting. Share the same room code to reconnect.")
                            : Loc.T("Partner left — still hosting. Share the same room code to reconnect."));
                    }
                    else if (wasHost && reason == DisconnectReason.VersionMismatch)
                    {
                        // Don't keep hosting on version mismatch; user needs to update
                        SessionState?.SetDisconnected();
                        MenuUI?.SetStatusMessage(Loc.T("Version mismatch — update both players to the same version."));
                    }

                    // Schedule auto-reconnect on unexpected disconnect
                    bool autoReconnect = AutoReconnectConfig?.Value ?? true;
                    int maxAttempts = Math.Clamp(MaxReconnectAttemptsConfig?.Value ?? 5, 1, 10);
                    bool creatingLobby = _sessionService?.CurrentAttempt.Stage == SessionAttemptStage.CreatingLobby;
                    if (autoReconnect && !wasHost && !creatingLobby && !string.IsNullOrEmpty(reconnectTarget) &&
                        reason != DisconnectReason.GracefulDisconnect && reason != DisconnectReason.PeerDisconnected &&
                        reason != DisconnectReason.None && reason != DisconnectReason.VersionMismatch &&
                        reason != DisconnectReason.SaveSharingMismatch)
                    {
                        if (_reconnectAttempts < maxAttempts)
                        {
                            _reconnectIsSteam = (transport == SteamTransport);
                            _reconnectAddress = reconnectTarget;
                            _reconnectAttempts++;
                            float backoff = Math.Min((float)Math.Pow(2, _reconnectAttempts - 1), 16f);
                            _nextReconnectTime = Time.unscaledTime + backoff;
                            _reconnectPending = true;
                            Logger.LogInfo($"[Coop] Auto-reconnect scheduled in {backoff}s (attempt {_reconnectAttempts}/{maxAttempts})");
                            MenuUI?.SetStatusMessage(Loc.T("Disconnected. Reconnecting in {0}s...", backoff));
                        }
                        else
                        {
                            Logger.LogWarning($"[Coop] Max reconnect attempts ({maxAttempts}) reached. Giving up.");
                            MenuUI?.SetStatusMessage(Loc.T("Connection lost. Max reconnect attempts reached."));
                        }
                    }

                    if (reason == DisconnectReason.SaveSharingMismatch)
                        MenuUI?.SetStatusMessage(Loc.T("Save sharing settings differ. Choose the same options on each client."));
                    _sessionService?.OnTransportEnded(transport, reason, stillHosting);
                }
                catch (Exception ex)
                {
                    Logger.LogError($"[Coop] Exception in OnPeerDisconnected handler: {ex.Message}\n{ex.StackTrace}");
                }
            };

            transport.OnDataReceived += (peer, data, offset, length) =>
            {
                PacketRouter?.HandleDataReceived(transport, ActiveTransport, peer, data, offset, length);
            };
        }

        private void ApplyWalletSeed(NetworkPeerId peer, WalletSeedPacket seed) => HandshakeCoordinator?.ApplyWalletSeed(peer, seed);

        internal void OnCurrencyQueueDrained() => _vitalsSyncManager?.OnCurrencyQueueDrained();
        internal void ScheduleWalletReconcile() => _vitalsSyncManager?.ScheduleWalletReconcile();

        private void ResetPeerReadiness() => HandshakeCoordinator?.ResetPeerReadiness();
        private void PumpPeerReadiness() => HandshakeCoordinator?.PumpPeerReadiness();

        private void ProcessPacket(NetworkPeerId peer, ReadOnlySpan<byte> span) => PacketRouter?.ProcessPacket(peer, span);
        #endregion
    }
}
