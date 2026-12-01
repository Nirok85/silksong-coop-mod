using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using SilksongCoop.Core.Events;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.State;
using SilksongCoop.Mod;
using SilksongCoop.Mod.Networking;
using SilksongCoop.Mod.Services;

InvalidTargetsPreserveLiveState();
IncompatibleGameCannotStartSession();
BackupConfirmationGatesHostAndJoin();
DnsFailureAndCancellationPreserveLiveState();
ManualJoinTakesOverReconnectResolution();
FailedBindEndsExactlyOnce();
LobbyAndPeerReadinessAreDifferent();
RoomCodeSurvivesRealUdpReconnect();
DirectHostAcceptsResolvedIpv4();
PublicUdpRequiresSecretAndRejectsUnauthenticated();
IncompatibleGameVersionRejectedBeforeReady();
StaleCallbacksAcrossTransportsPreserveActiveSession();
SolReviveChecks.Run();
Console.WriteLine("SolSessionChecks: session and revive checks passed.");

static void BackupConfirmationGatesHostAndJoin()
{
    using var fixture = new Fixture(_ => throw new InvalidOperationException("Started DNS before backup confirmation"));
    fixture.Plugin.SaveBackupConfirmed = false;
    var requests = new[]
    {
        fixture.Service.HostUdp(7777), fixture.Service.HostSteam(),
        fixture.Service.JoinUdp("localhost"), fixture.Service.JoinSteam("42")
    };
    Require(requests.All(attempt => attempt.Stage == SessionAttemptStage.Failed &&
        attempt.Error?.Contains("backup", StringComparison.Ordinal) == true), "Backup confirmation must gate host and join.");
    Require(fixture.Udp.BoundPort == 0 && fixture.Steam.Opens == 0, "A transport opened before confirmation.");
    fixture.Plugin.SaveBackupConfirmed = true;
    Require(fixture.Service.HostSteam().Stage == SessionAttemptStage.CreatingLobby, "Confirmation must allow the next attempt.");
}

static void IncompatibleGameCannotStartSession()
{
    using var fixture = new Fixture(_ => throw new InvalidOperationException("Started DNS on incompatible game"));
    fixture.Plugin.SessionBindingError = "Incompatible game bindings: Shared wallet";
    var requests = new[]
    {
        fixture.Service.HostUdp(7777), fixture.Service.HostSteam(),
        fixture.Service.JoinUdp("127.0.0.1"), fixture.Service.JoinSteam("42")
    };
    Require(requests.All(attempt => attempt.Stage == SessionAttemptStage.Failed &&
        attempt.Error == fixture.Plugin.SessionBindingError), "Incompatible bindings did not block each command");
    Require(fixture.Udp.BoundPort == 0 && fixture.Steam.Opens == 0 && fixture.Plugin.ReconnectCancellations == 0,
        "Incompatible bindings altered a transport");
}

static void InvalidTargetsPreserveLiveState()
{
    string zeroPortCode = RoomCodeCodec.EncodeWithSecret(IPAddress.Loopback, 0);
    foreach (var status in new[] { SessionStatus.Disconnected, SessionStatus.Hosting, SessionStatus.Connecting, SessionStatus.Connected })
    {
        using var fixture = new Fixture();
        fixture.PlaceIn(status);
        string? previousRoomCode = fixture.State.CurrentRoomCode;
        var hostZeroBare = fixture.Service.HostUdp(0);
        var hostZeroInvite = fixture.Service.HostUdp(0, IPAddress.Loopback, requireRoomCode: true);
        Require(hostZeroBare.Stage == SessionAttemptStage.Failed && hostZeroBare.Address == null &&
            hostZeroInvite.Stage == SessionAttemptStage.Failed && hostZeroInvite.Address == null &&
            fixture.Udp.BoundPort == 0 && fixture.State.CurrentRoomCode == previousRoomCode,
            "HostUdp(0) did not reject before creating an invite");
        Require(fixture.Service.JoinUdp(zeroPortCode).Stage == SessionAttemptStage.Failed,
            "JoinUdp accepted a canonical room code with port 0");
        Require(fixture.Service.JoinUdp("127.0.0.1:65536").Stage == SessionAttemptStage.Failed, "UDP accepted invalid port");
        Require(fixture.Service.JoinSteam("not-a-lobby").Stage == SessionAttemptStage.Failed, "Steam accepted invalid ID");
        Require(fixture.State.Status == status && fixture.Plugin.CleanupCalls == 0 &&
            fixture.Plugin.ReconnectCancellations == 0, $"A rejected command altered {status}");
    }
}

