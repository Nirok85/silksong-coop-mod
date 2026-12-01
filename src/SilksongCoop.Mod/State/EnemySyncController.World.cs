using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using SilksongCoop.Core.State;
using SilksongCoop.Mod.Networking;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SilksongCoop.Mod.State
{
    public partial class EnemySyncController
    {
        #region World events

        private const int MaxWorldReplayEvents = 1024;
        private const int MaxPersistentReplayStates = 2048;

        private sealed class WorldReplay
        {
            public readonly Queue<(bool IsPersistent, ulong Key)> Order = new();
            public readonly Dictionary<(bool, ulong), ReplayItem> Items = new();
            public float NextSendTime;

            public void Enqueue(ReplayItem item)
            {
                var key = (item.IsPersistent, item.IsPersistent ? item.Persistent.ItemKey : item.World.ObjectKey);
                if (!Items.ContainsKey(key)) Order.Enqueue(key);
                Items[key] = item;
            }

            public void Clear()
            {
                Order.Clear();
                Items.Clear();
                NextSendTime = 0f;
            }
        }

        internal bool HasPendingWorldReplay(NetworkPeerId peer) => _peerWorldReplays.ContainsKey(peer);
        internal float GetWorldReplayProgressAt(NetworkPeerId peer) =>
            _peerWorldProgressAt.TryGetValue(peer, out float progress) ? progress : 0f;
        internal void RemoveWorldReplay(NetworkPeerId peer)
        {
            _peerWorldReplays.Remove(peer);
            _peerWorldProgressAt.Remove(peer);
        }

        private uint GetPeerHitGeneration(NetworkPeerId peer) =>
            _peerHitGenerations.TryGetValue(peer, out uint generation) ? generation : 1u;

        internal void ResetPeerState(NetworkPeerId peer)
        {
            RemoveWorldReplay(peer);
            _unloadedEnemyDamage.RemoveSender(peer.Value);
            _peerHitGenerations[peer] = unchecked(GetPeerHitGeneration(peer) + 1u);
        }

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
                OriginScene = transform.gameObject.scene.name,
                EventType = eventType,
                PositionX = transform.position.x,
                PositionY = transform.position.y,
                StateRevision = _packetSequence == 0 ? ++_packetSequence : _packetSequence,
                OriginPeerId = _revisionOrigin
            };

            // Register even before a peer connects so a later client is caught up.
            RecordWorldEventForReplay(packet);

            SendLiveWorldChange(new ReplayItem { World = packet });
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
                while (_worldEvents.Count >= MaxWorldReplayEvents && _worldEventOrder.Count > 0)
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
        private void QueueWorldReplay(WorldReplay replay)
        {
            replay.Clear();

            foreach (var stored in _worldEvents.Values)
            {
                replay.Enqueue(new ReplayItem { IsPersistent = false, World = stored });
            }

            foreach (var stored in _persistentStates.Values)
            {
                replay.Enqueue(new ReplayItem { IsPersistent = true, Persistent = stored });
            }
        }

        private void SendLiveWorldChange(ReplayItem item)
        {
            var session = _plugin?.SessionState;
            if (session?.IsConnected != true || !session.IsHost) return;

            foreach (var peer in session.RemotePeerIds)
            {
                if (!_peerWorldReplays.TryGetValue(peer, out var replay))
                {
                    bool sent = item.IsPersistent ? SendPersistentPacket(item.Persistent, peer) : SendWorldPacket(item.World, peer);
                    if (sent) continue;
                    _peerWorldReplays[peer] = replay = new WorldReplay { NextSendTime = Time.unscaledTime + 0.05f };
                }

                var key = (item.IsPersistent, item.IsPersistent ? item.Persistent.ItemKey : item.World.ObjectKey);
                if (replay.Items.Count >= MaxWorldReplayEvents + MaxPersistentReplayStates && !replay.Items.ContainsKey(key))
                {
                    if (_plugin?.ActiveTransport is SteamP2PTransport steam) steam.FailReliablePeer(peer);
                    else
                    {
                        _plugin?.DisconnectFromSession(DisconnectReason.ConnectionFailed);
                        return;
                    }
                    continue;
                }
                replay.Enqueue(item);
            }
        }

        /// <summary>
        /// Sends a bounded batch of queued world-state packets, pausing while the transport
        /// still has many unacknowledged reliable packets. This keeps the stream contiguous
        /// (the transport drops new reliable packets once its 512-packet window is full).
        /// </summary>
        private void PumpWorldReplay(WorldReplay replay, NetworkPeerId? target = null)
        {
            if (replay.Items.Count == 0) return;
            if (Time.unscaledTime < replay.NextSendTime) return;

            var transport = _plugin?.ActiveTransport;
            if (transport == null) return;

            int Backlog() => target.HasValue && transport is SteamP2PTransport steam
                ? steam.GetReliableBacklog(target.Value)
                : transport.ReliableBacklogCount;

            if (Backlog() >= ReplayBacklogThreshold)
            {
                replay.NextSendTime = Time.unscaledTime + 0.05f;
                return;
            }

            for (int i = 0; i < ReplayBatchSize && replay.Items.Count > 0; i++)
            {
                // Peek, then dequeue only after the transport accepted the packet. A refused
                // send previously lost the item for this replay pass; pausing keeps it for
                // the next pump (and _worldReplayPending still re-queues everything after a
                // reconnect or a detected reliable drop).
                var key = replay.Order.Peek();
                var item = replay.Items[key];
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
                    }, target);
                }
                else
                {
                    var stored = item.World;
                    sent = SendWorldPacket(new WorldEventPacket
                    {
                        Header = new PacketHeader(PacketType.WorldEvent, WorldChannel, ++_packetSequence, NetworkClock.NowMs),
                        ObjectKey = stored.ObjectKey,
                        OriginScene = stored.OriginScene,
                        EventType = stored.EventType,
                        PositionX = stored.PositionX,
                        PositionY = stored.PositionY,
                        StateRevision = stored.StateRevision,
                        OriginPeerId = stored.OriginPeerId
                    }, target);
                }

                if (!sent)
                {
                    // Backpressure or a refused send: retry this batch shortly instead of
                    // advancing past unsent state.
                    replay.NextSendTime = Time.unscaledTime + 0.05f;
                    return;
                }
                replay.Order.Dequeue();
                replay.Items.Remove(key);
                if (target.HasValue) _peerWorldProgressAt[target.Value] = Time.unscaledTime;

                if (Backlog() >= ReplayBacklogThreshold)
                    break;
            }

            // ~16 packets every 20 ms: fast enough for a late join, slow enough that the
            // receiver's rate limiter and the sender's retransmit window are not flooded.
            replay.NextSendTime = Time.unscaledTime + 0.02f;
        }

        /// <summary>True when the transport accepted the packet for delivery.</summary>
        private bool SendWorldPacket(WorldEventPacket packet, NetworkPeerId? target = null)
        {
            var transport = _plugin?.ActiveTransport;
            if (transport == null || !transport.IsHost || packet.OriginPeerId != _revisionOrigin) return false;
            packet.OriginPeerId = transport.LocalPeerId.Value;

            byte[] buffer = ArrayPool<byte>.Shared.Rent(512);
            try
            {
                var writer = new PacketWriter(buffer);
                packet.Serialize(ref writer);
                return SendBuffer(buffer, writer.Position, target: target);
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
        public void ApplyRemoteWorldEvent(WorldEventPacket packet)
        {
            if (RemoteApplyScope.IsActive) return;
            if (packet.ObjectKey == 0 || packet.OriginPeerId == _revisionOrigin) return;

            // Idempotency: drop stale or duplicate revisions. A revision is only meaningful
            // together with its origin, and revision 0 means "unversioned" (legacy sender).
            if (_appliedWorldRevisions.IsStale(packet.ObjectKey, packet.StateRevision, packet.OriginPeerId))
                return;

            if (!TryApplyWorldEvent(packet))
            {
                CachePendingWorldEvent(packet);
            }
            else
            {
                _appliedWorldRevisions.Record(packet.ObjectKey, packet.StateRevision, packet.OriginPeerId);
            }
        }

        private bool TryApplyWorldEvent(WorldEventPacket packet)
        {
            if (!packet.TargetsScene(SceneManager.GetActiveScene().name)) return false;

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
                                    packet.ObjectKey, packet.PositionX, packet.PositionY);
                            }
                            if (breakable == null) return false;
                            breakable.BreakSelf();
                            return true;

                        case WorldEventType.GateOpened:
                            var gate = FindIndexedWorldObject(_gateIndex, packet.ObjectKey, packet.PositionX, packet.PositionY);
                            if (gate == null)
                            {
                                gate = FindObjectByKey<Gate>(
                                    packet.ObjectKey, packet.PositionX, packet.PositionY);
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

        private void CachePendingWorldEvent(WorldEventPacket packet)
        {
            if (!_pendingWorldEvents.ContainsKey(packet.ObjectKey))
            {
                while (_pendingWorldEvents.Count >= MaxPendingWorldEvents &&
                       _pendingWorldEventOrder.Count > 0)
                {
                    ulong oldest = _pendingWorldEventOrder.First!.Value;
                    _pendingWorldEventOrder.RemoveFirst();
                    if (_pendingWorldEvents.Remove(oldest)) break;
                }

                _pendingWorldEventOrder.AddLast(packet.ObjectKey);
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
            }
            _pendingWorldRetryAt = Math.Min(_pendingWorldRetryAt, Time.unscaledTime + 0.25f);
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

                if (!TryApplyWorldEvent(pair.Value)) continue;
                _appliedWorldRevisions.Record(pair.Key, pair.Value.StateRevision, pair.Value.OriginPeerId);
                (applied ??= new List<ulong>()).Add(pair.Key);
            }

            if (stale != null)
            {
                for (int i = 0; i < stale.Count; i++)
                {
                    _pendingWorldEvents.Remove(stale[i]);
                    _pendingWorldEventOrder.Remove(stale[i]);
                }
            }

            if (applied != null || stale != null)
            {
                if (applied != null)
                {
                    for (int i = 0; i < applied.Count; i++)
                    {
                        _pendingWorldEvents.Remove(applied[i]);
                        _pendingWorldEventOrder.Remove(applied[i]);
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

            SendLiveWorldChange(new ReplayItem { IsPersistent = true, Persistent = packet });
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
                while (_persistentStates.Count >= MaxPersistentReplayStates && _persistentStateOrder.Count > 0)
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
                    if (_boolItems == null || !_boolItems.TryGetValue(packet.ItemKey, out var item) || item == null || !item.HasLoadedValue)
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
                    if (_intItems == null || !_intItems.TryGetValue(packet.ItemKey, out var item) || item == null || !item.HasLoadedValue)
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
                    ulong oldest = _pendingPersistentOrder.First!.Value;
                    _pendingPersistentOrder.RemoveFirst();
                    if (_pendingPersistentStates.Remove(oldest)) break;
                }

                _pendingPersistentOrder.AddLast(packet.ItemKey);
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
            _pendingPersistentRetryAt = Math.Min(_pendingPersistentRetryAt, Time.unscaledTime + 0.25f);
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
                {
                    _pendingPersistentStates.Remove(stale[i]);
                    _pendingPersistentOrder.Remove(stale[i]);
                }
            }

            if (applied != null || stale != null)
            {
                if (applied != null)
                {
                    for (int i = 0; i < applied.Count; i++)
                    {
                        _pendingPersistentStates.Remove(applied[i]);
                        _pendingPersistentOrder.Remove(applied[i]);
                    }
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
        private bool SendPersistentPacket(PersistentStatePacket packet, NetworkPeerId? target = null)
        {
            var transport = _plugin?.ActiveTransport;
            if (transport == null || !transport.IsHost || packet.OriginPeerId != _revisionOrigin) return false;
            packet.OriginPeerId = transport.LocalPeerId.Value;

            byte[] buffer = ArrayPool<byte>.Shared.Rent(64);
            try
            {
                var writer = new PacketWriter(buffer);
                packet.Serialize(ref writer);
                return SendBuffer(buffer, writer.Position, target: target);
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

        private T? FindObjectByKey<T>(ulong key, float x, float y) where T : Component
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
            return exact ?? (ambiguousPosition ? null : nearby);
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
