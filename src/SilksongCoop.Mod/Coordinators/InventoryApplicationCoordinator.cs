using System;
using System.Collections.Generic;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using SilksongCoop.Core.State;
using SilksongCoop.Mod.Services;
using SilksongCoop.Mod.State;
using UnityEngine;

namespace SilksongCoop.Mod.Coordinators
{
    /// <summary>
    /// Coordinates applying item unlocks to local PlayerData, merging heart and silk fragment baselines,
    /// and managing bounded retry queues for inventory unlocks and currency receipts.
    /// Implements IInventoryGameplayActions to decouple inventory application from the main plugin.
    /// </summary>
    public sealed partial class InventoryApplicationCoordinator : IInventoryGameplayActions, ISyncOrchestrator, IDisposable
    {
        private readonly ISessionService _sessionService;
        private readonly IInventorySyncService _inventorySync;
        private readonly IVitalsSyncService _vitalsSync;
        private readonly Func<INetworkTransport?> _transportProvider;
        private readonly Func<INetworkDiagnostics?> _diagnosticsProvider;

        private readonly Queue<(NetworkPeerId Peer, ItemUnlockPacket Packet, float Deadline)> _inventoryRetries = new();
        private readonly HashSet<(NetworkPeerId Peer, Guid TransactionId)> _inventoryRetryIds = new();
        private readonly Queue<(NetworkPeerId Peer, Guid TransactionId, float Deadline)> _pendingCurrencyReceipts = new();
        private readonly HashSet<(NetworkPeerId, Guid)> _pendingCurrencyReceiptIds = new();
        private const int MaxPendingCurrencyReceipts = 4096;

        public InventoryApplicationCoordinator(
            ISessionService sessionService,
            IInventorySyncService inventorySync,
            IVitalsSyncService vitalsSync,
            Func<INetworkTransport?> transportProvider,
            Func<INetworkDiagnostics?> diagnosticsProvider)
        {
            _sessionService = sessionService ?? throw new ArgumentNullException(nameof(sessionService));
            _inventorySync = inventorySync ?? throw new ArgumentNullException(nameof(inventorySync));
            _vitalsSync = vitalsSync ?? throw new ArgumentNullException(nameof(vitalsSync));
            _transportProvider = transportProvider ?? throw new ArgumentNullException(nameof(transportProvider));
            _diagnosticsProvider = diagnosticsProvider ?? throw new ArgumentNullException(nameof(diagnosticsProvider));
        }

        public void Initialize() { }

        public void OnSessionStarted(bool isHost)
        {
            ClearInventoryRetries();
            _fragmentPeers.Clear();
        }

        public void OnSessionEnded()
        {
            ClearInventoryRetries();
            _fragmentPeers.Clear();
        }

        public void Dispose()
        {
            ClearInventoryRetries();
        }

        public void Update()
        {
            PumpInventoryRetries();
            PumpCurrencyReceipts();
            PumpFragmentProgress();
        }

        public void ApplyRemoteItemUnlock(string itemId, ItemCategory category)
            => TryApplyRemoteItemUnlock(itemId, category);

        public bool TryApplyRemoteItemUnlock(string itemId, ItemCategory category)
            => ApplyRemoteItemUnlockWithResult(itemId, category) != UnlockResult.Retry;

        public UnlockResult ApplyRemoteItemUnlockWithResult(string itemId, ItemCategory category) =>
            ApplyRemoteItemUnlockWithResult(default, itemId, category);

