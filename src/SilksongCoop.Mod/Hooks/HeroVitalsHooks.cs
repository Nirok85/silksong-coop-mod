using System;
using HarmonyLib;
using SilksongCoop.Core.Protocol.Packets;
using SilksongCoop.Mod.State;

namespace SilksongCoop.Mod.Hooks
{
    /// <summary>
    /// Harmony hooks for synchronizing hero vitals (health, silk, needle upgrades) and actions.
    /// </summary>
    [HarmonyPatch]
    public static class HeroVitalsHooks
    {
        #region Harmony Patches

        /// <summary>
        /// Hook that fires after max health is increased.
        /// </summary>
        /// <param name="amount">The amount of health added to max.</param>
        [HarmonyPostfix]
        [HarmonyPatch(typeof(HeroController), nameof(HeroController.AddToMaxHealth))]
        public static void PostfixAddToMaxHealth(int amount, bool __runOriginal)
        {
            if (!__runOriginal || RemoteApplyScope.IsActive) return;
            
            try
            {
                var plugin = SilksongCoopPlugin.Instance;
                var save = PlayerData.instance;
                if (plugin == null || save == null) return;
                plugin.NoteLocalHealthUpgrade(amount);
                if (plugin.SessionState?.IsConnected == true)
                    plugin.VitalsSync?.OnLocalMaxHealthUpgrade(save.maxHealthBase);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[HeroVitalsHooks] PostfixAddToMaxHealth error: {ex.Message}");
            }
        }

        /// <summary>
        /// Hook that fires after max silk is increased.
        /// </summary>
        /// <param name="amount">The amount of silk added to max.</param>
        [HarmonyPostfix]
        [HarmonyPatch(typeof(HeroController), nameof(HeroController.AddToMaxSilk))]
        public static void PostfixAddToMaxSilk(int amount, bool __runOriginal)
        {
            if (!__runOriginal || RemoteApplyScope.IsActive) return;
            
            try
            {
                var plugin = SilksongCoopPlugin.Instance;
                var save = PlayerData.instance;
                if (plugin == null || save == null) return;
                plugin.NoteLocalSilkUpgrade(amount);
                if (plugin.SessionState?.IsConnected == true)
                    plugin.VitalsSync?.OnLocalMaxSilkUpgrade(save.silkMax);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[HeroVitalsHooks] PostfixAddToMaxSilk error: {ex.Message}");
            }
        }

        /// <summary>
        /// Hook that fires after the hero takes damage.
        /// </summary>
        /// <param name="damageAmount">The amount of damage taken.</param>
        [HarmonyPostfix]
        [HarmonyPatch(typeof(HeroController), nameof(HeroController.TakeDamage))]
        public static void PostfixTakeDamage(int damageAmount)
        {
            try
            {
                if (SilksongCoopPlugin.Instance?.VitalsSync == null || !SilksongCoopPlugin.Instance.SessionState.IsConnected) return;
                if (PlayerData.instance == null) return;
                
                SilksongCoopPlugin.Instance.VitalsSync.OnLocalDamageTaken(damageAmount, PlayerData.instance.health);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[HeroVitalsHooks] PostfixTakeDamage error: {ex.Message}");
            }
        }

        /// <summary>
        /// Hook that fires after silk is consumed.
        /// </summary>
        /// <param name="amount">The amount of silk used.</param>
        /// <param name="source">The source of the silk consumption.</param>
        [HarmonyPostfix]
        [HarmonyPatch(typeof(HeroController), nameof(HeroController.TakeSilk), new Type[] { typeof(int), typeof(SilkSpool.SilkTakeSource) })]
        public static void PostfixTakeSilk(int amount, SilkSpool.SilkTakeSource source)
        {
            try
            {
                if (SilksongCoopPlugin.Instance?.VitalsSync == null || !SilksongCoopPlugin.Instance.SessionState.IsConnected) return;
                if (PlayerData.instance == null) return;
                
                SilksongCoopPlugin.Instance.VitalsSync.OnLocalSilkUsed(amount, PlayerData.instance.silk);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[HeroVitalsHooks] PostfixTakeSilk error: {ex.Message}");
            }
        }

        /// <summary>
        /// Hook that fires after health is restored.
        /// </summary>
        /// <param name="amount">The amount of health restored.</param>
        [HarmonyPostfix]
        [HarmonyPatch(typeof(HeroController), nameof(HeroController.AddHealth))]
        public static void PostfixAddHealth(int amount)
        {
            try
            {
                if (SilksongCoopPlugin.Instance?.VitalsSync == null || !SilksongCoopPlugin.Instance.SessionState.IsConnected) return;
                if (PlayerData.instance == null) return;
                
                SilksongCoopPlugin.Instance.VitalsSync.OnLocalHealthGained(amount, PlayerData.instance.health);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[HeroVitalsHooks] PostfixAddHealth error: {ex.Message}");
            }
        }

