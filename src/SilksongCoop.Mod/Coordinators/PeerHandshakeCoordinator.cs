using System;
using System.Collections.Generic;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using SilksongCoop.Core.State;
using SilksongCoop.Mod.Networking;
using SilksongCoop.Mod.Services;
using SilksongCoop.Mod.State;
using SilksongCoop.Mod.UI;
using UnityEngine;

namespace SilksongCoop.Mod.Coordinators
{
    /// <summary>
    /// Coordinates peer readiness handshake, wallet seed transmission and retry loop,
    /// and the initial catch-up packet burst sequence.
    /// </summary>
    public sealed class PeerHandshakeCoordinator : ISyncOrchestrator, IDisposable
    {
        private readonly ISessionService _sessionService;
        private readonly VitalsSyncService _vitalsSync;
        private readonly DeathLifecycleCoordinator _deathCoordinator;
        private readonly IInventorySyncService _inventorySync;
        private readonly QuestStateSyncManager? _questStateSync;
        private readonly EnemySyncController? _enemySync;
        private readonly ReviveLifecycleCoordinator _reviveCoordinator;
        private readonly InventoryApplicationCoordinator _inventoryCoordinator;
        private readonly Func<VitalsSyncManager?> _vitalsSyncManagerProvider;
        private readonly Func<INetworkTransport?> _transportProvider;
        private readonly Func<NetworkDiagnostics?> _diagnosticsProvider;
        private readonly Func<bool> _isSaveReadyProvider;
        private readonly Action<DisconnectReason> _disconnectCallback;
        private readonly Func<SaveSharing> _sharingProvider;

        private readonly Dictionary<NetworkPeerId, PeerCatchUp> _peerCatchUps = new();
        private readonly Dictionary<NetworkPeerId, Guid> _walletPeerInstances = new();
        private readonly Dictionary<NetworkPeerId, bool> _walletPeerBootstrapCompleted = new();
        private readonly Dictionary<NetworkPeerId, BenchCheckpointSyncPacket> _outgoingCheckpoints = new();
        private readonly Dictionary<NetworkPeerId, float> _checkpointRetryAt = new();
        private readonly Dictionary<NetworkPeerId, BenchCheckpointSyncPacket> _pendingCheckpoints = new();
        private readonly Dictionary<NetworkPeerId, WalletSeedRetryState> _walletSeedOutstanding = new();
        private readonly WalletSeedAssembler _walletSeedAssembler = new();
        private readonly Dictionary<NetworkPeerId, (float NextAttempt, CatchUpChannels Sent)> _catchUpMarkers = new();

        private string? _walletRoom;
        private SaveSharing _walletSharing;
        private PlayerData? _walletSave;
        private Guid _walletSaveInstance;
        private bool _awaitingWalletSeed;
        private float _awaitingWalletSeedSince;
        private bool _initializedVitalsForConnection;
        private BenchCheckpointSyncPacket? _lastBenchCheckpoint;
        private PlayerData? _benchSave;

        private const float WalletSeedTimeoutSeconds = 20f;
        private const float WalletSeedRetrySeconds = 20f;
        private const float WalletSeedRetryIntervalSeconds = 0.25f;
        private const float CatchUpMarkerTimeoutSeconds = 20f;
        private const float InitialHandshakeTimeoutSeconds = WalletSeedRetrySeconds + CatchUpMarkerTimeoutSeconds;

        [Flags]
        private enum CatchUpChannels : byte
        {
            None = 0,
            Currency = 1,
            Death = 2,
            World = 4,
            All = Currency | Death | World
        }

        private enum HandshakeStage
        {
            WaitingForSave,
            SaveReady,
            SharingConfirmed,
            CatchUpStarted,
            CatchUpComplete,
            Ready,
            Rejected
        }

        private sealed class PeerCatchUp
        {
            public HandshakeStage Stage;
            public Guid ExpectedSaveInstance;
            public Guid LocalSaveInstance;
            public SaveSharing PeerSharingMask;
            public CatchUpChannels SentConsent;
            public CatchUpChannels ReceivedConsent;
            public CatchUpChannels ReceivedCatchUpChannels;
            public bool WalletSeedComplete;
            public bool WalletSeedReceived;
            public bool LifecycleQueued;
            public bool InventoryQueued;
            public bool QuestReplayStarted;
            public float HandshakeDeadline;
            public bool HasHandshakeDeadline;
            public WalletSeedPacket? PendingWalletSeed;

            public bool InventoryCatchUpComplete =>
                (PeerSharingMask & SaveSharing.Inventory) == 0 ||
                (InventoryQueued && ReceivedCatchUpChannels.HasFlag(CatchUpChannels.Currency));

            public bool QuestCatchUpComplete =>
                (PeerSharingMask & SaveSharing.QuestFlags) == 0 ||
                (ReceivedConsent.HasFlag(CatchUpChannels.World) && WorldCatchUpComplete);

            public bool WorldCatchUpComplete => ReceivedCatchUpChannels.HasFlag(CatchUpChannels.World);
        }

        public enum LocalSyncStage
        {
            WaitingForSave,
            WaitingForPeer,
            SynchronizingWallet,
            QueueingInitialState,
            InitialStateQueued
        }

