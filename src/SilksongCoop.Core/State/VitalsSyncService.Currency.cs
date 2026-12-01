using System;
using System.Collections.Generic;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;

namespace SilksongCoop.Core.State
{
    public partial class VitalsSyncService
    {
        /// <summary>
        /// Handles local player's currency changing.
        /// </summary>
        /// <param name="currency">Type of currency that changed.</param>
        /// <param name="deltaAmount">Amount of currency gained or lost.</param>
        /// <param name="newTotal">New total amount of currency.</param>
        /// <param name="transactionId">Unique transaction identifier for deduplication.</param>
        public void OnLocalCurrencyChanged(CurrencyType currency, int deltaAmount, int newTotal, Guid transactionId)
        {
            OnLocalCurrencyChanged(currency, deltaAmount, newTotal, transactionId, pickupKey: 0, float.NaN, float.NaN);
        }

        /// <summary>
        /// Handles a local currency change attributed to a physical pickup (key only).
        /// </summary>
        public void OnLocalCurrencyChanged(CurrencyType currency, int deltaAmount, int newTotal, Guid transactionId, ulong pickupKey)
        {
            OnLocalCurrencyChanged(currency, deltaAmount, newTotal, transactionId, pickupKey, float.NaN, float.NaN);
        }

        /// <summary>
        /// Handles a local currency change, optionally attributing it to a physical pickup.
        /// When the same pickup was already credited by the peer, the local game already added
        /// the amount, so it is reverted instead of being broadcast twice.
        /// </summary>
        /// <param name="currency">Type of currency that changed.</param>
        /// <param name="deltaAmount">Amount of currency gained or lost.</param>
        /// <param name="newTotal">New total amount of currency (0 = derive from the delta).</param>
        /// <param name="transactionId">Unique transaction identifier for deduplication.</param>
        /// <param name="pickupKey">Stable physical-drop key, or 0 for non-pickup changes.</param>
        /// <param name="pickupX">World X of the collected drop (NaN when unknown).</param>
        /// <param name="pickupY">World Y of the collected drop (NaN when unknown).</param>
        public void OnLocalCurrencyChanged(CurrencyType currency, int deltaAmount, int newTotal, Guid transactionId, ulong pickupKey, float pickupX, float pickupY)
        {
            if (deltaAmount == 0) return;
            if (transactionId == Guid.Empty) return;

            deltaAmount = Math.Clamp(deltaAmount, -PacketValidator.MaxReasonableCurrency, PacketValidator.MaxReasonableCurrency);
            int currentWallet = 0;
            uint packetSequence = 0;
            bool duplicatePickup = false;

            lock (_transactionLock)
            {
                if (!_processedTransactions.Add(transactionId))
                {
                    return; // Already processed
                }

                RecordTransactionOrder(transactionId);

                if (pickupKey != 0)
                {
                    if (IsPickupAlreadyClaimed(currency, pickupKey))
                    {
                        duplicatePickup = true;
                        currentWallet = currency == CurrencyType.Rosaries ? SharedRosaries : SharedShellShards;
                    }
                    else
                    {
                        TrackClaimedPickup(currency, pickupKey, pickupX, pickupY, observedLocally: true);
                    }
                }

                if (!duplicatePickup)
                {
                    _activeCurrencies.Add(currency);
                    _committedActiveCurrencies.Add(currency);
                    packetSequence = ++_currencySequence;

                    // The local game is authoritative for this player's wallet snapshot.
                    // When the caller supplies a real total, prefer it over the arithmetic —
                    // this also repairs drift from a previously lost packet. Tests and older
                    // call sites pass 0, which means "derive from the delta".
                    if (currency == CurrencyType.Rosaries)
                    {
                        int next = (int)Math.Clamp((long)_sharedRosaries + deltaAmount, int.MinValue, PacketValidator.MaxReasonableCurrency);
                        if (newTotal > 0) next = Math.Min(newTotal, PacketValidator.MaxReasonableCurrency);
                        _sharedRosaries = next;
                        _committedRosaries = newTotal > 0
                            ? next
                            : (int)Math.Clamp((long)_committedRosaries + deltaAmount, int.MinValue, PacketValidator.MaxReasonableCurrency);
                        currentWallet = Math.Max(0, _sharedRosaries);
                    }
                    else
                    {
                        int next = (int)Math.Clamp((long)_sharedShellShards + deltaAmount, int.MinValue, PacketValidator.MaxReasonableCurrency);
                        if (newTotal > 0) next = Math.Min(newTotal, PacketValidator.MaxReasonableCurrency);
                        _sharedShellShards = next;
                        _committedShellShards = newTotal > 0
                            ? next
                            : (int)Math.Clamp((long)_committedShellShards + deltaAmount, int.MinValue, PacketValidator.MaxReasonableCurrency);
                        currentWallet = Math.Max(0, _sharedShellShards);
                    }
                }
            }

            if (duplicatePickup)
            {
                // The peer already credited this drop. The local game added it anyway, so
                // restore PlayerData to the shared total without broadcasting anything.
                OnSharedCurrencyChanged?.Invoke(currency, -deltaAmount, currentWallet);
                return;
            }

            var packet = new CurrencySyncPacket
            {
                Header = new PacketHeader(PacketType.CurrencySync, 3, 0, NetworkClock.NowMs),
                Currency = currency,
                TotalWalletAmount = currentWallet,
                DeltaAmount = deltaAmount,
                PickupUniqueId = packetSequence,
                TransactionId = transactionId,
                PickupKey = pickupKey,
                PickupX = pickupX,
                PickupY = pickupY
            };

            OnOutgoingCurrencyBroadcast?.Invoke(packet);
        }