        /// <summary>
        /// Hook that fires after the hero performs an attack.
        /// </summary>
        /// <param name="__instance">The HeroController instance.</param>
        [HarmonyPostfix]
        [HarmonyPatch(typeof(HeroController), "DoAttack")]
        public static void PostfixDoAttack(HeroController __instance)
        {
            if (RemoteApplyScope.IsActive) return;
            if (SilksongCoopPlugin.Instance?.SessionState?.IsConnected != true) return;
            try
            {
                bool up = __instance != null && __instance.vertical_input > 0.5f;
                SilksongCoopPlugin.Instance?.BroadcastActionTrigger(up ? ActionType.SlashUp : ActionType.SlashNormal);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[HeroVitalsHooks] PostfixDoAttack error: {ex.Message}");
            }
        }

        /// <summary>
        /// Hook that fires after the hero performs a down attack.
        /// </summary>
        [HarmonyPostfix]
        [HarmonyPatch(typeof(HeroController), "DownAttack")]
        public static void PostfixDownAttack()
        {
            if (RemoteApplyScope.IsActive) return;
            if (SilksongCoopPlugin.Instance?.SessionState?.IsConnected != true) return;
            try
            {
                SilksongCoopPlugin.Instance?.BroadcastActionTrigger(ActionType.SlashDown);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[HeroVitalsHooks] PostfixDownAttack error: {ex.Message}");
            }
        }

        /// <summary>
        /// Hook that fires after the hero performs a dash.
        /// </summary>
        /// <param name="__instance">The HeroController instance.</param>
        [HarmonyPostfix]
        [HarmonyPatch(typeof(HeroController), "HeroDash")]
        public static void PostfixHeroDash(HeroController __instance)
        {
            if (RemoteApplyScope.IsActive) return;
            if (SilksongCoopPlugin.Instance?.SessionState?.IsConnected != true) return;
            try
            {
                bool isAir = __instance != null && !__instance.cState.onGround;
                var plugin = SilksongCoopPlugin.Instance;
                plugin?.BroadcastActionTrigger(isAir ? ActionType.AirDash : ActionType.HarpoonDash);
                plugin?.TriggerLocalDashTrail(isAir);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[HeroVitalsHooks] PostfixHeroDash error: {ex.Message}");
            }
        }

        /// <summary>
        /// Hook that fires after an integer value is set in PlayerData.
        /// </summary>
        /// <param name="intName">The name of the integer field.</param>
        /// <param name="value">The new value.</param>
        [HarmonyPostfix]
        [HarmonyPatch(typeof(PlayerData), nameof(PlayerData.SetInt))]
        public static void PostfixSetInt(string intName, int value)
        {
            if (RemoteApplyScope.IsActive) return;
            
            try
            {
                if (SilksongCoopPlugin.Instance?.SessionState?.IsConnected != true) return;

                if (intName == "nailUpgrades" && SilksongCoopPlugin.Instance?.VitalsSync != null)
                {
                    SilksongCoopPlugin.Instance.VitalsSync.OnLocalNeedleUpgrade(value);
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[HeroVitalsHooks] PostfixSetInt error: {ex.Message}");
            }
        }

        /// <summary>
        /// Hook that fires after an integer value is incremented in PlayerData.
        /// </summary>
        /// <param name="intName">The name of the integer field.</param>
        /// <param name="amount">The amount to add.</param>
        [HarmonyPostfix]
        [HarmonyPatch(typeof(PlayerData), nameof(PlayerData.IntAdd))]
        public static void PostfixIntAdd(string intName, int amount)
        {
            if (RemoteApplyScope.IsActive) return;
            
            try
            {
                if (SilksongCoopPlugin.Instance?.SessionState?.IsConnected != true) return;
                var pd = PlayerData.instance;
                if (pd == null) return;

                if (intName == "nailUpgrades" && SilksongCoopPlugin.Instance?.VitalsSync != null)
                {
                    SilksongCoopPlugin.Instance.VitalsSync.OnLocalNeedleUpgrade(pd.nailUpgrades);
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[HeroVitalsHooks] PostfixIntAdd error: {ex.Message}");
            }
        }

        #endregion
    }
}