        public LocalSyncStage GetLocalStage(NetworkPeerId peer)
        {
            if (!_initializedVitalsForConnection) return LocalSyncStage.WaitingForSave;
            if (!_peerCatchUps.TryGetValue(peer, out var state) ||
                state.Stage < HandshakeStage.CatchUpStarted || state.Stage == HandshakeStage.Rejected)
                return LocalSyncStage.WaitingForPeer;

            if (_walletSeedOutstanding.ContainsKey(peer) ||
                (_awaitingWalletSeed && _sessionService.SessionState?.RemotePeerId == peer))
                return LocalSyncStage.SynchronizingWallet;

            return _catchUpMarkers.ContainsKey(peer)
                ? LocalSyncStage.QueueingInitialState
                : LocalSyncStage.InitialStateQueued;
        }

        public Guid WalletSaveInstance => _walletSaveInstance;
        public bool AwaitingWalletSeed => _awaitingWalletSeed;

        internal bool IsPeerReady(NetworkPeerId peer) =>
            _peerCatchUps.TryGetValue(peer, out var state) && state.Stage == HandshakeStage.Ready &&
            IsCurrentSave(state);

        internal bool IsSharing(SaveSharing category) => (_sharingProvider() & category) != 0;

        internal bool CanShareWith(NetworkPeerId peer, SaveSharing category) =>
            HasMatchingSharing(peer, category, out var state) &&
            state.SentConsent.HasFlag(ConsentChannel(category));

        internal bool CanReceiveSharing(NetworkPeerId peer, SaveSharing category) =>
            HasMatchingSharing(peer, category, out var state) &&
            state.ReceivedConsent.HasFlag(ConsentChannel(category));

        private bool HasMatchingSharing(NetworkPeerId peer, SaveSharing category, out PeerCatchUp state) =>
            _peerCatchUps.TryGetValue(peer, out state!) &&
            state.Stage is >= HandshakeStage.CatchUpStarted and <= HandshakeStage.Ready &&
            IsCurrentSave(state) && state.PeerSharingMask == _sharingProvider() && IsSharing(category);

        private static CatchUpChannels ConsentChannel(SaveSharing category) =>
            category == SaveSharing.QuestFlags ? CatchUpChannels.World : CatchUpChannels.Currency;

        internal bool HasQueuedLifecycle(NetworkPeerId peer) =>
            _peerCatchUps.TryGetValue(peer, out var state) && state.Stage != HandshakeStage.Rejected &&
            state.LifecycleQueued;

        private bool IsCurrentSave(PeerCatchUp state) =>
            _initializedVitalsForConnection &&
            state.LocalSaveInstance != Guid.Empty && state.LocalSaveInstance == _walletSaveInstance &&
            ReferenceEquals(_walletSave, PlayerData.instance);

        private PeerCatchUp GetPeerCatchUp(NetworkPeerId peer)
        {
            if (!_peerCatchUps.TryGetValue(peer, out var state))
                _peerCatchUps.Add(peer, state = new PeerCatchUp());
            return state;
        }

        public BenchCheckpointSyncPacket? LastBenchCheckpoint => _lastBenchCheckpoint;
        public string? WalletRoom => _walletRoom;
        public PlayerData? WalletSave => _walletSave;

        private readonly struct WalletSeedRetryState
        {
            public readonly float Deadline;
            public readonly float NextAttempt;
            public readonly WalletSeedPacket Seed;
            public WalletSeedRetryState(float deadline, float nextAttempt, WalletSeedPacket seed)
            {
                Deadline = deadline;
                NextAttempt = nextAttempt;
                Seed = seed;
            }
        }

        public PeerHandshakeCoordinator(
            ISessionService sessionService,
            VitalsSyncService vitalsSync,
            DeathLifecycleCoordinator deathCoordinator,
            IInventorySyncService inventorySync,
            QuestStateSyncManager? questStateSync,
            EnemySyncController? enemySync,
            ReviveLifecycleCoordinator reviveCoordinator,
            InventoryApplicationCoordinator inventoryCoordinator,
            Func<VitalsSyncManager?> vitalsSyncManagerProvider,
            Func<INetworkTransport?> transportProvider,
            Func<NetworkDiagnostics?> diagnosticsProvider,
            Func<bool> isSaveReadyProvider,
            Action<DisconnectReason> disconnectCallback,
            Func<SaveSharing> sharingProvider)
        {
            _sessionService = sessionService ?? throw new ArgumentNullException(nameof(sessionService));
            _vitalsSync = vitalsSync ?? throw new ArgumentNullException(nameof(vitalsSync));
            _deathCoordinator = deathCoordinator ?? throw new ArgumentNullException(nameof(deathCoordinator));
            _inventorySync = inventorySync ?? throw new ArgumentNullException(nameof(inventorySync));
            _questStateSync = questStateSync;
            _enemySync = enemySync;
            _reviveCoordinator = reviveCoordinator ?? throw new ArgumentNullException(nameof(reviveCoordinator));
            _inventoryCoordinator = inventoryCoordinator ?? throw new ArgumentNullException(nameof(inventoryCoordinator));
            _vitalsSyncManagerProvider = vitalsSyncManagerProvider ?? throw new ArgumentNullException(nameof(vitalsSyncManagerProvider));
            _transportProvider = transportProvider ?? throw new ArgumentNullException(nameof(transportProvider));
            _diagnosticsProvider = diagnosticsProvider ?? throw new ArgumentNullException(nameof(diagnosticsProvider));
            _isSaveReadyProvider = isSaveReadyProvider ?? throw new ArgumentNullException(nameof(isSaveReadyProvider));
            _disconnectCallback = disconnectCallback ?? throw new ArgumentNullException(nameof(disconnectCallback));
            _sharingProvider = sharingProvider ?? throw new ArgumentNullException(nameof(sharingProvider));
        }

