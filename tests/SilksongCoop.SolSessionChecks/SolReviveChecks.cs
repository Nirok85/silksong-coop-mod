using BepInEx.Configuration;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using SilksongCoop.Core.Revive;
using SilksongCoop.Core.State;
using SilksongCoop.Mod;
using SilksongCoop.Mod.Clones;
using SilksongCoop.Mod.Coordinators;
using SilksongCoop.Mod.Services;
using SilksongCoop.Tests.TestHarness;

internal static class SolReviveChecks
{
    public static void Run()
    {
        SoloFallback(partnerLeaves: true);
        SoloFallback(partnerLeaves: false);
        DisconnectAndReconnect(duringLoad: false);
        DisconnectAndReconnect(duringLoad: true);
        ReconnectWhileSpectating();
        ReconnectDuringSoloBench();
        ReviveSettingsAndCleanup();
        BenchRespawnTimeoutReleasesLatchWithoutMarkingAlive();
    }

    private static void SoloFallback(bool partnerLeaves)
    {
        using var link = new PairedTestTransport();
        using var fallen = new Client(link.Host);
        using var partner = new Client(link.Client);
        fallen.Die();
        link.AdvanceDelivery(25);
        Ensure(!partner.Death.IsPartnerAlive, "Partner missed solo death");

        fallen.Clones.InSameScene = !partnerLeaves;
        fallen.Prober.Safe = false;
        fallen.Tick(15);
        fallen.StepGame();
        link.AdvanceDelivery(25);
        Ensure(fallen.Game.BenchLoads == 1 && partner.Game.BenchLoads == 0, "Solo fallback reloaded the wrong hero");
        Ensure(partner.Hero.Control && !partner.Death.IsPartnerAlive, "Partner lost control or saw recovery during loading");

        fallen.FinishBench();
        link.AdvanceDelivery(25);
        Ensure(partner.Death.IsPartnerAlive && fallen.Hero.Control, "Bench completion did not restore both views");
        Ensure(fallen.Received.Count == 0 && partner.Received.Count(type => type == DeathEventType.SoloBenchRespawn) == 1,
            "Solo completion was announced more than once");
    }

    private static void DisconnectAndReconnect(bool duringLoad)
    {
        using var link = new PairedTestTransport();
        using var first = new Client(link.Host);
        using var second = new Client(link.Client);
        Wipe(link, first, second);

        if (duringLoad)
        {
            first.StepGame();
            second.StepGame();
            Ensure(first.Game.IsInSceneTransition && second.Game.IsInSceneTransition, "Bench loads did not start");
        }

        link.Reconnect();
        if (duringLoad)
        {
            first.FinishBench();
            second.FinishBench();
        }
        else
        {
            first.StepGame();
            second.StepGame();
        }
        link.AdvanceDelivery(25);
        Ensure(first.Received.Count == 0 && second.Received.Count == 0, "Old recovery changed the new connection");
        Ensure(first.Death.CurrentEpoch == 1 && second.Death.CurrentEpoch == 1 &&
            first.Hero.CanInput() && second.Hero.CanInput(), "Cleanup left hero dead or controls locked");

        Wipe(link, first, second);
        first.RepeatCleanup();
        second.RepeatCleanup();
        first.StepGame();
        second.StepGame();
        int expectedLoads = duringLoad ? 2 : 1;
        Ensure(first.Game.BenchLoads == expectedLoads && second.Game.BenchLoads == expectedLoads,
            "New confirmed wipe did not reload exactly once per hero");
        first.FinishBench();
        second.FinishBench();
        link.AdvanceDelivery(25);
        Ensure(first.Death.IsPartnerAlive && second.Death.IsPartnerAlive, "After team wipe, remote life states diverged");
    }

