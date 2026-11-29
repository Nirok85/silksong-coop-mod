using System;
using System.Runtime.CompilerServices;
using HarmonyLib;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using SilksongCoop.Mod.State;
using UnityEngine;

namespace SilksongCoop.Mod.Hooks
{
    internal static class FragmentHooks
    {
        [ThreadStatic] private static ulong _pickupSource;
        [ThreadStatic] private static int _counterWriteDepth;
        private static readonly ConditionalWeakTable<Fsm, DuplicateConversion> DuplicateConversions = new();
        private static readonly ConditionalWeakTable<GameObject, SpawnedPickup> SpawnedPickups = new();

        private sealed class DuplicateConversion
        {
            public PlayerData? Save;
            public bool Health;
            public bool Silk;
        }

        private sealed class SpawnedPickup(ulong source)
        {
            public readonly ulong Source = source;
        }

        internal struct Spawn
        {
            public ulong PreviousSource;
            public ulong Source;
            public GameObject? PreviousObject;
        }

        internal struct CounterWrite
        {
            public PlayerData? Save;
            public bool Health;
            public bool Outermost;
            public int Previous;
            public ulong Source;
            public Fsm? Fsm;
        }

        [HarmonyPrefix]
        internal static void PrefixPickup(CollectableItemPickup __instance, out ulong __state)
        {
            __state = _pickupSource;
            if (_pickupSource == 0) _pickupSource = GetPickupSource(__instance.gameObject);
        }

        [HarmonyPrefix]
        internal static void PrefixPurchase(ShopItem __instance, string ___playerDataBoolName, int subItemIndex, out ulong __state)
        {
            __state = _pickupSource;
            string item = string.IsNullOrEmpty(___playerDataBoolName) ? __instance.name : ___playerDataBoolName;
            _pickupSource = WorldObjectKey.HashString($"shop|{item}|{subItemIndex}");
        }

        [HarmonyFinalizer]
        internal static void RestorePickupSource(ulong __state) => _pickupSource = __state;

        [HarmonyPrefix]
        internal static void PrefixCreateObject(CreateObject __instance, out Spawn __state)
            => __state = BeginSpawn(__instance.Fsm, __instance.storeObject);

        [HarmonyPrefix]
        internal static void PrefixCreateObjectV2(CreateObjectV2 __instance, out Spawn __state)
            => __state = BeginSpawn(__instance.Fsm, __instance.storeObject);

        [HarmonyPostfix]
        internal static void PostfixCreateObject(CreateObject __instance, Spawn __state)
            => RememberSpawn(__instance.storeObject, __state);

        [HarmonyPostfix]
        internal static void PostfixCreateObjectV2(CreateObjectV2 __instance, Spawn __state)
            => RememberSpawn(__instance.storeObject, __state);

        [HarmonyFinalizer]
        internal static void RestoreSpawnSource(Spawn __state) => _pickupSource = __state.PreviousSource;

        private static Spawn BeginSpawn(Fsm? fsm, FsmGameObject? result)
        {
            ulong source = _pickupSource;
            if (source == 0 && fsm != null && (fsm.HasEvent("HEART PIECE SAVE") || fsm.HasEvent("SILK SPOOL SAVE")))
                source = GetActionSource(fsm);
            var spawn = new Spawn
            {
                PreviousSource = _pickupSource,
                Source = source,
                PreviousObject = result?.Value
            };
            _pickupSource = spawn.Source;
            return spawn;
        }

        private static void RememberSpawn(FsmGameObject? result, Spawn spawn)
        {
            var created = result?.Value;
            if (ReferenceEquals(created, spawn.PreviousObject)) return;
            RememberSpawn(created, spawn.Source);
        }

        [HarmonyPostfix]
        internal static void PostfixSpawnPurchase(GameObject __result)
            => RememberSpawn(__result, _pickupSource);

        private static void RememberSpawn(GameObject? created, ulong source)
        {
            if (source == 0 || created == null) return;
            // The fragment is awarded by the spawned animation in a later FSM tick.
            SpawnedPickups.Remove(created);
            SpawnedPickups.Add(created, new SpawnedPickup(source));
        }

        [HarmonyPrefix]
        internal static void PrefixCounter(PlayerData __instance, string __0, out CounterWrite __state)
            => __state = BeginWrite(__instance, __0);

        [HarmonyPrefix]
        internal static void PrefixIntOperation(string ___variableName, out CounterWrite __state)
            => __state = BeginWrite(PlayerData.instance, ___variableName);