static void DnsFailureAndCancellationPreserveLiveState()
{
    var dns = new TaskCompletionSource<IPEndPoint>();
    int requests = 0;
    using var fixture = new Fixture(target =>
    {
        requests++;
        Require(target.ConnectionAddress == "localhost:7778", "Configured default port was ignored");
        return dns.Task;
    });
    var active = fixture.Service.HostSteam();
    var changes = new List<SessionAttempt>();
    fixture.Service.AttemptChanged += changes.Add;
    var pending = fixture.Service.JoinUdp(" LOCALHOST ");
    var repeated = fixture.Service.JoinUdp("localhost:7778");
    Require(pending.Stage == SessionAttemptStage.ResolvingAddress && repeated.Id == pending.Id && requests == 1,
        "Repeated join started a second resolution");

    fixture.Service.OnSteamLobbyCreated(fixture.Steam, fixture.Steam.SessionGeneration, 42);
    Require(fixture.State.Status == SessionStatus.Hosting && fixture.Service.CurrentAttempt.Id == pending.Id,
        "DNS blocked the pending Steam lobby callback");
    dns.SetException(new SocketException((int)SocketError.HostNotFound));
    fixture.Service.Update();
    Require(changes.Last().Stage == SessionAttemptStage.Failed && changes.Last().Id == pending.Id &&
        fixture.Service.CurrentAttempt.Id == active.Id && fixture.Service.CurrentAttempt.Stage == SessionAttemptStage.Hosting &&
        fixture.Plugin.CleanupCalls == 0 && fixture.State.Status == SessionStatus.Hosting,
        "Failed DNS did not restore the active attempt");

    dns = new TaskCompletionSource<IPEndPoint>();
    pending = fixture.Service.JoinUdp("localhost");
    Require(fixture.Service.CancelAttempt(pending.Id), "Could not cancel pending resolution");
    dns.SetResult(new IPEndPoint(IPAddress.Loopback, 7778));
    fixture.Service.Update();
    Require(fixture.State.Status == SessionStatus.Hosting && fixture.Plugin.CleanupCalls == 0 &&
        changes.Last().Stage == SessionAttemptStage.Cancelled && changes.Last().Id == pending.Id &&
        fixture.Service.CurrentAttempt.Id == active.Id && fixture.Udp.BoundPort == 0,
        "Cancelled DNS result replaced the active session");
}

static void ManualJoinTakesOverReconnectResolution()
{
    var dns = new TaskCompletionSource<IPEndPoint>();
    using var fixture = new Fixture(_ => dns.Task);
    var automatic = fixture.Service.Reconnect("localhost", isSteam: false);
    Require(automatic.Stage == SessionAttemptStage.ResolvingAddress && fixture.Plugin.ReconnectCancellations == 0,
        "Automatic DNS unexpectedly cancelled reconnect");
    var manual = fixture.Service.JoinUdp("localhost");
    Require(manual.Id == automatic.Id && fixture.Plugin.ReconnectCancellations == 1 &&
        fixture.Service.HasManualUdpResolution, "Manual join did not replace the old reconnect");
    dns.SetException(new SocketException((int)SocketError.HostNotFound));
    fixture.Service.Update();
    Require(fixture.Service.CurrentAttempt.Stage == SessionAttemptStage.Failed &&
        fixture.Plugin.ReconnectFailures == 0, "Manual DNS failure restarted the old reconnect");
}

static void FailedBindEndsExactlyOnce()
{
    using var reserved = ReservePort();
    using var fixture = new Fixture();
    var stages = new List<SessionAttemptStage>();
    fixture.Service.AttemptChanged += attempt => stages.Add(attempt.Stage);
    fixture.PlaceIn(SessionStatus.Connected);
    var result = fixture.Service.HostUdp(((IPEndPoint)reserved.LocalEndPoint!).Port);
    Require(result.Stage == SessionAttemptStage.Failed && !string.IsNullOrWhiteSpace(result.Error) &&
        fixture.State.Status == SessionStatus.Disconnected && fixture.Plugin.CleanupCalls == 1 &&
        stages.SequenceEqual(new[] { SessionAttemptStage.Failed }), "Bind failure did not end cleanly");
}

