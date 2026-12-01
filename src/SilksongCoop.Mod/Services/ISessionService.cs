using System;
using System.Net;
using SilksongCoop.Core.Events;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.State;

namespace SilksongCoop.Mod.Services
{
    /// <summary>
    /// Manages session lifecycle and state.
    /// </summary>
    public interface ISessionService
    {
        CoopSessionState SessionState { get; }
        void StartHost(int port);
        void StartHostSteam();
        void Connect(string address);
        void ConnectSteam(string lobbyId);
        void Disconnect(DisconnectReason reason = DisconnectReason.GracefulDisconnect);
        void PrepareNewSession();
    }

    /// <summary>Game-thread commands and progress for the session menu.</summary>
    public interface ISessionLifecycle : ISessionService
    {
        SessionAttempt CurrentAttempt { get; }
        event Action<SessionAttempt>? AttemptChanged;
        bool TryParseUdpTarget(string? input, out UdpJoinTarget? target, out string? error);
        bool TryParseSteamTarget(string? input, out ulong lobbyId);
        SessionAttempt HostUdp(int port, IPAddress? advertisedAddress = null, bool requireRoomCode = false,
            IPAddress? bindAddress = null);
        SessionAttempt HostSteam();
        SessionAttempt JoinUdp(string input);
        SessionAttempt JoinSteam(string input);
        bool CancelAttempt(long attemptId);
    }

    public enum SessionAttemptStage
    {
        Idle,
        ResolvingAddress,
        CreatingLobby,
        Hosting,
        Connecting,
        Synchronizing,
        PeerReady,
        Failed,
        Cancelled
    }

    public readonly struct SessionAttempt
    {
        public long Id { get; }
        public SessionAttemptStage Stage { get; }
        public string? Address { get; }
        public string? Error { get; }

        public SessionAttempt(long id, SessionAttemptStage stage, string? address = null, string? error = null)
        {
            Id = id;
            Stage = stage;
            Address = address;
            Error = error;
        }
    }

    public class SessionStartedEvent : GameEvent
    {
        public bool IsHost { get; set; }
        public string TransportType { get; set; } = string.Empty;
    }

    public class SessionEndedEvent : GameEvent
    {
        public DisconnectReason Reason { get; set; }
    }

    public class PeerConnectedEvent : GameEvent
    {
        public NetworkPeerId PeerId { get; set; }
    }

    public class PeerDisconnectedEvent : GameEvent
    {
        public NetworkPeerId PeerId { get; set; }
        public DisconnectReason Reason { get; set; }
    }
}
