using System;
using HarmonyLib;
using System.Collections.Generic;
using System.Linq;
using SilksongCoop.Mod.Networking;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Events;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Protocol.Packets;
using SilksongCoop.Core.State;
using SilksongCoop.Mod.State;
using UnityEngine;

namespace SilksongCoop.Mod.Services
{
    /// <summary>
    /// Bridges VitalsSyncService with transport and game state, replacing inline callbacks.
    /// </summary>
    public class VitalsSyncManager : ISyncOrchestrator, IDisposable
    {
        private readonly ISessionService _sessionService;
        private readonly ITransportService _transportService;
        private readonly IVitalsSyncService _vitalsSync;
        private readonly DeathLifecycleCoordinator _deathCoordinator;
        private readonly EnemySyncController? _enemySync;
        private readonly Dictionary<NetworkPeerId, List<CurrencySyncPacket>> _currencyJournal = new();
        private readonly HashSet<NetworkPeerId> _exhaustedCurrencyJournals = new();
        /// <summary>Peers already warned about a filling journal; warns once per peer.</summary>
        private readonly HashSet<NetworkPeerId> _journalWarned = new();
        private readonly HashSet<NetworkPeerId> _currencyPeersReady = new();
        // Per-peer cursor in the unconfirmed journal. A reconnect starts again at index zero.
        private readonly Dictionary<NetworkPeerId, int> _nextCurrencySend = new();
        private readonly Dictionary<NetworkPeerId, (Guid TransactionId, float NextRetryAt, float Deadline)> _currencyHeadAwait = new();
        private readonly Dictionary<NetworkPeerId, (WalletSeedPacket[] Parts, int Next)> _seedSends = new();
        private readonly Dictionary<NetworkPeerId, (VitalsSyncPacket Packet, float RetryAt)> _pendingVitals = new();
        private readonly List<(NetworkPeerId Peer, Guid TransactionId)> _deferredReceipts = new();
        private Action<NetworkPeerId, Guid>? _onDeferredReceiptFailed;
        private bool _applyingLocalCurrency;
        private float _walletReconcileDeadline;

        private const int MaxUnconfirmedTransactions = 4096;
        private const float VitalsRetrySeconds = 0.25f;
        private const float CurrencyReceiptRetrySeconds = 2.0f;
        private const float CurrencyReceiptTimeoutSeconds = 30.0f;
        private const float WalletReconcileTimeoutSeconds = 30.0f;

        private static readonly System.Reflection.FieldInfo CurrencyUpdateQueued =
            AccessTools.Field(typeof(CurrencyManager), "updateQueued");
        private static readonly Action<int, CurrencyType, bool> ProcessCurrency =
            AccessTools.MethodDelegate<Action<int, CurrencyType, bool>>(
                AccessTools.Method(typeof(CurrencyManager), "ProcessCurrency",
                    new[] { typeof(int), typeof(CurrencyType), typeof(bool) }));

        /// <summary>
        /// Optional diagnostics sink, wired up after the Menu UI is created.
        /// </summary>
        public INetworkDiagnostics? Diagnostics { get; set; }

        public VitalsSyncManager(
            ISessionService sessionService,
            ITransportService transportService,
            IVitalsSyncService vitalsSync,
            DeathLifecycleCoordinator deathCoordinator,
            EnemySyncController? enemySync)
        {
            _sessionService = sessionService;
            _transportService = transportService;
            _vitalsSync = vitalsSync;
            _deathCoordinator = deathCoordinator;
            _enemySync = enemySync;

            _vitalsSync.OnOutgoingVitalsBroadcast += OnOutgoingVitals;
            _vitalsSync.OnOutgoingCurrencyBroadcast += OnOutgoingCurrency;
            _vitalsSync.OnSharedMaxHealthChanged += OnSharedMaxHealthChanged;
            _vitalsSync.OnSharedNeedleUpgradeChanged += OnSharedNeedleUpgradeChanged;
            _vitalsSync.OnSharedMaxSilkChanged += OnSharedMaxSilkChanged;
            _vitalsSync.OnSharedCurrencyChanged += OnSharedCurrencyChanged;
            _vitalsSync.OnRemotePickupClaimed += OnRemotePickupClaimed;
            if (_vitalsSync is VitalsSyncService concrete)
                concrete.LocalCurrencyWriter = ApplyLocalCurrencyToSave;
        }