        public void Initialize() { }

        public void OnSessionStarted(bool isHost)
        {
            ResetPeerReadiness();
        }

        public void OnSessionEnded()
        {
            ResetPeerReadiness();
            _walletSave = null;
            _walletRoom = null;
            _lastBenchCheckpoint = null;
            _benchSave = null;
            _walletPeerInstances.Clear();
            _walletPeerBootstrapCompleted.Clear();
        }

        public void Dispose()
        {
            ResetPeerReadiness();
        }

        public void Update()
        {
            PumpPeerReadiness();
        }

        public void ResetPeerReadiness()
        {
            _walletSeedAssembler.Reset();
            _catchUpMarkers.Clear();
            _peerCatchUps.Clear();
            _pendingCheckpoints.Clear();
            _outgoingCheckpoints.Clear();
            _checkpointRetryAt.Clear();
            _initializedVitalsForConnection = false;
            _awaitingWalletSeed = false;
            _walletSeedOutstanding.Clear();
            _sessionService.SessionState?.ResetRemotePeerReadiness();
        }

        public void ResetPeerState(NetworkPeerId peer)
        {
            _peerCatchUps.Remove(peer);
            // Drop connection readiness, but keep the save identity and committed currency
            // watermark until the next handshake tells us whether this is a different save.
            _walletPeerBootstrapCompleted.Remove(peer);
            _pendingCheckpoints.Remove(peer);
            _outgoingCheckpoints.Remove(peer);
            _checkpointRetryAt.Remove(peer);
            _walletSeedOutstanding.Remove(peer);
            _catchUpMarkers.Remove(peer);
            if (_sessionService.SessionState?.RemotePeerId == peer)
            {
                _walletSeedAssembler.Reset();
                _awaitingWalletSeed = false;
            }
            _inventorySync.ResetPeerState(peer);
            _inventoryCoordinator.RemovePeer(peer);
            _questStateSync?.RemovePeer(peer);
            _enemySync?.ResetPeerState(peer);
            _sessionService.SessionState?.SetRemotePeerState(peer, PeerState.Authenticated);
        }

        public void PumpPeerReadiness()
        {
            if (!_isSaveReadyProvider()) return;
            var transport = _transportProvider();
            var session = _sessionService.SessionState;
            if (transport == null || session?.IsConnected != true) return;

            if (!_initializedVitalsForConnection)
            {
                var pd = PlayerData.instance;
                if (pd != null)
                {
                    string? room = transport is SteamP2PTransport steam
                        ? steam.CurrentLobbyId.m_SteamID.ToString()
                        : session.CurrentRoomCode;
                    var sharing = _sharingProvider();
                    bool resume = ReferenceEquals(_walletSave, pd) && !string.IsNullOrEmpty(room) &&
                                  _walletRoom == room && _walletSharing == sharing;
                    if (resume)
                    {
                        _vitalsSyncManagerProvider()?.FlushOrRollbackStagedCurrency();
                    }
                    else
                    {
                        _walletSave = pd;
                        _walletRoom = room;
                        _walletSharing = sharing;
                        _walletSaveInstance = Guid.NewGuid();
                        _walletPeerInstances.Clear();
                        _walletPeerBootstrapCompleted.Clear();
                        _vitalsSyncManagerProvider()?.ResetCurrencyJournal();
                    }
                    _vitalsSync.InitializeState(pd.health, pd.maxHealthBase, pd.silk,
                        Math.Max(1, pd.silkMax), pd.nailUpgrades, pd.geo, pd.ShellShards, preserveWallet: resume);
                    if (!session.IsHost && !resume && IsSharing(SaveSharing.Currency)) _vitalsSync.BeginWalletSeed();
                    _inventoryCoordinator.ObserveFragmentSave(pd);
                    _initializedVitalsForConnection = true;
                }
            }

            if (!_initializedVitalsForConnection) return;
            if (!PumpWalletSeed() || !PumpWalletSeedTimeout()) return;
            if (_vitalsSync.WalletSeedOverflow)
            {
                _disconnectCallback(DisconnectReason.ConnectionFailed);
                return;
            }

            foreach (var peer in session.RemotePeerIds)
            {
                var state = GetPeerCatchUp(peer);
                if (state.Stage == HandshakeStage.Rejected) continue;

                if (state.Stage == HandshakeStage.WaitingForSave)
                {
                    state.LocalSaveInstance = _walletSaveInstance;
                    state.Stage = HandshakeStage.SaveReady;
                    ExtendHandshakeDeadline(state, Time.unscaledTime, InitialHandshakeTimeoutSeconds);
                }
                if (!IsCurrentSave(state)) continue;

                float lastWorldProgress = Math.Max(_enemySync?.GetWorldReplayProgressAt(peer) ?? 0f,
                    _questStateSync?.GetQuestReplayProgressAt(peer) ?? 0f);
                if (lastWorldProgress > 0f)
                    ExtendHandshakeDeadline(state, lastWorldProgress, CatchUpMarkerTimeoutSeconds);

                QueueConsent(transport, peer, state);

                if (state.Stage == HandshakeStage.SaveReady)
                {
                    if (!state.SentConsent.HasFlag(CatchUpChannels.Currency) || state.ExpectedSaveInstance == Guid.Empty)
                    {
                        if (!CheckHandshakeDeadline(peer, state)) return;
                        continue;
                    }

                    state.Stage = HandshakeStage.SharingConfirmed;
                }

                if (state.Stage == HandshakeStage.SharingConfirmed && !StartCatchUp(transport, session, peer, state))
                    return;
                if (state.Stage == HandshakeStage.Rejected) continue;

                if (state.PendingWalletSeed.HasValue && !state.WalletSeedReceived &&
                    TryApplyCompletedWalletSeed(transport, peer, state, state.PendingWalletSeed.Value))
                {
                    state.PendingWalletSeed = null;
                }

                if (!state.QuestReplayStarted && CanShareWith(peer, SaveSharing.QuestFlags))
                {
                    _questStateSync?.ReplayAuthoredChanges(peer);
                    state.QuestReplayStarted = true;
                    ExtendHandshakeDeadline(state, Time.unscaledTime, CatchUpMarkerTimeoutSeconds);
                }

                if (HasQueuedLifecycle(peer)) PumpBenchCheckpoint(transport, peer, state);
                PumpCatchUpMarker(transport, peer, state);
                AdvanceReadiness(peer, state);
                if (!CheckHandshakeDeadline(peer, state)) return;
                if (state.Stage == HandshakeStage.Rejected) continue;

                if (_pendingCheckpoints.TryGetValue(peer, out var bench) &&
                    TryApplyRemoteBenchCheckpoint(bench.SceneName, bench.RespawnMarker, bench.SpawnType, bench.FacingRight))
                {
                    _pendingCheckpoints.Remove(peer);
                }
            }
        }

