using System;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using SilksongCoop.Core.Events;
using SilksongCoop.Core.Localization;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.State;
using SilksongCoop.Mod.Networking;

namespace SilksongCoop.Mod.Services
{
    public sealed class SessionService : ISessionLifecycle
    {
        private readonly IEventBus _eventBus;
        private readonly ITransportService _transports;
        private readonly SilksongCoopPlugin _plugin;
        private readonly Func<UdpJoinTarget, Task<IPEndPoint>> _resolveUdp;
        private (long Id, UdpJoinTarget Target, Task<IPEndPoint> Resolution, bool Reconnecting)? _pendingUdp;
        private INetworkTransport? _attemptTransport;
        private int _steamLobbyGeneration;
        private long _nextId;

        public CoopSessionState SessionState { get; }
        internal SessionAttempt ActiveAttempt { get; private set; }
        internal bool HasManualUdpResolution => _pendingUdp is { Reconnecting: false };
        public SessionAttempt CurrentAttempt => _pendingUdp is { } pending
            ? new SessionAttempt(pending.Id, SessionAttemptStage.ResolvingAddress, pending.Target.ConnectionAddress)
            : ActiveAttempt;
        public event Action<SessionAttempt>? AttemptChanged;

        public SessionService(IEventBus eventBus, ITransportService transportService, SilksongCoopPlugin plugin, CoopSessionState sessionState)
            : this(eventBus, transportService, plugin, sessionState, target => target.ResolveAsync())
        {
        }

        internal SessionService(IEventBus eventBus, ITransportService transportService, SilksongCoopPlugin plugin,
            CoopSessionState sessionState, Func<UdpJoinTarget, Task<IPEndPoint>> resolveUdp)
        {
            _eventBus = eventBus;
            _transports = transportService;
            _plugin = plugin ?? throw new ArgumentNullException(nameof(plugin));
            SessionState = sessionState ?? throw new ArgumentNullException(nameof(sessionState));
            _resolveUdp = resolveUdp;
        }

        public void StartHost(int port) => HostUdp(port);
        public void StartHostSteam() => HostSteam();
        public void Connect(string address) => JoinUdp(address);
        public void ConnectSteam(string lobbyId) => JoinSteam(lobbyId);

        public bool TryParseUdpTarget(string? input, out UdpJoinTarget? target, out string? error) =>
            UdpJoinTarget.TryParse(input, Math.Clamp(_plugin.DefaultUdpPortConfig?.Value ?? 7777, 1024, 65535),
                out target, out error);

        public bool TryParseSteamTarget(string? input, out ulong lobbyId) =>
            SteamP2PTransport.TryParseLobbyId(input, out lobbyId);

        public SessionAttempt HostUdp(int port, IPAddress? advertisedAddress = null, bool requireRoomCode = false,
            IPAddress? bindAddress = null)
        {
            var udp = _transports.UdpTransport;
            if (udp == null) return Reject("UDP transport not available.");
            if (port < 1 || port > 65535) return Reject("Invalid UDP port.");
            if (advertisedAddress != null &&
                (advertisedAddress.AddressFamily != AddressFamily.InterNetwork || advertisedAddress.Equals(IPAddress.Any)))
                return Reject("A concrete advertised IPv4 address is required.");
            if (requireRoomCode && advertisedAddress == null) return Reject("An advertised IPv4 address is required.");
            bindAddress ??= advertisedAddress == null ? IPAddress.Loopback :
                IsPrivateOrLoopbackIpv4(advertisedAddress) ? advertisedAddress : IPAddress.Any;
            if (bindAddress.AddressFamily != AddressFamily.InterNetwork) return Reject("An IPv4 bind address is required.");
            if (!requireRoomCode && (!IsPrivateOrLoopbackIpv4(bindAddress) ||
                (advertisedAddress != null && !IsPrivateOrLoopbackIpv4(advertisedAddress))))
                return Reject("Public or wildcard UDP hosting requires a room code with a secret.");

            string? code = requireRoomCode && advertisedAddress != null
                ? RoomCodeCodec.EncodeWithSecret(advertisedAddress, port)
                : null;
            string displayAddress = code ?? $"{advertisedAddress ?? bindAddress}:{port}";
            return Start(udp, displayAddress, SessionAttemptStage.Hosting, () =>
            {
                udp.SetLocalPeerId(1, "Host");
                udp.SetRoomCode(code);
                udp.RequireRoomCode = requireRoomCode;
                udp.StartHost(port, bindAddress);
                SessionState.SetHosting(udp.LocalPeerId, displayAddress);
            });
        }

