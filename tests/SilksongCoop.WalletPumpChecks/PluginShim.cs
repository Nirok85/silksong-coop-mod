using System.Linq;
using System;
using System.Collections;
using System.Collections.Generic;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using SilksongCoop.Core.State;
using SilksongCoop.Mod.Services;

internal sealed class TestSession : ISessionService
{
    public CoopSessionState SessionState { get; } = new();
    public void StartHost(int port) => throw new NotSupportedException();
    public void StartHostSteam() => throw new NotSupportedException();
    public void Connect(string address) => throw new NotSupportedException();
    public void ConnectSteam(string lobbyId) => throw new NotSupportedException();
    public void Disconnect(DisconnectReason reason) => SessionState.SetDisconnected();
    public void PrepareNewSession() => throw new NotSupportedException();
}

public class TestTransport : INetworkTransport
{
    public readonly record struct Attempt(NetworkPeerId Target, PacketType Type, byte[] Data, float Time, bool Accepted,
        DeliveryMethod Delivery, byte Channel);
    public List<Attempt> Attempts { get; } = new();
    public Func<NetworkPeerId, PacketType, bool> Accept { get; set; } = (_, _) => true;
    public event Action<NetworkPeerId> OnPeerConnected { add { } remove { } }
    public event Action<NetworkPeerId, DisconnectReason> OnPeerDisconnected { add { } remove { } }
    public event Action<NetworkPeerId, byte[], int, int> OnDataReceived { add { } remove { } }
    public bool IsHost { get; init; }
    public bool IsConnected => true;
    public NetworkPeerId LocalPeerId => new(1);
    public IReadOnlyList<NetworkPeerId> ConnectedPeers { get; set; } = Array.Empty<NetworkPeerId>();
    public int RoundTripTimeMs => 0;
    public int PacketLossPercent => 0;
    public int ReliableBacklogCount => 0;
    public void StartHost(int port = 7777) => throw new NotSupportedException();
    public void Connect(string addressOrCode) => throw new NotSupportedException();
    public void Disconnect() { }
    public void PollEvents() { }
    public void Dispose() { }

    public bool Send(NetworkPeerId target, byte[] data, int offset, int length, DeliveryMethod method, byte channel)
    {
        byte[] bytes = data.AsSpan(offset, length).ToArray();
        var header = PacketHeader.ReadFrom(bytes);
        bool accepted = Accept(target, header.PacketId);
        Attempts.Add(new Attempt(target, header.PacketId, bytes, UnityEngine.Time.unscaledTime, accepted, method, channel));
        return accepted;
    }
}

namespace UnityEngine
{
    public static class Time
    {
        public static float unscaledTime;
        public static float realtimeSinceStartup => unscaledTime;
    }

    public static class PlayerPrefs
    {
        private static readonly Dictionary<string, string> Store = new(StringComparer.Ordinal);
        public static string GetString(string key, string defaultValue = "") =>
            Store.TryGetValue(key, out string? value) ? value : defaultValue;
        public static void SetString(string key, string value) => Store[key] = value;
        public static bool HasKey(string key) => Store.ContainsKey(key);
        public static void DeleteKey(string key) => Store.Remove(key);
        public static void Save() { }
        public static void Reset() => Store.Clear();
    }

    public struct Vector3
    {
        public readonly float x => 0;
        public readonly float y => 0;
        public static Vector3 zero => default;
    }

    public sealed class Transform
    {
        public Vector3 position => Vector3.zero;
    }

    public sealed class WaitForSecondsRealtime(float seconds)
    {
        public float Seconds { get; } = seconds;
    }

    public enum KeyCode
    {
        None = 0,
        Backspace = 8,
        Tab = 9,
        Return = 13,
        Escape = 27,
        Space = 32,
        Quote = 39,
        Comma = 44,
        Minus = 45,
        Period = 46,
        Slash = 47,
        Alpha0 = 48,
        Alpha9 = 57,
        Semicolon = 59,
        Equals = 61,
        LeftBracket = 91,
        Backslash = 92,
        RightBracket = 93,
        BackQuote = 96,
        A = 97,
        Z = 122,
        Delete = 127,
        Keypad0 = 256,
        Keypad9 = 265,
        KeypadEnter = 271,
        UpArrow = 273,
        DownArrow = 274,
        RightArrow = 275,
        LeftArrow = 276,
        F1 = 282,
        F2 = 283,
        F3 = 284,
        F4 = 285,
        F5 = 286,
        F6 = 287,
        F7 = 288,
        F8 = 289,
        F9 = 290,
        F10 = 291,
        F11 = 292,
        F12 = 293,
        RightShift = 303,
        LeftShift = 304,
        RightControl = 305,
        LeftControl = 306,
        RightAlt = 307,
        LeftAlt = 308
    }