        private bool StartCatchUp(INetworkTransport transport, CoopSessionState session, NetworkPeerId peer,
            PeerCatchUp state)
        {
            state.Stage = HandshakeStage.CatchUpStarted;
            Guid saveInstance = state.ExpectedSaveInstance;
            bool existingPeer = _walletPeerInstances.TryGetValue(peer, out var previousSave);
            bool samePeerSave = existingPeer && previousSave == saveInstance;
            bool resumedPeer = samePeerSave &&
                _walletPeerBootstrapCompleted.TryGetValue(peer, out var bootstrapCompleted) && bootstrapCompleted;
            bool shareCurrency = IsSharing(SaveSharing.Currency);
            state.WalletSeedComplete = !shareCurrency || resumedPeer ||
                (!session.IsHost && session.RemotePeerId != peer);
            if (shareCurrency && samePeerSave && _vitalsSyncManagerProvider()?.CanResumeCurrencyPeer(peer) == false)
            {
                SilksongCoopPlugin.LogWarn($"[HandshakeCoordinator] Cannot resume wallet sync for peer {peer.Value}: currency journal exhausted.");
                return RejectPeer(peer, state, DisconnectReason.ConnectionFailed);
            }
            _walletPeerInstances[peer] = saveInstance;
            if (!resumedPeer)
            {
                if (_inventorySync is InventorySyncService concrete)
                    concrete.ResetCounterPeer(peer);
                if (!samePeerSave)
                {
                    _vitalsSync.ResetCurrencyPeer(peer);
                    if (existingPeer || session.IsHost)
                        _vitalsSyncManagerProvider()?.ForgetCurrencyPeer(peer);
                }
                if (shareCurrency && session.IsHost)
                {
                    var seed = _vitalsSync.CaptureWalletSeed(transport.LocalPeerId, session.RemotePeerIds);
                    if (_vitalsSyncManagerProvider()?.SendWalletSeed(peer, seed) != true)
                        _walletSeedOutstanding[peer] = new WalletSeedRetryState(Time.unscaledTime + WalletSeedRetrySeconds,
                            Time.unscaledTime + WalletSeedRetryIntervalSeconds, seed);
                    else
                        CompleteWalletBootstrap(peer, state);
                }
                else if (shareCurrency && session.RemotePeerId == peer)
                {
                    _vitalsSync.EnsureWalletSeedCollection();
                    _awaitingWalletSeed = true;
                    _awaitingWalletSeedSince = Time.unscaledTime;
                }
            }
            if (shareCurrency && (session.IsHost || resumedPeer || session.RemotePeerId != peer))
                _vitalsSyncManagerProvider()?.EnableCurrencyPeer(peer);

            state.InventoryQueued = !IsSharing(SaveSharing.Inventory);
            if (session.IsHost) _enemySync?.BeginCatchUpForNewPeer(peer);
            _vitalsSync.BroadcastCurrentVitals();
            if (shareCurrency) _vitalsSync.BroadcastClaimedPickups();
            if (_lastBenchCheckpoint.HasValue && ReferenceEquals(_benchSave, PlayerData.instance) &&
                session.IsHost)
                _outgoingCheckpoints[peer] = _lastBenchCheckpoint.Value;

            _catchUpMarkers[peer] = (Time.unscaledTime, CatchUpChannels.None);
            ExtendHandshakeDeadline(state, Time.unscaledTime, WalletSeedRetrySeconds + CatchUpMarkerTimeoutSeconds);
            return true;
        }