        public void Dispose()
        {
            if (_vitalsSync is VitalsSyncService concrete &&
                ReferenceEquals(concrete.LocalCurrencyWriter, (Func<Core.Protocol.Packets.CurrencyType, int, CurrencyWriteStatus>)ApplyLocalCurrencyToSave))
            {
                concrete.LocalCurrencyWriter = null;
            }
            _vitalsSync.OnOutgoingVitalsBroadcast -= OnOutgoingVitals;
            _vitalsSync.OnOutgoingCurrencyBroadcast -= OnOutgoingCurrency;
            _vitalsSync.OnSharedMaxHealthChanged -= OnSharedMaxHealthChanged;
            _vitalsSync.OnSharedNeedleUpgradeChanged -= OnSharedNeedleUpgradeChanged;
            _vitalsSync.OnSharedMaxSilkChanged -= OnSharedMaxSilkChanged;
            _vitalsSync.OnSharedCurrencyChanged -= OnSharedCurrencyChanged;
            _vitalsSync.OnRemotePickupClaimed -= OnRemotePickupClaimed;
            _pendingVitals.Clear();
            _deferredReceipts.Clear();
        }

        public void Initialize() { }
        public void Update()
        {
            var session = _sessionService.SessionState;
            if (session?.IsConnected != true || !session.RemotePeerId.HasValue) return;

            var transport = _transportService.ActiveTransport;
            if (transport != null && _pendingVitals.Count > 0)
            {
                float now = Time.unscaledTime;
                foreach (var peer in session.RemotePeerIds)
                    if (_pendingVitals.TryGetValue(peer, out var pending) && now >= pending.RetryAt)
                        SendVitals(transport, peer, pending.Packet, now);
            }

            foreach (var peer in session.RemotePeerIds) FlushCurrencyJournal(peer);
            if (_walletReconcilePlayerData != null && !(bool)CurrencyUpdateQueued.GetValue(null))
                OnCurrencyQueueDrained();
        }

        public void OnSessionStarted(bool isHost) { }

        public void OnSessionEnded()
        {
            FlushOrRollbackStagedCurrency();
            _currencyPeersReady.Clear();
            _nextCurrencySend.Clear();
            _currencyHeadAwait.Clear();
            _seedSends.Clear();
            _pendingVitals.Clear();
            _deferredReceipts.Clear();
            _walletReconcilePlayerData = null;
            _walletReconcileDeadline = 0f;
        }

        internal void ResetCurrencyJournal()
        {
            _currencyJournal.Clear();
            _nextCurrencySend.Clear();
            _currencyHeadAwait.Clear();
            _exhaustedCurrencyJournals.Clear();
            _journalWarned.Clear();
        }

        internal void OnCurrencyPeerDisconnected(NetworkPeerId peer)
        {
            _currencyPeersReady.Remove(peer);
            _nextCurrencySend.Remove(peer);
            _currencyHeadAwait.Remove(peer);
            _seedSends.Remove(peer);
            _pendingVitals.Remove(peer);
            _deferredReceipts.RemoveAll(entry => entry.Peer == peer);
        }

        internal void ForgetCurrencyPeer(NetworkPeerId peer)
        {
            _currencyJournal.Remove(peer);
            _nextCurrencySend.Remove(peer);
            _currencyHeadAwait.Remove(peer);
            _seedSends.Remove(peer);
            _exhaustedCurrencyJournals.Remove(peer);
            _journalWarned.Remove(peer);
        }

