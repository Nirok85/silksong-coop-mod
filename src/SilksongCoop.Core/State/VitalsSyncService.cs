using System;
using System.Collections.Generic;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;

namespace SilksongCoop.Core.State
{
    public enum CurrencyApplyResult
    {
        Applied,
        Deferred,
        AlreadyProcessed,
        Rejected,
        Failed
    }

    public enum CurrencyWriteStatus
    {
        Applied,
        Deferred,
        Failed
    }

    /// <summary>
    /// Synchronizes player vitals (health, silk, upgrades) and currency between co-op peers.
    /// </summary>
    public partial class VitalsSyncService : IVitalsSyncService
    {
        public Func<CurrencyType, int, CurrencyWriteStatus>? LocalCurrencyWriter { get; set; }
        #region Fields and Properties

        private static void Log(string msg) => CoopLog.Warn(msg);

        private readonly HashSet<Guid> _processedTransactions = new HashSet<Guid>();
        private readonly Queue<Guid> _transactionOrder = new Queue<Guid>();
        private readonly object _transactionLock = new object();
        private const int MaxTrackedTransactions = 500;

        // Monotonic per-sender sequence carried in PickupUniqueId. The GUID window is
        // intentionally capped at 500 (pinned by tests); after eviction a replayed old
        // packet has an older sequence and is still rejected here.
        private readonly Dictionary<(NetworkPeerId Peer, CurrencyType Currency), uint> _lastCurrencySequences = new();
        private readonly Dictionary<(NetworkPeerId Peer, CurrencyType Currency), uint> _stagedCurrencySequences = new();
        private readonly Dictionary<(NetworkPeerId Peer, CurrencyType Currency), (uint Sequence, Guid TransactionId)> _pendingFailedCurrency = new();
        private uint _currencySequence;

        // A join snapshot seeds the starting balance. Once a currency has changed,
        // only transactions can update it because snapshots have no causal watermark.
        private readonly HashSet<CurrencyType> _activeCurrencies = new();
        private readonly HashSet<CurrencyType> _committedActiveCurrencies = new();
        private readonly HashSet<CurrencyType> _seededCurrencies = new();
        private long _preSeedRemoteDeltaRosaries;
        private long _preSeedRemoteDeltaShards;
        private int _sharedRosaries;
        private int _sharedShellShards;
        private int _committedRosaries;
        private int _committedShellShards;

        // Physical drops exist in BOTH simulations (each client kills the same enemy and
        // spawns its own copy). A shared key lets the second pickup be credited only once.
        public const ulong PersistentPickupBit = 1UL << 63;

        private struct ClaimedPickup
        {
            public ulong Key;
            public float X;
            public float Y;
            public CurrencyType Currency;
            public bool ObservedLocally;
            public Guid StagedTransactionId;
        }

        private struct StagedCurrencyTransaction
        {
            public NetworkPeerId Sender;
            public CurrencySyncPacket Packet;
            public bool AdvanceSequence;
            public bool AddedSeedTransaction;
            public int PreSeedDelta;
        }

        private readonly List<StagedCurrencyTransaction> _stagedTransactions = new();
        private readonly HashSet<Guid> _stagedTransactionIds = new();

        private readonly List<ClaimedPickup> _claimedPickups = new List<ClaimedPickup>();
        private const int MaxTrackedPickupKeys = 1024;

        public int LocalHealth { get; private set; } = 5;
        public int LocalSilk { get; private set; } = 9;
        public int SharedMaxHealth { get; private set; } = 5;
        public int SharedMaxSilkSpools { get; private set; } = 1;
        public int SharedNeedleUpgradeLevel { get; private set; } = 0;
        public int SharedRosaries { get => Math.Max(0, _sharedRosaries); private set => _sharedRosaries = value; }
        public int SharedShellShards { get => Math.Max(0, _sharedShellShards); private set => _sharedShellShards = value; }

        // Remote (partner) vitals for HUD display. Updated from incoming VitalsSync packets.
        private int _remoteHealth;
        public int RemoteHealth
        {
            get { lock (_stateLock) { return _remoteHealth; } }
            private set { lock (_stateLock) { _remoteHealth = value; } }
        }

