using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Progression;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using SilksongCoop.Core.State;
using SilksongCoop.Mod.Services;
using UnityEngine;

namespace SilksongCoop.Mod.Coordinators
{
    public sealed partial class InventoryApplicationCoordinator
    {
        private const string HeartFragment = "heartFragment:";
        private const string SilkFragment = "silkFragment:";
        private const string HeartBaseline = "heartFragmentBase:";
        private const string SilkBaseline = "silkFragmentBase:";
        private const string FragmentSaveNamespace = "SilksongCoop.Fragments";
        private const string EarnedHealth = "earnedHealth";
        private const string EarnedSilk = "earnedSilk";

        private readonly FragmentAcquisitions _heartFragments = new(4, 5, PacketValidator.MaxReasonableMaxHealth);
        private readonly FragmentAcquisitions _silkFragments = new(2, 9, PacketValidator.MaxReasonableSilkSpools);
        private readonly Dictionary<NetworkPeerId, uint> _fragmentPeers = new();
        private readonly Dictionary<(NetworkPeerId Peer, bool Health), int> _peerUnkeyedBaselines = new();
        private PlayerData? _fragmentSave;
        private SceneData? _fragmentSceneData;
        private int _baseMaxHealth;
        private int _baseMaxSilkSpools;
        private uint _fragmentRevision;
        private float _fragmentRetryAt;

        internal void ObserveFragmentSave(PlayerData save)
        {
            var sceneData = SceneData.instance;
            if (ReferenceEquals(save, _fragmentSave) && ReferenceEquals(sceneData, _fragmentSceneData)) return;
            ClearFragmentSave();
            _fragmentSave = save;
            _fragmentSceneData = sceneData;
            var records = sceneData.PersistentInts;
            int health = records.GetValueOrDefault(FragmentSaveNamespace, EarnedHealth);
            int silk = records.GetValueOrDefault(FragmentSaveNamespace, EarnedSilk);
            _baseMaxHealth = health >= 5 && health <= save.maxHealthBase ? health : save.maxHealthBase;
            _baseMaxSilkSpools = silk >= 9 && silk <= save.silkMax ? silk : save.silkMax;
            records.Mutate(entry =>
            {
                if (entry.SceneName != FragmentSaveNamespace || entry.Value != 1 || string.IsNullOrEmpty(entry.ID)) return;
                bool isHealth = entry.ID.StartsWith(HeartFragment, StringComparison.Ordinal);
                if (!isHealth && !entry.ID.StartsWith(SilkFragment, StringComparison.Ordinal)) return;
                if (ulong.TryParse(entry.ID.AsSpan((isHealth ? HeartFragment : SilkFragment).Length),
                        NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ulong key))
                    (isHealth ? _heartFragments : _silkFragments).Record(key);
            });
            if (health != _baseMaxHealth) SaveFragmentRecord(EarnedHealth, _baseMaxHealth);
            if (silk != _baseMaxSilkSpools) SaveFragmentRecord(EarnedSilk, _baseMaxSilkSpools);
        }

        internal void ClearFragmentSave()
        {
            _fragmentSave = null;
            _fragmentSceneData = null;
            _heartFragments.Clear();
            _silkFragments.Clear();
            _fragmentPeers.Clear();
            _peerUnkeyedBaselines.Clear();
            _fragmentRetryAt = 0;
        }

        public void NoteLocalHealthUpgrade(int amount) => NoteLocalFragmentUpgrade(health: true, amount);
        public void NoteLocalSilkUpgrade(int amount) => NoteLocalFragmentUpgrade(health: false, amount);

        private void NoteLocalFragmentUpgrade(bool health, int amount)
        {
            var save = PlayerData.instance;
            if (save == null) return;
            bool observed = ReferenceEquals(save, _fragmentSave) && ReferenceEquals(SceneData.instance, _fragmentSceneData);
            ObserveFragmentSave(save);
            if (observed)
            {
                ref int earned = ref (health ? ref _baseMaxHealth : ref _baseMaxSilkSpools);
                FragmentProgress.NoteLocal(ref earned, amount, health ? save.maxHealthBase : save.silkMax,
                    health ? PacketValidator.MaxReasonableMaxHealth : PacketValidator.MaxReasonableSilkSpools);
            }
            SaveFragmentRecord(health ? EarnedHealth : EarnedSilk, health ? _baseMaxHealth : _baseMaxSilkSpools);
            _fragmentRevision++;
        }