static void LobbyAndPeerReadinessAreDifferent()
{
    using var fixture = new Fixture();
    var result = fixture.Service.HostSteam();
    Require(result.Stage == SessionAttemptStage.CreatingLobby && fixture.Steam.Opens == 1 &&
        fixture.Service.HostSteam().Id == result.Id && fixture.Steam.Opens == 1, "Steam failed to debounce creation");
    Require(fixture.State.Status == SessionStatus.Connecting, "Steam request reported a live lobby");
    Require(fixture.Service.CancelAttempt(result.Id), "Could not cancel lobby creation");
    int previousGeneration = fixture.Steam.SessionGeneration;
    fixture.Service.OnSteamLobbyCreated(fixture.Steam, previousGeneration, 42);
    Require(fixture.Service.CurrentAttempt.Stage == SessionAttemptStage.Cancelled, "Late lobby changed cancelled state");

    result = fixture.Service.HostSteam();
    fixture.Service.OnSteamLobbyCreated(fixture.Steam, previousGeneration, 42);
    Require(fixture.Service.CurrentAttempt.Stage == SessionAttemptStage.CreatingLobby, "Old lobby completed the new request");
    fixture.Service.OnSteamLobbyCreated(fixture.Steam, fixture.Steam.SessionGeneration, 43);
    fixture.Service.OnSteamLobbyCreated(fixture.Steam, fixture.Steam.SessionGeneration, 44);
    Require(fixture.Service.CurrentAttempt.Stage == SessionAttemptStage.Hosting && fixture.State.SteamLobbyId == 43,
        "Lobby creation failed or published twice");
    fixture.State.SetConnected(new NetworkPeerId(1), SessionRole.Host);
    fixture.Service.Update();
    Require(fixture.Service.CurrentAttempt.Stage == SessionAttemptStage.Synchronizing, "Transport connection marked peer ready");
    fixture.Plugin.HandshakeCoordinator.Ready = true;
    fixture.Service.Update();
    Require(fixture.Service.CurrentAttempt.Stage == SessionAttemptStage.PeerReady &&
        fixture.Service.CurrentAttempt.Id == result.Id, "Ready transition lost its request identity");
}

static void RoomCodeSurvivesRealUdpReconnect()
{
    using var host = new Fixture();
    using var guest = new Fixture();
    int port;
    using (var reservation = ReservePort()) port = ((IPEndPoint)reservation.LocalEndPoint!).Port;
    var hosted = host.Service.HostUdp(port, IPAddress.Loopback, requireRoomCode: true);
    Require(hosted.Stage == SessionAttemptStage.Hosting && hosted.Address != null && host.Udp.RequireRoomCode, "Host did not open secret room");
    string roomCode = hosted.Address!;
    guest.Service.JoinUdp(roomCode.ToLowerInvariant().Replace("-", string.Empty)[2..]);
    Require(guest.State.CurrentRoomCode == roomCode, "Room code was not canonicalized");
    PumpUntil(() => guest.Udp.IsConnected && host.Udp.IsConnected, host.Udp, guest.Udp);
    guest.Service.Disconnect();
    PumpUntil(() => !host.Udp.IsConnected, host.Udp, guest.Udp);
    Require(host.Udp.BoundPort == port, "Partner exit closed the host port");
    guest.Service.JoinUdp(roomCode);
    PumpUntil(() => guest.Udp.IsConnected && host.Udp.IsConnected, host.Udp, guest.Udp);
}

static void DirectHostAcceptsResolvedIpv4()
{
    using var host = new Fixture();
    using var guest = new Fixture();
    int port;
    using (var reservation = ReservePort()) port = ((IPEndPoint)reservation.LocalEndPoint!).Port;
    var hosted = host.Service.HostUdp(port);
    Require(hosted.Stage == SessionAttemptStage.Hosting && !host.Udp.RequireRoomCode, "Direct host required a room code");

    guest.Service.JoinUdp($"localhost:{port}");
    PumpUntil(() =>
    {
        guest.Service.Update();
        return guest.Udp.IsConnected && host.Udp.IsConnected;
    }, host.Udp, guest.Udp);
}