        // Per-peer snapshots; legacy Remote* fields above mirror the primary peer.
        private readonly Dictionary<NetworkPeerId, RemotePeerVitals> _remoteVitals =
            new Dictionary<NetworkPeerId, RemotePeerVitals>();
        // Cached read-only view returned by RemotePeers. Rebuilt under _stateLock after
        // every mutation of _remoteVitals, so reads outside mutations allocate nothing.
        // The view wraps a private copy so callers cannot mutate the live dictionary.
        private IReadOnlyList<RemotePeerVitals> _remotePeersSnapshot = Array.Empty<RemotePeerVitals>();
        private NetworkPeerId? _primaryRemotePeer;

        /// <summary>Snapshot of every peer that has sent vitals this session.</summary>
        public IReadOnlyList<RemotePeerVitals> RemotePeers
        {
            get
            {
                lock (_stateLock)
                {
                    return _remotePeersSnapshot;
                }
            }
        }

        /// <summary>
        /// Rebuilds the cached <see cref="RemotePeers"/> snapshot. Must be called under
        /// <see cref="_stateLock"/> after <see cref="_remoteVitals"/> was mutated.
        /// </summary>
        private void RebuildRemotePeersSnapshot()
        {
            if (_remoteVitals.Count == 0)
            {
                _remotePeersSnapshot = Array.Empty<RemotePeerVitals>();
                return;
            }

            var snapshot = new RemotePeerVitals[_remoteVitals.Count];
            _remoteVitals.Values.CopyTo(snapshot, 0);
            _remotePeersSnapshot = Array.AsReadOnly(snapshot);
        }

        public bool TryGetRemoteVitals(NetworkPeerId peer, out RemotePeerVitals vitals)
        {
            lock (_stateLock)
            {
                return _remoteVitals.TryGetValue(peer, out vitals);
            }
        }

        private int _remoteSilk;
        public int RemoteSilk
        {
            get { lock (_stateLock) { return _remoteSilk; } }
            private set { lock (_stateLock) { _remoteSilk = value; } }
        }

        private int _remoteMaxHealth;
        public int RemoteMaxHealth
        {
            get { lock (_stateLock) { return _remoteMaxHealth; } }
            private set { lock (_stateLock) { _remoteMaxHealth = value; } }
        }

        private int _remoteMaxSilk;
        public int RemoteMaxSilk
        {
            get { lock (_stateLock) { return _remoteMaxSilk; } }
            private set { lock (_stateLock) { _remoteMaxSilk = value; } }
        }

        private int _remoteNeedleUpgradeLevel;
        /// <summary>
        /// The remote player's needle upgrade level as observed from their last
        /// <see cref="VitalsSyncPacket"/> (BUG-06: authoritative source for remote clone
        /// damage instead of the local PlayerData).
        /// </summary>
        public int RemoteNeedleUpgradeLevel
        {
            get { lock (_stateLock) { return _remoteNeedleUpgradeLevel; } }
            private set { lock (_stateLock) { _remoteNeedleUpgradeLevel = value; } }
        }

        private bool _hasRemoteData;
        public bool HasRemoteData
        {
            get { lock (_stateLock) { return _hasRemoteData; } }
            private set { lock (_stateLock) { _hasRemoteData = value; } }
        }

        private readonly object _stateLock = new object();

        #endregion

        #region Events

        public event Action<int, int>? OnRemoteVitalsObserved;
        public event Action<NetworkPeerId, int, int>? OnRemotePeerVitalsObserved;
        public event Action<int>? OnSharedMaxHealthChanged;
        public event Action<int>? OnSharedMaxSilkChanged;
        public event Action<int>? OnSharedNeedleUpgradeChanged;
        public event Action<CurrencyType, int, int>? OnSharedCurrencyChanged;
        public event Action<VitalsSyncPacket>? OnOutgoingVitalsBroadcast;
        public event Action<CurrencySyncPacket>? OnOutgoingCurrencyBroadcast;

        /// <summary>
        /// Raised when a remote pickup was credited; the Unity layer destroys the local copy
        /// of the same drop so both players cannot collect it twice.
        /// </summary>
        public event Action<CurrencyType, ulong, float, float>? OnRemotePickupClaimed;