        internal bool CanResumeCurrencyPeer(NetworkPeerId peer) => !_exhaustedCurrencyJournals.Contains(peer);

        internal void EnableCurrencyPeer(NetworkPeerId peer)
        {
            if (!_currencyPeersReady.Add(peer)) return;
            if (!_currencyJournal.TryGetValue(peer, out var journal))
                _currencyJournal.Add(peer, journal = new List<CurrencySyncPacket>());
            FlushCurrencyJournal(peer);
        }

        internal void ReceiveCurrencyReceipt(NetworkPeerId peer, Guid transactionId)
        {
            if (!_currencyJournal.TryGetValue(peer, out var journal)) return;
            int index = journal.FindIndex(packet => packet.TransactionId == transactionId);
            if (index < 0) return;
            journal.RemoveAt(index);
            if (_nextCurrencySend.TryGetValue(peer, out int next) && index < next)
                _nextCurrencySend[peer] = next - 1;
            if (index == 0)
            {
                _currencyHeadAwait.Remove(peer);
                if (journal.Count > 0 && _nextCurrencySend.TryGetValue(peer, out int remainingNext) && remainingNext > 0)
                {
                    float now = Time.unscaledTime;
                    _currencyHeadAwait[peer] = (journal[0].TransactionId, now + CurrencyReceiptRetrySeconds,
                        now + CurrencyReceiptTimeoutSeconds);
                }
            }
        }

        internal long GetPendingCurrencyDelta(NetworkPeerId peer, Core.Protocol.Packets.CurrencyType currency)
        {
            long total = 0;
            if (_currencyJournal.TryGetValue(peer, out var journal))
                foreach (var packet in journal)
                    if (packet.Currency == currency) total += packet.DeltaAmount;
            return total;
        }

        /// <summary>True when the transport accepted the seed for delivery.</summary>
        internal bool SendWalletSeed(NetworkPeerId peer, WalletSeedPacket seed)
        {
            var transport = _transportService.ActiveTransport;
            if (transport == null) return false;
            if (!_seedSends.TryGetValue(peer, out var pending))
                pending = (seed.CreateChunks(), 0);
            while (pending.Next < pending.Parts.Length)
            {
                if (!PacketSender.SendTo(transport, peer, pending.Parts[pending.Next],
                        DeliveryMethod.ReliableOrdered, NetworkChannels.Currency, WalletSeedPacket.MaxWireSize, Diagnostics))
                {
                    _seedSends[peer] = pending;
                    return false;
                }
                pending.Next++;
            }
            _seedSends.Remove(peer);
            return true;
        }

        internal CurrencySyncPacket[] GetPendingCurrencyPackets(NetworkPeerId peer) =>
            _currencyJournal.TryGetValue(peer, out var journal) ? journal.ToArray() : Array.Empty<CurrencySyncPacket>();