        public UnlockResult ApplyRemoteItemUnlockWithResult(NetworkPeerId peer, string itemId, ItemCategory category)
        {
            if (string.IsNullOrEmpty(itemId))
            {
                SilksongCoopPlugin.LogWarn("[InventoryCoordinator] ApplyRemoteItemUnlock called with null or empty itemId");
                return UnlockResult.Rejected;
            }

            try
            {
                using (RemoteApplyScope.Begin())
                {
                    var playerData = PlayerData.instance;
                    if (playerData == null)
                    {
                        SilksongCoopPlugin.LogWarn("[InventoryCoordinator] Cannot apply remote item unlock: PlayerData.instance is null");
                        return UnlockResult.Retry;
                    }

                    var fragmentResult = ApplyFragmentProgress(peer, playerData, itemId, category);
                    if (fragmentResult.HasValue) return fragmentResult.Value;
                    bool catalogReady = ToolItemManager.Instance != null;

                    switch (category)
                    {
                        case ItemCategory.Crest:
                            if (!catalogReady) return UnlockResult.Retry;
                            var crest = ToolItemManager.GetCrestByName(itemId);
                            if (crest == null) return UnlockResult.Rejected;
                            var localCrest = playerData.CurrentCrestID;
                            try { crest.Unlock(); }
                            finally
                            {
                                if (playerData.CurrentCrestID != localCrest)
                                    ToolItemManager.SetEquippedCrest(localCrest);
                            }
                            break;

                        case ItemCategory.Tool:
                            if (!catalogReady) return UnlockResult.Retry;
                            var tool = ToolItemManager.GetToolByName(itemId);
                            if (tool == null) return UnlockResult.Rejected;
                            tool.Unlock(null, ToolItem.PopupFlags.None);
                            break;

                        case ItemCategory.Ability:
                        case ItemCategory.KeyItem:
                            var toolSkill = catalogReady ? ToolItemManager.GetToolByName(itemId) : null;
                            if (toolSkill != null)
                                toolSkill.Unlock(null, ToolItem.PopupFlags.None);
                            else if (Hooks.InventoryHooks.IsAllowedSaveBool(itemId, category))
                                playerData.SetBool(itemId, true);
                            else
                                return catalogReady ? UnlockResult.Rejected : UnlockResult.Retry;
                            break;

                        default:
                            return UnlockResult.Rejected;
                    }
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogError($"[InventoryCoordinator] Failed applying remote item unlock for {itemId} ({category}): {ex.Message}");
                return UnlockResult.Retry;
            }
            return UnlockResult.Applied;
        }

        public void ProcessRemoteUnlock(NetworkPeerId peer, ItemUnlockPacket packet)
        {
            var key = (peer, packet.TransactionId);
            if (_inventoryRetryIds.Contains(key)) return;
            if (_inventorySync is InventorySyncService concrete)
            {
                if (concrete.TryHandleItemUnlockPacket(peer, packet)) return;
            }
            else
            {
                _inventorySync.HandleItemUnlockPacket(peer, packet);
                return;
            }

            if (_inventoryRetries.Count >= 4096)
            {
                SilksongCoopPlugin.LogWarn("[InventoryCoordinator] Inventory retry queue exhausted; disconnecting before losing progression.");
                SilksongCoopPlugin.Instance?.DisconnectFromSession(DisconnectReason.ConnectionFailed);
                return;
            }
            _inventoryRetryIds.Add(key);
            _inventoryRetries.Enqueue((peer, packet, Time.unscaledTime + 30f));
        }

        private static bool ContainsPeer(IReadOnlyList<NetworkPeerId>? peers, NetworkPeerId peer)
        {
            if (peers == null) return false;
            for (int i = 0; i < peers.Count; i++)
            {
                if (peers[i] == peer) return true;
            }
            return false;
        }

        internal bool HasPendingInventoryApplications(NetworkPeerId peer)
        {
            foreach (var pending in _inventoryRetryIds)
            {
                if (pending.Peer == peer) return true;
            }
            return false;
        }

        private void PumpInventoryRetries()
        {
            int budget = Math.Min(32, _inventoryRetries.Count);
            while (budget-- > 0)
            {
                var item = _inventoryRetries.Dequeue();
                var session = _sessionService.SessionState;
                if (session == null || !ContainsPeer(session.RemotePeerIds, item.Peer) ||
                    (_inventorySync is InventorySyncService concrete && concrete.TryHandleItemUnlockPacket(item.Peer, item.Packet)))
                {
                    _inventoryRetryIds.Remove((item.Peer, item.Packet.TransactionId));
                    continue;
                }
                if (Time.unscaledTime >= item.Deadline)
                {
                    SilksongCoopPlugin.LogWarn("[InventoryCoordinator] Inventory apply failed for 30 seconds; reconnect after the game is ready.");
                    ClearInventoryRetries();
                    SilksongCoopPlugin.Instance?.DisconnectFromSession(DisconnectReason.ConnectionFailed);
                    return;
                }
                _inventoryRetries.Enqueue(item);
            }
        }

        public void EnqueueCurrencyReceipt(NetworkPeerId peer, Guid transactionId)
        {
            if (_pendingCurrencyReceiptIds.Contains((peer, transactionId))) return;
            if (_pendingCurrencyReceipts.Count >= MaxPendingCurrencyReceipts)
            {
                FailReceiptDelivery(peer);
                return;
            }
            _pendingCurrencyReceiptIds.Add((peer, transactionId));
            _pendingCurrencyReceipts.Enqueue((peer, transactionId, Time.unscaledTime + 30f));
        }

        private void PumpCurrencyReceipts()
        {
            int budget = Math.Min(32, _pendingCurrencyReceipts.Count);
            var transport = _transportProvider();
            var session = _sessionService.SessionState;
            while (budget-- > 0 && _pendingCurrencyReceipts.Count > 0)
            {
                var item = _pendingCurrencyReceipts.Dequeue();
                _pendingCurrencyReceiptIds.Remove((item.Peer, item.TransactionId));
                if (session?.IsConnected != true ||
                    !ContainsPeer(session.RemotePeerIds, item.Peer))
                {
                    continue;
                }
                if (transport != null && PacketSender.SendTo(transport, item.Peer, new CurrencyReceiptPacket
                {
                    Header = new PacketHeader(PacketType.CurrencyReceipt, NetworkChannels.Currency, 0, NetworkClock.NowMs),
                    TransactionId = item.TransactionId
                }, DeliveryMethod.ReliableOrdered, NetworkChannels.Currency, PacketHeader.HeaderSize + 16, _diagnosticsProvider()))
                {
                    continue;
                }
                if (Time.unscaledTime < item.Deadline)
                {
                    _pendingCurrencyReceiptIds.Add((item.Peer, item.TransactionId));
                    _pendingCurrencyReceipts.Enqueue(item);
                }
                else
                {
                    FailReceiptDelivery(item.Peer);
                    return;
                }
            }
        }

        private void FailReceiptDelivery(NetworkPeerId peer)
        {
            SilksongCoopPlugin.LogWarn("[InventoryCoordinator] Currency receipt delivery failed; reconnecting allows the unconfirmed transaction to replay.");
            if (_transportProvider() is Networking.SteamP2PTransport steam) steam.FailReliablePeer(peer);
            else _sessionService.Disconnect(DisconnectReason.ConnectionFailed);
        }

        public void ClearInventoryRetries()
        {
            _inventoryRetries.Clear();
            _inventoryRetryIds.Clear();
            _pendingCurrencyReceipts.Clear();
            _pendingCurrencyReceiptIds.Clear();
        }

        internal void RemovePeer(NetworkPeerId peer)
        {
            _fragmentPeers.Remove(peer);
            _peerUnkeyedBaselines.Remove((peer, true));
            _peerUnkeyedBaselines.Remove((peer, false));
            for (int remaining = _inventoryRetries.Count; remaining > 0; remaining--)
            {
                var item = _inventoryRetries.Dequeue();
                if (item.Peer == peer) _inventoryRetryIds.Remove((peer, item.Packet.TransactionId));
                else _inventoryRetries.Enqueue(item);
            }
            for (int remaining = _pendingCurrencyReceipts.Count; remaining > 0; remaining--)
            {
                var item = _pendingCurrencyReceipts.Dequeue();
                if (item.Peer == peer) _pendingCurrencyReceiptIds.Remove((peer, item.TransactionId));
                else _pendingCurrencyReceipts.Enqueue(item);
            }
        }

        public bool BroadcastInitialInventory(NetworkPeerId targetPeer)
        {
            try
            {
                var pd = PlayerData.instance;
                var transport = _transportProvider();
                if (pd == null || transport == null || ToolItemManager.Instance == null) return false;

                // Collect local items to unlock
                var itemsToBroadcast = new List<(string Name, ItemCategory Category)>();

                // 1. Shared ability bools
                foreach (var boolName in Hooks.InventoryHooks.GetValidatedAbilityBools())
                {
                    if (pd.GetBool(boolName))
                    {
                        itemsToBroadcast.Add((boolName, ItemCategory.Ability));
                    }
                }

                // 2. Unlocked tools
                try
                {
                    var unlocked = ToolItemManager.GetUnlockedTools();
                    if (unlocked != null)
                    {
                        foreach (var tool in unlocked)
                        {
                            if (tool != null && !string.IsNullOrEmpty(tool.name))
                            {
                                itemsToBroadcast.Add((tool.name, ItemCategory.Tool));
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    SilksongCoopPlugin.LogWarn($"[InventoryCoordinator] Failed enumerating unlocked tools: {ex.Message}");
                    return false;
                }

                // 3. All unlocked crests & Current crest
                try
                {
                    var allCrests = ToolItemManager.GetAllCrests();
                    if (allCrests != null)
                    {
                        foreach (var crest in allCrests)
                        {
                            if (crest != null && crest.IsUnlocked && !string.IsNullOrEmpty(crest.name))
                            {
                                itemsToBroadcast.Add((crest.name, ItemCategory.Crest));
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    SilksongCoopPlugin.LogWarn($"[InventoryCoordinator] Failed enumerating unlocked crests: {ex.Message}");
                    return false;
                }

                if (!string.IsNullOrEmpty(pd.CurrentCrestID))
                {
                    itemsToBroadcast.Add((pd.CurrentCrestID, ItemCategory.Crest));
                }

                foreach (var item in itemsToBroadcast)
                {
                    if (_inventorySync.HasPeerReceivedItem(targetPeer, item.Name)) continue;

                    var transaction = (_inventorySync as InventorySyncService)?.GetOrCreateSnapshotTransaction(item.Name, item.Category);
                    if (!TrySendKnownItem(transport, targetPeer, item.Name, item.Category, transaction)) return false;
                }

                if (!TrySendFragmentProgress(transport, targetPeer, pd)) return false;
                _fragmentPeers[targetPeer] = _fragmentRevision;
                return true;
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[InventoryCoordinator] Failed broadcasting initial inventory: {ex.Message}");
                return false;
            }
        }
    }
}