        private void QueueConsent(INetworkTransport transport, NetworkPeerId peer, PeerCatchUp state)
        {
            if (!state.SentConsent.HasFlag(CatchUpChannels.Currency))
            {
                if (!SendPeerReady(transport, peer, NetworkChannels.Currency)) return;
                state.SentConsent |= CatchUpChannels.Currency;
                ExtendHandshakeDeadline(state, Time.unscaledTime, CatchUpMarkerTimeoutSeconds);
            }
            if (IsSharing(SaveSharing.QuestFlags) && !state.SentConsent.HasFlag(CatchUpChannels.World) &&
                SendPeerReady(transport, peer, NetworkChannels.World))
            {
                state.SentConsent |= CatchUpChannels.World;
                ExtendHandshakeDeadline(state, Time.unscaledTime, CatchUpMarkerTimeoutSeconds);
            }
        }

        private void AdvanceReadiness(NetworkPeerId peer, PeerCatchUp state)
        {
            var session = _sessionService.SessionState;
            if (state.Stage != HandshakeStage.CatchUpStarted || !_isSaveReadyProvider() || !IsCurrentSave(state) ||
                state.ExpectedSaveInstance == Guid.Empty || state.PeerSharingMask != _sharingProvider() ||
                session?.IsConnected != true || !session.Peers.TryGet(peer, out _) ||
                _catchUpMarkers.ContainsKey(peer) || !state.ReceivedConsent.HasFlag(CatchUpChannels.Currency) ||
                !state.ReceivedCatchUpChannels.HasFlag(CatchUpChannels.Death) || !state.WorldCatchUpComplete ||
                !state.InventoryCatchUpComplete || !state.QuestCatchUpComplete ||
                (IsSharing(SaveSharing.Inventory) && _inventoryCoordinator.HasPendingInventoryApplications(peer)) ||
                (IsSharing(SaveSharing.Currency) &&
                    (!state.ReceivedCatchUpChannels.HasFlag(CatchUpChannels.Currency) ||
                     !state.WalletSeedComplete ||
                     _vitalsSyncManagerProvider()?.HasPendingWalletReconcile == true)))
                return;

            state.Stage = HandshakeStage.CatchUpComplete;
            state.Stage = HandshakeStage.Ready;
            state.HasHandshakeDeadline = false;
            session.SetRemotePeerState(peer, PeerState.Ready);
            // Vitals travel on a separate channel and can arrive before the first PeerReady.
            if (IsSharing(SaveSharing.Inventory)) _vitalsSync.BroadcastCurrentVitals();
        }

        private void PumpCatchUpMarker(INetworkTransport transport, NetworkPeerId peer, PeerCatchUp state)
        {
            if (!_catchUpMarkers.TryGetValue(peer, out var pending)) return;

            float now = Time.unscaledTime;
            if (now < pending.NextAttempt) return;

            if (!state.LifecycleQueued)
            {
                var position = HeroController.instance != null ? HeroController.instance.transform.position : Vector3.zero;
                if (PacketSender.SendTo(transport, peer, _deathCoordinator.CreateLifecycleSnapshot(position.x, position.y),
                        DeliveryMethod.ReliableOrdered, NetworkChannels.Death, 64, _diagnosticsProvider()))
                {
                    state.LifecycleQueued = true;
                    ExtendHandshakeDeadline(state, now, CatchUpMarkerTimeoutSeconds);
                }
            }

            if (!state.InventoryQueued && _inventoryCoordinator.BroadcastInitialInventory(peer))
            {
                state.InventoryQueued = true;
                ExtendHandshakeDeadline(state, now, CatchUpMarkerTimeoutSeconds);
            }

            if (HasQueuedLifecycle(peer)) PumpBenchCheckpoint(transport, peer, state);
            bool queued = state.LifecycleQueued && state.InventoryQueued &&
                          !_outgoingCheckpoints.ContainsKey(peer);
            if (queued && (_walletSeedOutstanding.ContainsKey(peer) ||
                           (_awaitingWalletSeed && _sessionService.SessionState.RemotePeerId == peer))) return;

            if (queued)
            {
                var sentBefore = pending.Sent;
                if ((pending.Sent & CatchUpChannels.Currency) == 0 &&
                    TrySendCatchUpMarker(transport, peer, state.ExpectedSaveInstance, NetworkChannels.Currency))
                    pending.Sent |= CatchUpChannels.Currency;
                if ((pending.Sent & CatchUpChannels.Death) == 0 &&
                    TrySendCatchUpMarker(transport, peer, state.ExpectedSaveInstance, NetworkChannels.Death))
                    pending.Sent |= CatchUpChannels.Death;
                if ((pending.Sent & CatchUpChannels.World) == 0 &&
                    (!IsSharing(SaveSharing.QuestFlags) || state.QuestReplayStarted) &&
                    _questStateSync?.HasPendingCatchUp(peer) != true &&
                    _enemySync?.HasPendingWorldReplay(peer) != true &&
                    TrySendCatchUpMarker(transport, peer, state.ExpectedSaveInstance, NetworkChannels.World))
                    pending.Sent |= CatchUpChannels.World;

                if (pending.Sent != sentBefore)
                    ExtendHandshakeDeadline(state, now, CatchUpMarkerTimeoutSeconds);

                if (pending.Sent == CatchUpChannels.All)
                {
                    // Outgoing markers are queued, but keep state.HandshakeDeadline armed until Ready.
                    _catchUpMarkers.Remove(peer);
                    return;
                }
            }

            _catchUpMarkers[peer] = (now + WalletSeedRetryIntervalSeconds, pending.Sent);
        }