    private static void ReconnectWhileSpectating()
    {
        using var link = new PairedTestTransport();
        using var fallen = new Client(link.Host);
        using var partner = new Client(link.Client);
        fallen.Die();
        Ensure(!fallen.Hero.Control && !fallen.Hero.gameObject.Collider.enabled, "Death did not enter spectator mode");
        link.Reconnect();
        fallen.StepGame();
        link.AdvanceDelivery(25);
        Ensure(fallen.Hero.CanInput() && fallen.Hero.Gravity && fallen.Hero.gameObject.Collider.enabled &&
            fallen.Hero.gameObject.Renderer.enabled && !fallen.Game.cameraCtrl.camTarget.Free,
            "Reconnect left spectator effects active");
        Ensure(fallen.Game.BenchLoads == 0 && partner.Received.Count == 0, "Old spectator recovery leaked across reconnect");
    }

    private static void ReconnectDuringSoloBench()
    {
        using var link = new PairedTestTransport();
        using var fallen = new Client(link.Host);
        using var partner = new Client(link.Client);
        fallen.Die();
        link.AdvanceDelivery(25);
        fallen.Prober.Safe = false;
        fallen.Tick(15);
        fallen.StepGame();

        link.Reconnect();
        fallen.FinishBench();
        link.AdvanceDelivery(25);
        Ensure(fallen.Hero.CanInput() && partner.Hero.CanInput() && fallen.Death.CurrentEpoch == 1 &&
            partner.Death.IsPartnerAlive && partner.Received.Count == 0,
            "Old solo bench completion affected the new session");
    }

    private static void ReviveSettingsAndCleanup()
    {
        using var link = new PairedTestTransport();
        using var first = new Client(link.Host);
        using var second = new Client(link.Client);

        first.Cooldown.Value = 27;
        first.Health.Value = 0.4f;
        first.Invulnerability.Value = 0;
        first.Die();
        Ensure(first.Death.RemainingSpectatorTime == 27, "Cooldown config did not reach gameplay");
        first.Tick(27);
        Ensure(first.Data.health == 2 && !first.Hero.cState.invulnerable, "Health or zero invulnerability was ignored");

        first.Invulnerability.Value = 3;
        first.Die();
        first.Tick(27);
        Ensure(first.Hero.cState.invulnerable, "Expected revive invulnerability");
        link.Reconnect();
        Ensure(!first.Hero.cState.invulnerable && first.Hero.DamageMode == GlobalEnums.DamageMode.FULL_DAMAGE,
            "Reconnect left temporary damage mode active");
    }

    private static void BenchRespawnTimeoutReleasesLatchWithoutMarkingAlive()
    {
        using var link = new PairedTestTransport();
        using var first = new Client(link.Host);
        using var second = new Client(link.Client);
        Wipe(link, first, second);

        // Step well past BenchControlReturnTimeoutSeconds (20s at 0.1s/step) without returning hero control.
        for (int i = 0; i < 210; i++)
            first.StepGame();
        link.AdvanceDelivery(25);

        Ensure(first.Death.CurrentState == DeathState.TeamWipe,
            "Bench control timeout must not declare the hero alive.");
        Ensure(!second.Death.IsPartnerAlive &&
            second.Received.Count(t => t == DeathEventType.BenchCheckpointUpdate || t == DeathEventType.SoloBenchRespawn) == 0,
            "Bench control timeout must not announce bench respawn completion to partners.");

        // Latch was released in finally so a subsequent bench respawn routine can still run cleanly.
        first.ReenterDeathHook();
        first.StepGame();
        first.FinishBench();
        second.StepGame();
        second.FinishBench();
        link.AdvanceDelivery(25);
        Ensure(first.Game.BenchLoads == 2 && first.Death.CurrentState == DeathState.Alive && second.Death.IsPartnerAlive,
            "Released bench latch must allow a subsequent respawn to finish cleanly.");
    }

