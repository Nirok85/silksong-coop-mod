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

        private readonly HashSet<NetworkPeerId> _readySent = new();
        private readonly Dictionary<NetworkPeerId, Guid> _readyForCatchUp = new();
        private readonly Dictionary<NetworkPeerId, Guid> _walletPeerInstances = new();
        private readonly Dictionary<NetworkPeerId, bool> _walletPeerBootstrapCompleted = new();
        private readonly HashSet<NetworkPeerId> _initialStateSent = new();
        private readonly HashSet<NetworkPeerId> _pendingLifecycle = new();
        private readonly HashSet<NetworkPeerId> _pendingInitialInventory = new();
        private readonly Dictionary<NetworkPeerId, BenchCheckpointSyncPacket> _outgoingCheckpoints = new();
        private readonly Dictionary<NetworkPeerId, float> _checkpointRetryAt = new();
        private readonly Dictionary<NetworkPeerId, CatchUpChannels> _receivedCatchUpMarkers = new();
        private readonly Dictionary<NetworkPeerId, BenchCheckpointSyncPacket> _pendingCheckpoints = new();
        private readonly Dictionary<NetworkPeerId, WalletSeedRetryState> _walletSeedOutstanding = new();
        private readonly WalletSeedAssembler _walletSeedAssembler = new();
        private readonly HashSet<NetworkPeerId> _appliedWalletSeeds = new();
        private readonly Dictionary<NetworkPeerId, (float Deadline, float NextAttempt, CatchUpChannels Sent)> _catchUpMarkers = new();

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

        [Flags]
        private enum CatchUpChannels : byte
        {
            None = 0,
            Currency = 1,
            Death = 2,
            World = 4,
            All = Currency | Death | World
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
            if (!_readySent.Contains(peer) || !_readyForCatchUp.ContainsKey(peer))
                return LocalSyncStage.WaitingForPeer;

            if (_walletSeedOutstanding.ContainsKey(peer) ||
                (_awaitingWalletSeed && _sessionService.SessionState?.RemotePeerId == peer))
                return LocalSyncStage.SynchronizingWallet;

            return !_initialStateSent.Contains(peer) || _catchUpMarkers.ContainsKey(peer)
                ? LocalSyncStage.QueueingInitialState
                : LocalSyncStage.InitialStateQueued;
        }

        public Guid WalletSaveInstance => _walletSaveInstance;
        public bool AwaitingWalletSeed => _awaitingWalletSeed;

        internal bool IsPeerReady(NetworkPeerId peer) =>
            GetLocalStage(peer) == LocalSyncStage.InitialStateQueued &&
            _receivedCatchUpMarkers.TryGetValue(peer, out var received) && received == CatchUpChannels.All;
        internal bool IsSharing(SaveSharing category) => (_sharingProvider() & category) != 0;

        internal bool CanShareWith(NetworkPeerId peer, SaveSharing category) =>
            IsSharing(category) && _readyForCatchUp.ContainsKey(peer);

        internal bool HasQueuedLifecycle(NetworkPeerId peer) =>
            _initialStateSent.Contains(peer) && !_pendingLifecycle.Contains(peer);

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
            _appliedWalletSeeds.Clear();
            _catchUpMarkers.Clear();
            _readySent.Clear();
            _readyForCatchUp.Clear();
            _initialStateSent.Clear();
            _receivedCatchUpMarkers.Clear();
            _pendingCheckpoints.Clear();
            _pendingLifecycle.Clear();
            _pendingInitialInventory.Clear();
            _outgoingCheckpoints.Clear();
            _checkpointRetryAt.Clear();
            _initializedVitalsForConnection = false;
            _awaitingWalletSeed = false;
            _walletSeedOutstanding.Clear();
            _sessionService.SessionState?.ResetRemotePeerReadiness();
        }

        public void ResetPeerState(NetworkPeerId peer)
        {
            _readySent.Remove(peer);
            _readyForCatchUp.Remove(peer);
            // Drop connection readiness, but keep the save identity and committed currency
            // watermark until the next handshake tells us whether this is a different save.
            _walletPeerBootstrapCompleted.Remove(peer);
            _initialStateSent.Remove(peer);
            _receivedCatchUpMarkers.Remove(peer);
            _pendingCheckpoints.Remove(peer);
            _pendingLifecycle.Remove(peer);
            _pendingInitialInventory.Remove(peer);
            _outgoingCheckpoints.Remove(peer);
            _checkpointRetryAt.Remove(peer);
            _walletSeedOutstanding.Remove(peer);
            _catchUpMarkers.Remove(peer);
            _appliedWalletSeeds.Remove(peer);
            if (_sessionService.SessionState?.RemotePeerId == peer)
            {
                _walletSeedAssembler.Reset();
                _awaitingWalletSeed = false;
            }
            _inventorySync.ResetPeerState(peer);
            _inventoryCoordinator.RemovePeer(peer);
            _questStateSync?.RemovePeer(peer);
            _enemySync?.RemoveWorldReplay(peer);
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
                    if (!resume)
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
                if (!_readySent.Contains(peer))
                {
                    if (!SendPeerReady(transport, peer, NetworkChannels.Currency) ||
                        (IsSharing(SaveSharing.QuestFlags) && !SendPeerReady(transport, peer, NetworkChannels.World)))
                        continue;

                    _readySent.Add(peer);
                }

                if (_readyForCatchUp.TryGetValue(peer, out var saveInstance) && _initialStateSent.Add(peer))
                {
                    bool existingPeer = _walletPeerInstances.TryGetValue(peer, out var previousSave);
                    bool samePeerSave = existingPeer && previousSave == saveInstance;
                    bool resumedPeer = samePeerSave &&
                        _walletPeerBootstrapCompleted.TryGetValue(peer, out var bootstrapCompleted) && bootstrapCompleted;
                    bool shareCurrency = IsSharing(SaveSharing.Currency);
                    if (shareCurrency && samePeerSave && _vitalsSyncManagerProvider()?.CanResumeCurrencyPeer(peer) == false)
                    {
                        SilksongCoopPlugin.LogWarn($"[HandshakeCoordinator] Cannot resume wallet sync for peer {peer.Value}: currency journal exhausted.");
                        if (transport is SteamP2PTransport steam)
                            steam.FailReliablePeer(peer);
                        else
                        {
                            _disconnectCallback(DisconnectReason.ConnectionFailed);
                            return;
                        }
                        continue;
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
                                _walletPeerBootstrapCompleted[peer] = true;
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

                    _pendingLifecycle.Add(peer);
                    if (IsSharing(SaveSharing.Inventory)) _pendingInitialInventory.Add(peer);
                    if (session.IsHost) _enemySync?.BeginCatchUpForNewPeer(peer);
                    _vitalsSync.BroadcastCurrentVitals();
                    if (shareCurrency) _vitalsSync.BroadcastClaimedPickups();
                    if (IsSharing(SaveSharing.QuestFlags)) _questStateSync?.ReplayAuthoredChanges(peer);
                    if (_lastBenchCheckpoint.HasValue && ReferenceEquals(_benchSave, PlayerData.instance) &&
                        session.IsHost)
                        _outgoingCheckpoints[peer] = _lastBenchCheckpoint.Value;

                    _catchUpMarkers[peer] = (Time.unscaledTime + WalletSeedRetrySeconds + CatchUpMarkerTimeoutSeconds, Time.unscaledTime, CatchUpChannels.None);
                }

                if (HasQueuedLifecycle(peer)) PumpBenchCheckpoint(transport, peer);
                if (!PumpCatchUpMarker(transport, peer)) return;
                PublishPeerReadiness(peer);

                if (_pendingCheckpoints.TryGetValue(peer, out var bench) &&
                    TryApplyRemoteBenchCheckpoint(bench.SceneName, bench.RespawnMarker, bench.SpawnType, bench.FacingRight))
                {
                    _pendingCheckpoints.Remove(peer);
                }
            }
        }

        private void PublishPeerReadiness(NetworkPeerId peer)
        {
            var session = _sessionService.SessionState;
            if (session?.Peers.TryGet(peer, out var current) != true ||
                current.State == PeerState.Ready || !IsPeerReady(peer)) return;

            session.SetRemotePeerState(peer, PeerState.Ready);
            // Vitals travel on a separate channel and can arrive before the first PeerReady.
            if (IsSharing(SaveSharing.Inventory)) _vitalsSync.BroadcastCurrentVitals();
        }

        private bool PumpCatchUpMarker(INetworkTransport transport, NetworkPeerId peer)
        {
            if (!_catchUpMarkers.TryGetValue(peer, out var pending) ||
                !_readyForCatchUp.TryGetValue(peer, out var saveInstance))
                return true;

            float now = Time.unscaledTime;
            if (now < pending.NextAttempt) return true;
            float lastWorldProgress = Math.Max(_enemySync?.GetWorldReplayProgressAt(peer) ?? 0f,
                _questStateSync?.GetQuestReplayProgressAt(peer) ?? 0f);
            pending.Deadline = Math.Max(pending.Deadline, lastWorldProgress + CatchUpMarkerTimeoutSeconds);
            if (_pendingLifecycle.Contains(peer))
            {
                var position = HeroController.instance != null ? HeroController.instance.transform.position : Vector3.zero;
                if (PacketSender.SendTo(transport, peer, _deathCoordinator.CreateLifecycleSnapshot(position.x, position.y),
                        DeliveryMethod.ReliableOrdered, NetworkChannels.Death, 64, _diagnosticsProvider()))
                    _pendingLifecycle.Remove(peer);
            }

            if (_pendingInitialInventory.Contains(peer) && _inventoryCoordinator.BroadcastInitialInventory(peer))
                _pendingInitialInventory.Remove(peer);

            if (HasQueuedLifecycle(peer)) PumpBenchCheckpoint(transport, peer);
            bool queued = HasQueuedLifecycle(peer) && !_pendingInitialInventory.Contains(peer) &&
                          !_outgoingCheckpoints.ContainsKey(peer);
            if (queued && (_walletSeedOutstanding.ContainsKey(peer) ||
                           (_awaitingWalletSeed && _sessionService.SessionState.RemotePeerId == peer))) return true;

            if (queued)
            {
                if ((pending.Sent & CatchUpChannels.Currency) == 0 &&
                    TrySendCatchUpMarker(transport, peer, saveInstance, NetworkChannels.Currency))
                    pending.Sent |= CatchUpChannels.Currency;
                if ((pending.Sent & CatchUpChannels.Death) == 0 &&
                    TrySendCatchUpMarker(transport, peer, saveInstance, NetworkChannels.Death))
                    pending.Sent |= CatchUpChannels.Death;
                if ((pending.Sent & CatchUpChannels.World) == 0 &&
                    _questStateSync?.HasPendingCatchUp(peer) != true &&
                    _enemySync?.HasPendingWorldReplay(peer) != true &&
                    TrySendCatchUpMarker(transport, peer, saveInstance, NetworkChannels.World))
                    pending.Sent |= CatchUpChannels.World;
                if (pending.Sent == CatchUpChannels.All)
                {
                    _catchUpMarkers.Remove(peer);
                    return true;
                }
            }

            if (now < pending.Deadline)
            {
                _catchUpMarkers[peer] = (pending.Deadline, now + WalletSeedRetryIntervalSeconds, pending.Sent);
                return true;
            }

            _catchUpMarkers.Remove(peer);
            SilksongCoopPlugin.LogWarn("[HandshakeCoordinator] Catch-up marker could not be queued.");
            if (transport is SteamP2PTransport steam)
            {
                steam.FailReliablePeer(peer);
                return true;
            }

            _disconnectCallback(DisconnectReason.ConnectionFailed);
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

        public void HandlePeerReady(NetworkPeerId peer, Guid saveInstance, SaveSharing sharing)
        {
            var session = _sessionService.SessionState;
            if (saveInstance == Guid.Empty || session?.IsConnected != true || !session.Peers.TryGet(peer, out _))
                return;

            if (sharing != _sharingProvider())
            {
                _readyForCatchUp.Remove(peer);
                SilksongCoopPlugin.LogWarn("[HandshakeCoordinator] The peer selected different save sharing settings.");
                if (_transportProvider() is SteamP2PTransport steam)
                    steam.FailReliablePeer(peer, DisconnectReason.SaveSharingMismatch);
                else
                    _disconnectCallback(DisconnectReason.SaveSharingMismatch);
                return;
            }

            if (_readyForCatchUp.TryAdd(peer, saveInstance))
            {
                PumpPeerReadiness();
            }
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
            if (completedInstance == Guid.Empty || completedInstance != _walletSaveInstance || marker == CatchUpChannels.None)
            {
                _diagnosticsProvider()?.RecordRejected();
                return;
            }

            _receivedCatchUpMarkers.TryGetValue(peer, out var received);
            var combined = received | marker;
            _receivedCatchUpMarkers[peer] = combined;
            if (received != CatchUpChannels.All && combined == CatchUpChannels.All)
            {
                SilksongCoopPlugin.LogInfo($"[HandshakeCoordinator] Initial catch-up markers received from peer {peer.Value}.");
                PublishPeerReadiness(peer);
            }
        }

        public void HandleWalletSeed(NetworkPeerId peer, WalletSeedPacket seed)
        {
            var session = _sessionService.SessionState;
            if (CanShareWith(peer, SaveSharing.Currency) &&
                session?.IsConnected == true && !session.IsHost && session.RemotePeerId == peer &&
                _transportProvider() != null && !_appliedWalletSeeds.Contains(peer))
            {
                // A resumed local connection may not have armed seed collection; arm it
                // lazily so an incoming seed is never silently dropped.
                if (!_awaitingWalletSeed)
                {
                    _vitalsSync.EnsureWalletSeedCollection();
                    _awaitingWalletSeed = true;
                    _awaitingWalletSeedSince = Time.unscaledTime;
                }
                if (!_walletSeedAssembler.TryAdd(seed, out var completedSeed)) return;
                ApplyWalletSeed(peer, completedSeed);
                _appliedWalletSeeds.Add(peer);
                _walletPeerBootstrapCompleted[peer] = true;
                _awaitingWalletSeed = false;
                _vitalsSyncManagerProvider()?.EnableCurrencyPeer(peer);
            }
        }

        public void ApplyWalletSeed(NetworkPeerId peer, WalletSeedPacket seed)
        {
            var transport = _transportProvider();
            if (transport == null || !CanShareWith(peer, SaveSharing.Currency)) return;
            _vitalsSync.ApplyWalletSeed(seed, transport.LocalPeerId,
                _vitalsSyncManagerProvider()?.GetPendingCurrencyPackets(peer) ?? Array.Empty<CurrencySyncPacket>());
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
                if (HasQueuedLifecycle(peer)) PumpBenchCheckpoint(transport, peer);
            }
        }

        private void PumpBenchCheckpoint(INetworkTransport transport, NetworkPeerId peer)
        {
            if (!_outgoingCheckpoints.TryGetValue(peer, out var checkpoint)) return;
            float now = Time.unscaledTime;
            if (_checkpointRetryAt.TryGetValue(peer, out float retryAt) && now < retryAt) return;

            if (PacketSender.SendTo(transport, peer, checkpoint, DeliveryMethod.ReliableOrdered,
                    NetworkChannels.Death, 1024, _diagnosticsProvider()))
            {
                _outgoingCheckpoints.Remove(peer);
                _checkpointRetryAt.Remove(peer);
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
                if (now < pair.Value.NextAttempt)
                {
                    continue;
                }

                if (_vitalsSyncManagerProvider()?.SendWalletSeed(pair.Key, pair.Value.Seed) == true)
                {
                    _walletPeerBootstrapCompleted[pair.Key] = true;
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
                if (transport is SteamP2PTransport steam)
                {
                    steam.FailReliablePeer(pair.Key);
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