        private static void ExtendHandshakeDeadline(PeerCatchUp state, float progressAt,
            float extensionSeconds = CatchUpMarkerTimeoutSeconds)
        {
            float candidate = progressAt + extensionSeconds;
            if (!state.HasHandshakeDeadline || candidate > state.HandshakeDeadline)
            {
                state.HandshakeDeadline = candidate;
                state.HasHandshakeDeadline = true;
            }
        }

        private bool CheckHandshakeDeadline(NetworkPeerId peer, PeerCatchUp state)
        {
            if (state.Stage == HandshakeStage.Ready || state.Stage == HandshakeStage.Rejected ||
                !state.HasHandshakeDeadline || Time.unscaledTime < state.HandshakeDeadline)
                return true;

            SilksongCoopPlugin.LogWarn($"[HandshakeCoordinator] Peer {peer.Value} handshake timed out in stage {state.Stage}.");
            return RejectPeer(peer, state, DisconnectReason.ConnectionFailed);
        }

        private bool RejectPeer(NetworkPeerId peer, PeerCatchUp state, DisconnectReason reason)
        {
            state.Stage = HandshakeStage.Rejected;
            state.HasHandshakeDeadline = false;
            state.PendingWalletSeed = null;
            _catchUpMarkers.Remove(peer);
            _walletSeedOutstanding.Remove(peer);
            _pendingCheckpoints.Remove(peer);
            _outgoingCheckpoints.Remove(peer);
            _checkpointRetryAt.Remove(peer);
            _vitalsSyncManagerProvider()?.OnCurrencyPeerDisconnected(peer);
            _inventoryCoordinator.RemovePeer(peer);
            _sessionService.SessionState?.SetRemotePeerState(peer, PeerState.Authenticated);
            if (_transportProvider() is SteamP2PTransport steam)
            {
                steam.FailReliablePeer(peer, reason);
                return true;
            }

            _disconnectCallback(reason);
            return false;
        }

        private bool TrySendCatchUpMarker(INetworkTransport transport, NetworkPeerId peer, Guid saveInstance, byte channel) =>
            PacketSender.SendTo(transport, peer, new CatchUpCompletePacket
            {
                Header = new PacketHeader(PacketType.CatchUpComplete, channel, 0, NetworkClock.NowMs),
                SaveInstance = saveInstance
            }, DeliveryMethod.ReliableOrdered, channel, PacketHeader.HeaderSize + 16, _diagnosticsProvider());

        private bool SendPeerReady(INetworkTransport transport, NetworkPeerId peer, byte channel) =>
            PacketSender.SendTo(transport, peer, new PeerReadyPacket
            {
                Header = new PacketHeader(PacketType.PeerReady, channel, 0, NetworkClock.NowMs),
                SaveInstance = _walletSaveInstance,
                Sharing = _sharingProvider()
            }, DeliveryMethod.ReliableOrdered, channel, PeerReadyPacket.WireSize, _diagnosticsProvider());

        public void HandlePeerReady(NetworkPeerId peer, Guid saveInstance, SaveSharing sharing,
            byte channel = NetworkChannels.Currency)
        {
            var session = _sessionService.SessionState;
            if (saveInstance == Guid.Empty || session?.IsConnected != true || !session.Peers.TryGet(peer, out _))
                return;

            var state = GetPeerCatchUp(peer);
            if (state.Stage == HandshakeStage.Rejected) return;
            if (sharing != _sharingProvider())
            {
                SilksongCoopPlugin.LogWarn("[HandshakeCoordinator] The peer selected different save sharing settings.");
                RejectPeer(peer, state, DisconnectReason.SaveSharingMismatch);
                return;
            }
            if (state.ExpectedSaveInstance != Guid.Empty && state.ExpectedSaveInstance != saveInstance)
            {
                SilksongCoopPlugin.LogWarn("[HandshakeCoordinator] The peer changed its save instance during catch-up.");
                RejectPeer(peer, state, DisconnectReason.ConnectionFailed);
                return;
            }

            var channelConsent = channel == NetworkChannels.World ? CatchUpChannels.World : CatchUpChannels.Currency;
            bool progressed = state.ExpectedSaveInstance == Guid.Empty || !state.ReceivedConsent.HasFlag(channelConsent);
            state.ExpectedSaveInstance = saveInstance;
            state.PeerSharingMask = sharing;
            state.ReceivedConsent |= channelConsent;
            if (progressed)
                ExtendHandshakeDeadline(state, Time.unscaledTime, CatchUpMarkerTimeoutSeconds);
            PumpPeerReadiness();
        }