    private static void Wipe(PairedTestTransport link, Client first, Client second)
    {
        first.Die();
        second.Die();
        link.AdvanceDelivery(25);
        Ensure(first.Death.CurrentState == DeathState.TeamWipe && second.Death.CurrentState == DeathState.TeamWipe,
            "Both players did not converge on team wipe");
        first.ReenterDeathHook();
        second.ReenterDeathHook();
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class Client : IDisposable
    {
        private readonly SilksongCoopPlugin _plugin;
        private readonly MockNetworkTransport _transport;
        private readonly DeathSyncManager _sync;
        private readonly ReviveLifecycleCoordinator _revive;

        public DeathLifecycleCoordinator Death { get; } = new();
        public CoopSessionState Session { get; } = new();
        public HeroController Hero { get; } = new();
        public PlayerData Data { get; } = new();
        public GameManager Game { get; } = new();
        public RemoteHornetSpawner Clones { get; } = new();
        public GroundProber Prober { get; } = new();
        public ConfigEntry<float> Cooldown { get; } = new(15f);
        public ConfigEntry<float> Health { get; } = new(0.5f);
        public ConfigEntry<float> Invulnerability { get; } = new(2.5f);
        public List<DeathEventType> Received { get; } = new();

        public Client(MockNetworkTransport transport)
        {
            _transport = transport;
            var transports = new TransportService(null, null);
            transports.SetActiveTransport(transport);
            var service = new SessionService(new SilksongCoop.Core.Events.EventBus(), transports, new SilksongCoopPlugin(), Session);
            _revive = new ReviveLifecycleCoordinator(service, Death, Prober, () => Clones, () => null,
                Game, Cooldown, Health, Invulnerability);
            _plugin = new SilksongCoopPlugin { SessionState = Session, DeathCoordinator = Death, ReviveCoordinator = _revive };
            _sync = new DeathSyncManager(service, transports, _revive, Death, _ => true,
                reason => throw new InvalidOperationException($"Unexpected disconnect: {reason}"));

            transport.OnPeerConnected += Connect;
            transport.OnPeerDisconnected += Disconnect;
            transport.OnDataReceived += Receive;
            Connect(transport.ConnectedPeers.Single());
        }

        private void Activate()
        {
            SilksongCoopPlugin.Instance = _plugin;
            GameManager.instance = Game;
            PlayerData.instance = Data;
            HeroController.instance = Hero;
        }

        private void Connect(NetworkPeerId peer)
        {
            Activate();
            _revive.OnSessionStarted(_transport.IsHost);
            Session.SetConnected(peer, _transport.IsHost ? SessionRole.Host : SessionRole.Client);
            Death.RegisterRemotePeer(peer);
        }

        private void Disconnect(NetworkPeerId peer, DisconnectReason reason)
        {
            Activate();
            Session.SetDisconnected(reason);
            _sync.OnSessionEnded();
            _revive.EndSessionRecovery(respawnSpectator: true);
            Received.Clear();
        }

        private void Receive(NetworkPeerId peer, byte[] data, int offset, int length)
        {
            Activate();
            var reader = new PacketReader(data.AsSpan(offset, length));
            var packet = DeathLifecyclePacket.Deserialize(ref reader);
            Received.Add(packet.EventType);
            Death.HandleDeathPacket(peer, packet);
        }

        public void Die()
        {
            Activate();
            Hero.cState.dead = true;
            Hero.RelinquishControl();
            Game.StartCoroutine(Game.PlayerDead(1.5f));
        }

        public void RepeatCleanup()
        {
            Activate();
            _revive.EndSessionRecovery(respawnSpectator: true);
        }

        public void ReenterDeathHook()
        {
            Activate();
            Game.StartCoroutine(Game.PlayerDead(1.5f));
        }

        public void Tick(float seconds)
        {
            Activate();
            Death.UpdateTick(seconds);
        }

        public void StepGame()
        {
            Activate();
            Game.Step();
        }

        public void FinishBench()
        {
            Activate();
            Game.FinishLoading();
            Game.Step();
        }

        public void Dispose()
        {
            _transport.OnPeerConnected -= Connect;
            _transport.OnPeerDisconnected -= Disconnect;
            _transport.OnDataReceived -= Receive;
            Activate();
            _sync.Dispose();
            _revive.Dispose();
        }

        public sealed class GroundProber : IGroundProber
        {
            public bool Safe { get; set; } = true;
            public int CalculateReviveHealth(int maxHealth) => maxHealth / 2;
            public bool TryFindSafeGround(float x, float y, out float safeX, out float safeY)
            {
                safeX = x;
                safeY = y;
                return Safe;
            }
        }
    }
}