static void PublicUdpRequiresSecretAndRejectsUnauthenticated()
{
    using var host = new Fixture();
    int port;
    using (var reservation = ReservePort()) port = ((IPEndPoint)reservation.LocalEndPoint!).Port;

    var rejectedPublic = host.Service.HostUdp(port, IPAddress.Parse("203.0.113.10"), requireRoomCode: false);
    Require(rejectedPublic.Stage == SessionAttemptStage.Failed && host.Udp.BoundPort == 0,
        "Public UDP hosting without a secret room code must be rejected.");

    var rejectedWildcard = host.Service.HostUdp(port, IPAddress.Loopback, bindAddress: IPAddress.Any);
    Require(rejectedWildcard.Stage == SessionAttemptStage.Failed && host.Udp.BoundPort == 0,
        "A private advertised address allowed a secretless wildcard bind.");

    var publicSecret = host.Service.HostUdp(port, IPAddress.Parse("203.0.113.10"), requireRoomCode: true);
    Require(publicSecret.Stage == SessionAttemptStage.Hosting &&
        RoomCodeCodec.TryDecode(publicSecret.Address, out _, out int decodedPort) && decodedPort == port &&
        host.Udp.RequireRoomCode,
        "Public UDP hosting with secret must succeed and enforce RequireRoomCode.");

    host.Service.Disconnect();
    using (var reservation = ReservePort()) port = ((IPEndPoint)reservation.LocalEndPoint!).Port;
    var hosted = host.Service.HostUdp(port, IPAddress.Loopback, requireRoomCode: true);
    Require(hosted.Stage == SessionAttemptStage.Hosting && host.Udp.RequireRoomCode, "Host did not open secret room.");

    // Direct IP without room code must be rejected before Connected/Ready.
    using var unauthGuest = new Fixture();
    unauthGuest.Service.JoinUdp($"127.0.0.1:{port}");
    for (int i = 0; i < 15; i++)
    {
        host.Udp.PollEvents();
        unauthGuest.Udp.PollEvents();
        Thread.Sleep(5);
    }
    Require(!host.Udp.IsConnected && !unauthGuest.Udp.IsConnected &&
        host.State.Status == SessionStatus.Hosting,
        "Unauthenticated direct-IP join must be rejected before Ready when room code is required.");

    // Wrong secret must also be rejected.
    using var wrongSecretGuest = new Fixture();
    wrongSecretGuest.Service.JoinUdp(RoomCodeCodec.EncodeWithSecret(IPAddress.Loopback, port));
    for (int i = 0; i < 15; i++)
    {
        host.Udp.PollEvents();
        wrongSecretGuest.Udp.PollEvents();
        Thread.Sleep(5);
    }
    Require(!host.Udp.IsConnected && !wrongSecretGuest.Udp.IsConnected,
        "Wrong room-code secret must be rejected before Ready.");
}

static void IncompatibleGameVersionRejectedBeforeReady()
{
    using var host = new Fixture(gameVersion: "1.0.30000");
    using var wrongGameGuest = new Fixture(gameVersion: "1.0.29999");
    int port;
    using (var reservation = ReservePort()) port = ((IPEndPoint)reservation.LocalEndPoint!).Port;
    var hosted = host.Service.HostUdp(port, IPAddress.Loopback, requireRoomCode: true);
    wrongGameGuest.Service.JoinUdp(hosted.Address!);
    for (int i = 0; i < 15; i++)
    {
        host.Udp.PollEvents();
        wrongGameGuest.Udp.PollEvents();
        Thread.Sleep(5);
    }
    Require(!host.Udp.IsConnected && !wrongGameGuest.Udp.IsConnected &&
        host.State.Status == SessionStatus.Hosting,
        "Incompatible game version must be rejected before Connected/Ready.");
}

