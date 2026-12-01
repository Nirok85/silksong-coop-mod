using System;
using System.Collections.Generic;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using SilksongCoop.Core.State;
using SilksongCoop.Tests.TestHarness;
using Xunit;

namespace SilksongCoop.Tests.Lifecycle;

public sealed class PairedDeathLifecycleTests
{
    [Fact]
    public void SoloFallback_KeepsPartnerAlive_AndAnnouncesRecoveryAfterLoading()
    {
        using var link = new PairedTestTransport();
        var fallen = new Player(link.Host);
        var partner = new Player(link.Client);
        fallen.Death.OnReviveAtPartnerRequested += (_, _) => fallen.Death.BeginSoloBenchRespawn();

        Assert.True(fallen.Death.OnLocalPlayerDied(5, 6));
        link.AdvanceDelivery(24);
        Assert.True(partner.Death.IsPartnerAlive);
        link.AdvanceDelivery(1);
        Assert.False(partner.Death.IsPartnerAlive);

        fallen.Death.UpdateTick(30);
        link.AdvanceDelivery(25);
        Assert.Equal(1, fallen.BenchLoads);
        Assert.Equal(0, partner.BenchLoads);
        Assert.Equal(DeathState.Alive, partner.Death.CurrentState);
        Assert.False(partner.Death.IsPartnerAlive);
        Assert.DoesNotContain(fallen.Sent, p => p.EventType == DeathEventType.TeamWipeOccurred);

        fallen.Death.ResetAfterBenchRespawn();
        link.AdvanceDelivery(25);
        Assert.True(partner.Death.IsPartnerAlive);
        Assert.Equal(DeathState.Alive, fallen.Death.CurrentState);
        Assert.Single(fallen.Sent, p => p.EventType == DeathEventType.SoloBenchRespawn);
    }

    [Fact]
    public void DelayedWipeCannotReloadLivingPlayer()
    {
        using var link = new PairedTestTransport();
        var first = new Player(link.Host);
        var second = new Player(link.Client);
        first.Death.IsPartnerAlive = false; // sender's view lags the partner's recovery

        Assert.False(first.Death.OnLocalPlayerDied(3, 4));
        link.AdvanceDelivery(25);

        Assert.Single(first.Sent, p => p.EventType == DeathEventType.TeamWipeOccurred);
        Assert.Equal(DeathState.Alive, second.Death.CurrentState);
        Assert.False(second.Death.IsPartnerAlive);
        Assert.Equal(0, second.BenchLoads);
    }

    [Fact]
    public void DelayedOldPacketsAreDroppedOnReset_AndNewWipeRunsOncePerPlayer()
    {
        using var link = new PairedTestTransport();
        var first = new Player(link.Host);
        var second = new Player(link.Client);
        first.Death.OnLocalPlayerDied(1, 2);
        link.Reconnect();
        link.AdvanceDelivery(25);

        Assert.True(second.Death.IsPartnerAlive);
        Assert.Equal(DeathState.Alive, first.Death.CurrentState);

        first.Death.OnLocalPlayerDied(3, 4);
        link.AdvanceDelivery(25);
        second.Death.OnLocalPlayerDied(5, 6);
        var wipe = Assert.Single(second.Sent, p => p.EventType == DeathEventType.TeamWipeOccurred);
        second.Send(wipe);
        link.AdvanceDelivery(25);
        Assert.Equal(1, first.BenchLoads);
        Assert.Equal(1, second.BenchLoads);
        Assert.Equal(DeathState.TeamWipe, first.Death.CurrentState);
        Assert.Equal(DeathState.TeamWipe, second.Death.CurrentState);

        first.Death.ResetAfterBenchRespawn();
        second.Death.ResetAfterBenchRespawn();
        first.Death.BroadcastEpochSync();
        second.Death.BroadcastEpochSync();
        second.Send(wipe);
        link.AdvanceDelivery(25);
        Assert.Equal(1, first.BenchLoads);
        Assert.Equal(1, second.BenchLoads);
        Assert.True(first.Death.IsPartnerAlive);
        Assert.True(second.Death.IsPartnerAlive);
    }

    private sealed class Player
    {
        private readonly MockNetworkTransport _transport;
        public DeathLifecycleCoordinator Death { get; } = new();
        public List<DeathLifecyclePacket> Sent { get; } = new();
        public int BenchLoads { get; private set; }

        public Player(MockNetworkTransport transport)
        {
            _transport = transport;
            Death.OnTeamWipeTriggered += () => BenchLoads++;
            Death.OnOutgoingDeathPacket += packet =>
            {
                Sent.Add(packet);
                Send(packet);
            };
            transport.OnPeerDisconnected += (_, _) => Death.SynchronizeEpochForNewSession();
            transport.OnPeerConnected += Death.RegisterRemotePeer;
            Death.RegisterRemotePeer(Assert.Single(transport.ConnectedPeers));
            transport.OnDataReceived += (sender, data, offset, length) =>
            {
                var reader = new PacketReader(data.AsSpan(offset, length));
                Death.HandleDeathPacket(sender, DeathLifecyclePacket.Deserialize(ref reader));
            };
        }

        public void Send(DeathLifecyclePacket packet)
        {
            var data = new byte[64];
            var writer = new PacketWriter(data);
            packet.Serialize(ref writer);
            Assert.True(_transport.Send(Assert.Single(_transport.ConnectedPeers), data, 0,
                writer.Position, DeliveryMethod.ReliableOrdered, NetworkChannels.Death));
        }
    }
}