        private static bool IsNewerSequence(uint candidate, uint last)
        {
            // candidate == last is not newer; otherwise rely on modular arithmetic so a
            // wraparound from uint.MaxValue to 0 is treated as progress.
            return candidate != last && (int)(candidate - last) > 0;
        }

        private bool IsPickupAlreadyClaimed(CurrencyType currency, ulong pickupKey)
        {
            for (int i = 0; i < _claimedPickups.Count; i++)
            {
                var claimed = _claimedPickups[i];
                if (claimed.Currency == currency && claimed.Key == pickupKey)
                    return true;
            }

            return false;
        }

        private void TrackClaimedPickup(
            CurrencyType currency, ulong pickupKey, float x, float y, bool observedLocally = false, Guid stagedTransactionId = default)
        {
            _claimedPickups.Add(new ClaimedPickup
            {
                Key = pickupKey,
                X = x,
                Y = y,
                Currency = currency,
                ObservedLocally = observedLocally,
                StagedTransactionId = stagedTransactionId
            });

            while (_claimedPickups.Count > MaxTrackedPickupKeys)
            {
                _claimedPickups.RemoveAt(0);
            }
        }

        public void ResetCurrencyPeer(NetworkPeerId peer)
        {
            lock (_transactionLock)
            {
                _lastCurrencySequences.Remove((peer, CurrencyType.Rosaries));
                _lastCurrencySequences.Remove((peer, CurrencyType.ShellShards));
                _stagedCurrencySequences.Remove((peer, CurrencyType.Rosaries));
                _stagedCurrencySequences.Remove((peer, CurrencyType.ShellShards));
                _pendingFailedCurrency.Remove((peer, CurrencyType.Rosaries));
                _pendingFailedCurrency.Remove((peer, CurrencyType.ShellShards));
            }
        }

        public bool HasStagedCurrency
        {
            get
            {
                lock (_transactionLock)
                    return _stagedTransactions.Count > 0;
            }
        }

        public (int Rosaries, int Shards) GetWalletBalances()
        {
            lock (_transactionLock)
                return (_sharedRosaries, _sharedShellShards);
        }

        public (int Rosaries, int Shards) GetCommittedWalletBalances()
        {
            lock (_transactionLock)
                return (_committedRosaries, _committedShellShards);
        }

        public void CommitStagedCurrency()
        {
            lock (_transactionLock)
            {
                CommitStagedCurrencyLocked(null);
            }
        }

        public void RollbackStagedCurrency()
        {
            lock (_transactionLock)
            {
                RollbackStagedCurrencyLocked(null);
            }
        }