        private static bool IsPrivateOrLoopbackIpv4(IPAddress address)
        {
            byte[] bytes = address.GetAddressBytes();
            if (bytes.Length != 4) return false;
            return bytes[0] == 127 || // Loopback 127.0.0.0/8
                   bytes[0] == 10 || // RFC1918 10.0.0.0/8
                   (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) || // RFC1918 172.16.0.0/12
                   (bytes[0] == 192 && bytes[1] == 168) || // RFC1918 192.168.0.0/16
                   (bytes[0] == 169 && bytes[1] == 254) || // Link-local 169.254.0.0/16
                   (bytes[0] == 100 && bytes[1] >= 64 && bytes[1] <= 127); // CGNAT 100.64.0.0/10
        }

        public SessionAttempt HostSteam()
        {
            var steam = _transports.SteamTransport;
            if (steam == null || !SteamP2PTransport.IsSteamAvailable) return Reject("Steam is offline.");
            if (ActiveAttempt.Stage == SessionAttemptStage.CreatingLobby && !_pendingUdp.HasValue) return ActiveAttempt;

            return Start(steam, null, SessionAttemptStage.CreatingLobby, () =>
            {
                // Mark the request live so a transport failure has an active session to end.
                SessionState.SetConnecting(steam.LocalPeerId, string.Empty);
                steam.StartHost();
                _steamLobbyGeneration = steam.SessionGeneration;
            });
        }

        public SessionAttempt JoinUdp(string input) => JoinUdp(input, reconnecting: false);

        public SessionAttempt JoinSteam(string input) => JoinSteam(input, reconnecting: false);

        public bool CancelAttempt(long attemptId)
        {
            var attempt = CurrentAttempt;
            if (attemptId != attempt.Id) return false;
            if (attempt.Stage == SessionAttemptStage.ResolvingAddress)
            {
                _plugin.CancelReconnect();
                AbandonResolution();
                FinishResolution(new SessionAttempt(attempt.Id, SessionAttemptStage.Cancelled, attempt.Address));
                return true;
            }
            if (ActiveAttempt.Stage != SessionAttemptStage.CreatingLobby &&
                ActiveAttempt.Stage != SessionAttemptStage.Connecting &&
                ActiveAttempt.Stage != SessionAttemptStage.Synchronizing) return false;
            Disconnect();
            return true;
        }

        internal SessionAttempt Reconnect(string input, bool isSteam) =>
            isSteam ? JoinSteam(input, reconnecting: true) : JoinUdp(input, reconnecting: true);

        private SessionAttempt JoinSteam(string input, bool reconnecting)
        {
            if (!TryParseSteamTarget(input, out ulong lobbyId)) return Reject("Invalid Steam lobby ID.");
            var steam = _transports.SteamTransport;
            if (steam == null || !SteamP2PTransport.IsSteamAvailable) return Reject("Steam is offline.");
            string address = lobbyId.ToString(CultureInfo.InvariantCulture);
            if (!_pendingUdp.HasValue && IsJoining(steam, address)) return ActiveAttempt;

            return Start(steam, address, SessionAttemptStage.Connecting, () =>
            {
                SessionState.SetConnecting(steam.LocalPeerId, address);
                SessionState.SteamLobbyId = lobbyId;
                steam.ConnectLobby(lobbyId);
            }, reconnecting);
        }

        private SessionAttempt JoinUdp(string input, bool reconnecting)
        {
            var udp = _transports.UdpTransport;
            if (udp == null) return Reject("UDP transport not available.");
            if (!_plugin.SaveBackupConfirmed) return Reject(Loc.T("Check your save backup in the co-op menu before connecting."));
            if (_plugin.SessionBindingError is string bindingError) return Reject(bindingError);
            if (!TryParseUdpTarget(input, out var parsed, out var error)) return Reject(error!);
            var target = parsed!;
            if (!reconnecting) _plugin.CancelReconnect();
            if (_pendingUdp is { } existing && existing.Target.ConnectionAddress == target.ConnectionAddress)
            {
                _pendingUdp = (existing.Id, target, existing.Resolution, reconnecting);
                return CurrentAttempt;
            }
            if (!_pendingUdp.HasValue && IsJoining(udp, target.ConnectionAddress)) return ActiveAttempt;

            AbandonResolution();
            long id = ++_nextId;
            Task<IPEndPoint> resolution;
            try { resolution = _resolveUdp(target); }
            catch (Exception ex) { resolution = Task.FromException<IPEndPoint>(ex); }
            _pendingUdp = (id, target, resolution, reconnecting);
            var attempt = CurrentAttempt;
            AttemptChanged?.Invoke(attempt);
            return AdvanceResolution() ?? attempt;
        }

