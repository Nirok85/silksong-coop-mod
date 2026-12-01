using System;
using System.Linq;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Protocol.Packets;
using SilksongCoop.Core.State;

internal static partial class Program
{
    private static void SolReconnectAppliesReplacementSeed()
    {
        using var fixture = new Fixture(host: false);
        fixture.Ready(A);
        fixture.Coordinator.HandleWalletSeed(A, Seed(70).CreateChunks().Single());
        fixture.Coordinator.ResetPeerState(A);
        fixture.Coordinator.ResetPeerReadiness();
        fixture.Step(0.5f);
        fixture.Ready(A);
        int previousMarkers = fixture.Markers(A).Length;
        Require(previousMarkers == 0, "Guest queued completion before applying the full wallet seed.");

        var replacement = Seed(90);
        replacement.CreditedPickups = Enumerable.Range(1, WalletSeedPacket.MaxPickupsPerChunk + 1)
            .Select(key => new WalletSeedPickup { Currency = CurrencyType.Rosaries, Key = (ulong)key }).ToArray();
        var chunks = replacement.CreateChunks();
        fixture.Coordinator.HandleWalletSeed(A, chunks[0]);
        Require(fixture.Vitals.SharedRosaries == 70 && fixture.Coordinator.AwaitingWalletSeed,
            "A partial replacement seed changed the saved wallet.");
        fixture.Coordinator.HandleWalletSeed(A, chunks[1]);
        Require(fixture.Vitals.SharedRosaries == 90 && !fixture.Coordinator.AwaitingWalletSeed,
            "The complete replacement seed was marked applied but left the old balance.");
        fixture.Step(1f);
        Require(fixture.Markers(A).Length == previousMarkers + 1 && !fixture.Coordinator.IsPeerReady(A),
            "A local marker alone must not mark the peer ready.");
        fixture.Coordinator.HandleCatchUpComplete(A, fixture.Coordinator.WalletSaveInstance, NetworkChannels.Currency);
        fixture.Coordinator.HandleCatchUpComplete(A, fixture.Coordinator.WalletSaveInstance, NetworkChannels.Death);
        fixture.Coordinator.HandleCatchUpComplete(A, fixture.Coordinator.WalletSaveInstance, NetworkChannels.World);
        Require(fixture.Coordinator.IsPeerReady(A), "A current remote marker must complete peer readiness.");
    }

    private static void SolReconnectRetainsGuestWatermark()
    {
        using var fixture = new Fixture();
        Guid guestSave = fixture.Ready(A);
        var received = new CurrencySyncPacket
        {
            Currency = CurrencyType.Rosaries,
            DeltaAmount = 5,
            PickupUniqueId = 17,
            TransactionId = Guid.NewGuid()
        };
        fixture.Vitals.HandleCurrencyPacket(A, received);
        Require(fixture.Vitals.SharedRosaries == 45, "Guest transaction was not applied before reconnect.");

        fixture.Coordinator.ResetPeerState(A);
        fixture.Coordinator.ResetPeerReadiness();
        fixture.Step(0.5f);
        fixture.Coordinator.HandlePeerReady(A, guestSave, fixture.Sharing);
        var replacementSeed = fixture.Sender.Calls.Last().Seed;
        Require(fixture.Sender.Calls.Count == 2 && replacementSeed.Rosaries == 45 &&
            replacementSeed.Includes(A, CurrencyType.Rosaries, received.PickupUniqueId),
            "The host forgot a committed guest sequence in the replacement seed.");

        fixture.Coordinator.ResetPeerState(A);
        fixture.Coordinator.ResetPeerReadiness();
        fixture.Step(1f);
        fixture.Ready(A);
        Require(!fixture.Sender.Calls.Last().Seed.Includes(A, CurrencyType.Rosaries, received.PickupUniqueId),
            "A different guest save inherited the previous save's sequence.");
    }
}