        /// <summary>
        /// Initializes the local player's vitals and currency state.
        /// </summary>
        /// <param name="initialHealth">Initial health value.</param>
        /// <param name="initialMaxHealth">Initial maximum health value.</param>
        /// <param name="initialSilk">Initial silk value.</param>
        /// <param name="initialMaxSilkSpools">Initial maximum silk spools.</param>
        /// <param name="needleLevel">Initial needle upgrade level.</param>
        /// <param name="initialRosaries">Initial rosaries currency.</param>
        /// <param name="initialShards">Initial shell shards currency.</param>
        public void InitializeState(int initialHealth, int initialMaxHealth, int initialSilk, int initialMaxSilkSpools, int needleLevel, int initialRosaries, int initialShards, bool preserveWallet = false)
        {
            lock (_stateLock)
            {
                LocalHealth = initialHealth;
                SharedMaxHealth = initialMaxHealth;
                LocalSilk = initialSilk;
                SharedMaxSilkSpools = initialMaxSilkSpools;
                SharedNeedleUpgradeLevel = needleLevel;

                // BUG-11: reset the remote vitals HUD state too — otherwise a reconnect
                // shows the previous partner's stale health/silk until a new packet arrives.
                _remoteHealth = 0;
                _remoteSilk = 0;
                _remoteMaxHealth = 0;
                _remoteMaxSilk = 0;
                _remoteNeedleUpgradeLevel = 0;
                _hasRemoteData = false;
                _remoteVitals.Clear();
                _remotePeersSnapshot = Array.Empty<RemotePeerVitals>();
                // (the view is rebuilt by ClearRemotePeers/InitializeState explicitly;
                // this line keeps the invariant even if the dictionary is cleared here)
                _primaryRemotePeer = null;
            }
            if (preserveWallet) return;
            lock (_transactionLock)
            {
                SharedRosaries = initialRosaries;
                SharedShellShards = initialShards;
                _committedRosaries = initialRosaries;
                _committedShellShards = initialShards;
                // New session: peer sequences restart from 1 on both sides. Currency transaction
                // GUIDs also restart, so the dedup buffer must not carry over stale entries
                // from a previous session (a reconnecting peer would otherwise have its
                // legitimate transactions dropped).
                _lastCurrencySequences.Clear();
                _stagedCurrencySequences.Clear();
                _pendingFailedCurrency.Clear();
                _stagedTransactions.Clear();
                _stagedTransactionIds.Clear();
                _activeCurrencies.Clear();
                _committedActiveCurrencies.Clear();
                _seededCurrencies.Clear();
                _preSeedRemoteDeltaRosaries = 0;
                _preSeedRemoteDeltaShards = 0;
                _processedTransactions.Clear();
                _transactionOrder.Clear();
                _currencySequence = 0;
                _seedTransactions.Clear();
                _collectingWalletSeed = false;
                WalletSeedOverflow = false;
                // _claimedPickups intentionally survives: a peer that connects later must be
                // told which drops were already collected so it can remove its local copies.
            }
        }

        #endregion

        #region State Synchronization

        /// <summary>
        /// Handles local player taking damage.
        /// </summary>
        /// <param name="damageAmount">Amount of damage taken.</param>
        /// <param name="newHealth">New health value after damage.</param>
        public void OnLocalDamageTaken(int damageAmount, int newHealth)
        {
            lock (_stateLock) { LocalHealth = Math.Max(0, Math.Min(SharedMaxHealth > 0 ? SharedMaxHealth : int.MaxValue, newHealth)); }
            // Current health reduction is local only. We do not sync damage to partner's current HP.
            // We broadcast an informational packet so the partner UI can display teammate health bars.
            BroadcastCurrentVitals();
        }

        /// <summary>
        /// Handles local player using silk.
        /// </summary>
        /// <param name="silkUsed">Amount of silk used.</param>
        /// <param name="newSilk">New silk value after use.</param>
        public void OnLocalSilkUsed(int silkUsed, int newSilk)
        {
            lock (_stateLock) { LocalSilk = Math.Max(0, newSilk); }
            // Current silk is local only.
            BroadcastCurrentVitals();
        }

        /// <summary>
        /// Handles local player gaining health.
        /// </summary>
        /// <param name="healAmount">Amount of health gained.</param>
        /// <param name="newHealth">New health value after healing.</param>
        public void OnLocalHealthGained(int healAmount, int newHealth)
        {
            lock (_stateLock)
            {
                LocalHealth = Math.Max(0, Math.Min(SharedMaxHealth > 0 ? SharedMaxHealth : int.MaxValue, newHealth));
            }
            BroadcastCurrentVitals();
        }

        /// <summary>
        /// Handles local player gaining silk.
        /// </summary>
        /// <param name="silkGain">Amount of silk gained.</param>
        /// <param name="newSilk">New silk value after gain.</param>
        public void OnLocalSilkGained(int silkGain, int newSilk)
        {
            lock (_stateLock)
            {
                LocalSilk = Math.Min(Math.Max(9, SharedMaxSilkSpools), newSilk);
            }
            BroadcastCurrentVitals();
        }

