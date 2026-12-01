using System;
using System.Collections.Generic;
using System.Linq;
using SilksongCoop.Core.Events;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Progression;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using SilksongCoop.Core.State;
using SilksongCoop.Mod;
using SilksongCoop.Mod.Coordinators;
using SilksongCoop.Mod.Networking;
using SilksongCoop.Mod.Services;
using SilksongCoop.Mod.Settings;
using SilksongCoop.Mod.UI;
using UnityEngine;
using UnityEngine.SceneManagement;

internal static partial class Program
{
    private static readonly NetworkPeerId A = new(2);
    private static readonly NetworkPeerId B = new(3);

    private static int Main()
    {
        (string Name, Action Run)[] checks =
        {
            ("Ordinary join queues a marker with the peer's save token", OrdinaryJoin),
            ("Readiness waits for initialized PlayerData", ReadinessWaitsForPlayerData),
            ("Disabled currency ignores deltas, seeds and receipts", CurrencySharingDisabled),
            ("Disabled currency sends no wallet catch-up on reconnect", DisabledWalletReconnect),
            ("Disabled inventory keeps remote vitals observable and local progression separate", InventorySharingDisabled),
            ("Enabled inventory applies an unlock once", InventoryAppliesOnce),
            ("Quest settings default off and ignore the legacy opt-in", LegacyQuestOptInIgnored),
            ("Quest ingress and replay honor the sharing setting and allowlist", QuestSharingPolicy),
            ("World and bench catch-up remain active with all sharing options off", WorldSharingIndependent),
            ("UDP mismatch ends the session once with the sharing reason", UdpSharingMismatch),
            ("A conflicting World consent copy rejects only the affected Steam peer", ConflictingWorldConsent),
            ("Completion markers wait for an applied wallet seed", MarkersWaitForWalletSeed),
            ("A stale save instance cannot complete a restarted handshake", StaleSaveCannotBecomeReady),
            ("A sharing mismatch isolates the affected Steam peer", SaveSharingMismatchIsPeerScoped),
            ("Refused seed delays marker; retry retains wallet and is throttled", SeedRetry),
            ("Marker-only retry does not restart seed or inventory", MarkerRetry),
            ("Inventory refusal retries for only the affected peer", InventoryRefusalIsPeerScoped),
            ("Lifecycle refusal retries with the current snapshot", LifecycleRefusalUsesLatestState),
            ("Bench refusal retries the newest checkpoint", BenchRefusalUsesLatestCheckpoint),
            ("Delayed lifecycle channel holds peer readiness", DelayedDeathChannelHoldsReadiness),
            ("Quest and world replay hold the World catch-up marker", WorldCatchUpHoldsReadiness),
            ("World catch-up only times out when replay stops making progress", WorldCatchUpProgressExtendsDeadline),
            ("Quest progress extends the World marker deadline", QuestProgressExtendsDeadline),
            ("Death transitions retry in order for each peer", DeathTransitionsRetryInOrder),
            ("Only an accepted bench revive displays a status message", BenchReviveStatusRequiresTransition),
            ("Quest catch-up replays undelivered flags for only the same save", QuestReconnectKeepsLocalChanges),
            ("Quest catch-up resumes at the refused batch after its retry delay", QuestReplayResumesAtRefusedBatch),
            ("Currency deferred during save load applies before the next live packet", SaveLoadRetainsCurrencyOrder),
            ("Expired and overflowed wallet receipts recover after reconnect", WalletReceiptRecoversAfterReconnect),
            ("A slow guest does not stall a second guest", IndependentGuests),
            ("Refused seed expires once", SeedTimeout),
            ("Steam seed timeout isolates the expired guest", SteamGuestSeedTimeout),
            ("Peer reset cancels pending output", ResetCancelsOutput),
            ("Repeated received seed cannot replace committed wallet", DuplicateSeed),
            ("Interrupted assembly cannot mutate wallet", InterruptedAssembly),
            ("Sol: reconnect reapplies only a complete replacement seed", SolReconnectAppliesReplacementSeed),
            ("Sol: reconnect seed retains same-save guest watermarks", SolReconnectRetainsGuestWatermark),
            ("Issue 1: refused item unlock retries per peer and delivers", InventoryUnlockRefusalRetriesAndDelivers),
            ("Issue 2: host retains guest-completed quest flags for later peers", QuestGuestFlagIncludedForNewPeer),
            ("Issue 3: local bench rest clears older deferred remote bench", LocalBenchClearsDeferredRemoteBench),
            ("Late join receives the latest guest bench after that guest leaves", GuestBenchIncludedForNewPeer),
            ("Issue 8: packet router forwards sender identity to DesyncDetector", RouterForwardsSenderToDesyncDetector),
            ("Diagnostics preserves counters and distinguishes decoding from handler failures", DiagnosticsPreservesCompletedSession),
            ("Issue 9: KeypadEnter maps to numpadEnterKey in New Input System", KeypadEnterMapsToNumpadEnterKey),
            ("H2: failed local currency write withholds receipt and preserves retry", FailedLocalCurrencyWriteWithholdsReceipt),
            ("H2: initial join merges fragments without swapping local progress", InitialJoinDoesNotSwapFragments),
            ("H2: fragment overflow and parallel pickups converge across two instances", FragmentOverflowAndParallelPickupsConverge),
            ("H2: stale fragment snapshots do not regress or double-credit", StaleFragmentSnapshotIgnored),
            ("H3: connection history stores non-secret targets, excludes SK- secrets, and clears PlayerPrefs", ConnectionHistoryExcludesSecretsAndClears),
            ("NET-03: SaveReady handshake timeout isolates stalled peer cleanly", SaveReadyHandshakeTimesOut),
            ("STATE-01: failed router currency write blocks later seq and drains bounded FIFO", RouterCurrencySequenceShiftAndTimeout),
            ("STATE-02: staged currency rolls back on disconnect so reconnect replays cleanly", StagedCurrencyReconnectRollback),
            ("STATE-05: quest sync journal stays monotonic against local regression", QuestJournalMonotonicRegressionCheck)
        };

        int passed = 0;
        foreach (var check in checks)
        {
            try
            {
                check.Run();
                passed++;
                Console.WriteLine($"PASS {check.Name}");
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"FAIL {check.Name}: {ex}");
            }
        }
        Console.WriteLine($"WalletPumpChecks: {passed}/{checks.Length} passed, {checks.Length - passed} failed.");
        return passed == checks.Length ? 0 : 1;
    }

    private static void OrdinaryJoin()
    {
        using var fixture = new Fixture();
        Guid save = fixture.Ready(A);
        var marker = fixture.Markers(A).Single();
        var reader = new PacketReader(marker.Data);
        Require(reader.ReadHeader().ChannelId == NetworkChannels.Currency && reader.ReadGuid() == save,
            "Marker must acknowledge the recipient's save instance on the currency channel.");
        Require(marker.Accepted && fixture.Sender.Calls.Count == 1, "Join must queue one seed and one marker.");
        fixture.Step(3f);
        Require(fixture.Markers(A).Length == 1 && fixture.InventoryAttempts().Length == 1,
            "Subsequent steps must not restart successful catch-up.");
    }

    private static void ReadinessWaitsForPlayerData()
    {
        using var fixture = new Fixture();
        var save = PlayerData.instance;
        try
        {
            PlayerData.instance = null;
            fixture.Ready(A);
            fixture.Step(1f);
            Require(fixture.Transport.Attempts.All(a => a.Type != PacketType.PeerReady),
                "No readiness message should be sent before PlayerData exists.");
            Require(fixture.Coordinator.GetLocalStage(A) == PeerHandshakeCoordinator.LocalSyncStage.WaitingForSave,
                "A connected client still needs a local save.");

            PlayerData.instance = save;
            fixture.Step(2f);
            var sent = fixture.Transport.Attempts.Single(a => a.Type == PacketType.PeerReady);
            var reader = new PacketReader(sent.Data);
            reader.ReadHeader();
            Guid token = reader.ReadGuid();
            Require(sent.Accepted && token != Guid.Empty && token == fixture.Coordinator.WalletSaveInstance,
                "The queued readiness must identify the loaded save.");
        }
        finally
        {
            PlayerData.instance = save;
        }
    }

    private static void SaveSharingMismatchIsPeerScoped()
    {
        var steam = new SteamP2PTransport { IsHost = true };
        using var fixture = new Fixture(transport: steam, sharing: SaveSharing.Inventory);
        fixture.Session.SessionState.AddRemotePeer(B);
        Guid wrongSave = Guid.NewGuid();
        fixture.Coordinator.HandlePeerReady(A, wrongSave, SaveSharing.All);
        fixture.Coordinator.HandlePeerReady(A, wrongSave, SaveSharing.All, NetworkChannels.World);
        fixture.Ready(B);

        Require(steam.PeerFailures.SequenceEqual(new[] { (A, DisconnectReason.SaveSharingMismatch) }) &&
            fixture.Disconnects.Count == 0,
            "Different options must disconnect only the mismatched Steam peer.");
        Require(!fixture.Coordinator.CanShareWith(A, SaveSharing.Inventory) &&
            fixture.InventoryAttempts().All(attempt => attempt.Target == B) &&
            fixture.InventoryAttempts().Length > 0 && fixture.Sender.Calls.Count == 0,
            "Only the matching peer gets inventory and neither peer gets a wallet seed.");
    }

    private static void SeedRetry()
    {
        using var fixture = new Fixture();
        fixture.Sender.Delivery = (_, _) => false;
        fixture.Ready(A);
        fixture.Vitals.OnLocalCurrencyChanged(CurrencyType.Rosaries, 10, 50, Guid.NewGuid());
        Require(fixture.Vitals.SharedRosaries == 50, "Fixture must change the live wallet after capture.");

        fixture.Step(0f);
        fixture.Step(0.249f);
        Require(fixture.Sender.Calls.Count == 1 && fixture.Markers(A).Length == 0,
            "Refused seed must block the marker and same-frame retries.");
        Require(fixture.Coordinator.GetLocalStage(A) == PeerHandshakeCoordinator.LocalSyncStage.SynchronizingWallet,
            "Local stage must report the outstanding wallet handoff.");

        fixture.Sender.Delivery = (_, _) => true;
        fixture.Step(0.25f);
        Require(fixture.Sender.Calls.Count == 2 && fixture.Sender.Calls.All(c => c.Seed.Rosaries == 40),
            "Retry must use the captured balance even when the live wallet changes.");
        Require(fixture.Markers(A).Single().Accepted && fixture.InventoryAttempts().Length == 1,
            "Successful retry must release the marker without repeating inventory.");
        Require(fixture.Coordinator.GetLocalStage(A) == PeerHandshakeCoordinator.LocalSyncStage.InitialStateQueued,
            "Local stage must report initial state queued after seed and marker handoff.");
    }

    private static void MarkerRetry()
    {
        using var fixture = new Fixture();
        fixture.Transport.Accept = (_, kind) => kind != PacketType.CatchUpComplete;
        fixture.Ready(A);
        fixture.Step(0.249f);
        Require(!fixture.Markers(A).Single().Accepted, "Refused marker must wait for its retry interval.");
        fixture.Transport.Accept = (_, _) => true;
        fixture.Step(0.25f);
        Require(fixture.Markers(A).Select(m => m.Accepted).SequenceEqual(new[] { false, true }),
            "Refused marker must be retried once, then clear.");
        Require(fixture.Sender.Calls.Count == 1 && fixture.InventoryAttempts().Length == 1,
            "Marker backpressure must not replay the initial seed or inventory.");
    }

    private static void IndependentGuests()
    {
        using var fixture = new Fixture();
        fixture.Session.SessionState.AddRemotePeer(B);
        fixture.Sender.Delivery = (peer, _) => peer == B;
        fixture.Ready(A);
        fixture.Ready(B);
        Require(fixture.Markers(A).Length == 0 && fixture.Markers(B).Single().Accepted,
            "One refusal must not delay another guest's progress.");
        fixture.Step(0.25f);
        Require(fixture.Sender.Calls.Count(c => c.Peer == A) == 2 &&
                fixture.Sender.Calls.Count(c => c.Peer == B) == 1,
            "Only the refused guest is retried.");
    }

    private static void SeedTimeout()
    {
        using var fixture = new Fixture();
        fixture.Sender.Delivery = (_, _) => false;
        fixture.Ready(A);
        fixture.Step(19.75f);
        Require(fixture.Disconnects.Count == 0, "Seed must not time out before the deadline.");
        fixture.Step(20f);
        fixture.Step(21f);
        Require(fixture.Disconnects.SequenceEqual(new[] { DisconnectReason.ConnectionFailed }) &&
                fixture.Markers(A).Length == 0, "Timeout must disconnect once without sending a marker.");
    }

    private static void SteamGuestSeedTimeout()
    {
        var steam = new SteamP2PTransport { IsHost = true };
        using var fixture = new Fixture(transport: steam);
        fixture.Session.SessionState.AddRemotePeer(B);
        fixture.Sender.Delivery = (peer, _) => peer == A;
        fixture.Ready(A);
        fixture.Ready(B);
        fixture.Step(19.75f);
        Require(steam.PeerFailures.Count == 0, "No guest must time out before the deadline.");
        fixture.Step(20f);
        fixture.Step(21f);
        Require(steam.FailedPeers.SequenceEqual(new[] { B }),
            "Steam timeout must fail only the secondary guest and only once.");
        Require(fixture.Disconnects.Count == 0 && fixture.Session.SessionState.IsConnected &&
                fixture.Markers(A).Single().Accepted && fixture.Markers(B).Length == 0,
            "An expired guest must not disconnect the session or disturb a healthy guest's catch-up.");
    }

    private static void ResetCancelsOutput()
    {
        using var fixture = new Fixture();
        fixture.Sender.Delivery = (_, _) => false;
        fixture.Ready(A);
        fixture.Coordinator.ResetPeerState(A);
        fixture.Session.SessionState.RemoveRemotePeer(A);
        fixture.Step(21f);
        Require(fixture.Sender.Calls.Count == 1 && fixture.Markers(A).Length == 0 && fixture.Disconnects.Count == 0,
            "Reset must cancel retries, marker and timeout.");
    }

    private static void DuplicateSeed()
    {
        using var fixture = new Fixture(host: false);
        fixture.Ready(A);
        fixture.Coordinator.HandleWalletSeed(A, Seed(70).CreateChunks().Single());
        fixture.Coordinator.HandleWalletSeed(A, Seed(99).CreateChunks().Single());
        Require(fixture.Vitals.SharedRosaries == 70 && !fixture.Coordinator.AwaitingWalletSeed,
            "A repeated complete seed must not overwrite an already-applied wallet.");
        Require(fixture.Sender.Enabled.SequenceEqual(new[] { A }), "Currency must be enabled once.");
    }

    private static void InterruptedAssembly()
    {
        using var fixture = new Fixture(host: false);
        fixture.Ready(A);
        var seed = Seed(70);
        seed.CreditedPickups = Enumerable.Range(1, WalletSeedPacket.MaxPickupsPerChunk + 1)
            .Select(i => new WalletSeedPickup { Currency = CurrencyType.Rosaries, Key = (ulong)i }).ToArray();
        var chunks = seed.CreateChunks();
        fixture.Coordinator.HandleWalletSeed(A, chunks[0]);
        Require(fixture.Vitals.SharedRosaries == 40 && fixture.Coordinator.AwaitingWalletSeed,
            "The first chunk alone must not mutate the wallet.");

        fixture.Coordinator.ResetPeerReadiness();
        fixture.Step(0.5f);
        fixture.Ready(A);
        fixture.Coordinator.HandleWalletSeed(A, Seed(90).CreateChunks().Single());
        Require(fixture.Vitals.SharedRosaries == 90 && !fixture.Coordinator.AwaitingWalletSeed,
            "Reconnect must start with an empty assembler.");
    }

    private static void InventoryRefusalIsPeerScoped()
    {
        using var fixture = new Fixture();
        fixture.Session.SessionState.AddRemotePeer(B);
        int firstPeerAttempts = 0;
        fixture.Transport.Accept = (peer, type) =>
            type != PacketType.ItemUnlockSync || peer != A || ++firstPeerAttempts > 1;
        fixture.Ready(A);
        fixture.Ready(B);
        Require(fixture.Markers(A).Length == 0 && fixture.Markers(B).Single().Accepted,
            "Only the refused peer must wait for inventory.");
        fixture.Step(0.3f);
        Require(fixture.Markers(A).Single().Accepted &&
            fixture.InventoryAttempts().Select(attempt => attempt.Target).SequenceEqual(new[] { A, B, A }),
            "The next attempt must target only the refused peer.");
    }

    private static void LifecycleRefusalUsesLatestState()
    {
        using var fixture = new Fixture();
        int attempts = 0;
        fixture.Transport.Accept = (_, type) => type != PacketType.PlayerDeath || ++attempts > 1;
        fixture.Ready(A);
        Require(!fixture.Coordinator.HasQueuedLifecycle(A) && fixture.Markers(A).Length == 0,
            "A refused lifecycle snapshot must leave catch-up pending.");

        fixture.Death.OnLocalPlayerDied(3, 4);
        fixture.Step(0.3f);
        var delivered = fixture.Transport.Attempts.Single(a => a.Type == PacketType.PlayerDeath && a.Accepted);
        var reader = new PacketReader(delivered.Data);
        var lifecycle = DeathLifecyclePacket.Deserialize(ref reader);
        Require(lifecycle.EventType == DeathEventType.LifecycleSnapshot && lifecycle.FallenPlayerIndex == 1 &&
            lifecycle.CoordinateX == 3 && lifecycle.CoordinateY == 4 && fixture.Markers(A).Single().Accepted,
            "Retry must report the latest life state and complete catch-up.");
    }

    private static void BenchRefusalUsesLatestCheckpoint()
    {
        using var fixture = new Fixture();
        bool accept = false;
        fixture.Transport.Accept = (_, type) => type != PacketType.BenchCheckpointSync || accept;
        fixture.Coordinator.BroadcastBenchCheckpoint(Checkpoint("Old_Bench"));
        fixture.Ready(A);
        Require(fixture.Markers(A).Length == 0 &&
            fixture.Transport.Attempts.Count(a => a.Type == PacketType.BenchCheckpointSync && !a.Accepted) == 1,
            "A refused checkpoint must leave catch-up pending.");

        fixture.Coordinator.BroadcastBenchCheckpoint(Checkpoint("New_Bench"));
        accept = true;
        fixture.Step(0.3f);
        var delivered = fixture.Transport.Attempts.Single(a => a.Type == PacketType.BenchCheckpointSync && a.Accepted);
        var reader = new PacketReader(delivered.Data);
        Require(BenchCheckpointSyncPacket.Deserialize(ref reader).RespawnMarker == "New_Bench" &&
            fixture.Markers(A).Single().Accepted,
            "Retry must queue the newest checkpoint and complete catch-up.");
    }

    private static void DelayedDeathChannelHoldsReadiness()
    {
        using var sender = new Fixture();
        sender.Coordinator.BroadcastBenchCheckpoint(Checkpoint("New_Bench"));
        sender.Death.OnLocalPlayerDied(3, 4);
        Guid receiverSave = Guid.NewGuid();
        sender.Coordinator.HandlePeerReady(A, receiverSave, sender.Sharing);
        var deathChannel = sender.Transport.Attempts.Where(a => a.Accepted && a.Channel == NetworkChannels.Death).ToArray();
        Require(deathChannel.All(a => a.Delivery == DeliveryMethod.ReliableOrdered &&
            PacketHeader.ReadFrom(a.Data).ChannelId == a.Channel), "Death packets must use reliable ordered delivery.");
        Require(deathChannel.Select(a => a.Type).SequenceEqual(new[]
        {
            PacketType.PlayerDeath, PacketType.BenchCheckpointSync, PacketType.CatchUpComplete
        }), "The ordered Death channel must queue lifecycle and bench before its completion marker.");
        var marker = new PacketReader(deathChannel[2].Data);
        marker.ReadHeader();
        Require(marker.ReadGuid() == receiverSave, "Death marker must acknowledge the recipient's save instance.");

        using var receiver = new Fixture();
        receiver.Ready(A);
        Require(receiver.Session.SessionState.Peers.TryGet(A, out var record) && record.State == PeerState.Authenticated,
            "Transport and PeerReady must leave the registry at Authenticated.");
        Guid save = receiver.Coordinator.WalletSaveInstance;
        using var router = new IncomingPacketRouter(receiver.Session, receiver.Coordinator,
            new ReviveLifecycleCoordinator(), receiver.Inventory, receiver.Vitals, receiver.Death,
            null, null, () => null, () => null, () => null, () => receiver.Sender,
            () => true, () => true, () => receiver.Transport, receiver.Session.Disconnect, () => null);
        void ReceiveMarker(byte channel, Guid instance)
        {
            var packet = new CatchUpCompletePacket
            {
                Header = new PacketHeader(PacketType.CatchUpComplete, channel, 0, 0),
                SaveInstance = instance
            };
            var writer = new PacketWriter(new byte[64]);
            packet.Serialize(ref writer);
            router.ProcessPacket(A, writer.WrittenSpan);
        }

        ReceiveMarker(NetworkChannels.Currency, save);
        ReceiveMarker(NetworkChannels.Currency, save);
        ReceiveMarker(NetworkChannels.Death, Guid.NewGuid());
        ReceiveMarker(NetworkChannels.World, save);
        Require(!receiver.Coordinator.IsPeerReady(A), "Currency, duplicate and stale markers cannot unblock readiness.");
        var scene = new Scene(true, "Room");
        SceneManager.ActiveScene = scene;
        GameManager.instance = new GameManager();
        RespawnMarker.Markers = new[]
        {
            new RespawnMarker { name = "New_Bench", gameObject = new RespawnMarker.MarkerObject { scene = scene } }
        };
        try
        {
            router.ProcessPacket(A, deathChannel[0].Data);
            router.ProcessPacket(A, deathChannel[1].Data);
            Require(!receiver.Death.IsRemotePeerAlive(A) && PlayerData.instance!.BenchRespawnMarker == "New_Bench" &&
                !receiver.Coordinator.IsPeerReady(A), "Lifecycle and bench must apply before completion.");
            ReceiveMarker(NetworkChannels.Death, save);
            Require(receiver.Coordinator.IsPeerReady(A), "All three ordered markers must complete peer readiness.");
        }
        finally
        {
            RespawnMarker.Markers = Array.Empty<RespawnMarker>();
            GameManager.instance = null;
            SceneManager.ActiveScene = new Scene(false, string.Empty);
        }
    }

    private static void WorldCatchUpHoldsReadiness()
    {
        var enemy = new SilksongCoop.Mod.State.EnemySyncController();
        using var sender = new Fixture(syncQuests: true, enemy: enemy);
        sender.Quests!.Poll();
        PlayerData.instance!.QuestSampleComplete = true;
        sender.Step(2f);
        var worldReady = sender.Transport.Attempts.Single(a => a.Target == A && a.Type == PacketType.PeerReady &&
            a.Channel == NetworkChannels.World && a.Accepted);
        sender.Quests.Poll();
        sender.Transport.Attempts.Clear();
        sender.Transport.Accept = (_, type) => type != PacketType.QuestState;
        sender.Ready(A);

        bool IsWorldMarker(TestTransport.Attempt attempt) =>
            attempt.Type == PacketType.CatchUpComplete && attempt.Channel == NetworkChannels.World;
        Require(sender.Transport.Attempts.Any(a => a.Type == PacketType.QuestState && !a.Accepted) &&
                !sender.Transport.Attempts.Any(IsWorldMarker), "A refused quest packet must hold the World marker.");

        sender.Transport.Accept = (_, _) => true;
        sender.Quests.Poll();
        Require(sender.Transport.Attempts.Count(a => a.Type == PacketType.QuestState) == 1,
            "Quest retry must wait for the per-peer delay.");
        sender.Step(2.3f);
        sender.Quests.Poll();
        Require(!sender.Transport.Attempts.Any(IsWorldMarker), "An unfinished world replay must hold the marker after quest retry.");

        sender.Session.SessionState.AddRemotePeer(B);
        sender.Ready(B);
        enemy.PendingWorldReplays.Remove(B);
        sender.Step(2.6f);
        Require(sender.Transport.Attempts.Any(a => IsWorldMarker(a) && a.Target == B && a.Accepted) &&
                !sender.Transport.Attempts.Any(a => IsWorldMarker(a) && a.Target == A),
            "A stalled world replay must not delay the other guest's World marker.");

        enemy.PendingWorldReplays.Remove(A);
        sender.Step(2.9f);
        var quest = sender.Transport.Attempts.Single(a => a.Target == A && a.Type == PacketType.QuestState && a.Accepted);
        var marker = sender.Transport.Attempts.Single(a => IsWorldMarker(a) && a.Target == A);
        Require(marker.Accepted && marker.Delivery == DeliveryMethod.ReliableOrdered &&
                sender.Transport.Attempts.IndexOf(quest) < sender.Transport.Attempts.IndexOf(marker),
            "The World marker must be queued after the quest packet on the ordered channel.");

        using var receiver = new Fixture(syncQuests: true);
        receiver.Step(2.9f);
        Guid save = receiver.Coordinator.WalletSaveInstance;
        receiver.Coordinator.HandlePeerReady(A, sender.Coordinator.WalletSaveInstance, sender.Sharing);
        receiver.Coordinator.HandleCatchUpComplete(A, save, NetworkChannels.Currency);
        receiver.Coordinator.HandleCatchUpComplete(A, save, NetworkChannels.Death);
        Require(!receiver.Coordinator.IsPeerReady(A), "Readiness must wait while the World channel is delayed.");
        using var router = new IncomingPacketRouter(receiver.Session, receiver.Coordinator,
            new ReviveLifecycleCoordinator(), receiver.Inventory, receiver.Vitals, receiver.Death,
            receiver.Quests, null, () => null, () => null, () => null, () => receiver.Sender,
            () => true, () => true, () => receiver.Transport, receiver.Session.Disconnect, () => null);
        Require(worldReady.Time < quest.Time && worldReady.Delivery == DeliveryMethod.ReliableOrdered,
            "Quest catch-up must queue consent first on the ordered World channel.");
        router.ProcessPacket(A, quest.Data);
        Require(!PlayerData.instance!.QuestSampleComplete, "Quest data must wait for World consent.");
        router.ProcessPacket(A, worldReady.Data);
        router.ProcessPacket(A, quest.Data);
        Require(PlayerData.instance!.QuestSampleComplete && !receiver.Coordinator.IsPeerReady(A),
            "The quest packet must apply before the World marker makes the peer ready.");
        receiver.Coordinator.HandleCatchUpComplete(A, save, NetworkChannels.World);
        Require(receiver.Coordinator.IsPeerReady(A) && receiver.Session.SessionState.Peers.ReadyPeers.Contains(A),
            "The World marker must finish readiness in the coordinator and registry.");
        receiver.Coordinator.ResetPeerReadiness();
        Require(receiver.Session.SessionState.Peers.TryGet(A, out var resetRecord) && resetRecord.State == PeerState.Authenticated,
            "A readiness reset must make the peer authenticate the new catch-up again.");
    }

    private static void WorldCatchUpProgressExtendsDeadline()
    {
        var enemy = new SilksongCoop.Mod.State.EnemySyncController();
        using var fixture = new Fixture(enemy: enemy);
        fixture.Ready(A);
        fixture.Step(30f);
        enemy.WorldReplayProgressAt = 39f;
        fixture.Step(41f);
        Require(fixture.Disconnects.Count == 0, "World progress must extend the original marker deadline.");
        fixture.Step(60f);
        Require(fixture.Disconnects.SequenceEqual(new[] { DisconnectReason.ConnectionFailed }),
            "A stalled world replay must still time out.");
    }

    private static void QuestProgressExtendsDeadline()
    {
        using var fixture = new Fixture(syncQuests: true);
        var quests = fixture.Quests!;
        SeedQuestJournal(quests, 3 * QuestStatePacket.MaxEntries);
        int acceptedBatches = 0;
        int allowedBatches = 1;
        fixture.Transport.Accept = (_, type) => type != PacketType.QuestState ||
            (acceptedBatches < allowedBatches && ++acceptedBatches > 0);
        fixture.Ready(A);
        Require(acceptedBatches == 1 && quests.HasPendingCatchUp(A), "Quest replay must be partially queued.");

        fixture.Step(39f);
        allowedBatches = 2;
        quests.Poll();
        Require(acceptedBatches == 2 && quests.HasPendingCatchUp(A), "The second batch must make observable progress.");
        fixture.Step(41f);
        Require(fixture.Disconnects.Count == 0, "Quest progress must extend the original deadline.");
        quests.Poll();
        fixture.Step(60f);
        Require(fixture.Disconnects.SequenceEqual(new[] { DisconnectReason.ConnectionFailed }),
            "A refused quest batch must not extend the new deadline.");
    }

    private static BenchCheckpointSyncPacket Checkpoint(string marker) => new()
    {
        Header = new PacketHeader(PacketType.BenchCheckpointSync, NetworkChannels.Death, 0, 0),
        SceneName = "Room",
        RespawnMarker = marker,
        SpawnType = 1
    };

    private static void DeathTransitionsRetryInOrder()
    {
        using var fixture = new Fixture();
        fixture.Session.SessionState.AddRemotePeer(B);
        fixture.Ready(A);
        fixture.Ready(B);
        fixture.Transport.Attempts.Clear();

        using var sync = new DeathSyncManager(fixture.Session, new DeathTestTransport(fixture.Transport),
            new DeathTestGameplay(), fixture.Death, fixture.Coordinator.HasQueuedLifecycle, fixture.Session.Disconnect);
        bool accept = false;
        fixture.Transport.Accept = (peer, _) => peer != A || accept;
        fixture.Death.OnLocalPlayerDied(3, 4);
        fixture.Death.ResetAfterBenchRespawn();
        fixture.Death.BroadcastEpochSync();
        Require(fixture.Transport.Attempts.Count(a => a.Target == A) == 1 &&
            fixture.Transport.Attempts.Count(a => a.Target == B && a.Accepted) == 2,
            "A blocked peer must retain both transitions without stalling the other peer.");

        accept = true;
        fixture.Step(0.3f);
        sync.Update();
        var packets = fixture.Transport.Attempts.Where(a => a.Target == A && a.Accepted).Select(a =>
        {
            var reader = new PacketReader(a.Data);
            return DeathLifecyclePacket.Deserialize(ref reader);
        }).ToArray();
        Require(packets.Length == 2 && packets[0].EventType == DeathEventType.SoloDeathOccurred &&
            packets[1].EventType == DeathEventType.LifecycleSnapshot && packets[1].FallenPlayerIndex == 0 &&
            packets[1].Epoch > packets[0].Epoch, "Retry must deliver death before the newer recovery.");
    }

    private static void QuestReconnectKeepsLocalChanges()
    {
        using var fixture = new Fixture();
        fixture.Transport.ConnectedPeers = new[] { A };
        var plugin = new SilksongCoopPlugin { SessionState = fixture.Session.SessionState, ActiveTransport = fixture.Transport };
        var quests = new QuestStateSyncManager(plugin, _ => true);
        quests.Poll();

        fixture.Transport.Accept = (_, type) => type != PacketType.QuestState;
        PlayerData.instance!.QuestSampleComplete = true;
        fixture.Step(1.1f);
        quests.Poll();
        Require(fixture.Transport.Attempts.Any(a => a.Type == PacketType.QuestState && !a.Accepted),
            "The first flag send must fail.");

        fixture.Session.Disconnect(DisconnectReason.ConnectionFailed);
        quests.ResetSession();
        fixture.Session.SessionState.SetHosting(fixture.Transport.LocalPeerId, "room");
        fixture.Session.SessionState.SetConnected(A);
        fixture.Transport.Accept = (_, _) => true;
        quests.ReplayAuthoredChanges(A);
        var sent = fixture.Transport.Attempts.Single(a => a.Type == PacketType.QuestState && a.Accepted);
        var reader = new PacketReader(sent.Data);
        var flags = QuestStatePacket.Deserialize(ref reader);
        Require(flags.Entries[0].Key == nameof(PlayerData.QuestSampleComplete) && flags.Entries[0].BoolValue,
            "Reconnect must replay the locally authored flag.");

        PlayerData.instance = new PlayerData();
        quests.ReplayAuthoredChanges(A);
        Require(fixture.Transport.Attempts.Count(a => a.Type == PacketType.QuestState && a.Accepted) == 1,
            "A different PlayerData instance must start with a clean journal.");
    }

    private static void SaveLoadRetainsCurrencyOrder()
    {
        using var fixture = new Fixture();
        PlayerData.instance!.geo = 100;
        bool ready = false;
        using var router = new IncomingPacketRouter(fixture.Session, fixture.Coordinator,
            new ReviveLifecycleCoordinator(), fixture.Inventory, fixture.Vitals, fixture.Death,
            null, null, () => null, () => null, () => null, () => fixture.Sender,
            () => ready, () => ready, () => fixture.Transport, fixture.Session.Disconnect, () => null);
        var first = CurrencyDelta(1, 10);
        var second = CurrencyDelta(2, 5);
        router.HandleDataReceived(fixture.Transport, fixture.Transport, A, first, 0, first.Length);
        Require(router.DeferredGamePacketsCount == 1, "Save loading must defer the first wallet packet.");
        ready = true;
        fixture.Ready(A);
        router.HandleDataReceived(fixture.Transport, fixture.Transport, A, second, 0, second.Length);
        router.HandleDataReceived(fixture.Transport, fixture.Transport, A, first, 0, first.Length);
        for (uint sequence = 3; sequence <= 40; sequence++)
        {
            var more = CurrencyDelta(sequence, 1);
            router.HandleDataReceived(fixture.Transport, fixture.Transport, A, more, 0, more.Length);
        }
        Require(router.DeferredGamePacketsCount == 41 && fixture.Vitals.SharedRosaries == 100,
            "Incoming callbacks must append to the queue while a backlog remains.");
        router.DrainDeferredPackets();
        Require(router.DeferredGamePacketsCount is >= 9 and < 41, "One frame must process no more than 32 packets.");
        for (int frame = 0; frame < 41 && router.DeferredGamePacketsCount > 0; frame++)
            router.DrainDeferredPackets();
        Require(router.DeferredGamePacketsCount == 0 && fixture.Vitals.SharedRosaries == 153,
            "The old packet must be applied first and a replay must not credit it twice.");
    }

    private static void QuestReplayResumesAtRefusedBatch()
    {
        using var fixture = new Fixture(syncQuests: true);
        var quests = fixture.Quests!;
        SeedQuestJournal(quests, QuestStatePacket.MaxEntries + 1);

        int submissions = 0;
        fixture.Transport.Accept = (_, type) => type != PacketType.QuestState || ++submissions == 1;
        quests.ReplayAuthoredChanges(A);
        Require(submissions == 2 && quests.HasPendingCatchUp(A), "The second quest batch must remain pending.");
        quests.Poll();
        Require(submissions == 2, "A frame before the retry deadline must perform no sends.");

        fixture.Step(0.3f);
        fixture.Transport.Accept = (_, _) => true;
        quests.Poll();
        var attempts = fixture.Transport.Attempts.Where(a => a.Type == PacketType.QuestState).ToArray();
        Require(attempts.Length == 3 && attempts[2].Accepted && !quests.HasPendingCatchUp(A),
            "Recovery must send only the refused batch.");
        var refused = new PacketReader(attempts[1].Data);
        var retried = new PacketReader(attempts[2].Data);
        Require(QuestStatePacket.Deserialize(ref refused).Entries.Select(e => e.Key)
                .SequenceEqual(QuestStatePacket.Deserialize(ref retried).Entries.Select(e => e.Key)),
            "The retry must carry the same flag keys as the refused batch.");
    }

    private static void SeedQuestJournal(QuestStateSyncManager quests, int count)
    {
        quests.Poll();
        var field = typeof(QuestStateSyncManager).GetField("_authoredChanges",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var journal = (Dictionary<string, QuestFlagValue>)field.GetValue(quests)!;
        for (int i = 0; i < count; i++)
            journal.Add($"Quest{i:D2}", QuestFlagValue.FromBool(true));
    }

    private static void WalletReceiptRecoversAfterReconnect()
    {
        foreach (bool overflow in new[] { false, true })
        {
            var steam = new SteamP2PTransport { IsHost = true };
            using var fixture = new Fixture(transport: steam);
            fixture.Session.SessionState.AddRemotePeer(B);
            fixture.Ready(A);
            using var router = new IncomingPacketRouter(fixture.Session, fixture.Coordinator,
                new ReviveLifecycleCoordinator(), fixture.Inventory, fixture.Vitals, fixture.Death,
                null, null, () => null, () => null, () => null, () => fixture.Sender,
                () => true, () => true, () => steam, fixture.Session.Disconnect, () => null);
            steam.Accept = (peer, type) => peer != A || type != PacketType.CurrencyReceipt;
            var frame = CurrencyDelta(1, 10);
            if (overflow)
                for (int i = 0; i < 4096; i++)
                    fixture.Inventory.EnqueueCurrencyReceipt(A, Guid.NewGuid());

            router.ProcessPacket(A, frame);
            Require(fixture.Vitals.SharedRosaries == 50, "The wallet change must apply before its receipt is sent.");
            if (!overflow)
            {
                fixture.Step(29f);
                fixture.Inventory.Update();
                Require(steam.PeerFailures.Count == 0, "The receipt must retry until its deadline.");
                fixture.Step(31f);
                fixture.Inventory.Update();
            }
            Require(steam.FailedPeers.SequenceEqual(new[] { A }), "Only the peer with the failed receipt must reconnect.");

            fixture.Session.SessionState.RemoveRemotePeer(A);
            fixture.Coordinator.ResetPeerState(A);
            fixture.Session.SessionState.AddRemotePeer(A);
            steam.Accept = (_, _) => true;
            fixture.Ready(A);
            router.ProcessPacket(A, frame);
            Require(fixture.Vitals.SharedRosaries == 50, "Replaying the same wallet change must not apply it twice.");
            var receipt = steam.Attempts.Single(attempt => attempt.Type == PacketType.CurrencyReceipt && attempt.Accepted);
            var receivedReader = new PacketReader(receipt.Data);
            receivedReader.ReadHeader();
            var originalReader = new PacketReader(frame);
            Require(receivedReader.ReadGuid() == CurrencySyncPacket.Deserialize(ref originalReader).TransactionId,
                "The replay must acknowledge the original transaction.");
        }
    }

    private static byte[] CurrencyDelta(uint sequence, int amount)
    {
        var packet = new CurrencySyncPacket
        {
            Header = new PacketHeader(PacketType.CurrencySync, NetworkChannels.Currency, sequence, 0),
            Currency = CurrencyType.Rosaries,
            DeltaAmount = amount,
            TransactionId = Guid.NewGuid()
        };
        var writer = new PacketWriter(new byte[128]);
        packet.Serialize(ref writer);
        return writer.WrittenSpan.ToArray();
    }

    private static void BenchReviveStatusRequiresTransition()
    {
        using var fixture = new Fixture();
        var menu = new SilksongCoop.Mod.UI.CoopMenuUI();
        using var router = new IncomingPacketRouter(fixture.Session, fixture.Coordinator,
            new ReviveLifecycleCoordinator(), fixture.Inventory, fixture.Vitals, fixture.Death,
            null, null, () => null, () => menu, () => null, () => fixture.Sender,
            () => true, () => true, () => fixture.Transport, fixture.Session.Disconnect, () => null);

        Send(DeathEventType.LifecycleSnapshot, 2);
        Send(DeathEventType.SoloDeathOccurred, 2);
        Require(!fixture.Death.IsRemotePeerAlive(A), "The partner must be dead before testing recovery.");
        menu.StatusMessages.Clear();
        Send(DeathEventType.SoloBenchRespawn, 1);
        Require(menu.StatusMessages.Count == 0 && !fixture.Death.IsRemotePeerAlive(A),
            "A rejected stale recovery must leave status and life state untouched.");
        Send(DeathEventType.SoloBenchRespawn, 2);
        Send(DeathEventType.SoloBenchRespawn, 2);
        Require(fixture.Death.IsRemotePeerAlive(A) && menu.StatusMessages.Count == 1,
            "An accepted recovery must display one status message even if received twice.");

        void Send(DeathEventType type, uint epoch)
        {
            var packet = new DeathLifecyclePacket
            {
                Header = new PacketHeader(PacketType.PlayerDeath, NetworkChannels.Death, 0, 0),
                EventType = type,
                Epoch = epoch
            };
            var writer = new PacketWriter(new byte[128]);
            packet.Serialize(ref writer);
            router.ProcessPacket(A, writer.WrittenSpan);
        }
    }

    private static WalletSeedPacket Seed(int rosaries) => new()
    {
        Header = new PacketHeader(PacketType.WalletSeed, NetworkChannels.Currency, 0, 0),
        Rosaries = rosaries,
        Shards = 9
    };

    private static void InventoryUnlockRefusalRetriesAndDelivers()
    {
        using var fixture = new Fixture();
        fixture.Session.SessionState.AddRemotePeer(B);
        var inventory = new InventorySyncService();
        using var manager = new InventorySyncManager(
            fixture.Session,
            new DeathTestTransport(fixture.Transport),
            new InventoryTestGameplay(),
            inventory, _ => true);

        // Peer A accepts immediately; Peer B refuses once then accepts.
        bool acceptB = false;
        fixture.Transport.Accept = (peer, type) => type != PacketType.ItemUnlockSync || peer != B || acceptB;

        inventory.OnLocalItemDiscovered("hasWalljump", ItemCategory.Ability);
        Require(inventory.IsItemUnlocked("hasWalljump"), "Queued unlock must remain registered.");
        Require(inventory.HasPeerReceivedItem(A, "hasWalljump") && !inventory.HasPeerReceivedItem(B, "hasWalljump"),
            "Only the peer that accepted the send should be marked as having received the item.");
        Require(fixture.Transport.Attempts.Count(a => a.Target == A && a.Type == PacketType.ItemUnlockSync && a.Accepted) == 1,
            "Peer A must receive the unlock immediately.");

        acceptB = true;
        fixture.Step(0.3f);
        manager.Update();
        Require(inventory.HasPeerReceivedItem(B, "hasWalljump"),
            "Retry must deliver the refused unlock to Peer B.");
        Require(fixture.Transport.Attempts.Count(a => a.Target == A && a.Type == PacketType.ItemUnlockSync && a.Accepted) == 1,
            "Retry for Peer B must not duplicate to Peer A.");
        Require(fixture.Transport.Attempts.Count(a => a.Target == B && a.Type == PacketType.ItemUnlockSync && a.Accepted) == 1,
            "Peer B must receive the retried unlock once.");

        // Disconnected discovery rolls back so a later retry after reconnect is not swallowed.
        var disconnectedTransport = new DeathTestTransport(fixture.Transport);
        disconnectedTransport.SetActiveTransport(null!);
        using var offlineManager = new InventorySyncManager(
            fixture.Session,
            disconnectedTransport,
            new InventoryTestGameplay(),
            inventory, _ => true);
        inventory.OnLocalItemDiscovered("hasDoubleJump", ItemCategory.Ability);
        Require(!inventory.IsItemUnlocked("hasDoubleJump"),
            "An unqueued unlock when transport is unavailable must roll back.");

        // Session end clears pending retry queues so a new session does not send stale unlocks.
        using var resetManager = new InventorySyncManager(
            fixture.Session,
            new DeathTestTransport(fixture.Transport),
            new InventoryTestGameplay(),
            inventory, _ => true);
        fixture.Transport.Accept = (_, type) => type != PacketType.ItemUnlockSync;
        inventory.OnLocalItemDiscovered("hasNeedolin", ItemCategory.Ability);
        resetManager.OnSessionEnded();
        int sentBefore = fixture.Transport.Attempts.Count(a => a.Type == PacketType.ItemUnlockSync && a.Accepted);
        fixture.Transport.Accept = (_, _) => true;
        fixture.Step(1.0f);
        resetManager.Update();
        int sentAfter = fixture.Transport.Attempts.Count(a => a.Type == PacketType.ItemUnlockSync && a.Accepted);
        Require(sentAfter == sentBefore,
            "OnSessionEnded must clear pending unlock retries so stale packets are not sent after session teardown.");

        // Overflow disconnects the stalled Steam peer so it can recover through catch-up.
        var steam = new SilksongCoop.Mod.Networking.SteamP2PTransport { IsHost = true };
        using var overflowFixture = new Fixture(transport: steam);
        overflowFixture.Session.SessionState.AddRemotePeer(B);
        var overflowInventory = overflowFixture.InventorySync;
        using var overflowManager = new InventorySyncManager(
            overflowFixture.Session,
            new DeathTestTransport(steam),
            new InventoryTestGameplay(),
            overflowInventory, _ => true);
        steam.Accept = (peer, type) => type != PacketType.ItemUnlockSync || peer != B;
        for (int i = 0; i < 4096; i++)
            overflowInventory.OnLocalItemDiscovered($"fill:{i}", ItemCategory.Tool);
        var transaction = Guid.NewGuid();
        overflowInventory.OnLocalItemDiscovered("hasWalljump", ItemCategory.Ability, transaction);
        Require(!overflowInventory.IsTransactionProcessed(transaction) &&
                overflowInventory.HasPeerReceivedItem(A, "hasWalljump") &&
                !overflowInventory.HasPeerReceivedItem(B, "hasWalljump") && steam.FailedPeers.SequenceEqual(new[] { B }),
            "The clear peer must receive the unlock even when the stalled peer reaches its queue limit.");
        overflowManager.RemovePeer(B);
        overflowFixture.Session.SessionState.RemoveRemotePeer(B);
        overflowFixture.Coordinator.ResetPeerState(B);
        overflowFixture.Session.SessionState.AddRemotePeer(B);
        steam.Accept = (_, _) => true;
        overflowFixture.Ready(B);
        Require(overflowInventory.HasPeerReceivedItem(B, "hasWalljump"),
            "The handshake must send the saved unlock to the reconnecting peer.");
        var deliveries = overflowFixture.InventoryAttempts().Where(attempt => attempt.Accepted).ToArray();
        Require(deliveries.Select(attempt => attempt.Target).SequenceEqual(new[] { A, B }),
            "The snapshot must recover the unlock without sending it to the healthy peer again.");
        foreach (var attempt in deliveries)
        {
            var reader = new PacketReader(attempt.Data);
            var packet = ItemUnlockPacket.Deserialize(ref reader);
            Require(packet.Category == ItemCategory.Ability && packet.TransactionId == transaction,
                "The original delivery and the snapshot must keep the same category and GUID.");
        }
    }

    private static void QuestGuestFlagIncludedForNewPeer()
    {
        QuestGuestFlagIncludedForNewPeer(hostStage: 0);
        QuestGuestFlagIncludedForNewPeer(hostStage: 3);
        QuestGuestFlagIncludedForNewPeer(hostStage: 5);
    }

    private static void QuestGuestFlagIncludedForNewPeer(int hostStage)
    {
        using var fixture = new Fixture();
        PlayerData.instance!.QuestSampleComplete = hostStage > 0;
        PlayerData.instance.QuestSampleStage = hostStage;
        fixture.Transport.ConnectedPeers = new[] { A };
        var plugin = new SilksongCoopPlugin { SessionState = fixture.Session.SessionState, ActiveTransport = fixture.Transport };
        var quests = new QuestStateSyncManager(plugin, _ => true);

        // Guest A completes both a bool quest flag and an int quest stage and sends them to Host.
        quests.ApplyRemote(new QuestStatePacket
        {
            Header = new PacketHeader(PacketType.QuestState, NetworkChannels.World, 1, 0),
            Count = 2,
            Entries = new[]
            {
                new QuestFlagEntry { Kind = QuestFlagKind.Bool, Key = nameof(PlayerData.QuestSampleComplete), BoolValue = true },
                new QuestFlagEntry { Kind = QuestFlagKind.Int, Key = nameof(PlayerData.QuestSampleStage), IntValue = 3 }
            }
        });
        Require(PlayerData.instance!.QuestSampleComplete && PlayerData.instance.QuestSampleStage == Math.Max(3, hostStage),
            "Host must apply the guest's quest progress without rolling back its save.");

        // Guest A leaves and a new Guest B joins.
        quests.RemovePeer(A);
        fixture.Session.SessionState.RemoveRemotePeer(A);
        fixture.Session.SessionState.AddRemotePeer(B);
        fixture.Transport.ConnectedPeers = new[] { B };

        quests.ReplayAuthoredChanges(B);
        var sent = fixture.Transport.Attempts.Single(a => a.Target == B && a.Type == PacketType.QuestState && a.Accepted);
        var reader = new PacketReader(sent.Data);
        var replayed = QuestStatePacket.Deserialize(ref reader);
        Require(replayed.Count == 2 &&
            replayed.Entries.Any(e => e.Key == nameof(PlayerData.QuestSampleComplete) && e.BoolValue) &&
            replayed.Entries.Any(e => e.Key == nameof(PlayerData.QuestSampleStage) && e.IntValue == 3),
            "New Guest B must receive the guest-completed quest flags from the host.");
    }

    private static void GuestBenchIncludedForNewPeer()
    {
        using var fixture = new Fixture();
        fixture.Coordinator.BroadcastBenchCheckpoint(Checkpoint("BenchOld"));
        fixture.Ready(A);
        fixture.Coordinator.HandleBenchCheckpoint(A, Checkpoint("BenchNew"));
        fixture.Session.SessionState.RemoveRemotePeer(A);
        fixture.Coordinator.ResetPeerState(A);
        fixture.Session.SessionState.AddRemotePeer(B);
        fixture.Ready(B);

        var delivered = fixture.Transport.Attempts.Single(a =>
            a.Target == B && a.Type == PacketType.BenchCheckpointSync && a.Accepted);
        var reader = new PacketReader(delivered.Data);
        Require(BenchCheckpointSyncPacket.Deserialize(ref reader).RespawnMarker == "BenchNew",
            "The host must replay the guest checkpoint even if its scene has yet to load locally.");
    }

    private static void LocalBenchClearsDeferredRemoteBench()
    {
        using var fixture = new Fixture();
        var roomB = new Scene(true, "RoomB");
        var roomA = new Scene(true, "RoomA");
        GameManager.instance = new GameManager();
        var prevMarkers = RespawnMarker.Markers;
        try
        {
            // Local player starts in RoomB and receives a remote bench checkpoint for RoomA (deferred).
            SceneManager.ActiveScene = roomB;
            RespawnMarker.Markers = new[]
            {
                new RespawnMarker { name = "BenchB", gameObject = new RespawnMarker.MarkerObject { scene = roomB } }
            };
            fixture.Coordinator.HandleBenchCheckpoint(A, new BenchCheckpointSyncPacket
            {
                Header = new PacketHeader(PacketType.BenchCheckpointSync, NetworkChannels.Death, 0, 0),
                SceneName = "RoomA",
                RespawnMarker = "BenchA",
                SpawnType = 1,
                FacingRight = true
            });

            // Local player rests at BenchB in RoomB.
            PlayerData.instance!.SetBenchRespawn("BenchB", "RoomB", 1, true);
            fixture.Coordinator.BroadcastBenchCheckpoint(new BenchCheckpointSyncPacket
            {
                Header = new PacketHeader(PacketType.BenchCheckpointSync, NetworkChannels.Death, 0, 0),
                SceneName = "RoomB",
                RespawnMarker = "BenchB",
                SpawnType = 1,
                FacingRight = true
            });

            // Local player enters RoomA: the stale deferred BenchA must NOT overwrite BenchB.
            SceneManager.ActiveScene = roomA;
            RespawnMarker.Markers = new[]
            {
                new RespawnMarker { name = "BenchA", gameObject = new RespawnMarker.MarkerObject { scene = roomA } }
            };
            fixture.Step(1.0f);
            Require(PlayerData.instance.BenchRespawnMarker == "BenchB",
                "Stale deferred bench from RoomA must not overwrite newer local BenchB.");
        }
        finally
        {
            RespawnMarker.Markers = prevMarkers;
            GameManager.instance = null;
            SceneManager.ActiveScene = new Scene(false, string.Empty);
        }
    }

    private static void RouterForwardsSenderToDesyncDetector()
    {
        using var fixture = new Fixture();
        fixture.Session.SessionState.AddRemotePeer(B);
        NetworkPeerId elsewhere = new(4);
        fixture.Session.SessionState.AddRemotePeer(elsewhere);
        var clones = new SilksongCoop.Mod.Clones.RemoteHornetSpawner { IsInScene = peer => peer != elsewhere };
        var bus = new EventBus();
        var detector = new DesyncDetector(bus) { ReportCooldownSeconds = 0f };
        var detected = new List<DesyncDetector.DesyncDetectedEvent>();
        bus.Subscribe<DesyncDetector.DesyncDetectedEvent>(e => detected.Add(e));

        using var router = new IncomingPacketRouter(fixture.Session, fixture.Coordinator,
            new ReviveLifecycleCoordinator(), fixture.Inventory, fixture.Vitals, fixture.Death,
            null, null, () => clones, () => null, () => null, () => fixture.Sender,
            () => true, () => true, () => fixture.Transport, fixture.Session.Disconnect, () => detector);

        byte[] frameA = new byte[DesyncChecksumFrame.FrameSize];
        DesyncChecksumFrame.Write(frameA, 12u, 0xBAD00001u);
        byte[] frameB = new byte[DesyncChecksumFrame.FrameSize];
        DesyncChecksumFrame.Write(frameB, 12u, 0x600D0001u);

        router.ProcessPacket(elsewhere, frameA);
        router.ProcessPacket(A, frameA);
        router.ProcessPacket(B, frameB);
        detector.Update(1.0f, 0x600D0001u, 12u);

        Require(detected.Count == 1 && detected[0].RemoteChecksum == "BAD00001",
            "The router must compare both same-scene guests and ignore the guest in another scene.");
    }

    private static void DiagnosticsPreservesCompletedSession()
    {
        using var fixture = new Fixture();
        var session = fixture.Session.SessionState;
        var diagnostics = new NetworkDiagnostics { SessionState = session };
        diagnostics.OnSessionStarted();
        using var router = new IncomingPacketRouter(fixture.Session, fixture.Coordinator,
            new ReviveLifecycleCoordinator(), fixture.Inventory, fixture.Vitals, fixture.Death,
            null, null, () => throw new FormatException("Test handler failure"), () => null,
            () => diagnostics, () => fixture.Sender, () => true, () => true,
            () => fixture.Transport, fixture.Session.Disconnect, () => null);

        byte[] truncated = new byte[PacketHeader.HeaderSize];
        var header = new PacketHeader(PacketType.VitalsSync, NetworkChannels.Vitals, 0, NetworkClock.NowMs);
        var writer = new PacketWriter(truncated);
        writer.WriteHeader(header);
        router.ProcessPacket(A, truncated);
        byte[] checksum = new byte[DesyncChecksumFrame.FrameSize];
        DesyncChecksumFrame.Write(checksum, 1u, 42u);
        router.ProcessPacket(A, checksum);

        fixture.Transport.ConnectedPeers = new[] { A, B };
        fixture.Transport.Accept = (peer, _) => peer == B;
        bool accepted = PacketSender.SendPayload(fixture.Transport, null, truncated, truncated.Length,
            DeliveryMethod.Unreliable, NetworkChannels.Vitals, diagnostics);
        Require(!accepted && fixture.Transport.Attempts.Count == 2 && session.SentPackets == 1 &&
            session.SentBytes == (ulong)truncated.Length, "Partial broadcast counted refused or missed accepted sends");

        diagnostics.Update(2f);
        diagnostics.OnSessionEnded();
        diagnostics.OnSessionEnded();
        var snapshot = diagnostics.ExportSnapshot();
        Require(snapshot.Contains("scope=last_completed") && snapshot.Contains("rejected=1 decode_errors=1 handler_errors=1"),
            "The completed snapshot lost counters or counted a handler exception as a decode failure.");
        diagnostics.OnSessionStarted();
        Require(diagnostics.RejectedPackets == 0 && diagnostics.ExportSnapshot().Contains("scope=active"),
            "A new session inherited the previous diagnostic counters.");
    }

    private static void KeypadEnterMapsToNumpadEnterKey()
    {
        Require(KeybindManager.MapKeyCodeToInputSystemProperty(KeyCode.KeypadEnter) == "numpadEnterKey",
            "KeypadEnter must map to numpadEnterKey.");
        Require(KeybindManager.MapKeyCodeToInputSystemProperty(KeyCode.Return) == "enterKey",
            "Return must map to enterKey.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class Fixture : IDisposable
    {
        public TestSession Session { get; } = new();
        public VitalsSyncService Vitals { get; } = new();
        public DeathLifecycleCoordinator Death { get; } = new();
        public VitalsSyncManager Sender { get; } = new();
        public InventorySyncService InventorySync { get; } = new();
        public InventoryApplicationCoordinator Inventory { get; }
        public TestTransport Transport { get; }
        public PeerHandshakeCoordinator Coordinator { get; }
        public QuestStateSyncManager? Quests { get; }
        public List<DisconnectReason> Disconnects { get; } = new();
        public SaveSharing Sharing { get; }

        public Fixture(bool host = true, TestTransport? transport = null, bool syncQuests = false,
            SilksongCoop.Mod.State.EnemySyncController? enemy = null, SaveSharing? sharing = null)
        {
            Sharing = sharing ?? (SaveSharing.Currency | SaveSharing.Inventory |
                (syncQuests ? SaveSharing.QuestFlags : SaveSharing.None));
            Time.unscaledTime = 0;
            PlayerData.instance = new();
            PlayerData.instance.SetBool("hasWalljump", true);
            SceneData.instance = new();
            SilksongCoopPlugin.Warnings.Clear();
            Transport = transport ?? new TestTransport { IsHost = host };
            if (host)
                Session.SessionState.SetHosting(Transport.LocalPeerId, "room");
            else
                Session.SessionState.SetConnecting(Transport.LocalPeerId, "room");
            Session.SessionState.SetConnected(A);
            if (syncQuests)
                Quests = new QuestStateSyncManager(new SilksongCoopPlugin
                {
                    SessionState = Session.SessionState,
                    ActiveTransport = Transport,
                    SessionSaveSharing = Sharing
                }, _ => true);
            Inventory = new InventoryApplicationCoordinator(Session, InventorySync, Vitals, () => Transport, () => null);
            InventorySync.RemotePeerItemResultApplier = Inventory.ApplyRemoteItemUnlockWithResult;
            Coordinator = new PeerHandshakeCoordinator(Session, Vitals, Death,
                InventorySync, Quests, enemy, new ReviveLifecycleCoordinator(), Inventory,
                () => Sender, () => Transport, () => null, () => true, reason =>
                {
                    Disconnects.Add(reason);
                    Session.Disconnect(reason);
                }, () => Sharing);
        }

        public Guid Ready(NetworkPeerId peer)
        {
            Guid saveInstance = Guid.NewGuid();
            Coordinator.HandlePeerReady(peer, saveInstance, Sharing);
            if ((Sharing & SaveSharing.QuestFlags) != 0)
                Coordinator.HandlePeerReady(peer, saveInstance, Sharing, NetworkChannels.World);
            return saveInstance;
        }

        public void Step(float now)
        {
            Time.unscaledTime = now;
            Coordinator.Update();
        }

        public TestTransport.Attempt[] Markers(NetworkPeerId target) =>
            Transport.Attempts.Where(a => a.Target == target && a.Type == PacketType.CatchUpComplete &&
                PacketHeader.ReadFrom(a.Data).ChannelId == NetworkChannels.Currency).ToArray();

        public TestTransport.Attempt[] InventoryAttempts() => Transport.Attempts.Where(attempt =>
        {
            if (attempt.Type != PacketType.ItemUnlockSync) return false;
            var reader = new PacketReader(attempt.Data);
            return ItemUnlockPacket.Deserialize(ref reader).ItemId == "hasWalljump";
        }).ToArray();

        public void Dispose()
        {
            InventorySync.RemotePeerItemResultApplier = null;
            Coordinator.Dispose();
            Inventory.Dispose();
            PlayerData.instance = null;
        }
    }
}