        private bool IsJoining(INetworkTransport transport, string address) =>
            ReferenceEquals(_attemptTransport, transport) && ActiveAttempt.Address == address &&
            ActiveAttempt.Stage is SessionAttemptStage.Connecting or SessionAttemptStage.Synchronizing;

        internal void Update()
        {
            AdvanceResolution();
            var active = _transports.ActiveTransport;
            if (active == null) return;
            var stage = ActiveAttempt.Stage;
            if (ReferenceEquals(_attemptTransport, active))
            {
                if (stage == SessionAttemptStage.Connecting || stage == SessionAttemptStage.Hosting)
                {
                    if (SessionState.IsConnected) SetStage(SessionAttemptStage.Synchronizing);
                }
                if (ActiveAttempt.Stage == SessionAttemptStage.Synchronizing &&
                    SessionState.RemotePeerId is NetworkPeerId peer &&
                    _plugin.HandshakeCoordinator?.IsPeerReady(peer) == true)
                {
                    SetStage(SessionAttemptStage.PeerReady);
                }
            }
        }

        private SessionAttempt? AdvanceResolution()
        {
            if (_pendingUdp is not { } pending || !pending.Resolution.IsCompleted) return null;
            _pendingUdp = null;

            IPEndPoint endpoint;
            try { endpoint = pending.Resolution.GetAwaiter().GetResult(); }
            catch (Exception ex)
            {
                var failed = new SessionAttempt(pending.Id, SessionAttemptStage.Failed,
                    pending.Target.ConnectionAddress, $"Failed to resolve UDP hostname: {ex.Message}");
                FinishResolution(failed);
                if (pending.Reconnecting) _plugin.OnReconnectAttemptFailed();
                return failed;
            }

            var udp = _transports.UdpTransport!;
            var result = Start(udp, pending.Target.ConnectionAddress, SessionAttemptStage.Connecting, () =>
            {
                udp.SetLocalPeerId(2, "Client");
                SessionState.SetConnecting(udp.LocalPeerId, pending.Target.ConnectionAddress);
                udp.Connect(endpoint, pending.Target.RoomCode);
            }, pending.Reconnecting, pending.Id);
            if (result.Id == 0)
            {
                result = new SessionAttempt(pending.Id, result.Stage, pending.Target.ConnectionAddress, result.Error);
                FinishResolution(result);
            }
            if (pending.Reconnecting && result.Stage == SessionAttemptStage.Failed)
                _plugin.OnReconnectAttemptFailed();
            return result;
        }

        private void FinishResolution(SessionAttempt result)
        {
            if (SessionState.Status == SessionStatus.Disconnected)
                ActiveAttempt = result;
            AttemptChanged?.Invoke(result);
        }

        private SessionAttempt Start(INetworkTransport transport, string? address, SessionAttemptStage stage,
            Action open, bool reconnecting = false, long id = 0)
        {
            if (!_plugin.SaveBackupConfirmed) return Reject(Loc.T("Check your save backup in the co-op menu before connecting."));
            if (_plugin.SessionBindingError is string bindingError) return Reject(bindingError);
            AbandonResolution();
            if (!reconnecting && id == 0) _plugin.CancelReconnect();
            _attemptTransport = null;
            CloseCurrent(DisconnectReason.GracefulDisconnect, respawnSpectator: false);
            _plugin.BeginSaveSharing();
            SelectTransport(transport);
            _attemptTransport = transport;
            if (id == 0) id = ++_nextId;
            try { open(); }
            catch (Exception ex)
            {
                CloseCurrent(DisconnectReason.ConnectionFailed, respawnSpectator: false);
                return SetAttempt(new SessionAttempt(id, SessionAttemptStage.Failed, address, ex.Message));
            }
            var attempt = SetAttempt(new SessionAttempt(id, stage, address));
            if (stage == SessionAttemptStage.Hosting)
                _eventBus.Publish(new SessionStartedEvent { IsHost = true, TransportType = "UDP" });
            return attempt;
        }

        internal void OnSteamLobbyCreated(SteamP2PTransport transport, int generation, ulong lobbyId)
        {
            if (!ReferenceEquals(transport, _transports.ActiveTransport) ||
                !ReferenceEquals(transport, _attemptTransport) || generation != _steamLobbyGeneration ||
                ActiveAttempt.Stage != SessionAttemptStage.CreatingLobby)
                return;

            string address = lobbyId.ToString(CultureInfo.InvariantCulture);
            SessionState.SetHosting(transport.LocalPeerId, address);
            SessionState.SteamLobbyId = lobbyId;
            SetAttempt(new SessionAttempt(ActiveAttempt.Id, SessionAttemptStage.Hosting, address));
            _eventBus.Publish(new SessionStartedEvent { IsHost = true, TransportType = "Steam" });
        }