        /// <summary>
        /// Handles local player's max health being upgraded.
        /// </summary>
        /// <param name="newMaxHealth">New maximum health value.</param>
        public void OnLocalMaxHealthUpgrade(int newMaxHealth)
        {
            bool changed;
            lock (_stateLock)
            {
                if (newMaxHealth > SharedMaxHealth)
                {
                    SharedMaxHealth = newMaxHealth;
                    changed = true;
                }
                else
                {
                    changed = false;
                }
            }
            if (changed)
            {
                OnSharedMaxHealthChanged?.Invoke(SharedMaxHealth);
                BroadcastCurrentVitals();
            }
        }

        /// <summary>
        /// Handles local player's max silk being upgraded.
        /// </summary>
        /// <param name="newMaxSilk">New maximum silk spools value.</param>
        public void OnLocalMaxSilkUpgrade(int newMaxSilk)
        {
            bool changed;
            lock (_stateLock)
            {
                if (newMaxSilk > SharedMaxSilkSpools)
                {
                    SharedMaxSilkSpools = newMaxSilk;
                    changed = true;
                }
                else
                {
                    changed = false;
                }
            }
            if (changed)
            {
                OnSharedMaxSilkChanged?.Invoke(SharedMaxSilkSpools);
                BroadcastCurrentVitals();
            }
        }

        /// <summary>
        /// Handles local player's needle being upgraded.
        /// </summary>
        /// <param name="newNeedleLevel">New needle upgrade level.</param>
        public void OnLocalNeedleUpgrade(int newNeedleLevel)
        {
            bool changed;
            lock (_stateLock)
            {
                if (newNeedleLevel > SharedNeedleUpgradeLevel)
                {
                    SharedNeedleUpgradeLevel = newNeedleLevel;
                    changed = true;
                }
                else
                {
                    changed = false;
                }
            }
            if (changed)
            {
                OnSharedNeedleUpgradeChanged?.Invoke(SharedNeedleUpgradeLevel);
                BroadcastCurrentVitals();
            }
        }

        #endregion

        #region Packet Handling

        /// <summary>
        /// Handles an incoming vitals sync packet from a remote peer.
        /// </summary>
        /// <param name="sender">The peer that sent the packet.</param>
        /// <param name="packet">The vitals sync packet to process.</param>
        public void HandleVitalsPacket(NetworkPeerId sender, VitalsSyncPacket packet) =>
            HandleVitalsPacket(sender, packet, shareUpgrades: true);

        /// <summary>Observes remote vitals for display and optionally applies permanent upgrades.</summary>
        public void HandleVitalsPacket(NetworkPeerId sender, VitalsSyncPacket packet, bool shareUpgrades)
        {
            try
            {
                // Store per-peer vitals; the legacy fields mirror the primary peer.
                bool isPrimary;
                lock (_stateLock)
                {
                    var snapshot = new RemotePeerVitals(
                        sender,
                        packet.CurrentHealth,
                        packet.CurrentSilk,
                        packet.MaxHealth,
                        packet.MaxSilkSpools,
                        packet.NeedleUpgradeLevel);
                    _remoteVitals[sender] = snapshot;
                    RebuildRemotePeersSnapshot();

                    if (!_primaryRemotePeer.HasValue)
                    {
                        _primaryRemotePeer = sender;
                    }

                    isPrimary = _primaryRemotePeer.Value == sender;
                    if (isPrimary)
                    {
                        _remoteHealth = snapshot.Health;
                        _remoteSilk = snapshot.Silk;
                        _remoteMaxHealth = snapshot.MaxHealth;
                        _remoteMaxSilk = snapshot.MaxSilkSpools;
                        _remoteNeedleUpgradeLevel = snapshot.NeedleUpgradeLevel;
                    }
                    _hasRemoteData = true;
                }

                // Update remote player observation (for HUD display)
                OnRemotePeerVitalsObserved?.Invoke(sender, packet.CurrentHealth, packet.CurrentSilk);
                if (isPrimary)
                {
                    OnRemoteVitalsObserved?.Invoke(packet.CurrentHealth, packet.CurrentSilk);
                }

                if (!shareUpgrades) return;

                // Synchronize progression upgrades if remote has acquired a higher tier
                bool hpChanged, silkChanged, needleChanged;
                int newMaxHp, newMaxSilk, newNeedleLevel;
                lock (_stateLock)
                {
                    hpChanged = packet.MaxHealth > SharedMaxHealth;
                    silkChanged = packet.MaxSilkSpools > SharedMaxSilkSpools;
                    needleChanged = packet.NeedleUpgradeLevel > SharedNeedleUpgradeLevel;
                    if (hpChanged) SharedMaxHealth = packet.MaxHealth;
                    if (silkChanged) SharedMaxSilkSpools = packet.MaxSilkSpools;
                    if (needleChanged) SharedNeedleUpgradeLevel = packet.NeedleUpgradeLevel;
                    newMaxHp = SharedMaxHealth;
                    newMaxSilk = SharedMaxSilkSpools;
                    newNeedleLevel = SharedNeedleUpgradeLevel;
                }
                if (hpChanged) OnSharedMaxHealthChanged?.Invoke(newMaxHp);
                if (silkChanged) OnSharedMaxSilkChanged?.Invoke(newMaxSilk);
                if (needleChanged) OnSharedNeedleUpgradeChanged?.Invoke(newNeedleLevel);
            }
            catch (Exception ex)
            {
                Log($"[VitalsSyncService] HandleVitalsPacket error: {ex.Message}");
            }
        }

