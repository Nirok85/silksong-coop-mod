using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using SilksongCoop.Core.State;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SilksongCoop.Mod.State
{
    public partial class EnemySyncController
    {
        #region World events

        /// <summary>
        /// Broadcasts a permanent world change (breakable wall / opened gate).
        /// </summary>
        public void OnLocalWorldEvent(WorldEventType eventType, Transform? transform)
        {
            if (transform == null) return;

            // World events are permanent replay records; use a fresh key so a rename within
            // the cache window cannot create a key that peers can never resolve.
            ulong key = WorldObjectKey.ComputeFresh(transform);
            if (key == 0) return;

            var packet = new WorldEventPacket
            {
                Header = new PacketHeader(PacketType.WorldEvent, WorldChannel, ++_packetSequence, NetworkClock.NowMs),
                ObjectKey = key,
                EventType = eventType,
                PositionX = transform.position.x,
                PositionY = transform.position.y,
                StateRevision = _packetSequence == 0 ? ++_packetSequence : _packetSequence,
                OriginPeerId = _revisionOrigin
            };

            // Register even before a peer connects so a later client is caught up.
            RecordWorldEventForReplay(packet);

            if (_plugin?.SessionState?.IsConnected != true) return;

            SendWorldPacket(packet);
        }

        /// <summary>
        /// Stores a world event for late-join replay. Used both for local events and for
        /// events the host applied on behalf of another peer, so a third player who joins
        /// later still receives the opened gate/breakable.
        /// </summary>
        private void RecordWorldEventForReplay(WorldEventPacket packet)
        {
            if (packet.ObjectKey == 0) return;

            if (!_worldEvents.ContainsKey(packet.ObjectKey))
            {
                while (_worldEvents.Count >= 1024 && _worldEventOrder.Count > 0)
                {
                    ulong oldest = _worldEventOrder.Dequeue();
                    if (_worldEvents.Remove(oldest)) break;
                }
                _worldEventOrder.Enqueue(packet.ObjectKey);
            }
            _worldEvents[packet.ObjectKey] = packet;
        }

        /// <summary>
        /// Snapshots the current world registries into the replay queue. The queue is sent
        /// gradually by <see cref="PumpWorldReplay"/> so a late joiner can never overflow
        /// the sender's reliable window.
        /// </summary>
        private void QueueWorldReplay()
        {
            _replayQueue.Clear();

            foreach (var stored in _worldEvents.Values)
            {
                _replayQueue.Enqueue(new ReplayItem { IsPersistent = false, World = stored });
            }

            foreach (var stored in _persistentStates.Values)
            {
                _replayQueue.Enqueue(new ReplayItem { IsPersistent = true, Persistent = stored });
            }

            _nextReplaySendTime = 0f;
        }

        /// <summary>
        /// Sends a bounded batch of queued world-state packets, pausing while the transport
        /// still has many unacknowledged reliable packets. This keeps the stream contiguous
        /// (the transport drops new reliable packets once its 512-packet window is full).
        /// </summary>
        private void PumpWorldReplay()
        {
            if (_replayQueue.Count == 0) return;
            if (Time.unscaledTime < _nextReplaySendTime) return;

            var transport = _plugin?.ActiveTransport;
            if (transport == null) return;

            if (transport.ReliableBacklogCount >= ReplayBacklogThreshold)
            {
                _nextReplaySendTime = Time.unscaledTime + 0.05f;
                return;
            }

            for (int i = 0; i < ReplayBatchSize && _replayQueue.Count > 0; i++)
            {
                // Peek, then dequeue only after the transport accepted the packet. A refused
                // send previously lost the item for this replay pass; pausing keeps it for
                // the next pump (and _worldReplayPending still re-queues everything after a
                // reconnect or a detected reliable drop).
                var item = _replayQueue.Peek();
                bool sent;
                if (item.IsPersistent)
                {
                    var stored = item.Persistent;
                    sent = SendPersistentPacket(new PersistentStatePacket
                    {
                        Header = new PacketHeader(PacketType.PersistentState, WorldChannel, 0, NetworkClock.NowMs),
                        ItemKey = stored.ItemKey,
                        ValueType = stored.ValueType,
                        Value = stored.Value,
                        StateRevision = stored.StateRevision,
                        OriginPeerId = stored.OriginPeerId
                    });
                }
                else
                {
                    var stored = item.World;
                    sent = SendWorldPacket(new WorldEventPacket
                    {
                        Header = new PacketHeader(PacketType.WorldEvent, WorldChannel, ++_packetSequence, NetworkClock.NowMs),
                        ObjectKey = stored.ObjectKey,
                        EventType = stored.EventType,
                        PositionX = stored.PositionX,
                        PositionY = stored.PositionY,
                        StateRevision = stored.StateRevision,
                        OriginPeerId = stored.OriginPeerId
                    });
                }

                if (!sent)
                {
                    // Backpressure or a refused send: retry this batch shortly instead of
                    // advancing past unsent state.
                    _nextReplaySendTime = Time.unscaledTime + 0.05f;
                    break;
                }
                _replayQueue.Dequeue();

                if (transport.ReliableBacklogCount >= ReplayBacklogThreshold)
                    break;
            }

            // ~16 packets every 20 ms: fast enough for a late join, slow enough that the
            // receiver's rate limiter and the sender's retransmit window are not flooded.
            _nextReplaySendTime = Time.unscaledTime + 0.02f;
        }

        /// <summary>True when the transport accepted the packet for delivery.</summary>
        private bool SendWorldPacket(WorldEventPacket packet)
        {
            var transport = _plugin?.ActiveTransport;
            if (transport == null || !transport.IsHost || packet.OriginPeerId != _revisionOrigin) return false;
            packet.OriginPeerId = transport.LocalPeerId.Value;

            byte[] buffer = ArrayPool<byte>.Shared.Rent(64);
            try
            {
                var writer = new PacketWriter(buffer);
                packet.Serialize(ref writer);
                return SendBuffer(buffer, writer.Position);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[EnemySync] Failed sending world event: {ex.Message}");
                return false;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            }
        }

        /// <summary>
        /// Applies a permanent world change from the peer. If the object lives in a scene that
        /// is not loaded right now, the event is cached and retried after the next transition.
        /// </summary>
        /// <param name="packet">World event to apply.</param>
        /// <param name="sender">
        /// Peer that sent the event. Position-based matching is only allowed while that peer
        /// is confirmed to be in the local scene.
        /// </param>
        public void ApplyRemoteWorldEvent(WorldEventPacket packet, NetworkPeerId sender)
        {
            if (RemoteApplyScope.IsActive) return;
            if (packet.ObjectKey == 0 || packet.OriginPeerId == _revisionOrigin) return;

            // Idempotency: drop stale or duplicate revisions. A revision is only meaningful
            // together with its origin, and revision 0 means "unversioned" (legacy sender).
            if (_appliedWorldRevisions.IsStale(packet.ObjectKey, packet.StateRevision, packet.OriginPeerId))
                return;

            bool allowProximity = IsSenderInLocalScene(sender);
            if (!TryApplyWorldEvent(packet, allowProximity))
            {
                CachePendingWorldEvent(packet, sender);
            }
            else
            {
                _appliedWorldRevisions.Record(packet.ObjectKey, packet.StateRevision, packet.OriginPeerId);
            }
        }

        private bool TryApplyWorldEvent(WorldEventPacket packet, bool allowProximity)
        {
            try
            {
                EnsureWorldIndexes();

                using (RemoteApplyScope.Begin())
                {
                    switch (packet.EventType)
                    {
                        case WorldEventType.BreakableBroken:
                            var breakable = FindIndexedWorldObject(_breakableIndex, packet.ObjectKey, packet.PositionX, packet.PositionY);
                            if (breakable == null)
                            {
                                // Index miss: preserve the full exact-key/proximity/ambiguity
                                // behavior by checking current scene objects.
                                breakable = FindObjectByKey<Breakable>(
                                    packet.ObjectKey, packet.PositionX, packet.PositionY, allowProximity);
                            }
                            if (breakable == null) return false;
                            breakable.BreakSelf();
                            return true;

                        case WorldEventType.GateOpened:
                            var gate = FindIndexedWorldObject(_gateIndex, packet.ObjectKey, packet.PositionX, packet.PositionY);
                            if (gate == null)
                            {
                                gate = FindObjectByKey<Gate>(
                                    packet.ObjectKey, packet.PositionX, packet.PositionY, allowProximity);
                            }
                            if (gate == null) return false;
                            gate.Open();
                            return true;
                    }
                }

                // Unknown event types are validated away by PacketValidator; drop safely.
                return true;
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[EnemySync] Failed applying world event: {ex.Message}");
                return false;
            }
        }

        private void CachePendingWorldEvent(WorldEventPacket packet, NetworkPeerId sender)
        {
            if (!_pendingWorldEvents.ContainsKey(packet.ObjectKey))
            {
                while (_pendingWorldEvents.Count >= MaxPendingWorldEvents &&
                       _pendingWorldEventOrder.Count > 0)
                {
                    ulong oldest = _pendingWorldEventOrder.Dequeue();
                    if (_pendingWorldEvents.Remove(oldest))
                    {
                        _pendingWorldEventSenders.Remove(oldest);
                        break;
                    }
                }

                _pendingWorldEventOrder.Enqueue(packet.ObjectKey);
            }

            // Later events for the same object supersede earlier ones, but only if their
            // revision is newer (idempotency guard). Revisions from different origins are
            // not comparable, so an update from another peer must replace the cached one.
            if (!_pendingWorldEvents.TryGetValue(packet.ObjectKey, out var cached) ||
                cached.StateRevision == 0 || packet.StateRevision == 0 ||
                cached.OriginPeerId != packet.OriginPeerId ||
                RevisionLedger.IsNewer(packet.StateRevision, cached.StateRevision))
            {
                _pendingWorldEvents[packet.ObjectKey] = packet;
                _pendingWorldEventSenders[packet.ObjectKey] = sender;
            }
            _pendingWorldRetryAt = Time.unscaledTime + 0.25f;
        }

        private void PumpPendingWorldEvents()
        {
            if (_pendingWorldEvents.Count == 0) return;
            if (Time.unscaledTime < _pendingWorldRetryAt) return;

            List<ulong>? applied = null;
            List<ulong>? stale = null;
            foreach (var pair in _pendingWorldEvents)
            {
                // A newer revision for the same object may have been applied directly while
                // this event was queued (the object was not loaded when it arrived). Applying
                // the older cached value now would roll the world state back.
                if (_appliedWorldRevisions.IsStale(
                        pair.Key, pair.Value.StateRevision, pair.Value.OriginPeerId))
                {
                    (stale ??= new List<ulong>()).Add(pair.Key);
                    continue;
                }

                // A cached event belongs to a scene that was not loaded when it arrived.
                // Once the scene is loaded the sender may or may not be there; only allow
                // the proximity fallback when presence can actually be proven.
                bool allowProximity = _pendingWorldEventSenders.TryGetValue(pair.Key, out var sender) &&
                                      IsSenderInLocalScene(sender);
                if (!TryApplyWorldEvent(pair.Value, allowProximity)) continue;
                _appliedWorldRevisions.Record(pair.Key, pair.Value.StateRevision, pair.Value.OriginPeerId);
                (applied ??= new List<ulong>()).Add(pair.Key);
            }

            if (stale != null)
            {
                for (int i = 0; i < stale.Count; i++)
                {
                    _pendingWorldEvents.Remove(stale[i]);
                    _pendingWorldEventSenders.Remove(stale[i]);
                }
            }

            if (applied != null || stale != null)
            {
                if (applied != null)
                {
                    for (int i = 0; i < applied.Count; i++)
                    {
                        _pendingWorldEvents.Remove(applied[i]);
                        _pendingWorldEventSenders.Remove(applied[i]);
                    }
                }

                _pendingWorldRetryAt = Time.unscaledTime + 0.5f;
            }
            else
            {
                // Keep retrying at a slower cadence. The target may simply not be active
                // yet (lazy room load), so giving up after a few attempts loses state.
                _pendingWorldRetryAt = Time.unscaledTime + 5f;
            }

            while (_pendingWorldEventOrder.Count > 0 &&
                   !_pendingWorldEvents.ContainsKey(_pendingWorldEventOrder.Peek()))
            {
                _pendingWorldEventOrder.Dequeue();
            }
        }

        /// <summary>
        /// Called after a local persistent world item (door, lever, chest, cache) saves its
        /// value. Registers the state for catch-up and broadcasts it when connected.
        /// </summary>
        public void OnLocalPersistentState(string sceneName, string itemId, PersistentValueType valueType, int value)
        {
            ulong key = WorldObjectKey.ComputePersistent(sceneName, itemId, (int)valueType);
            if (key == 0) return;

            if (_persistentLastValue.TryGetValue(key, out var last) &&
                last.ValueType == valueType && last.Value == value)
            {
                return;
            }

            var packet = new PersistentStatePacket
            {
                Header = new PacketHeader(PacketType.PersistentState, WorldChannel, ++_packetSequence, NetworkClock.NowMs),
                ItemKey = key,
                ValueType = valueType,
                Value = value,
                StateRevision = _packetSequence == 0 ? ++_packetSequence : _packetSequence,
                OriginPeerId = _revisionOrigin
            };

            RecordPersistentStateForReplay(packet);

            if (_plugin?.SessionState?.IsConnected != true) return;

            SendPersistentPacket(packet);
        }

        /// <summary>
        /// Stores a persistent object value for late-join replay. Called for local changes
        /// and for remote changes the host applied, so a third player sees them too.
        /// </summary>
        private void RecordPersistentStateForReplay(PersistentStatePacket packet)
        {
            if (packet.ItemKey == 0) return;

            if (!_persistentStates.ContainsKey(packet.ItemKey))
            {
                while (_persistentStates.Count >= 2048 && _persistentStateOrder.Count > 0)
                {
                    ulong oldest = _persistentStateOrder.Dequeue();
                    if (_persistentStates.Remove(oldest))
                    {
                        _persistentLastValue.Remove(oldest);
                        break;
                    }
                }
                _persistentStateOrder.Enqueue(packet.ItemKey);
            }

            _persistentStates[packet.ItemKey] = packet;
            _persistentLastValue[packet.ItemKey] = packet;
        }

        /// <summary>
        /// Applies a persistent world value from the peer.
        /// </summary>
        public void ApplyRemotePersistentState(PersistentStatePacket packet)
        {
            if (RemoteApplyScope.IsActive) return;
            if (packet.ItemKey == 0 || IsStalePersistentState(packet)) return;

            EnsurePersistentIndex();

            bool applied;
            try
            {
                applied = TryApplyPersistentState(packet);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[EnemySync] Failed applying persistent state: {ex.Message}");
                CachePendingPersistentState(packet);
                return;
            }

            if (!applied)
            {
                // The object lives in a scene that is not loaded right now. Keep the packet
                // and retry after the next scene change instead of silently dropping it.
                CachePendingPersistentState(packet);
            }
            else
            {
                _appliedPersistentRevisions.Record(packet.ItemKey, packet.StateRevision, packet.OriginPeerId);
            }
        }

        private bool IsStalePersistentState(PersistentStatePacket packet)
        {
            if (packet.OriginPeerId == _revisionOrigin) return true;
            if (_appliedPersistentRevisions.IsStale(packet.ItemKey, packet.StateRevision, packet.OriginPeerId))
                return true;

            return false;
        }

        /// <summary>
        /// Applies one persistent value using the current scene's lookup index.
        /// Returns false when the object is not present in the loaded scene.
        /// </summary>
        private bool TryApplyPersistentState(PersistentStatePacket packet)
        {
            try
            {
                if (packet.ValueType == PersistentValueType.Bool)
                {
                    if (_boolItems == null || !_boolItems.TryGetValue(packet.ItemKey, out var item) || item == null)
                        return false;

                    bool value = packet.Value != 0;
                    if (item.GetCurrentValue() == value)
                    {
                        RememberPersistentValue(packet.ItemKey, packet.ValueType, packet.Value);
                        return true;
                    }

                    using (RemoteApplyScope.Begin())
                    {
                        item.SetValueOverride(value);
                        item.SaveState();
                    }
                    // The SaveState postfix is suppressed under RemoteApplyScope, so update
                    // the local heartbeat cache explicitly; otherwise the 1 Hz poll would
                    // re-broadcast the peer's own value back to it.
                    RememberPersistentValue(packet.ItemKey, packet.ValueType, packet.Value);
                    return true;
                }

                if (packet.ValueType == PersistentValueType.Int)
                {
                    if (_intItems == null || !_intItems.TryGetValue(packet.ItemKey, out var item) || item == null)
                        return false;

                    if (item.GetCurrentValue() == packet.Value)
                    {
                        RememberPersistentValue(packet.ItemKey, packet.ValueType, packet.Value);
                        return true;
                    }

                    using (RemoteApplyScope.Begin())
                    {
                        item.SetValueOverride(packet.Value);
                        item.SaveState();
                    }
                    RememberPersistentValue(packet.ItemKey, packet.ValueType, packet.Value);
                    return true;
                }

                // Unknown value type: acknowledged and discarded (the validator rejects new ones).
                return true;
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[EnemySync] Failed applying persistent state: {ex.Message}");
                return false;
            }
        }

        private void CachePendingPersistentState(PersistentStatePacket packet)
        {
            if (!_pendingPersistentStates.ContainsKey(packet.ItemKey))
            {
                while (_pendingPersistentStates.Count >= MaxPendingPersistentStates &&
                       _pendingPersistentOrder.Count > 0)
                {
                    ulong oldest = _pendingPersistentOrder.Dequeue();
                    if (_pendingPersistentStates.Remove(oldest)) break;
                }

                _pendingPersistentOrder.Enqueue(packet.ItemKey);
            }

            // Same rule as world events: revisions are only comparable within one origin,
            // so a second peer's update replaces a cached entry instead of being discarded.
            if (!_pendingPersistentStates.TryGetValue(packet.ItemKey, out var cached) ||
                cached.StateRevision == 0 || packet.StateRevision == 0 ||
                cached.OriginPeerId != packet.OriginPeerId ||
                RevisionLedger.IsNewer(packet.StateRevision, cached.StateRevision))
            {
                _pendingPersistentStates[packet.ItemKey] = packet;
            }
            _pendingPersistentRetryAt = Time.unscaledTime + 0.25f;
        }

        /// <summary>
        /// Rebuilds the key → object indexes for the active scene. Includes inactive objects
        /// so a door/lever/chest that activates later is still found by the pending-state
        /// pump instead of being retried forever.
        /// </summary>
        private void RebuildPersistentIndex()
        {
            var bools = new Dictionary<ulong, PersistentItem<bool>>();
            var ints = new Dictionary<ulong, PersistentItem<int>>();

            var boolItems = UnityEngine.Object.FindObjectsByType<PersistentBoolItem>(
                FindObjectsInactive.Include,
                FindObjectsSortMode.None);
            for (int i = 0; i < boolItems.Length; i++)
            {
                var item = boolItems[i];
                if (item == null) continue;
                ulong key = WorldObjectKey.ComputePersistent(item.GetSceneName(), item.GetId(), (int)PersistentValueType.Bool);
                AddWorldIndexEntry(bools, key, item);
            }

            var intItems = UnityEngine.Object.FindObjectsByType<PersistentIntItem>(
                FindObjectsInactive.Include,
                FindObjectsSortMode.None);
            for (int i = 0; i < intItems.Length; i++)
            {
                var item = intItems[i];
                if (item == null) continue;
                ulong key = WorldObjectKey.ComputePersistent(item.GetSceneName(), item.GetId(), (int)PersistentValueType.Int);
                AddWorldIndexEntry(ints, key, item);
            }

            _boolItems = bools;
            _intItems = ints;
            _persistentIndexScene = SceneManager.GetActiveScene().name;
            _persistentIndexDirty = false;
        }

        private void EnsurePersistentIndex()
        {
            if (_persistentIndexDirty ||
                _boolItems == null || _intItems == null ||
                !string.Equals(_persistentIndexScene, SceneManager.GetActiveScene().name, StringComparison.Ordinal))
            {
                RebuildPersistentIndex();
            }
        }

        private void PumpPendingPersistentStates()
        {
            if (_pendingPersistentStates.Count == 0) return;
            if (Time.unscaledTime < _pendingPersistentRetryAt) return;

            EnsurePersistentIndex();

            List<ulong>? applied = null;
            List<ulong>? stale = null;
            foreach (var pair in _pendingPersistentStates)
            {
                // A newer revision may have been applied directly after this packet was
                // queued (for example when the object streamed in while the pump was
                // waiting). Re-checking here prevents the old cached value from rolling the
                // door/chest/lift back and persisting that rollback through SaveState.
                if (IsStalePersistentState(pair.Value))
                {
                    (stale ??= new List<ulong>()).Add(pair.Key);
                    continue;
                }

                if (!TryApplyPersistentState(pair.Value)) continue;
                _appliedPersistentRevisions.Record(pair.Key, pair.Value.StateRevision, pair.Value.OriginPeerId);
                (applied ??= new List<ulong>()).Add(pair.Key);
            }

            if (stale != null)
            {
                for (int i = 0; i < stale.Count; i++)
                    _pendingPersistentStates.Remove(stale[i]);
            }

            if (applied != null || stale != null)
            {
                if (applied != null)
                {
                    for (int i = 0; i < applied.Count; i++)
                        _pendingPersistentStates.Remove(applied[i]);
                }

                _pendingPersistentRetryAt = Time.unscaledTime + 0.5f;
            }

            if (applied == null && _pendingPersistentStates.Count > 0)
            {
                // Some entries still could not be applied. Ask for a fresh index on the
                // next attempt: an object instantiated after the first scan is not in the
                // cached dictionary yet. When nothing changed at all, back off to 5 s so a
                // permanently missing object does not force a scene scan twice a second.
                _persistentIndexDirty = true;
                if (stale == null)
                    _pendingPersistentRetryAt = Time.unscaledTime + 5f;
            }

            while (_pendingPersistentOrder.Count > 0 &&
                   !_pendingPersistentStates.ContainsKey(_pendingPersistentOrder.Peek()))
            {
                _pendingPersistentOrder.Dequeue();
            }
        }

        /// <summary>
        /// Compares the current scene's persistent bool/int items against the last value
        /// this controller remembers and broadcasts any change. This covers doors, chests
        /// and lifts whose script changes the value without routing through the
        /// <c>SaveState</c> postfix (the common path is already event-driven).
        /// </summary>
        private void PollPersistentStateChanges()
        {
            if (Time.unscaledTime < _persistentPollAt) return;
            _persistentPollAt = Time.unscaledTime + PersistentPollInterval;

            EnsurePersistentIndex();

            if (_boolItems != null)
            {
                foreach (var pair in _boolItems)
                {
                    var item = pair.Value;
                    if (item == null || !item.HasLoadedValue) continue;

                    int value = item.GetCurrentValue() ? 1 : 0;
                    if (_persistentLastValue.TryGetValue(pair.Key, out var last) &&
                        last.ValueType == PersistentValueType.Bool)
                    {
                        if (last.Value == value) continue;
                        OnLocalPersistentState(item.GetSceneName(), item.GetId(), PersistentValueType.Bool, value);
                    }
                    else
                    {
                        // Seed the cache with the scene's initial state. Broadcasting every
                        // unchanged item on load would flood the reliable channel.
                        RememberPersistentValue(pair.Key, PersistentValueType.Bool, value);
                    }
                }
            }

            if (_intItems != null)
            {
                foreach (var pair in _intItems)
                {
                    var item = pair.Value;
                    if (item == null || !item.HasLoadedValue) continue;

                    int value = item.GetCurrentValue();
                    if (_persistentLastValue.TryGetValue(pair.Key, out var last) &&
                        last.ValueType == PersistentValueType.Int)
                    {
                        if (last.Value == value) continue;
                        OnLocalPersistentState(item.GetSceneName(), item.GetId(), PersistentValueType.Int, value);
                    }
                    else
                    {
                        RememberPersistentValue(pair.Key, PersistentValueType.Int, value);
                    }
                }
            }
        }

        /// <summary>
        /// Seeds the local "last value" cache so the poll does not re-broadcast a value
        /// that already matches what the peer is expected to have.
        /// </summary>
        private void RememberPersistentValue(ulong key, PersistentValueType valueType, int value)
        {
            _persistentLastValue[key] = new PersistentStatePacket
            {
                ItemKey = key,
                ValueType = valueType,
                Value = value
            };
        }

        /// <summary>True when the transport accepted the packet for delivery.</summary>
        private bool SendPersistentPacket(PersistentStatePacket packet)
        {
            var transport = _plugin?.ActiveTransport;
            if (transport == null || !transport.IsHost || packet.OriginPeerId != _revisionOrigin) return false;
            packet.OriginPeerId = transport.LocalPeerId.Value;

            byte[] buffer = ArrayPool<byte>.Shared.Rent(64);
            try
            {
                var writer = new PacketWriter(buffer);
                packet.Serialize(ref writer);
                return SendBuffer(buffer, writer.Position);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[EnemySync] Failed sending persistent state: {ex.Message}");
                return false;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            }
        }

        private T? FindObjectByKey<T>(ulong key, float x, float y, bool allowProximity) where T : Component
        {
            var sceneHandle = SceneManager.GetActiveScene().handle;
            var objects = UnityEngine.Object.FindObjectsByType<T>(FindObjectsSortMode.None);
            T? exact = null;
            T? nearby = null;
            bool ambiguousPosition = false;
            foreach (var component in objects)
            {
                if (!IsWorldPositionMatch(component, sceneHandle, x, y)) continue;

                if (WorldObjectKey.ComputeFresh(component.transform) == key)
                {
                    if (exact != null) return null;
                    exact = component;
                }

                if (nearby != null) ambiguousPosition = true;
                nearby = component;
            }

            // A hierarchy change can move the path hash to a different object. The
            // receiving peer may only fall back to a unique position in the same scene.
            return exact ?? (allowProximity && !ambiguousPosition ? nearby : null);
        }

        private static bool IsWorldPositionMatch(Component? component, int sceneHandle, float x, float y)
        {
            if (component == null || !component.gameObject.activeInHierarchy ||
                component.gameObject.scene.handle != sceneHandle)
                return false;

            var pos = component.transform.position;
            return WorldObjectMatch.IsAtPropPosition(pos.x, pos.y, x, y);
        }

        /// <summary>
        /// Rebuilds the Breakable/Gate exact-key indexes when the active scene changed. The
        /// scans use the default active-only semantics, matching the previous per-event
        /// FindObjectByKey scan.
        /// </summary>
        private void EnsureWorldIndexes()
        {
            var activeScene = SceneManager.GetActiveScene();
            if (!_worldIndexDirty &&
                _worldIndexSceneHandle == activeScene.handle &&
                string.Equals(_worldIndexScene, activeScene.name, StringComparison.Ordinal))
            {
                return;
            }

            _breakableIndex.Clear();
            _gateIndex.Clear();

            var breakables = UnityEngine.Object.FindObjectsByType<Breakable>(FindObjectsSortMode.None);
            for (int i = 0; i < breakables.Length; i++)
            {
                var breakable = breakables[i];
                if (breakable == null || breakable.gameObject.scene.handle != activeScene.handle) continue;
                ulong key = WorldObjectKey.ComputeFresh(breakable.transform);
                AddWorldIndexEntry(_breakableIndex, key, breakable);
            }

            var gates = UnityEngine.Object.FindObjectsByType<Gate>(FindObjectsSortMode.None);
            for (int i = 0; i < gates.Length; i++)
            {
                var gate = gates[i];
                if (gate == null || gate.gameObject.scene.handle != activeScene.handle) continue;
                ulong key = WorldObjectKey.ComputeFresh(gate.transform);
                AddWorldIndexEntry(_gateIndex, key, gate);
            }

            _worldIndexScene = activeScene.name;
            _worldIndexSceneHandle = activeScene.handle;
            _worldIndexDirty = false;
        }

        private static void AddWorldIndexEntry<T>(Dictionary<ulong, T> index, ulong key, T component)
            where T : Component
        {
            if (key != 0 && !index.TryAdd(key, component)) index[key] = null!;
        }

        /// <summary>Checks that the cached object still has the same path and position.</summary>
        private T? FindIndexedWorldObject<T>(Dictionary<ulong, T> index, ulong key, float x, float y)
            where T : Component
        {
            if (key == 0 || !index.TryGetValue(key, out var component) ||
                !IsWorldPositionMatch(component, _worldIndexSceneHandle, x, y))
                return null;

            if (WorldObjectKey.ComputeFresh(component.transform) == key) return component;

            // Do not reinsert under the new key. A sibling swap may already have
            // assigned that key to another indexed object.
            index.Remove(key);
            return null;
        }

        #endregion
    }
}