        private void CommitStagedCurrencyLocked(CurrencyType? filterCurrency)
        {
            if (_stagedTransactions.Count == 0)
            {
                if (!filterCurrency.HasValue || filterCurrency.Value == CurrencyType.Rosaries)
                    _committedRosaries = _sharedRosaries;
                if (!filterCurrency.HasValue || filterCurrency.Value == CurrencyType.ShellShards)
                    _committedShellShards = _sharedShellShards;
                return;
            }

            var committedIds = new HashSet<Guid>();
            for (int i = 0; i < _stagedTransactions.Count; i++)
            {
                var entry = _stagedTransactions[i];
                if (filterCurrency.HasValue && entry.Packet.Currency != filterCurrency.Value)
                    continue;

                committedIds.Add(entry.Packet.TransactionId);
                _stagedTransactionIds.Remove(entry.Packet.TransactionId);

                if (_processedTransactions.Add(entry.Packet.TransactionId))
                    RecordTransactionOrder(entry.Packet.TransactionId);

                if (entry.AdvanceSequence)
                {
                    var key = (entry.Sender, entry.Packet.Currency);
                    if (!_lastCurrencySequences.TryGetValue(key, out uint prev) ||
                        IsNewerSequence(entry.Packet.PickupUniqueId, prev))
                    {
                        _lastCurrencySequences[key] = entry.Packet.PickupUniqueId;
                    }
                    _stagedCurrencySequences.Remove(key);
                }

                if (entry.Packet.DeltaAmount != 0)
                    _committedActiveCurrencies.Add(entry.Packet.Currency);
            }

            if (committedIds.Count > 0)
            {
                _stagedTransactions.RemoveAll(entry => committedIds.Contains(entry.Packet.TransactionId));
                for (int i = 0; i < _claimedPickups.Count; i++)
                {
                    var pickup = _claimedPickups[i];
                    if (pickup.StagedTransactionId != Guid.Empty && committedIds.Contains(pickup.StagedTransactionId))
                    {
                        pickup.StagedTransactionId = Guid.Empty;
                        _claimedPickups[i] = pickup;
                    }
                }
            }

            if (!filterCurrency.HasValue || filterCurrency.Value == CurrencyType.Rosaries)
                _committedRosaries = _sharedRosaries;
            if (!filterCurrency.HasValue || filterCurrency.Value == CurrencyType.ShellShards)
                _committedShellShards = _sharedShellShards;
        }

        private void RollbackStagedCurrencyLocked(CurrencyType? filterCurrency)
        {
            if (_stagedTransactions.Count == 0)
                return;

            var rolledBackIds = new HashSet<Guid>();
            for (int i = 0; i < _stagedTransactions.Count; i++)
            {
                var entry = _stagedTransactions[i];
                if (filterCurrency.HasValue && entry.Packet.Currency != filterCurrency.Value)
                    continue;

                rolledBackIds.Add(entry.Packet.TransactionId);
                _stagedTransactionIds.Remove(entry.Packet.TransactionId);
                if (entry.PreSeedDelta != 0)
                {
                    if (entry.Packet.Currency == CurrencyType.Rosaries)
                        _preSeedRemoteDeltaRosaries -= entry.PreSeedDelta;
                    else
                        _preSeedRemoteDeltaShards -= entry.PreSeedDelta;
                }
            }

            if (rolledBackIds.Count == 0)
                return;

            _stagedTransactions.RemoveAll(entry => rolledBackIds.Contains(entry.Packet.TransactionId));
            _claimedPickups.RemoveAll(pickup => pickup.StagedTransactionId != Guid.Empty && rolledBackIds.Contains(pickup.StagedTransactionId));
            _seedTransactions.RemoveAll(seedEntry => rolledBackIds.Contains(seedEntry.Packet.TransactionId));

            var keysToRemove = new List<(NetworkPeerId, CurrencyType)>();
            foreach (var key in _stagedCurrencySequences.Keys)
            {
                if (!filterCurrency.HasValue || key.Currency == filterCurrency.Value)
                    keysToRemove.Add(key);
            }
            for (int i = 0; i < keysToRemove.Count; i++)
                _stagedCurrencySequences.Remove(keysToRemove[i]);

            if (!filterCurrency.HasValue || filterCurrency.Value == CurrencyType.Rosaries)
                _sharedRosaries = _committedRosaries;
            if (!filterCurrency.HasValue || filterCurrency.Value == CurrencyType.ShellShards)
                _sharedShellShards = _committedShellShards;

            _activeCurrencies.Clear();
            foreach (var currency in _committedActiveCurrencies)
                _activeCurrencies.Add(currency);
            for (int i = 0; i < _stagedTransactions.Count; i++)
            {
                if (_stagedTransactions[i].Packet.DeltaAmount != 0)
                    _activeCurrencies.Add(_stagedTransactions[i].Packet.Currency);
            }
        }

