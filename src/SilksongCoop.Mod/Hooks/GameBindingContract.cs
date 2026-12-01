namespace SilksongCoop.Mod.Hooks
{
    // Shared with the metadata-only BindingCheck. Method signatures include the return
    // type, static/instance dispatch, parameter order, and by-ref/generic type shape.
    internal static class GameBindingContract
    {
        internal const string Wallet = "Shared wallet";
        internal const string Progression = "Shared progression";
        internal const string Vitals = "Player vitals";
        internal const string Death = "Death and revive";
        internal const string Scene = "Save and scene lifecycle";
        internal const string World = "World sync";
        internal const string Quest = "Quest sync";
        internal const string ActionCues = "Action cues";

        internal static readonly GameMethodBinding[] Methods =
        {
            new(Wallet, "CurrencyManager", "LateUpdate", "void()", true, "CurrencyHooks.PostfixCurrencyLateUpdate"),
            new(Wallet, "CurrencyManager", "ChangeCurrency", "void(int,CurrencyType,bool)", false, "CurrencyHooks.PostfixChangeCurrency"),
            new(Wallet, "CurrencyManager", "ProcessCurrency", "void(int,CurrencyType,bool)", false),
            new(Wallet, "CurrencyObjectBase", "DoCollect", "void()", true, "WorldSyncHooks.PrefixDoCollect", "WorldSyncHooks.FinishDoCollect"),

            new(Progression, "HeroController", "AddToMaxHealth", "void(int)", true,
                "FragmentHooks.AllowHealthConversion", "HeroVitalsHooks.PostfixAddToMaxHealth"),
            new(Progression, "HeroController", "AddToMaxSilk", "void(int)", true,
                "FragmentHooks.AllowSilkConversion", "HeroVitalsHooks.PostfixAddToMaxSilk"),
            new(Progression, "PlayerData", "SetInt", "void(string,int)", true,
                "HeroVitalsHooks.PostfixSetInt", "FragmentHooks.PrefixCounter", "FragmentHooks.FinishCounter"),
            new(Progression, "PlayerData", "IntAdd", "void(string,int)", true,
                "HeroVitalsHooks.PostfixIntAdd", "FragmentHooks.PrefixCounter", "FragmentHooks.FinishCounter"),
            new(Progression, "PlayerData", "IncrementInt", "void(string)", true,
                "FragmentHooks.PrefixCounter", "FragmentHooks.FinishCounter"),
            new(Progression, "PlayerDataIntOperation", "Execute", "void()", true,
                "FragmentHooks.PrefixIntOperation", "FragmentHooks.FinishCounter"),
            new(Progression, "HutongGames.PlayMaker.Actions.SetPlayerDataVariable", "OnEnter", "void()", true,
                "FragmentHooks.PrefixSetVariable", "FragmentHooks.FinishCounter"),
            new(Progression, "CollectableItemPickup", "DoPickupAction", "bool(bool)", true,
                "FragmentHooks.PrefixPickup", "FragmentHooks.RestorePickupSource"),
            new(Progression, "ShopItem", "SetPurchased", "void(System.Action,int)", true,
                "FragmentHooks.PrefixPurchase", "FragmentHooks.RestorePickupSource"),
            new(Progression, "ObjectPoolExtensions", "Spawn", "UnityEngine.GameObject(UnityEngine.GameObject)", false,
                "FragmentHooks.PostfixSpawnPurchase"),
            new(Progression, "HutongGames.PlayMaker.Actions.CreateObject", "OnEnter", "void()", true,
                "FragmentHooks.PrefixCreateObject", "FragmentHooks.PostfixCreateObject", "FragmentHooks.RestoreSpawnSource"),
            new(Progression, "HutongGames.PlayMaker.Actions.CreateObjectV2", "OnEnter", "void()", true,
                "FragmentHooks.PrefixCreateObjectV2", "FragmentHooks.PostfixCreateObjectV2", "FragmentHooks.RestoreSpawnSource"),
            new(Progression, "PlayerData", "SetBool", "void(string,bool)", true, "InventoryHooks.PostfixSetBool"),
            new(Progression, "ToolCrest", "Unlock", "void()", true, "InventoryHooks.PostfixToolCrestUnlock"),
            new(Progression, "ToolItem", "Unlock", "void(System.Action,ToolItem+PopupFlags)", true, "InventoryHooks.PostfixToolItemUnlock"),

            new(Vitals, "HeroController", "TakeDamage", "void(UnityEngine.GameObject,GlobalEnums.CollisionSide,int,GlobalEnums.HazardType,GlobalEnums.DamagePropertyFlags)", true, "HeroVitalsHooks.PostfixTakeDamage"),
            new(Vitals, "HeroController", "TakeSilk", "void(int,SilkSpool+SilkTakeSource)", true, "HeroVitalsHooks.PostfixTakeSilk"),
            new(Vitals, "HeroController", "AddHealth", "void(int)", true, "HeroVitalsHooks.PostfixAddHealth"),

            new(Death, "GameManager", "PlayerDead", "System.Collections.IEnumerator(float)", true, "DeathHooks.PrefixPlayerDead", "DeathHooks.PostfixPlayerDead"),
            new(Death, "GameManager", "get_RespawningHero", "bool()", true),
            new(Death, "GameManager", "get_IsInSceneTransition", "bool()", true),
            new(Death, "HeroController", "CanInput", "bool()", true),
            new(Death, "PlayerData", "SetBenchRespawn", "void(string,string,int,bool)", true, "DeathHooks.PostfixSetBenchRespawnFull"),
            new("Simple bench checkpoint fallback", "PlayerData", "SetBenchRespawn", "void(string,string,bool)", true, "DeathHooks.PostfixSetBenchRespawnSimple"),

            new(Scene, "GameManager", "BeginSceneTransition", "void(GameManager+SceneLoadInfo)", true, "SceneTransitionHooks.PostfixBeginSceneTransition"),
            new(Scene, "GameManager", "ReturnToMainMenu", "System.Collections.IEnumerator(bool,System.Action`1<bool>,bool,bool)", true, "SceneTransitionHooks.PrefixReturnToMainMenu"),

            new(World, "HealthManager", "Hit", "IHitResponder+HitResponse(HitInstance)", true, "WorldSyncHooks.PrefixHit", "WorldSyncHooks.PostfixHit"),
            new(World, "HealthManager", "Die", "void(System.Nullable`1<float>,AttackTypes,NailElements,UnityEngine.GameObject,bool,float,bool,bool)", true, "WorldSyncHooks.PostfixDie"),
            new(World, "Breakable", "Break", "void(float,float,float)", true, "WorldSyncHooks.PostfixBreakableBreak"),
            new(World, "Gate", "Open", "void()", true, "WorldSyncHooks.PostfixGateOpen"),
            new(World, "PersistentItem`1<bool>", "SaveState", "void()", true, "WorldSyncHooks.PostfixPersistentBoolSave"),
            new(World, "PersistentItem`1<int>", "SaveState", "void()", true, "WorldSyncHooks.PostfixPersistentIntSave"),

            new(Quest, "NPCControlBase", "StartDialogue", "void()", true, "QuestHooks.PrefixStartDialogue"),
            new(Quest, "NPCControlBase", "EndDialogue", "void()", true, "QuestHooks.PostfixEndDialogue"),
            new(Quest, "DialogueBox", "OnLeavingScene", "void()", true, "QuestHooks.PostfixDialogueLeavingScene"),
            new("Dialogue end fallback", "DialogueBox", "EndConversation", "void(bool,System.Action)", false, "QuestHooks.PostfixEndConversation"),

            new(ActionCues, "HeroController", "DoAttack", "void()", true, "HeroVitalsHooks.PostfixDoAttack"),
            new(ActionCues, "HeroController", "DownAttack", "void(bool&)", true, "HeroVitalsHooks.PostfixDownAttack"),
            new(ActionCues, "HeroController", "HeroDash", "void(bool)", true, "HeroVitalsHooks.PostfixHeroDash")
        };

        internal static readonly (string Feature, string Type, string Name, string FieldType, bool Static, bool Persistent)[] Fields =
        {
            (Wallet, "CurrencyManager", "updateQueued", "bool", true, false),
            (Progression, "ShopItem", "playerDataBoolName", "string", false, false),
            (Progression, "PlayerDataIntOperation", "variableName", "string", false, false),
            (Progression, "PlayerData", "silkMax", "int", false, true),
            (Progression, "PlayerData", "silkSpoolParts", "int", false, true),
            (Progression, "PlayerData", "heartPieces", "int", false, true),
            (Progression, "PlayerData", "maxHealthBase", "int", false, true)
        };

        internal static bool Required(string feature) =>
            feature is Wallet or Progression or Vitals or Death or Scene or World or Quest;

        internal static string TypeName(string name) => name switch
        {
            "System.Void" => "void",
            "System.Int32" => "int",
            "System.Single" => "float",
            "System.Boolean" => "bool",
            "System.String" => "string",
            _ => name
        };

        internal static string DeclaringDefinition(string typeName)
        {
            int genericArguments = typeName.IndexOf('<');
            return genericArguments < 0 ? typeName : typeName.Substring(0, genericArguments);
        }
    }

    internal sealed class GameMethodBinding
    {
        internal readonly string Feature;
        internal readonly string Type;
        internal readonly string Name;
        internal readonly string Signature;
        internal readonly bool Instance;
        internal readonly string[] Patches;

        internal GameMethodBinding(string feature, string type, string name, string signature, bool instance,
            params string[] patches)
        {
            Feature = feature;
            Type = type;
            Name = name;
            Signature = signature;
            Instance = instance;
            Patches = patches;
        }

        internal string Target => $"{Type}.{Name} {Signature}";
    }
}