    public static class Input
    {
        public static bool GetKeyDown(KeyCode _) => false;
    }

    public static class Debug
    {
        public static void Log(object _) { }
    }
}

namespace UnityEngine.SceneManagement
{
    public readonly record struct Scene(bool isLoaded, string name);

    public static class SceneManager
    {
        public static Scene ActiveScene { get; set; } = new(false, string.Empty);
        public static Scene GetActiveScene() => ActiveScene;
    }
}

public sealed class PlayerData
{
    public static PlayerData? instance;
    public int health = 5;
    public int maxHealthBase = 5;
    public int silk = 9;
    public int silkMax = 9;
    public int heartPieces;
    public int silkSpoolParts;
    public int nailUpgrades;
    public int geo = 40;
    public int ShellShards = 9;
    public bool QuestSampleComplete;
    public bool UnrelatedSaveFlag;
    public int QuestSampleStage;
    public string CurrentCrestID = string.Empty;
    private readonly HashSet<string> _bools = new(StringComparer.Ordinal);
    public bool GetBool(string name) => _bools.Contains(name);
    public void SetBool(string name, bool value)
    {
        if (value) _bools.Add(name);
        else _bools.Remove(name);
    }
    public string? BenchRespawnMarker { get; private set; }
    public void SetBenchRespawn(string marker, string scene, int type, bool facingRight) => BenchRespawnMarker = marker;
}

public sealed class HeroController
{
    public static HeroController? instance { get; set; }
    public UnityEngine.Transform transform { get; } = new();
    public void AddToMaxHealth(int amount)
    {
        if (PlayerData.instance != null) PlayerData.instance.maxHealthBase += amount;
    }
    public void AddToMaxSilk(int amount)
    {
        if (PlayerData.instance != null) PlayerData.instance.silkMax += amount;
    }
}

public sealed class ToolItem
{
    public enum PopupFlags { None }
    public string name = string.Empty;
    public void Unlock(object? source, PopupFlags flags) => throw new NotSupportedException();
}

public sealed class ToolCrest
{
    public string name = string.Empty;
    public bool IsUnlocked;
    public void Unlock() => throw new NotSupportedException();
}

public sealed class ToolItemManager
{
    public static ToolItemManager Instance { get; } = new();
    public static IReadOnlyList<ToolItem> GetUnlockedTools() => Array.Empty<ToolItem>();
    public static IReadOnlyList<ToolCrest> GetAllCrests() => Array.Empty<ToolCrest>();
    public static ToolItem? GetToolByName(string name) => null;
    public static ToolCrest? GetCrestByName(string name) => null;
    public static void SetEquippedCrest(string name) => throw new NotSupportedException();
}

public sealed class PersistentItemData<T>
{
    public string SceneName = string.Empty;
    public string ID = string.Empty;
    public T Value = default!;
}

public sealed class SceneData
{
    public static SceneData instance { get; set; } = new();
    public PersistentIntStore PersistentInts { get; } = new();
}

public sealed class PersistentIntStore
{
    private readonly Dictionary<(string, string), PersistentItemData<int>> _items = new();
    public int GetValueOrDefault(string scene, string id) =>
        _items.TryGetValue((scene, id), out var item) ? item.Value : 0;
    public void SetValue(PersistentItemData<int> item) => _items[(item.SceneName, item.ID)] = item;
    public void Mutate(Action<PersistentItemData<int>> visit)
    {
        foreach (var item in _items.Values) visit(item);
    }
}

public sealed class GameManager
{
    public static GameManager? instance;
    public int sceneNameHash => 0;
    public bool IsGameplayScene() => UnityEngine.SceneManagement.SceneManager.GetActiveScene().isLoaded;
}

public sealed class RespawnMarker
{
    public sealed class MarkerObject
    {
        public UnityEngine.SceneManagement.Scene scene { get; init; }
    }
    public static IReadOnlyList<RespawnMarker> Markers { get; set; } = Array.Empty<RespawnMarker>();
    public MarkerObject gameObject { get; init; } = new();
    public string name { get; init; } = string.Empty;
}

