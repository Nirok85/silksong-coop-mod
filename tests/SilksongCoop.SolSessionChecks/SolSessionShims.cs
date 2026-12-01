using SilksongCoop.Core.Networking;

namespace SilksongCoop.Mod
{
    public sealed class SilksongCoopPlugin
    {
        public sealed class ConfigPort
        {
            public int Value => 7778;
        }

        public sealed class TestHandshake
        {
            public bool Ready { get; set; }
            public bool IsPeerReady(NetworkPeerId peer) => Ready;
        }

        public static SilksongCoopPlugin? Instance { get; set; }
        public SilksongCoop.Core.State.CoopSessionState? SessionState { get; init; }
        public SilksongCoop.Core.State.DeathLifecycleCoordinator? DeathCoordinator { get; init; }
        public Coordinators.ReviveLifecycleCoordinator? ReviveCoordinator { get; init; }
        public TestVitals? VitalsSync => null;
        public sealed class TestVitals
        {
            public void OnLocalHealthGained(int amount, int health) { }
        }
        public void BeginPlayerDeadHook() => ReviveCoordinator?.BeginPlayerDeadHook();
        public void EndPlayerDeadHook() => ReviveCoordinator?.EndPlayerDeadHook();
        public bool TryEnterSpectatorMode() => ReviveCoordinator?.TryEnterSpectatorMode() ?? false;
        public void BroadcastBenchCheckpoint(string scene, string marker, int spawnType, bool facingRight) { }
        public static void LogError(string message) => throw new InvalidOperationException(message);

        public ConfigPort DefaultUdpPortConfig { get; } = new();
        public TestHandshake HandshakeCoordinator { get; } = new();
        public string? SessionBindingError { get; set; }
        public bool SaveBackupConfirmed { get; set; } = true;
        public void BeginSaveSharing() { }
        public INetworkTransport? Transport { get; private set; }
        public int CleanupCalls { get; private set; }
        public int ReconnectCancellations { get; private set; }
        public void CancelReconnect() => ReconnectCancellations++;
        public int ReconnectFailures { get; private set; }
        public void OnReconnectAttemptFailed() => ReconnectFailures++;
        public void SetTransportReference(INetworkTransport transport) => Transport = transport;
        public void CleanupClosedSession(DisconnectReason reason, bool respawnSpectator)
        {
            HandshakeCoordinator.Ready = false;
            CleanupCalls++;
        }
        public static void LogWarn(string message) => Console.Error.WriteLine(message);
    }
}

namespace SilksongCoop.Mod.Networking
{
    public sealed class SteamP2PTransport : INetworkTransport
    {
        event Action<NetworkPeerId> INetworkTransport.OnPeerConnected { add { } remove { } }
        event Action<NetworkPeerId, DisconnectReason> INetworkTransport.OnPeerDisconnected { add { } remove { } }
        event Action<NetworkPeerId, byte[], int, int> INetworkTransport.OnDataReceived { add { } remove { } }
        public static bool IsSteamAvailable => true;
        internal static bool TryParseLobbyId(string? input, out ulong lobbyId) => ulong.TryParse(input, out lobbyId) && lobbyId > 0;
        public int Opens { get; private set; }
        public int SessionGeneration => Opens;
        public bool IsHost { get; private set; }
        public bool IsConnected => false;
        public NetworkPeerId LocalPeerId => new(3);
        public IReadOnlyList<NetworkPeerId> ConnectedPeers => Array.Empty<NetworkPeerId>();
        public int RoundTripTimeMs => 0;
        public int PacketLossPercent => 0;
        public int ReliableBacklogCount => 0;

        public void StartHost(int port = 7777)
        {
            IsHost = true;
            Opens++;
        }

        internal void ConnectLobby(ulong lobbyId) => Opens++;
        public void Connect(string input) => ConnectLobby(ulong.Parse(input));
        public void Disconnect() => IsHost = false;
        public void PollEvents() { }
        public void Dispose() => Disconnect();
        public bool Send(NetworkPeerId peer, byte[] data, int offset, int length, DeliveryMethod method, byte channel) => false;
    }
}