        private void FlushCurrencyJournal(NetworkPeerId peer)
        {
            var transport = _transportService.ActiveTransport;
            if (transport == null || !_currencyPeersReady.Contains(peer) || !_currencyJournal.TryGetValue(peer, out var journal)) return;
            if (journal.Count == 0)
            {
                _currencyHeadAwait.Remove(peer);
                return;
            }

            float now = Time.unscaledTime;
            _nextCurrencySend.TryGetValue(peer, out int sentCursor);
            if (sentCursor > 0)
            {
                var headPacket = journal[0];
                if (!_currencyHeadAwait.TryGetValue(peer, out var head) || head.TransactionId != headPacket.TransactionId)
                {
                    _currencyHeadAwait[peer] = (headPacket.TransactionId, now + CurrencyReceiptRetrySeconds,
                        now + CurrencyReceiptTimeoutSeconds);
                }
                else if (now >= head.Deadline)
                {
                    _currencyHeadAwait.Remove(peer);
                    SilksongCoopPlugin.LogWarn($"[Coop] Currency receipt timed out for peer {peer.Value}.");
                    FailPeerOrDisconnect(peer);
                    return;
                }
                else if (now >= head.NextRetryAt)
                {
                    float retryDelay = PacketSender.SendTo(transport, peer, headPacket, DeliveryMethod.ReliableOrdered, NetworkChannels.Currency, 64, Diagnostics)
                        ? CurrencyReceiptRetrySeconds
                        : VitalsRetrySeconds;
                    _currencyHeadAwait[peer] = (headPacket.TransactionId, now + retryDelay, head.Deadline);
                }
            }

            int budget = 32;
            while (budget-- > 0 && _currencyPeersReady.Contains(peer))
            {
                _nextCurrencySend.TryGetValue(peer, out int next);
                if (next >= journal.Count) break;
                var packet = journal[next];
                if (!PacketSender.SendTo(transport, peer, packet, DeliveryMethod.ReliableOrdered, NetworkChannels.Currency, 64, Diagnostics)) break;
                if (next == 0 && !_currencyHeadAwait.ContainsKey(peer))
                {
                    _currencyHeadAwait[peer] = (packet.TransactionId, now + CurrencyReceiptRetrySeconds,
                        now + CurrencyReceiptTimeoutSeconds);
                }
                _nextCurrencySend.TryGetValue(peer, out next);
                if (_currencyPeersReady.Contains(peer) && next < journal.Count && journal[next].TransactionId == packet.TransactionId)
                    _nextCurrencySend[peer] = next + 1;
            }
        }

        private PlayerData? _walletReconcilePlayerData;

        private void OnOutgoingVitals(VitalsSyncPacket packet)
        {
            var session = _sessionService.SessionState;
            if (session?.IsConnected != true) return;

            var transport = _transportService.ActiveTransport;
            float now = Time.unscaledTime;
            foreach (var peer in session.RemotePeerIds)
            {
                if (_pendingVitals.TryGetValue(peer, out var pending) && now < pending.RetryAt)
                    _pendingVitals[peer] = (packet, pending.RetryAt);
                else
                    SendVitals(transport, peer, packet, now);
            }
        }

        private void SendVitals(INetworkTransport? transport, NetworkPeerId peer, VitalsSyncPacket packet, float now)
        {
            if (transport != null && PacketSender.SendTo(transport, peer, packet, DeliveryMethod.ReliableOrdered,
                    NetworkChannels.Vitals, 64, Diagnostics, "[VitalsSyncManager]"))
                _pendingVitals.Remove(peer);
            else
                _pendingVitals[peer] = (packet, now + VitalsRetrySeconds);
        }

        private void OnOutgoingCurrency(CurrencySyncPacket packet)
        {
            var session = _sessionService.SessionState;
            if (session == null) return;

            if (SilksongCoopPlugin.Instance?.CanTrackCurrency != true) return;
            foreach (var peer in session.RemotePeerIds)
                if (!_currencyJournal.ContainsKey(peer))
                    _currencyJournal.Add(peer, new List<CurrencySyncPacket>());

            foreach (var pair in _currencyJournal)
            {
                if (_exhaustedCurrencyJournals.Contains(pair.Key)) continue;
                // Early visibility: receipts stream in continuously, so a journal that
                // keeps growing here means the partner stopped confirming. Warn once
                // well before the exhaustion limit turns into a disconnect.
                if (pair.Value.Count >= MaxUnconfirmedTransactions * 3 / 4 &&
                    _journalWarned.Add(pair.Key))
                {
                    SilksongCoopPlugin.LogWarn(
                        $"[Coop] Currency journal for peer {pair.Key.Value} is at {pair.Value.Count}/{MaxUnconfirmedTransactions} unconfirmed transactions; the partner may have stopped confirming receipts.");
                }
                if (pair.Value.Count >= MaxUnconfirmedTransactions)
                {
                    _exhaustedCurrencyJournals.Add(pair.Key);
                    pair.Value.Clear();
                    _nextCurrencySend.Remove(pair.Key);
                    pair.Value.TrimExcess();
                    SilksongCoopPlugin.LogWarn($"[Coop] Currency journal exhausted for peer {pair.Key.Value}.");
                    if (session.RemotePeerIds.Contains(pair.Key))
                    {
                        if (_transportService.ActiveTransport is SteamP2PTransport steam)
                            steam.FailReliablePeer(pair.Key);
                        else
                        {
                            SilksongCoopPlugin.Instance?.DisconnectFromSession(DisconnectReason.ConnectionFailed);
                            return;
                        }
                    }
                    continue;
                }
                // The peer recovered from the earlier warning (receipts caught up): allow
                // a fresh warning if the journal ever starts growing again.
                if (pair.Value.Count < MaxUnconfirmedTransactions / 2) _journalWarned.Remove(pair.Key);

                pair.Value.Add(packet);
                if (_currencyPeersReady.Contains(pair.Key)) FlushCurrencyJournal(pair.Key);
            }
        }