namespace SilksongCoop.Mod
{
    public sealed class SilksongCoopPlugin
    {
        public UI.CoopMenuUI? MenuUI { get; set; }
        public static SilksongCoopPlugin? Instance => null;
        public static List<string> Warnings { get; } = new();
        public static void LogWarn(string message) => Warnings.Add(message);
        public static void LogError(string message) => Warnings.Add(message);
        public static void LogInfo(string message) { }
        public CoopSessionState? SessionState { get; init; }
        public INetworkTransport? ActiveTransport { get; init; }
        public bool ActionCuesAvailable => true;
        public SaveSharing SessionSaveSharing { get; init; } = SaveSharing.QuestFlags;
        public ConfigShim? Config => null;
        public void StartCoroutine(IEnumerator routine) => throw new NotSupportedException();
        public void DisconnectFromSession(DisconnectReason reason) => throw new NotSupportedException();
    }

    public sealed class ConfigShim
    {
        public ConfigEntryShim<T> Bind<T>(string section, string key, T defaultValue, string description) => new(defaultValue);
    }

    public sealed class ConfigEntryShim<T>(T value)
    {
        public T Value { get; set; } = value;
    }

    public sealed class QuestFlagSetting
    {
        public bool Value => true;
    }
}

namespace SilksongCoop.Mod.UI
{
    public sealed class CoopMenuUI
    {
        public NetworkDiagnostics Diagnostics { get; } = new();
        public List<string> StatusMessages { get; } = new();
        public void SetStatusMessage(string message) => StatusMessages.Add(message);
    }

}

namespace SilksongCoop.Mod.Networking
{
    public sealed class SteamP2PTransport : TestTransport
    {
        public readonly record struct LobbyId(ulong m_SteamID);
        public LobbyId CurrentLobbyId { get; } = new(1);
        public List<(NetworkPeerId Peer, DisconnectReason Reason)> PeerFailures { get; } = new();
        public IEnumerable<NetworkPeerId> FailedPeers => PeerFailures.Select(failure => failure.Peer);
        public void FailReliablePeer(NetworkPeerId peer, DisconnectReason reason = DisconnectReason.ConnectionFailed) =>
            PeerFailures.Add((peer, reason));
    }
}

namespace SilksongCoop.Mod.State
{
    public sealed class EnemySyncController
    {
        public HashSet<NetworkPeerId> PendingWorldReplays { get; } = new();
        public bool HasPendingWorldReplay(NetworkPeerId peer) => PendingWorldReplays.Contains(peer);
        public float GetWorldReplayProgressAt(NetworkPeerId peer) => WorldReplayProgressAt;
        public float WorldReplayProgressAt { get; set; }
        public void BeginCatchUpForNewPeer(NetworkPeerId peer) => PendingWorldReplays.Add(peer);
        public void RemoveWorldReplay(NetworkPeerId peer) => PendingWorldReplays.Remove(peer);
        public void ResetPeerState(NetworkPeerId peer) => RemoveWorldReplay(peer);
        public void ApplyRemoteHit(EnemySyncPacket packet, NetworkPeerId peer) => throw new NotSupportedException();
        public void ApplyRemoteSnapshot(EnemySnapshotPacket packet, NetworkPeerId peer) => throw new NotSupportedException();
        public List<WorldEventPacket> AppliedWorldEvents { get; } = new();
        public void ApplyRemoteWorldEvent(WorldEventPacket packet) => AppliedWorldEvents.Add(packet);
        public void ApplyRemotePersistentState(PersistentStatePacket packet) => throw new NotSupportedException();
    }
}

namespace SilksongCoop.Mod.Clones
{
    public sealed class RemoteHornetSpawner
    {
        public Func<NetworkPeerId, bool> IsInScene { get; set; } = _ => true;
        public bool IsRemoteInSameScene(NetworkPeerId peer) => IsInScene(peer);
        public void TriggerRemoteAction(NetworkPeerId peer, ActionType action, byte parameter, float x, float y) => throw new NotSupportedException();
        public void SetRemoteScenePresence(NetworkPeerId peer, bool present) => throw new NotSupportedException();
        public void SetRemotePartnerAlive(NetworkPeerId peer, bool alive) => throw new NotSupportedException();
        public void UpdateRemoteTransform(NetworkPeerId peer, float x, float y, float vx, float vy,
            byte facing, ushort flags, int clip, ushort time, uint timestamp, bool sameScene, uint sceneGeneration,
            bool sceneGenerationChanged = false)
            => throw new NotSupportedException();
    }
}