        public void SeedWallet(CurrencyType currency, int total, long pendingLocalDelta, long pendingRemoteDelta = 0)
        {
            int visible;
            lock (_transactionLock)
            {
                RollbackStagedCurrencyLocked(currency);
                _pendingFailedCurrency.Clear();
                long remoteDelta = pendingRemoteDelta;

                int value = (int)Math.Clamp(total + pendingLocalDelta + remoteDelta, int.MinValue, PacketValidator.MaxReasonableCurrency);
                if (currency == CurrencyType.Rosaries)
                {
                    _sharedRosaries = value;
                    _committedRosaries = value;
                    _preSeedRemoteDeltaRosaries = 0;
                }
                else
                {
                    _sharedShellShards = value;
                    _committedShellShards = value;
                    _preSeedRemoteDeltaShards = 0;
                }
                _seededCurrencies.Add(currency);
                _activeCurrencies.Add(currency);
                _committedActiveCurrencies.Add(currency);
                visible = Math.Max(0, value);
            }

            OnSharedCurrencyChanged?.Invoke(currency, 0, visible);
        }

        /// <summary>
        /// Handles an incoming currency sync packet from a remote peer.
        /// </summary>
        /// <param name="sender">The peer that sent the packet.</param>
        /// <param name="packet">The currency sync packet to process.</param>
        public void HandleCurrencyPacket(NetworkPeerId sender, CurrencySyncPacket packet) =>
            TryHandleCurrencyPacket(sender, packet);