        [HarmonyPrefix]
        internal static void PrefixSetVariable(SetPlayerDataVariable __instance, out CounterWrite __state)
            => __state = BeginWrite(PlayerData.instance, __instance.GetVariableName());

        private static CounterWrite BeginWrite(PlayerData? save, string name)
        {
            bool health = name == "heartPieces";
            if ((!health && name != "silkSpoolParts") || save == null ||
                RemoteApplyScope.IsActive || !ReferenceEquals(save, PlayerData.instance)) return default;

            var fsm = FsmExecutionStack.ExecutingFsm;
            return new CounterWrite
            {
                Save = save,
                Health = health,
                Outermost = _counterWriteDepth++ == 0,
                Previous = health ? save.heartPieces : save.silkSpoolParts,
                Source = _pickupSource != 0 ? _pickupSource : GetActionSource(fsm),
                Fsm = fsm
            };
        }

        [HarmonyFinalizer]
        internal static void FinishCounter(CounterWrite __state, Exception? __exception)
        {
            var save = __state.Save;
            if (save == null) return;
            _counterWriteDepth--;
            if (!__state.Outermost || __exception != null) return;

            try
            {
                int current = __state.Health ? save.heartPieces : save.silkSpoolParts;
                if (current < __state.Previous && IsDuplicateConversion(__state.Fsm, __state.Health))
                {
                    if (__state.Health) save.heartPieces = __state.Previous;
                    else save.silkSpoolParts = __state.Previous;
                    return;
                }
                if (current <= __state.Previous) return;

                bool duplicate = SilksongCoopPlugin.Instance?.InventoryCoordinator?.NoteLocalFragment(
                    save, __state.Health, __state.Previous, current, __state.Source) == true;
                if (__state.Fsm != null)
                {
                    var conversion = DuplicateConversions.GetOrCreateValue(__state.Fsm);
                    if (!ReferenceEquals(conversion.Save, save))
                    {
                        conversion.Save = save;
                        conversion.Health = false;
                        conversion.Silk = false;
                    }
                    if (__state.Health) conversion.Health = duplicate;
                    else conversion.Silk = duplicate;
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[FragmentHooks] Could not record local fragment: {ex.Message}");
            }
        }

        [HarmonyPrefix]
        internal static bool AllowHealthConversion() => AllowConversion(health: true);

        [HarmonyPrefix]
        internal static bool AllowSilkConversion() => AllowConversion(health: false);

        private static bool AllowConversion(bool health)
        {
            if (RemoteApplyScope.IsActive) return true;
            if (IsDuplicateConversion(FsmExecutionStack.ExecutingFsm, health)) return false;
            var save = PlayerData.instance;
            if (save != null) SilksongCoopPlugin.Instance?.InventoryCoordinator?.ObserveFragmentSave(save);
            return true;
        }

        // A native FSM can branch on a cached counter, even after a duplicate write was reverted.
        // Guard both the upgrade and the reset so this branch cannot consume earned fragments.
        private static bool IsDuplicateConversion(Fsm? fsm, bool health) =>
            fsm != null && DuplicateConversions.TryGetValue(fsm, out var state) &&
            ReferenceEquals(state.Save, PlayerData.instance) && (health ? state.Health : state.Silk);

        private static ulong GetActionSource(Fsm? fsm)
        {
            var owner = fsm?.GameObject;
            if (fsm == null || owner == null) return 0;

            for (var current = owner.transform; current != null; current = current.parent)
                if (SpawnedPickups.TryGetValue(current.gameObject, out var spawn)) return spawn.Source;

            ulong source = GetPickupSource(owner);
            if (source == 0 || owner.GetComponentInParent<PersistentBoolItem>() != null) return source;
            var state = fsm.ActiveState;
            int action = state == null ? -1 : Array.IndexOf(state.Actions, state.ActiveAction);
            return WorldObjectKey.HashString($"{source:x16}|{fsm.Name}|{fsm.ActiveStateName}|{action}");
        }

        private static ulong GetPickupSource(GameObject owner)
        {
            var persistent = owner.GetComponentInParent<PersistentBoolItem>();
            if (persistent != null)
            {
                ulong key = WorldObjectKey.ComputePersistent(persistent.GetSceneName(), persistent.GetId(), 0x46524147);
                if (key != 0) return key;
            }
            return WorldObjectKey.ComputeFresh(owner.transform);
        }
    }
}