        public void HandleCatchUpComplete(NetworkPeerId peer, Guid completedInstance, byte channel)
        {
            var marker = channel switch
            {
                NetworkChannels.Currency => CatchUpChannels.Currency,
                NetworkChannels.Death => CatchUpChannels.Death,
                NetworkChannels.World => CatchUpChannels.World,
                _ => CatchUpChannels.None
            };
            if (!_peerCatchUps.TryGetValue(peer, out var state) || !IsCurrentSave(state) ||
                state.Stage == HandshakeStage.Rejected || completedInstance != state.LocalSaveInstance ||
                marker == CatchUpChannels.None || !state.SentConsent.HasFlag(CatchUpChannels.Currency) ||
                (marker == CatchUpChannels.Currency && !state.ReceivedConsent.HasFlag(CatchUpChannels.Currency)) ||
                (marker == CatchUpChannels.World && IsSharing(SaveSharing.QuestFlags) &&
                    !state.ReceivedConsent.HasFlag(CatchUpChannels.World)))
            {
                _diagnosticsProvider()?.RecordRejected();
                return;
            }

            if (!state.ReceivedCatchUpChannels.HasFlag(marker))
                ExtendHandshakeDeadline(state, Time.unscaledTime, CatchUpMarkerTimeoutSeconds);
            state.ReceivedCatchUpChannels |= marker;
            AdvanceReadiness(peer, state);
        }

        public void HandleWalletSeed(NetworkPeerId peer, WalletSeedPacket seed)
        {
            var session = _sessionService.SessionState;
            if (!CanReceiveSharing(peer, SaveSharing.Currency) || session?.IsConnected != true ||
                session.IsHost || session.RemotePeerId != peer || _transportProvider() is not { } transport)
                return;

            var state = _peerCatchUps[peer];
            if (state.WalletSeedReceived) return;
            // A resumed local connection may not have armed seed collection; arm it
            // lazily so an incoming seed is never silently dropped.
            if (!_awaitingWalletSeed)
            {
                _vitalsSync.EnsureWalletSeedCollection();
                _awaitingWalletSeed = true;
                _awaitingWalletSeedSince = Time.unscaledTime;
            }
            if (!_walletSeedAssembler.TryAdd(seed, out var completedSeed))
            {
                float now = Time.unscaledTime;
                _awaitingWalletSeedSince = now;
                ExtendHandshakeDeadline(state, now, CatchUpMarkerTimeoutSeconds);
                return;
            }

            float completedAt = Time.unscaledTime;
            _awaitingWalletSeedSince = completedAt;
            ExtendHandshakeDeadline(state, completedAt, CatchUpMarkerTimeoutSeconds);

            if (!TryApplyCompletedWalletSeed(transport, peer, state, completedSeed))
            {
                state.PendingWalletSeed = completedSeed;
            }
        }

        private bool TryApplyCompletedWalletSeed(INetworkTransport transport, NetworkPeerId peer,
            PeerCatchUp state, WalletSeedPacket completedSeed)
        {
            try
            {
                _vitalsSync.ApplyWalletSeed(completedSeed, transport.LocalPeerId,
                    _vitalsSyncManagerProvider()?.GetPendingCurrencyPackets(peer) ?? Array.Empty<CurrencySyncPacket>());
            }
            catch (InvalidOperationException ex)
            {
                SilksongCoopPlugin.LogWarn($"[HandshakeCoordinator] Wallet seed local write failed; keeping seed pending retry: {ex.Message}");
                return false;
            }

            state.WalletSeedReceived = true;
            state.PendingWalletSeed = null;
            CompleteWalletBootstrap(peer, state);
            _awaitingWalletSeed = false;
            _vitalsSyncManagerProvider()?.EnableCurrencyPeer(peer);
            AdvanceReadiness(peer, state);
            return true;
        }

        private void CompleteWalletBootstrap(NetworkPeerId peer, PeerCatchUp state)
        {
            state.WalletSeedComplete = true;
            _walletPeerBootstrapCompleted[peer] = true;
            ExtendHandshakeDeadline(state, Time.unscaledTime, CatchUpMarkerTimeoutSeconds);
        }

        public void HandleBenchCheckpoint(NetworkPeerId peer, BenchCheckpointSyncPacket bench)
        {
            var session = _sessionService.SessionState;
            if (session?.IsHost == true && PlayerData.instance is { } save)
            {
                _lastBenchCheckpoint = bench;
                _benchSave = save;
                foreach (var recipient in session.RemotePeerIds)
                {
                    if (recipient != peer && _outgoingCheckpoints.ContainsKey(recipient))
                        _outgoingCheckpoints[recipient] = bench;
                }
                _outgoingCheckpoints.Remove(peer);
                _checkpointRetryAt.Remove(peer);
            }

            _pendingCheckpoints.Clear();
            if (!TryApplyRemoteBenchCheckpoint(bench.SceneName, bench.RespawnMarker, bench.SpawnType, bench.FacingRight))
                _pendingCheckpoints[peer] = bench;
        }

        public void BroadcastBenchCheckpoint(BenchCheckpointSyncPacket checkpoint)
        {
            _lastBenchCheckpoint = checkpoint;
            _benchSave = PlayerData.instance;
            _pendingCheckpoints.Clear();

            var session = _sessionService.SessionState;
            var transport = _transportProvider();
            if (session?.IsConnected != true || transport == null) return;
            foreach (var peer in session.RemotePeerIds)
            {
                _outgoingCheckpoints[peer] = checkpoint;
                if (HasQueuedLifecycle(peer))
                    PumpBenchCheckpoint(transport, peer, _peerCatchUps.TryGetValue(peer, out var state) ? state : null);
            }
        }