        private void OnSharedMaxHealthChanged(int newMax)
        {
            var pd = PlayerData.instance;
            if (pd == null || newMax <= pd.maxHealthBase || newMax > PacketValidator.MaxReasonableMaxHealth) return;
            using (RemoteApplyScope.Begin())
            {
                pd.maxHealthBase = newMax;
                if (pd.maxHealth < newMax) pd.maxHealth = newMax;
                if (pd.health > pd.maxHealth) pd.health = pd.maxHealth;
                EventRegister.SendEvent(EventRegisterEvents.HealthUpdate);
            }
        }

        private void OnSharedNeedleUpgradeChanged(int newLevel)
        {
            var pd = PlayerData.instance;
            if (pd == null || newLevel > 4) return;
            using (RemoteApplyScope.Begin())
            {
                if (newLevel > pd.nailUpgrades)
                    pd.nailUpgrades = newLevel;
            }
        }

        private void OnSharedMaxSilkChanged(int newSpools)
        {
            var pd = PlayerData.instance;
            if (pd == null || newSpools > PacketValidator.MaxReasonableSilkSpools) return;
            using (RemoteApplyScope.Begin())
            {
                int newMaxSilk = newSpools; // Protocol v12 transmits raw capacity.
                if (newMaxSilk > pd.silkMax)
                {
                    pd.silkMax = newMaxSilk;
                    HeroController.instance?.RefreshSilk();
                }
            }
        }

        private void OnSharedCurrencyChanged(Core.Protocol.Packets.CurrencyType type, int delta, int total)
        {
            if (!_applyingLocalCurrency)
                ScheduleWalletReconcile();
        }

        internal void DeferCurrencyReceipt(NetworkPeerId peer, Guid transactionId, Action<NetworkPeerId, Guid>? onSendFailed)
        {
            if (transactionId == Guid.Empty) return;
            _onDeferredReceiptFailed = onSendFailed ?? _onDeferredReceiptFailed;
            for (int i = 0; i < _deferredReceipts.Count; i++)
            {
                if (_deferredReceipts[i].Peer == peer && _deferredReceipts[i].TransactionId == transactionId)
                    return;
            }
            if (_deferredReceipts.Count >= MaxUnconfirmedTransactions)
            {
                SilksongCoopPlugin.LogWarn("[VitalsSyncManager] Deferred currency receipt queue exhausted; disconnecting.");
                if (_transportService.ActiveTransport is SteamP2PTransport steam)
                    steam.FailReliablePeer(peer);
                else
                    SilksongCoopPlugin.Instance?.DisconnectFromSession(DisconnectReason.ConnectionFailed);
                return;
            }
            _deferredReceipts.Add((peer, transactionId));
        }

        internal bool HasPendingWalletReconcile =>
            _walletReconcilePlayerData != null ||
            (_vitalsSync is VitalsSyncService concrete && concrete.HasStagedCurrency);

