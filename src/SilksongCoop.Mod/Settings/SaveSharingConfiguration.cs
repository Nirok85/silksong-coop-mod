using BepInEx.Configuration;

namespace SilksongCoop.Mod.Settings
{
    internal static class SaveSharingConfiguration
    {
        internal static (ConfigEntry<bool> Currency, ConfigEntry<bool> Inventory,
            ConfigEntry<bool> QuestFlags, ConfigEntry<bool> BackupAcknowledgment) Bind(ConfigFile config) => (
            config.Bind("SaveSharing", "SyncCurrency", false,
                "Share rosaries, shell shards and currency rewards when everyone opts in"),
            config.Bind("SaveSharing", "SyncInventory", false,
                "Share unlocks, fragments and permanent health, silk and needle upgrades when everyone opts in"),
            config.Bind("SaveSharing", "SyncQuestFlags", false,
                "Share only allowlisted PlayerData quest flags when everyone opts in"),
            config.Bind("SaveSharing", "BackupConfirmed", false,
                "Records your acknowledgment that you made and checked a backup. The mod does not create or verify it."));
    }
}