        private void PumpBenchCheckpoint(INetworkTransport transport, NetworkPeerId peer, PeerCatchUp? state = null)
        {
            if (!_outgoingCheckpoints.TryGetValue(peer, out var checkpoint)) return;
            float now = Time.unscaledTime;
            if (_checkpointRetryAt.TryGetValue(peer, out float retryAt) && now < retryAt) return;

            if (PacketSender.SendTo(transport, peer, checkpoint, DeliveryMethod.ReliableOrdered,
                    NetworkChannels.Death, 1024, _diagnosticsProvider()))
            {
                _outgoingCheckpoints.Remove(peer);
                _checkpointRetryAt.Remove(peer);
                if (state != null)
                    ExtendHandshakeDeadline(state, now, CatchUpMarkerTimeoutSeconds);
            }
            else
                _checkpointRetryAt[peer] = now + WalletSeedRetryIntervalSeconds;
        }

        public bool TryApplyRemoteBenchCheckpoint(string sceneName, string respawnMarker, int spawnType, bool facingRight)
        {
            try
            {
                var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
                if (!scene.isLoaded || scene.name != sceneName || GameManager.instance?.IsGameplayScene() != true)
                    return false;

                bool foundMarker = false;
                foreach (var marker in RespawnMarker.Markers)
                {
                    if (marker == null || marker.gameObject.scene != scene || marker.name != respawnMarker) continue;
                    foundMarker = true;
                    break;
                }
                if (!foundMarker) return false;

                using (RemoteApplyScope.Begin())
                {
                    var pd = PlayerData.instance;
                    if (pd != null)
                    {
                        pd.SetBenchRespawn(respawnMarker, sceneName, spawnType, facingRight);
                        SilksongCoopPlugin.LogInfo($"[HandshakeCoordinator] Applied remote bench checkpoint: {sceneName} / {respawnMarker}");
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[HandshakeCoordinator] Failed applying remote bench checkpoint: {ex.Message}");
            }
            return false;
        }

        private bool PumpWalletSeed()
        {
            if (_walletSeedOutstanding.Count == 0) return true;
            var session = _sessionService.SessionState;
            var transport = _transportProvider();
            if (session?.IsConnected != true || session.IsHost != true || transport == null)
            {
                _walletSeedOutstanding.Clear();
                return true;
            }

            var now = Time.unscaledTime;
            List<NetworkPeerId>? delivered = null;
            List<KeyValuePair<NetworkPeerId, WalletSeedRetryState>>? retries = null;
            foreach (var pair in _walletSeedOutstanding)
            {
                if (!CanShareWith(pair.Key, SaveSharing.Currency))
                {
                    if (_peerCatchUps.TryGetValue(pair.Key, out var state) && state.Stage == HandshakeStage.Rejected)
                    {
                        delivered ??= new List<NetworkPeerId>();
                        delivered.Add(pair.Key);
                    }
                    continue;
                }
                if (now < pair.Value.NextAttempt)
                {
                    continue;
                }

                if (_vitalsSyncManagerProvider()?.SendWalletSeed(pair.Key, pair.Value.Seed) == true)
                {
                    CompleteWalletBootstrap(pair.Key, _peerCatchUps[pair.Key]);
                    delivered ??= new List<NetworkPeerId>();
                    delivered.Add(pair.Key);
                    continue;
                }

                if (now < pair.Value.Deadline)
                {
                    retries ??= new List<KeyValuePair<NetworkPeerId, WalletSeedRetryState>>();
                    retries.Add(new KeyValuePair<NetworkPeerId, WalletSeedRetryState>(
                        pair.Key, new WalletSeedRetryState(pair.Value.Deadline, now + WalletSeedRetryIntervalSeconds, pair.Value.Seed)));
                    continue;
                }

                SilksongCoopPlugin.LogWarn("[HandshakeCoordinator] Wallet seed could not be queued.");
                if (transport is SteamP2PTransport)
                {
                    RejectPeer(pair.Key, _peerCatchUps[pair.Key], DisconnectReason.ConnectionFailed);
                    _catchUpMarkers.Remove(pair.Key);
                    delivered ??= new List<NetworkPeerId>();
                    delivered.Add(pair.Key);
                    continue;
                }

                _walletSeedOutstanding.Clear();
                _disconnectCallback(DisconnectReason.ConnectionFailed);
                return false;
            }

            if (delivered != null)
            {
                foreach (var peer in delivered) _walletSeedOutstanding.Remove(peer);
            }
            if (retries != null)
            {
                foreach (var retry in retries) _walletSeedOutstanding[retry.Key] = retry.Value;
            }
            return true;
        }

        private bool PumpWalletSeedTimeout()
        {
            if (!_awaitingWalletSeed || Time.unscaledTime - _awaitingWalletSeedSince < WalletSeedTimeoutSeconds)
                return true;

            _awaitingWalletSeed = false;
            SilksongCoopPlugin.LogWarn("[HandshakeCoordinator] Wallet seed was not received in time; disconnecting.");
            _disconnectCallback(DisconnectReason.ConnectionFailed);
            return false;
        }
    }
}