        private CurrencyWriteStatus ApplyLocalCurrencyToSave(Core.Protocol.Packets.CurrencyType type, int targetTotal)
        {
            var pd = PlayerData.instance;
            if (pd == null) return CurrencyWriteStatus.Failed;

            try
            {
                if (CurrencyUpdateQueued != null && (bool)CurrencyUpdateQueued.GetValue(null))
                {
                    ScheduleWalletReconcile();
                    return CurrencyWriteStatus.Deferred;
                }

                if (_walletReconcilePlayerData != null)
                {
                    OnCurrencyQueueDrained();
                    if (CurrencyUpdateQueued != null && (bool)CurrencyUpdateQueued.GetValue(null))
                    {
                        ScheduleWalletReconcile();
                        return CurrencyWriteStatus.Deferred;
                    }
                    if (_walletReconcilePlayerData != null)
                        return CurrencyWriteStatus.Failed;
                }

                _applyingLocalCurrency = true;
                try
                {
                    using (RemoteApplyScope.Begin())
                    {
                        if (type == Core.Protocol.Packets.CurrencyType.Rosaries)
                        {
                            int diff = targetTotal - pd.geo;
                            if (diff != 0) ProcessCurrency(diff, CurrencyType.Money, true);
                            return pd.geo == targetTotal ? CurrencyWriteStatus.Applied : CurrencyWriteStatus.Failed;
                        }
                        else
                        {
                            int diff = targetTotal - pd.ShellShards;
                            if (diff != 0) ProcessCurrency(diff, CurrencyType.Shard, true);
                            return pd.ShellShards == targetTotal ? CurrencyWriteStatus.Applied : CurrencyWriteStatus.Failed;
                        }
                    }
                }
                finally
                {
                    _applyingLocalCurrency = false;
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[VitalsSyncManager] Local currency write failed: {ex.Message}");
                return CurrencyWriteStatus.Failed;
            }
        }

        internal void ScheduleWalletReconcile()
        {
            if (_walletReconcilePlayerData == null || _walletReconcileDeadline <= 0f)
                _walletReconcileDeadline = Time.unscaledTime + WalletReconcileTimeoutSeconds;
            _walletReconcilePlayerData = PlayerData.instance;
        }

        internal void FlushOrRollbackStagedCurrency()
        {
            if (_vitalsSync is not VitalsSyncService concrete || !concrete.HasStagedCurrency)
                return;

            var pd = _walletReconcilePlayerData;
            if (pd != null && ReferenceEquals(pd, PlayerData.instance) &&
                !(CurrencyUpdateQueued != null && (bool)CurrencyUpdateQueued.GetValue(null)))
            {
                try
                {
                    using (RemoteApplyScope.Begin())
                    {
                        int rosaryDiff = _vitalsSync.SharedRosaries - pd.geo;
                        if (rosaryDiff != 0)
                            ProcessCurrency(rosaryDiff, CurrencyType.Money, true);

                        int shardDiff = _vitalsSync.SharedShellShards - pd.ShellShards;
                        if (shardDiff != 0)
                            ProcessCurrency(shardDiff, CurrencyType.Shard, true);
                    }

                    if (pd.geo == _vitalsSync.SharedRosaries && pd.ShellShards == _vitalsSync.SharedShellShards)
                    {
                        concrete.CommitStagedCurrency();
                        _walletReconcilePlayerData = null;
                        _walletReconcileDeadline = 0f;
                        return;
                    }
                }
                catch (Exception ex)
                {
                    SilksongCoopPlugin.LogWarn($"[VitalsSyncManager] Session-end wallet reconcile failed; rolling back staged currency: {ex.Message}");
                }
            }

            concrete.RollbackStagedCurrency();
            _walletReconcilePlayerData = null;
            _walletReconcileDeadline = 0f;
            _deferredReceipts.Clear();
        }

        internal void OnCurrencyQueueDrained()
        {
            var pd = _walletReconcilePlayerData;
            if (pd == null) return;
            if (CurrencyUpdateQueued != null && (bool)CurrencyUpdateQueued.GetValue(null))
                return;

            if (!ReferenceEquals(pd, PlayerData.instance))
            {
                _walletReconcilePlayerData = null;
                _walletReconcileDeadline = 0f;
                (_vitalsSync as VitalsSyncService)?.RollbackStagedCurrency();
                _deferredReceipts.Clear();
                return;
            }

            bool reconciled = false;
            try
            {
                using (RemoteApplyScope.Begin())
                {
                    int rosaryDiff = _vitalsSync.SharedRosaries - pd.geo;
                    if (rosaryDiff != 0)
                        ProcessCurrency(rosaryDiff, CurrencyType.Money, true);

                    int shardDiff = _vitalsSync.SharedShellShards - pd.ShellShards;
                    if (shardDiff != 0)
                        ProcessCurrency(shardDiff, CurrencyType.Shard, true);
                }

                reconciled = pd.geo == _vitalsSync.SharedRosaries &&
                             pd.ShellShards == _vitalsSync.SharedShellShards;
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[VitalsSyncManager] Deferred wallet reconcile failed: {ex.Message}");
            }

            if (!reconciled)
            {
                if (Time.unscaledTime < _walletReconcileDeadline)
                {
                    _walletReconcilePlayerData = pd;
                    return;
                }

                SilksongCoopPlugin.LogWarn("[VitalsSyncManager] Deferred wallet reconcile timed out; rolling back staged currency.");
                _walletReconcilePlayerData = null;
                _walletReconcileDeadline = 0f;
                (_vitalsSync as VitalsSyncService)?.RollbackStagedCurrency();
                var affectedPeers = _deferredReceipts.Select(entry => entry.Peer).Distinct().ToArray();
                _deferredReceipts.Clear();
                foreach (var peer in affectedPeers)
                    FailPeerOrDisconnect(peer);
                return;
            }

            _walletReconcilePlayerData = null;
            _walletReconcileDeadline = 0f;
            (_vitalsSync as VitalsSyncService)?.CommitStagedCurrency();
            FlushDeferredReceipts();
        }

        private void FailPeerOrDisconnect(NetworkPeerId peer)
        {
            if (_transportService.ActiveTransport is SteamP2PTransport steam)
                steam.FailReliablePeer(peer);
            else
                SilksongCoopPlugin.Instance?.DisconnectFromSession(DisconnectReason.ConnectionFailed);
        }

        private void FlushDeferredReceipts()
        {
            if (_deferredReceipts.Count == 0) return;
            var transport = _transportService.ActiveTransport;
            var session = _sessionService.SessionState;
            var snapshot = _deferredReceipts.ToArray();
            _deferredReceipts.Clear();

            for (int i = 0; i < snapshot.Length; i++)
            {
                var entry = snapshot[i];
                if (session?.IsConnected != true || !session.RemotePeerIds.Contains(entry.Peer))
                    continue;
                if (transport == null || !PacketSender.SendTo(transport, entry.Peer, new CurrencyReceiptPacket
                {
                    Header = new PacketHeader(PacketType.CurrencyReceipt, NetworkChannels.Currency, 0, NetworkClock.NowMs),
                    TransactionId = entry.TransactionId
                }, DeliveryMethod.ReliableOrdered, NetworkChannels.Currency, PacketHeader.HeaderSize + 16, Diagnostics))
                {
                    _onDeferredReceiptFailed?.Invoke(entry.Peer, entry.TransactionId);
                }
            }
        }

        private void OnRemotePickupClaimed(Core.Protocol.Packets.CurrencyType currency, ulong key, float x, float y)
        {
            _enemySync?.OnRemotePickupClaimed(currency, key);
        }
    }
}