namespace SilksongCoop.Mod.Coordinators
{
    public sealed class ReviveLifecycleCoordinator { }
}

namespace SilksongCoop.Mod.Hooks
{
    public static class InventoryHooks
    {
        public static IReadOnlyList<string> GetValidatedAbilityBools() => new[] { "hasWalljump" };
        public static bool IsAllowedSaveBool(string itemId, ItemCategory category) =>
            SilksongCoop.Core.Progression.SharedSaveBoolPolicy.IsAllowed(itemId, category);
    }
}

namespace SilksongCoop.Mod.Services
{
    internal sealed class DeathTestTransport(INetworkTransport transport) : ITransportService
    {
        public INetworkTransport? ActiveTransport { get; private set; } = transport;
        public LiteNetLibTransport? UdpTransport => null;
        public SilksongCoop.Mod.Networking.SteamP2PTransport? SteamTransport => null;
        public void SetActiveTransport(INetworkTransport value) => ActiveTransport = value;
    }

    internal sealed class DeathTestGameplay : IReviveGameplayActions
    {
        public void ReviveAtPartner(float x, float y) => throw new NotSupportedException();
        public bool TryReviveAtPartner(float x, float y, NetworkPeerId? peer) => throw new NotSupportedException();
        public void TriggerTeamWipe() { }
    }

    internal sealed class InventoryTestGameplay : IInventoryGameplayActions
    {
        public UnlockResult ApplyRemoteItemUnlockWithResult(string itemId, ItemCategory category) => UnlockResult.Applied;
        public bool TryApplyRemoteItemUnlock(string itemId, ItemCategory category) => true;
        public void ApplyRemoteItemUnlock(string itemId, ItemCategory category) { }
    }

    // Only the outbound handoff is scripted. Seed capture, retry and receive assembly are real.
    public sealed class VitalsSyncManager
    {
        public Func<NetworkPeerId, WalletSeedPacket, bool> Delivery { get; set; } = (_, _) => true;
        public List<(NetworkPeerId Peer, WalletSeedPacket Seed, float Time)> Calls { get; } = new();
        public List<NetworkPeerId> Enabled { get; } = new();

        public bool SendWalletSeed(NetworkPeerId peer, WalletSeedPacket seed)
        {
            Calls.Add((peer, seed, UnityEngine.Time.unscaledTime));
            return Delivery(peer, seed);
        }

        public void EnableCurrencyPeer(NetworkPeerId peer) => Enabled.Add(peer);
        public void OnCurrencyPeerDisconnected(NetworkPeerId peer) => Enabled.Remove(peer);
        public void ResetCurrencyJournal() { }
        public bool CanResumeCurrencyPeer(NetworkPeerId peer) => true;
        public void ForgetCurrencyPeer(NetworkPeerId peer) { }
        public bool HasPendingWalletReconcile { get; set; }
        public Action? OnFlushOrRollbackStagedCurrency { get; set; }
        public void FlushOrRollbackStagedCurrency() => OnFlushOrRollbackStagedCurrency?.Invoke();
        public List<Guid> ReceivedReceipts { get; } = new();
        public void ReceiveCurrencyReceipt(NetworkPeerId peer, Guid transactionId) => ReceivedReceipts.Add(transactionId);
        public void DeferCurrencyReceipt(NetworkPeerId peer, Guid transactionId, Action<NetworkPeerId, Guid>? onSendFailed) { }
        public IReadOnlyList<CurrencySyncPacket> GetPendingCurrencyPackets(NetworkPeerId peer) => Array.Empty<CurrencySyncPacket>();
    }
}

namespace BepInEx.Configuration
{
    public sealed class ConfigEntry<T>
    {
        public ConfigEntry(T value) => Value = value;
        public T Value { get; set; }
    }

    public sealed class ConfigFile
    {
        private readonly Dictionary<(string Section, string Key), object> _entries = new();

        public ConfigEntry<T> Bind<T>(string section, string key, T defaultValue, string description)
        {
            if (_entries.TryGetValue((section, key), out var entry)) return (ConfigEntry<T>)entry;
            var bound = new ConfigEntry<T>(defaultValue);
            _entries.Add((section, key), bound);
            return bound;
        }
    }
}