static void StaleCallbacksAcrossTransportsPreserveActiveSession()
{
    var dns = new TaskCompletionSource<IPEndPoint>();
    using var fixture = new Fixture(_ => dns.Task);

    // Active Steam session must survive a failed UDP DNS resolution and stay responsive.
    var steamAttempt = fixture.Service.HostSteam();
    fixture.Service.OnSteamLobbyCreated(fixture.Steam, fixture.Steam.SessionGeneration, 777);
    fixture.State.SetConnected(new NetworkPeerId(99), SessionRole.Host);
    Require(fixture.State.Status == SessionStatus.Connected, "Steam did not reach connected state.");

    var udpProbe = fixture.Service.JoinUdp("stale.invalid");
    Require(udpProbe.Stage == SessionAttemptStage.ResolvingAddress, "UDP probe did not enter resolution.");
    dns.SetException(new SocketException((int)SocketError.HostNotFound));
    fixture.Service.Update();
    Require(fixture.Service.CurrentAttempt.Id == steamAttempt.Id &&
        fixture.Service.CurrentAttempt.Stage == SessionAttemptStage.Synchronizing &&
        fixture.State.Status == SessionStatus.Connected && fixture.Plugin.CleanupCalls == 0,
        "Failed UDP resolution disturbed active Steam session.");

    // Active Steam session's transport must still be able to end cleanly after a failed UDP probe.
    fixture.State.SetDisconnected(DisconnectReason.Timeout);
    fixture.Service.OnTransportEnded(fixture.Steam, DisconnectReason.Timeout, stillHosting: false);
    Require(fixture.Service.CurrentAttempt.Id == steamAttempt.Id &&
        fixture.Service.CurrentAttempt.Stage == SessionAttemptStage.Failed &&
        fixture.Service.CurrentAttempt.Error == nameof(DisconnectReason.Timeout),
        "Steam transport end was not tracked.");

    // Switch to UDP, then verify stale Steam callbacks cannot end or hijack the UDP session.
    int port;
    using (var reservation = ReservePort()) port = ((IPEndPoint)reservation.LocalEndPoint!).Port;
    int staleGen = fixture.Steam.SessionGeneration;
    var udpHosted = fixture.Service.HostUdp(port, IPAddress.Loopback, requireRoomCode: true);
    Require(udpHosted.Stage == SessionAttemptStage.Hosting, "UDP host did not start.");
    fixture.Service.OnSteamLobbyCreated(fixture.Steam, staleGen, 888);
    fixture.Service.OnTransportEnded(fixture.Steam, DisconnectReason.ConnectionFailed, stillHosting: false);
    Require(fixture.State.Status == SessionStatus.Hosting &&
        fixture.Service.CurrentAttempt.Id == udpHosted.Id &&
        fixture.Service.CurrentAttempt.Stage == SessionAttemptStage.Hosting,
        "Stale Steam callbacks closed or altered the active UDP session.");
}

static Socket ReservePort()
{
    var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    if (OperatingSystem.IsWindows()) socket.ExclusiveAddressUse = true;
    socket.Bind(new IPEndPoint(IPAddress.Any, 0));
    return socket;
}

static void PumpUntil(Func<bool> done, LiteNetLibTransport first, LiteNetLibTransport second)
{
    var clock = Stopwatch.StartNew();
    while (!done())
    {
        first.PollEvents();
        second.PollEvents();
        Require(clock.Elapsed < TimeSpan.FromSeconds(3), "UDP operation timed out");
        Thread.Sleep(1);
    }
}

static void Require(bool condition, string error)
{
    if (!condition) throw new InvalidOperationException(error);
}

sealed class Fixture : IDisposable
{
    public LiteNetLibTransport Udp { get; }
    public SteamP2PTransport Steam { get; } = new();
    public SilksongCoopPlugin Plugin { get; } = new();
    public CoopSessionState State { get; } = new();
    public SessionService Service { get; }

    public Fixture(Func<UdpJoinTarget, Task<IPEndPoint>>? resolve = null, string? gameVersion = null)
    {
        Udp = new LiteNetLibTransport(1, "Player", gameVersion);
        var transports = new TransportService(Udp, Steam);
        Service = new SessionService(new EventBus(), transports, Plugin, State, resolve ?? (target => target.ResolveAsync()));
        Udp.OnPeerConnected += peer => State.SetConnected(peer, Udp.IsHost ? SessionRole.Host : SessionRole.Client);
    }

    public void PlaceIn(SessionStatus status)
    {
        switch (status)
        {
            case SessionStatus.Hosting: State.SetHosting(Udp.LocalPeerId, "room"); break;
            case SessionStatus.Connecting: State.SetConnecting(Udp.LocalPeerId, "room"); break;
            case SessionStatus.Connected: State.SetConnected(new NetworkPeerId(2)); break;
        }
    }

    public void Dispose()
    {
        Udp.Dispose();
        Steam.Dispose();
    }
}