        /// <summary>
        /// Applies an incoming currency packet atomically with optional local save verification.
        /// Returns <see cref="CurrencyApplyResult.Failed"/> or <see cref="CurrencyApplyResult.Rejected"/>
        /// without committing sequence/transaction state when the packet is invalid or local save write fails.
        /// </summary>
        public CurrencyApplyResult TryHandleCurrencyPacket(NetworkPeerId sender, CurrencySyncPacket packet)
        {
            try
            {
                if (packet.TransactionId == Guid.Empty) return CurrencyApplyResult.Rejected;

                int delta = packet.DeltaAmount;
                int updatedWallet;
                int appliedDelta;
                bool claimedPickup = false;
                CurrencyWriteStatus writeStatus = CurrencyWriteStatus.Applied;
                lock (_transactionLock)
                {
                    var sequenceKey = (sender, packet.Currency);

                    if (_processedTransactions.Contains(packet.TransactionId))
                    {
                        return CurrencyApplyResult.AlreadyProcessed; // Duplicate transaction, ignore
                    }

                    if (_stagedTransactionIds.Contains(packet.TransactionId))
                    {
                        return CurrencyApplyResult.Deferred; // Still staged, not yet save-committed
                    }

                    // Reject replayed/out-of-order snapshots even after their GUID has been
                    // evicted from the 500-entry FIFO. Packets from this build always carry
                    // a per-sender sequence; the value 0 keeps older/manual callers working.
                    bool advanceSequence = false;
                    if (packet.PickupUniqueId > 0 ||
                        _lastCurrencySequences.ContainsKey(sequenceKey) ||
                        _stagedCurrencySequences.ContainsKey(sequenceKey))
                    {
                        uint effectiveLast = 0;
                        bool hasLast = false;
                        if (_lastCurrencySequences.TryGetValue(sequenceKey, out uint committedSeq))
                        {
                            effectiveLast = committedSeq;
                            hasLast = true;
                        }
                        if (_stagedCurrencySequences.TryGetValue(sequenceKey, out uint stagedSeq) &&
                            (!hasLast || IsNewerSequence(stagedSeq, effectiveLast)))
                        {
                            effectiveLast = stagedSeq;
                            hasLast = true;
                        }

                        // Wraparound-safe: a uint sequence that has wrapped is still newer when
                        // the signed difference is positive. A reconnect resets the sequences,
                        // but a long-lived session must not reject everything after 2^32 sends.
                        if (hasLast && !IsNewerSequence(packet.PickupUniqueId, effectiveLast))
                        {
                            return CurrencyApplyResult.Rejected;
                        }
                        advanceSequence = true;
                    }

                    if (_pendingFailedCurrency.TryGetValue(sequenceKey, out var blocked) &&
                        packet.TransactionId != blocked.TransactionId)
                    {
                        if (advanceSequence && !IsNewerSequence(packet.PickupUniqueId, blocked.Sequence))
                            return CurrencyApplyResult.Rejected;
                        return CurrencyApplyResult.Failed;
                    }

                    // The same physical drop exists in both simulations. If this drop was
                    // already credited locally, the local player collected its copy — do not
                    // apply the peer's delta a second time.
                    if (packet.PickupKey != 0 &&
                        IsPickupAlreadyClaimed(packet.Currency, packet.PickupKey))
                    {
                        if (_pendingFailedCurrency.TryGetValue(sequenceKey, out var blockedClaimed) &&
                            blockedClaimed.TransactionId == packet.TransactionId)
                        {
                            _pendingFailedCurrency.Remove(sequenceKey);
                        }
                        if (_processedTransactions.Add(packet.TransactionId))
                            RecordTransactionOrder(packet.TransactionId);
                        if (advanceSequence)
                            _lastCurrencySequences[sequenceKey] = packet.PickupUniqueId;
                        return CurrencyApplyResult.AlreadyProcessed;
                    }

                    if (_collectingWalletSeed && delta != 0 && _seedTransactions.Count >= 4096)
                    {
                        WalletSeedOverflow = true;
                        return CurrencyApplyResult.Failed;
                    }

                    bool isRosaries = packet.Currency == CurrencyType.Rosaries;
                    int previousInternal = isRosaries ? _sharedRosaries : _sharedShellShards;
                    int previousClamped = Math.Max(0, previousInternal);
                    int nextInternal = previousInternal;
                    bool markActive = false;
                    bool adoptSnapshot = false;
                    if (delta != 0)
                    {
                        markActive = true;
                        nextInternal = (int)Math.Clamp((long)previousInternal + delta, int.MinValue, PacketValidator.MaxReasonableCurrency);
                        updatedWallet = Math.Max(0, nextInternal);
                    }
                    else if (packet.PickupKey == 0 && !_activeCurrencies.Contains(packet.Currency))
                    {
                        // Initial/reconnect sync: adopt the peer's total. Do not favour the
                        // larger balance, otherwise a spend that never reached the peer is
                        // silently restored (issue #2).
                        nextInternal = Math.Clamp(packet.TotalWalletAmount, 0, PacketValidator.MaxReasonableCurrency);
                        updatedWallet = nextInternal;
                        adoptSnapshot = true;
                    }
                    else
                    {
                        updatedWallet = previousClamped;
                    }

                    appliedDelta = updatedWallet - previousClamped;
                    var writer = LocalCurrencyWriter;
                    if (writer != null && (appliedDelta != 0 || adoptSnapshot))
                    {
                        try
                        {
                            writeStatus = writer(packet.Currency, updatedWallet);
                        }
                        catch (Exception ex)
                        {
                            Log($"[VitalsSyncService] LocalCurrencyWriter error: {ex.Message}");
                            if (!_pendingFailedCurrency.ContainsKey(sequenceKey))
                                _pendingFailedCurrency[sequenceKey] = (packet.PickupUniqueId, packet.TransactionId);
                            return CurrencyApplyResult.Failed;
                        }
                        if (writeStatus == CurrencyWriteStatus.Failed)
                        {
                            if (!_pendingFailedCurrency.ContainsKey(sequenceKey))
                                _pendingFailedCurrency[sequenceKey] = (packet.PickupUniqueId, packet.TransactionId);
                            return CurrencyApplyResult.Failed;
                        }
                    }

                    if (_pendingFailedCurrency.TryGetValue(sequenceKey, out var resolved) &&
                        resolved.TransactionId == packet.TransactionId)
                    {
                        _pendingFailedCurrency.Remove(sequenceKey);
                    }

                    bool isStaged = writeStatus == CurrencyWriteStatus.Deferred;
                    int preSeedDelta = 0;
                    bool addedSeed = false;

                    if (delta != 0)
                    {
                        if (!_seededCurrencies.Contains(packet.Currency))
                        {
                            preSeedDelta = delta;
                            if (isRosaries) _preSeedRemoteDeltaRosaries += delta;
                            else _preSeedRemoteDeltaShards += delta;
                        }

                        if (_collectingWalletSeed)
                        {
                            _seedTransactions.Add((sender, packet, delta));
                            addedSeed = true;
                        }
                    }

                    if (markActive)
                        _activeCurrencies.Add(packet.Currency);

                    if (delta != 0 || adoptSnapshot)
                    {
                        if (isRosaries) _sharedRosaries = nextInternal;
                        else _sharedShellShards = nextInternal;
                    }

                    if (isStaged)
                    {
                        if (advanceSequence)
                            _stagedCurrencySequences[sequenceKey] = packet.PickupUniqueId;
                        _stagedTransactionIds.Add(packet.TransactionId);
                        _stagedTransactions.Add(new StagedCurrencyTransaction
                        {
                            Sender = sender,
                            Packet = packet,
                            AdvanceSequence = advanceSequence,
                            AddedSeedTransaction = addedSeed,
                            PreSeedDelta = preSeedDelta
                        });
                        if (packet.PickupKey != 0)
                        {
                            TrackClaimedPickup(
                                packet.Currency, packet.PickupKey, packet.PickupX, packet.PickupY,
                                stagedTransactionId: packet.TransactionId);
                            claimedPickup = true;
                        }
                    }
                    else
                    {
                        CommitStagedCurrencyLocked(packet.Currency);
                        if (advanceSequence)
                            _lastCurrencySequences[sequenceKey] = packet.PickupUniqueId;
                        _processedTransactions.Add(packet.TransactionId);
                        RecordTransactionOrder(packet.TransactionId);
                        if (markActive)
                            _committedActiveCurrencies.Add(packet.Currency);
                        if (delta != 0 || adoptSnapshot)
                        {
                            if (isRosaries) _committedRosaries = nextInternal;
                            else _committedShellShards = nextInternal;
                        }
                        if (packet.PickupKey != 0)
                        {
                            TrackClaimedPickup(
                                packet.Currency, packet.PickupKey, packet.PickupX, packet.PickupY);
                            claimedPickup = true;
                        }
                    }
                }

                if (appliedDelta != 0)
                    OnSharedCurrencyChanged?.Invoke(packet.Currency, appliedDelta, updatedWallet);

                if (claimedPickup)
                {
                    // Destroy the local copy of the drop that the peer just collected.
                    OnRemotePickupClaimed?.Invoke(packet.Currency, packet.PickupKey, packet.PickupX, packet.PickupY);
                }

                return writeStatus == CurrencyWriteStatus.Deferred
                    ? CurrencyApplyResult.Deferred
                    : CurrencyApplyResult.Applied;
            }
            catch (Exception ex)
            {
                Log($"[VitalsSyncService] HandleCurrencyPacket error: {ex.Message}");
                return CurrencyApplyResult.Failed;
            }
        }