        /// <summary>
        /// Removes one peer's vitals (disconnect). Promotes the next peer to primary if
        /// the departing peer was the one mirrored by the legacy Remote* properties.
        /// </summary>
        public void RemoveRemotePeer(NetworkPeerId peer)
        {
            lock (_stateLock)
            {
                if (!_remoteVitals.Remove(peer)) return;

                if (_primaryRemotePeer.HasValue && _primaryRemotePeer.Value == peer)
                {
                    _primaryRemotePeer = null;
                    foreach (var candidate in _remoteVitals.Keys)
                    {
                        _primaryRemotePeer = candidate;
                        break;
                    }

                    if (_primaryRemotePeer.HasValue &&
                        _remoteVitals.TryGetValue(_primaryRemotePeer.Value, out var promoted))
                    {
                        _remoteHealth = promoted.Health;
                        _remoteSilk = promoted.Silk;
                        _remoteMaxHealth = promoted.MaxHealth;
                        _remoteMaxSilk = promoted.MaxSilkSpools;
                        _remoteNeedleUpgradeLevel = promoted.NeedleUpgradeLevel;
                    }
                    else
                    {
                        _remoteHealth = 0;
                        _remoteSilk = 0;
                        _remoteMaxHealth = 0;
                        _remoteMaxSilk = 0;
                        _remoteNeedleUpgradeLevel = 0;
                    }
                }

                _hasRemoteData = _remoteVitals.Count > 0;
                RebuildRemotePeersSnapshot();
            }
        }

        /// <summary>Clears every per-peer vitals snapshot (session end / reconnect).</summary>
        public void ClearRemotePeers()
        {
            lock (_stateLock)
            {
                _remoteVitals.Clear();
                RebuildRemotePeersSnapshot();
                _primaryRemotePeer = null;
                _remoteHealth = 0;
                _remoteSilk = 0;
                _remoteMaxHealth = 0;
                _remoteMaxSilk = 0;
                _remoteNeedleUpgradeLevel = 0;
                _hasRemoteData = false;
            }
        }

        #endregion

        #region Broadcasting

        /// <summary>
        /// Broadcasts the current local player's vitals to the remote peer.
        /// </summary>
        public void BroadcastCurrentVitals()
        {
            try
            {
                int health, silk, maxHp, maxSilk, needleLevel;
                lock (_stateLock)
                {
                    health = LocalHealth;
                    silk = LocalSilk;
                    maxHp = SharedMaxHealth;
                    maxSilk = SharedMaxSilkSpools;
                    needleLevel = SharedNeedleUpgradeLevel;
                }
                var packet = new VitalsSyncPacket
                {
                    Header = new PacketHeader(PacketType.VitalsSync, 2, 0, NetworkClock.NowMs),
                    CurrentHealth = (byte)Math.Clamp(health, 0, 255),
                    CurrentSilk = (byte)Math.Clamp(silk, 0, 255),
                    MaxHealth = (byte)Math.Clamp(maxHp, 0, 255),
                    MaxSilkSpools = (byte)Math.Clamp(maxSilk, 0, 255),
                    NeedleUpgradeLevel = (byte)Math.Clamp(needleLevel, 0, 255)
                };

                OnOutgoingVitalsBroadcast?.Invoke(packet);
            }
            catch (Exception ex)
            {
                Log($"[VitalsSyncService] BroadcastCurrentVitals error: {ex.Message}");
            }
        }

        #endregion
    }
}