        internal void OnTransportEnded(INetworkTransport transport, DisconnectReason reason, bool stillHosting)
        {
            if (!ReferenceEquals(transport, _attemptTransport) ||
                ActiveAttempt.Stage == SessionAttemptStage.Failed ||
                ActiveAttempt.Stage == SessionAttemptStage.Cancelled) return;

            SetStage(stillHosting ? SessionAttemptStage.Hosting :
                reason == DisconnectReason.GracefulDisconnect ? SessionAttemptStage.Cancelled : SessionAttemptStage.Failed,
                stillHosting || reason == DisconnectReason.GracefulDisconnect ? null : DisconnectMessage(reason));
        }

        public void Disconnect(DisconnectReason reason = DisconnectReason.GracefulDisconnect) =>
            Disconnect(reason, respawnSpectator: true);

        internal void Disconnect(DisconnectReason reason, bool respawnSpectator)
        {
            var resolution = _pendingUdp.HasValue ? CurrentAttempt : (SessionAttempt?)null;
            AbandonResolution();
            if (reason is DisconnectReason.GracefulDisconnect or DisconnectReason.SaveSharingMismatch) _plugin.CancelReconnect();
            _attemptTransport = null;
            CloseCurrent(reason, respawnSpectator);
            if (resolution is { } pending)
            {
                FinishResolution(new SessionAttempt(pending.Id,
                    reason == DisconnectReason.GracefulDisconnect ? SessionAttemptStage.Cancelled : SessionAttemptStage.Failed,
                    pending.Address, reason == DisconnectReason.GracefulDisconnect ? null : DisconnectMessage(reason)));
            }
            else if (ActiveAttempt.Stage != SessionAttemptStage.Idle &&
                ActiveAttempt.Stage != SessionAttemptStage.Failed &&
                ActiveAttempt.Stage != SessionAttemptStage.Cancelled)
            {
                SetStage(reason == DisconnectReason.GracefulDisconnect ? SessionAttemptStage.Cancelled : SessionAttemptStage.Failed,
                    reason == DisconnectReason.GracefulDisconnect ? null : DisconnectMessage(reason));
            }
        }

        private static string DisconnectMessage(DisconnectReason reason) =>
            reason == DisconnectReason.SaveSharingMismatch
                ? Loc.T("Save sharing settings differ. Choose the same options on each client.")
                : reason.ToString();

        internal void SwitchTransport(INetworkTransport transport)
        {
            if (ReferenceEquals(transport, _transports.ActiveTransport)) return;
            Disconnect(DisconnectReason.GracefulDisconnect, respawnSpectator: false);
            SelectTransport(transport);
        }

        public void PrepareNewSession() => Disconnect(DisconnectReason.GracefulDisconnect, respawnSpectator: false);

        private void SelectTransport(INetworkTransport transport)
        {
            _transports.SetActiveTransport(transport);
            _plugin.SetTransportReference(transport);
        }

        private void CloseCurrent(DisconnectReason reason, bool respawnSpectator)
        {
            bool wasActive = SessionState.Status != SessionStatus.Disconnected;
            if (wasActive) SessionState.SetDisconnected(reason);
            try
            {
                if (_transports.ActiveTransport is LiteNetLibTransport udp) udp.Disconnect(reason);
                else _transports.ActiveTransport?.Disconnect();
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[SessionService] Transport disconnect failed: {ex.Message}");
            }
            if (wasActive) _plugin.CleanupClosedSession(reason, respawnSpectator);
        }

        private void AbandonResolution()
        {
            if (_pendingUdp.HasValue)
            {
                // DNS cannot be cancelled by this runtime. Observe faults but never apply
                // results from an attempt that has been superseded or cancelled.
                _ = _pendingUdp.Value.Resolution.ContinueWith(t => { _ = t.Exception; },
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
                _pendingUdp = null;
            }
        }

        private SessionAttempt Reject(string error) => new SessionAttempt(0, SessionAttemptStage.Failed, error: error);
        private void SetStage(SessionAttemptStage stage, string? error = null) =>
            SetAttempt(new SessionAttempt(ActiveAttempt.Id, stage, ActiveAttempt.Address, error));

        private SessionAttempt SetAttempt(SessionAttempt attempt)
        {
            ActiveAttempt = attempt;
            AttemptChanged?.Invoke(attempt);
            return attempt;
        }
    }
}