        /// <summary>
        /// Broadcasts the current local player's currency to the remote peer.
        /// </summary>
        public void BroadcastCurrentCurrency()
        {
            try
            {
                int currentRosaries;
                int currentShards;
                lock (_transactionLock)
                {
                    currentRosaries = SharedRosaries;
                    currentShards = SharedShellShards;
                }

                {
                    var tx = Guid.NewGuid();
                    uint seq;
                    lock (_transactionLock)
                    {
                        _processedTransactions.Add(tx);
                        RecordTransactionOrder(tx);
                        seq = ++_currencySequence;
                    }

                    var packet = new CurrencySyncPacket
                    {
                        Header = new PacketHeader(PacketType.CurrencySync, 3, 0, NetworkClock.NowMs),
                        Currency = CurrencyType.Rosaries,
                        TotalWalletAmount = currentRosaries,
                        DeltaAmount = 0, // Initial sync: delta 0 to avoid double-counting on receiver
                        TransactionId = tx,
                        PickupUniqueId = seq
                    };
                    OnOutgoingCurrencyBroadcast?.Invoke(packet);
                }

                {
                    var tx = Guid.NewGuid();
                    uint seq;
                    lock (_transactionLock)
                    {
                        _processedTransactions.Add(tx);
                        RecordTransactionOrder(tx);
                        seq = ++_currencySequence;
                    }

                    var packet = new CurrencySyncPacket
                    {
                        Header = new PacketHeader(PacketType.CurrencySync, 3, 0, NetworkClock.NowMs),
                        Currency = CurrencyType.ShellShards,
                        TotalWalletAmount = currentShards,
                        DeltaAmount = 0, // Initial sync: delta 0 to avoid double-counting on receiver
                        TransactionId = tx,
                        PickupUniqueId = seq
                    };
                    OnOutgoingCurrencyBroadcast?.Invoke(packet);
                }
            }
            catch (Exception ex)
            {
                Log($"[VitalsSyncService] BroadcastCurrentCurrency error: {ex.Message}");
            }
        }