        internal bool NoteLocalFragment(PlayerData save, bool health, int previous, int current, ulong source)
        {
            if (current <= previous || previous < 0 || current - previous > 8) return false;
            ObserveFragmentSave(save);
            var fragments = health ? _heartFragments : _silkFragments;
            int accepted = 0;
            for (int unit = 0; unit < current - previous; unit++)
            {
                ulong key = source;
                if (source != 0 && unit != 0)
                    key = StableObjectKey.HashString(source.ToString("x16", CultureInfo.InvariantCulture) + ":" + unit);
                if (key != 0 && fragments.Contains(key)) continue;
                if (fragments.Record(key))
                    SaveFragmentRecord(FormatFragmentKey(health ? HeartFragment : SilkFragment, key), 1);
                accepted++;
            }

            // The native FSM will check the counter for conversion after this hook returns.
            // Restore the pre-pickup value for any units already credited by a peer.
            if (health) save.heartPieces = previous + accepted;
            else save.silkSpoolParts = previous + accepted;
            if (accepted > 0) _fragmentRevision++;
            return accepted < current - previous && previous + accepted < (health ? 4 : 2);
        }

        private UnlockResult? ApplyFragmentProgress(NetworkPeerId peer, PlayerData save, string itemId, ItemCategory category)
        {
            bool health = itemId.StartsWith(HeartFragment, StringComparison.Ordinal) ||
                          itemId.StartsWith(HeartBaseline, StringComparison.Ordinal);
            if (!health && !itemId.StartsWith(SilkFragment, StringComparison.Ordinal) &&
                !itemId.StartsWith(SilkBaseline, StringComparison.Ordinal)) return null;
            if (category != ItemCategory.KeyItem) return UnlockResult.Rejected;

            ObserveFragmentSave(save);
            string baselinePrefix = health ? HeartBaseline : SilkBaseline;
            bool isBaseline = itemId.StartsWith(baselinePrefix, StringComparison.Ordinal);
            var fragments = health ? _heartFragments : _silkFragments;
            ulong key = 0;
            int remoteUnits = 0;
            int unitsPerUpgrade = health ? 4 : 2;
            int initialMaximum = health ? 5 : 9;
            int limit = health ? PacketValidator.MaxReasonableMaxHealth : PacketValidator.MaxReasonableSilkSpools;
            if (isBaseline)
            {
                if (!int.TryParse(itemId.AsSpan(baselinePrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out remoteUnits) ||
                    remoteUnits > (limit - initialMaximum) * unitsPerUpgrade) return UnlockResult.Rejected;
            }
            else
            {
                int prefixLength = (health ? HeartFragment : SilkFragment).Length;
                if (itemId.Length != prefixLength + 16 ||
                    !ulong.TryParse(itemId.AsSpan(prefixLength), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out key) ||
                    key == 0) return UnlockResult.Rejected;
                if (fragments.Contains(key)) return UnlockResult.Applied;
                if (!fragments.HasCapacity) return UnlockResult.Rejected;
            }

            var hero = HeroController.instance;
            int currentMaximum = health ? save.maxHealthBase : save.silkMax;
            int partial = health ? save.heartPieces : save.silkSpoolParts;
            int shared = health ? _vitalsSync.SharedMaxHealth : _vitalsSync.SharedMaxSilkSpools;
            ref int storedMaximum = ref (health ? ref _baseMaxHealth : ref _baseMaxSilkSpools);
            int earned = storedMaximum;
            FragmentProgressUpdate progress;
            bool valid;
            if (isBaseline)
            {
                valid = fragments.TryMergeTotal(ref earned, partial, remoteUnits, currentMaximum, shared, out progress);
            }
            else
            {
                int localUnkeyed = Math.Max(0, fragments.TotalUnits(earned, partial) - fragments.Keys.Count);
                int commonUnkeyed = _peerUnkeyedBaselines.TryGetValue((peer, health), out int peerUnkeyed)
                    ? Math.Min(localUnkeyed, peerUnkeyed)
                    : 0;
                int candidateTotal = Math.Min((limit - initialMaximum) * unitsPerUpgrade,
                    Math.Max(fragments.Keys.Count + 1, commonUnkeyed + fragments.Keys.Count + 1));
                valid = fragments.TryMergeTotal(ref earned, partial, candidateTotal, currentMaximum, shared, out progress);
            }
            if (hero == null || !valid) return UnlockResult.Retry;

            for (int i = currentMaximum; i < progress.Maximum; i++)
            {
                if (health) hero.AddToMaxHealth(1);
                else hero.AddToMaxSilk(1);
            }
            if (health) save.heartPieces = progress.Partial;
            else save.silkSpoolParts = progress.Partial;

            if (isBaseline && peer.Value != 0)
            {
                if (!_peerUnkeyedBaselines.TryGetValue((peer, health), out int existing) || remoteUnits > existing)
                    _peerUnkeyedBaselines[(peer, health)] = remoteUnits;
            }
            if (key != 0 || earned != storedMaximum || partial != progress.Partial) _fragmentRevision++;
            if (key != 0 && fragments.Record(key)) SaveFragmentRecord(FormatFragmentKey(health ? HeartFragment : SilkFragment, key), 1);
            if (earned != storedMaximum) SaveFragmentRecord(health ? EarnedHealth : EarnedSilk, earned);
            storedMaximum = earned;
            if (progress.Maximum > shared)
            {
                if (health) _vitalsSync.OnLocalMaxHealthUpgrade(progress.Maximum);
                else _vitalsSync.OnLocalMaxSilkUpgrade(progress.Maximum);
            }
            return UnlockResult.Applied;
        }

        private void SaveFragmentRecord(string id, int value)
        {
            // Game serialization commits these records in the same slot as the counters.
            _fragmentSceneData?.PersistentInts.SetValue(new PersistentItemData<int>
            {
                SceneName = FragmentSaveNamespace,
                ID = id,
                Value = value
            });
        }

        private void PumpFragmentProgress()
        {
            var save = PlayerData.instance;
            var transport = _transportProvider();
            var session = _sessionService.SessionState;
            if (save == null || transport == null || session?.IsConnected != true || Time.unscaledTime < _fragmentRetryAt)
                return;

            foreach (var peer in session.RemotePeerIds)
            {
                if (!_fragmentPeers.TryGetValue(peer, out uint revision) || revision == _fragmentRevision) continue;
                if (TrySendFragmentProgress(transport, peer, save))
                    _fragmentPeers[peer] = _fragmentRevision;
                else
                    _fragmentRetryAt = Time.unscaledTime + 0.25f;
            }
        }

        private bool TrySendFragmentProgress(INetworkTransport transport, NetworkPeerId peer, PlayerData save)
        {
            ObserveFragmentSave(save);
            // A native upgrade may leave a full counter until its animation resets it.
            if ((uint)save.heartPieces >= 4 || (uint)save.silkSpoolParts >= 2) return false;

            return TrySendFragments(transport, peer, HeartBaseline, HeartFragment, _heartFragments, _baseMaxHealth, save.heartPieces) &&
                   TrySendFragments(transport, peer, SilkBaseline, SilkFragment, _silkFragments, _baseMaxSilkSpools, save.silkSpoolParts);
        }

        private bool TrySendFragments(INetworkTransport transport, NetworkPeerId peer,
            string baselinePrefix, string fragmentPrefix, FragmentAcquisitions fragments, int earned, int partial)
        {
            int unkeyedUnits = Math.Max(0, fragments.TotalUnits(earned, partial) - fragments.Keys.Count);
            if (!TrySendKnownItem(transport, peer, baselinePrefix + unkeyedUnits.ToString(CultureInfo.InvariantCulture), ItemCategory.KeyItem))
                return false;

            foreach (ulong key in fragments.Keys)
                if (!TrySendKnownItem(transport, peer, FormatFragmentKey(fragmentPrefix, key), ItemCategory.KeyItem))
                    return false;
            return true;
        }

        private static string FormatFragmentKey(string prefix, ulong key) =>
            prefix + key.ToString("x16", CultureInfo.InvariantCulture);

        private bool TrySendKnownItem(INetworkTransport transport, NetworkPeerId peer, string itemId, ItemCategory category,
            Guid? transaction = null)
        {
            if (_inventorySync.HasPeerReceivedItem(peer, itemId)) return true;
            uint now = NetworkClock.NowMs;
            var packet = new ItemUnlockPacket
            {
                Header = new PacketHeader(PacketType.ItemUnlockSync, NetworkChannels.Currency, 0, now),
                ItemId = itemId,
                Category = category,
                TransactionId = transaction ?? Guid.NewGuid(),
                Timestamp = now
            };
            if (!PacketValidator.ValidateItemUnlock(packet) || Encoding.UTF8.GetByteCount(itemId) > 400) return true;
            if (!PacketSender.SendTo(transport, peer, packet, DeliveryMethod.ReliableOrdered,
                    NetworkChannels.Currency, 512, _diagnosticsProvider())) return false;
            _inventorySync.MarkItemKnownByPeer(peer, itemId);
            return true;
        }
    }
}