        /// <summary>
        /// Re-broadcasts the most recent claimed pickups as delta-0 packets. A client that
        /// connects after a drop was collected uses this to disable its local copy; without
        /// it the reconnecting player could collect the same world drop a second time.
        /// </summary>
        public void BroadcastClaimedPickups()
        {
            try
            {
                List<ClaimedPickup> snapshot;
                int rosaries, shards;
                lock (_transactionLock)
                {
                    // A reconnecting peer must learn about every claimed pickup, otherwise an
                    // older drop can remain collectible and be credited twice. The list is
                    // already bounded to MaxTrackedPickupKeys, so this is a bounded handshake.
                    snapshot = new List<ClaimedPickup>(_claimedPickups);
                    rosaries = SharedRosaries;
                    shards = SharedShellShards;
                }

                foreach (var claimed in snapshot)
                {
                    if (claimed.Key == 0) continue;

                    var tx = Guid.NewGuid();
                    uint seq;
                    lock (_transactionLock)
                    {
                        _processedTransactions.Add(tx);
                        RecordTransactionOrder(tx);
                        seq = ++_currencySequence;
                    }

                    var packet = new CurrencySyncPacket
                    {
                        Header = new PacketHeader(PacketType.CurrencySync, 3, 0, NetworkClock.NowMs),
                        Currency = claimed.Currency,
                        TotalWalletAmount = claimed.Currency == CurrencyType.Rosaries ? rosaries : shards,
                        DeltaAmount = 0,
                        TransactionId = tx,
                        PickupUniqueId = seq,
                        PickupKey = claimed.Key,
                        PickupX = claimed.X,
                        PickupY = claimed.Y
                    };
                    OnOutgoingCurrencyBroadcast?.Invoke(packet);
                }
            }
            catch (Exception ex)
            {
                Log($"[VitalsSyncService] BroadcastClaimedPickups error: {ex.Message}");
            }
        }

        public void MarkPickupObserved(CurrencyType currency, ulong key)
        {
            lock (_transactionLock)
            {
                for (int i = 0; i < _claimedPickups.Count; i++)
                {
                    var pickup = _claimedPickups[i];
                    if (pickup.Currency != currency || pickup.Key != key) continue;
                    pickup.ObservedLocally = true;
                    _claimedPickups[i] = pickup;
                    break;
                }
            }
        }

        public void OnPickupSceneLoaded()
        {
            ClaimedPickup[] retained;
            lock (_transactionLock)
            {
                _claimedPickups.RemoveAll(pickup => pickup.ObservedLocally &&
                    (pickup.Key & PersistentPickupBit) == 0);
                retained = _claimedPickups.ToArray();
            }

            foreach (var pickup in retained)
                OnRemotePickupClaimed?.Invoke(pickup.Currency, pickup.Key, pickup.X, pickup.Y);
        }

        /// <summary>
        /// Clears the picked-up-drop registry after a world reset (bench respawn / scene
        /// change). Without this, a fresh drop at the same scene/position would be mistaken
        /// for one collected in the previous world.
        /// </summary>
        public void ClearClaimedPickups()
        {
            lock (_transactionLock)
            {
                _claimedPickups.Clear();
            }
        }

        private void RecordTransactionOrder(Guid transactionId)
        {
            _transactionOrder.Enqueue(transactionId);
            if (_transactionOrder.Count > MaxTrackedTransactions)
            {
                var oldest = _transactionOrder.Dequeue();
                _processedTransactions.Remove(oldest);
            }
        }
    }
}
