using System;
using System.Linq;
using BepInEx.Configuration;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Progression;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using SilksongCoop.Core.State;
using SilksongCoop.Mod.Coordinators;
using SilksongCoop.Mod.Settings;
using SilksongCoop.Mod.State;
using UnityEngine.SceneManagement;

internal static partial class Program
{
    private static void CurrencySharingDisabled()
    {
        using var fixture = new Fixture(host: false, sharing: SaveSharing.Inventory);
        fixture.Ready(A);
        using var router = MakeSharingRouter(fixture);
        router.ProcessPacket(A, CurrencyDelta(1, 25));
        Receive(router, Seed(900).CreateChunks().Single());
        Receive(router, new CurrencyReceiptPacket
        {
            Header = new PacketHeader(PacketType.CurrencyReceipt, NetworkChannels.Currency, 0, 0),
            TransactionId = Guid.NewGuid()
        });
        Require(fixture.Vitals.SharedRosaries == 40 && !fixture.Coordinator.AwaitingWalletSeed,
            "A disabled guest must ignore both a remote delta and wallet seed.");
        Require(fixture.Sender.ReceivedReceipts.Count == 0 &&
            fixture.Transport.Attempts.All(attempt => attempt.Type != PacketType.CurrencyReceipt),
            "Disabled currency must neither handle nor send a receipt.");
    }

    private static void DisabledWalletReconnect()
    {
        using var fixture = new Fixture(sharing: SaveSharing.None);
        Guid peerSave = fixture.Ready(A);
        fixture.Coordinator.ResetPeerState(A);
        fixture.Coordinator.HandlePeerReady(A, peerSave, fixture.Sharing);
        fixture.Step(0.5f);
        Require(fixture.Sender.Calls.Count == 0 && fixture.Sender.Enabled.Count == 0 &&
            fixture.Transport.Attempts.All(attempt => attempt.Type != PacketType.CurrencySync),
            "A matching disabled peer must not get a seed or currency journal on same-save reconnect.");
    }

    private static void InventorySharingDisabled()
    {
        using var fixture = new Fixture(sharing: SaveSharing.Currency);
        fixture.Ready(A);
        using var router = MakeSharingRouter(fixture);
        Receive(router, InventoryUnlock());
        Receive(router, new VitalsSyncPacket
        {
            Header = new PacketHeader(PacketType.VitalsSync, NetworkChannels.Vitals, 1, 0),
            CurrentHealth = 4, CurrentSilk = 9, MaxHealth = 9, MaxSilkSpools = 18, NeedleUpgradeLevel = 2
        });
        Require(!fixture.InventorySync.IsItemUnlocked("hasDoubleJump") &&
            fixture.Transport.Attempts.All(attempt => attempt.Type != PacketType.ItemUnlockSync) &&
            PlayerData.instance!.maxHealthBase == 5 && PlayerData.instance.silkMax == 9 &&
            PlayerData.instance.nailUpgrades == 0 && fixture.Vitals.SharedNeedleUpgradeLevel == 0,
            "Disabled inventory must block unlocks, initial inventory and permanent upgrades.");
        Require(fixture.Vitals.TryGetRemoteVitals(A, out var remote) && remote.Health == 4 &&
            remote.NeedleUpgradeLevel == 2, "Remote vitals must still reach the HUD and gameplay.");
    }

    private static void InventoryAppliesOnce()
    {
        using var fixture = new Fixture(sharing: SaveSharing.Inventory);
        using var router = MakeSharingRouter(fixture);
        var unlock = InventoryUnlock();
        int applied = 0;
        fixture.InventorySync.OnRemoteItemUnlocked += (_, _) => applied++;
        Receive(router, unlock);
        Require(applied == 0, "Inventory must wait for matching consent.");
        fixture.Ready(A);
        Receive(router, unlock);
        Receive(router, unlock);
        Require(applied == 1 && fixture.InventorySync.IsItemUnlocked(unlock.ItemId),
            "An enabled guest unlock must apply once.");
        Require(fixture.InventoryAttempts().Any(attempt => attempt.Accepted),
            "Matching peers must receive initial inventory when enabled.");
    }

    private static ItemUnlockPacket InventoryUnlock() => new()
    {
        Header = new PacketHeader(PacketType.ItemUnlockSync, NetworkChannels.Currency, 1, 0),
        ItemId = "hasDoubleJump",
        Category = ItemCategory.Ability,
        TransactionId = Guid.NewGuid()
    };

    private static void LegacyQuestOptInIgnored()
    {
        var config = new ConfigFile();
        config.Bind("Gameplay", "SyncQuestFlags", true, "Legacy setting");
        var settings = SaveSharingConfiguration.Bind(config);
        Require(!settings.Currency.Value && !settings.Inventory.Value && !settings.QuestFlags.Value &&
            !settings.BackupAcknowledgment.Value, "All v15 defaults must remain off with the legacy opt-in.");
        config.Bind("SaveSharing", "SyncQuestFlags", false, "v15 setting").Value = true;
        Require(SaveSharingConfiguration.Bind(config).QuestFlags.Value,
            "Only the new quest setting should opt in.");
    }

    private static void QuestSharingPolicy()
    {
        var quest = new QuestStatePacket
        {
            Header = new PacketHeader(PacketType.QuestState, NetworkChannels.World, 1, 0),
            Count = 1,
            Entries = new[]
            {
                new QuestFlagEntry { Kind = QuestFlagKind.Bool, Key = nameof(PlayerData.QuestSampleComplete), BoolValue = true }
            }
        };
        using (var disabled = new Fixture(syncQuests: true, sharing: SaveSharing.None))
        {
            disabled.Ready(A);
            using var router = MakeSharingRouter(disabled);
            Receive(router, quest);
            disabled.Quests!.ReplayAuthoredChanges(A);
            Require(!PlayerData.instance!.QuestSampleComplete &&
                disabled.Transport.Attempts.All(attempt => attempt.Type != PacketType.QuestState),
                "Disabled quests must not apply or send quest flags.");
        }

        using var enabled = new Fixture(syncQuests: true, sharing: SaveSharing.QuestFlags);
        enabled.Ready(A);
        using var enabledRouter = MakeSharingRouter(enabled);
        var unrelated = quest;
        unrelated.Entries = new[]
        {
            new QuestFlagEntry { Kind = QuestFlagKind.Bool, Key = nameof(PlayerData.UnrelatedSaveFlag), BoolValue = true }
        };
        Receive(enabledRouter, unrelated);
        Receive(enabledRouter, quest);
        Require(PlayerData.instance!.QuestSampleComplete && !PlayerData.instance.UnrelatedSaveFlag,
            "Quest opt-in must only apply allowlisted fields.");
    }

    private static void WorldSharingIndependent()
    {
        var world = new EnemySyncController();
        using var fixture = new Fixture(host: false, sharing: SaveSharing.None);
        using var router = MakeSharingRouter(fixture, world);
        fixture.Ready(A);
        var previousScene = SceneManager.ActiveScene;
        var previousManager = GameManager.instance;
        var previousMarkers = RespawnMarker.Markers;
        var scene = SceneManager.ActiveScene = new Scene(true, "Room");
        GameManager.instance = new GameManager();
        RespawnMarker.Markers = new[]
        {
            new RespawnMarker { name = "Bench", gameObject = new RespawnMarker.MarkerObject { scene = scene } }
        };
        try
        {
            Receive(router, Checkpoint("Bench"));
            Receive(router, new WorldEventPacket
            {
                Header = new PacketHeader(PacketType.WorldEvent, NetworkChannels.World, 0, 0),
                OriginPeerId = A.Value, OriginScene = "Room", ObjectKey = 1, EventType = WorldEventType.GateOpened
            });
            Guid token = fixture.Coordinator.WalletSaveInstance;
            fixture.Coordinator.HandleCatchUpComplete(A, token, NetworkChannels.Death);
            fixture.Coordinator.HandleCatchUpComplete(A, token, NetworkChannels.World);
            Require(fixture.Coordinator.IsPeerReady(A) && world.AppliedWorldEvents.Count == 1 &&
                PlayerData.instance!.BenchRespawnMarker == "Bench",
                "World and checkpoint packets must still apply. Readiness must not wait for disabled currency.");
        }
        finally
        {
            SceneManager.ActiveScene = previousScene;
            GameManager.instance = previousManager;
            RespawnMarker.Markers = previousMarkers;
        }
    }

    private static void UdpSharingMismatch()
    {
        using var fixture = new Fixture(sharing: SaveSharing.Currency);
        using var router = MakeSharingRouter(fixture);
        var ready = new PeerReadyPacket
        {
            Header = new PacketHeader(PacketType.PeerReady, NetworkChannels.Currency, 1, 0),
            SaveInstance = Guid.NewGuid(), Sharing = SaveSharing.None
        };
        Receive(router, ready);
        Receive(router, ready);
        Require(fixture.Disconnects.SequenceEqual(new[] { DisconnectReason.SaveSharingMismatch }) &&
            !fixture.Session.SessionState.IsConnected && fixture.Sender.Calls.Count == 0,
            "UDP mismatch must break the session once before wallet catch-up.");
    }

    private static void ConflictingWorldConsent()
    {
        var steam = new SilksongCoop.Mod.Networking.SteamP2PTransport { IsHost = true };
        using var fixture = new Fixture(transport: steam, sharing: SaveSharing.QuestFlags);
        using var router = MakeSharingRouter(fixture);
        var packet = new PeerReadyPacket
        {
            Header = new PacketHeader(PacketType.PeerReady, NetworkChannels.Currency, 0, 0),
            SaveInstance = Guid.NewGuid(), Sharing = SaveSharing.QuestFlags
        };
        Receive(router, packet);
        Require(fixture.Coordinator.CanShareWith(A, SaveSharing.QuestFlags) &&
            !fixture.Coordinator.CanReceiveSharing(A, SaveSharing.QuestFlags),
            "The Currency copy cannot authorize incoming World quest data.");
        packet.Header = new PacketHeader(PacketType.PeerReady, NetworkChannels.World, 0, 0);
        packet.Sharing = SaveSharing.None;
        Receive(router, packet);
        Require(steam.PeerFailures.SequenceEqual(new[] { (A, DisconnectReason.SaveSharingMismatch) }) &&
            !fixture.Coordinator.CanShareWith(A, SaveSharing.QuestFlags),
            "A conflicting World copy must revoke sharing and reject only the affected peer.");
    }

    private static void MarkersWaitForWalletSeed()
    {
        using var fixture = new Fixture(host: false, sharing: SaveSharing.Currency);
        fixture.Ready(A);
        using var router = MakeSharingRouter(fixture);
        Guid token = fixture.Coordinator.WalletSaveInstance;
        fixture.Coordinator.HandleCatchUpComplete(A, token, NetworkChannels.Currency);
        fixture.Coordinator.HandleCatchUpComplete(A, token, NetworkChannels.Death);
        fixture.Coordinator.HandleCatchUpComplete(A, token, NetworkChannels.World);
        Require(!fixture.Coordinator.IsPeerReady(A), "Completion markers cannot substitute for an applied seed.");

        Receive(router, Seed(90).CreateChunks().Single());
        Receive(router, Seed(900).CreateChunks().Single());
        fixture.Step(0.5f);
        Require(fixture.Coordinator.IsPeerReady(A) && fixture.Vitals.SharedRosaries == 90,
            "The first valid wallet seed should complete catch-up exactly once.");
    }

    private static void StaleSaveCannotBecomeReady()
    {
        using var fixture = new Fixture(sharing: SaveSharing.None);
        Guid remote = fixture.Ready(A);
        Guid stale = fixture.Coordinator.WalletSaveInstance;
        fixture.Coordinator.ResetPeerReadiness();
        PlayerData.instance = new PlayerData();
        fixture.Coordinator.HandlePeerReady(A, remote, fixture.Sharing);
        Guid current = fixture.Coordinator.WalletSaveInstance;
        Require(current != stale, "A new local save must get a different catch-up token.");
        fixture.Coordinator.HandleCatchUpComplete(A, stale, NetworkChannels.Death);
        fixture.Coordinator.HandleCatchUpComplete(A, stale, NetworkChannels.World);
        Require(!fixture.Coordinator.IsPeerReady(A), "Obsolete markers must not finish the new save's handshake.");
        fixture.Coordinator.HandleCatchUpComplete(A, current, NetworkChannels.Death);
        fixture.Coordinator.HandleCatchUpComplete(A, current, NetworkChannels.World);
        Require(fixture.Coordinator.IsPeerReady(A), "Current markers must finish catch-up.");
    }

    private static void FailedLocalCurrencyWriteWithholdsReceipt()
    {
        using var fixture = new Fixture(host: false, sharing: SaveSharing.Currency);
        bool allowWrite = false;
        fixture.Vitals.LocalCurrencyWriter = (_, _) => allowWrite ? CurrencyWriteStatus.Applied : CurrencyWriteStatus.Failed;
        fixture.Ready(A);
        using var router = MakeSharingRouter(fixture);
        var frame = CurrencyDelta(1, 25);

        router.ProcessPacket(A, frame);
        Require(fixture.Vitals.SharedRosaries == 40 &&
            fixture.Transport.Attempts.All(a => a.Type != PacketType.CurrencyReceipt),
            "Failed local save write must neither mutate shared wallet nor emit a receipt.");

        allowWrite = true;
        router.ProcessPacket(A, frame);
        Require(fixture.Vitals.SharedRosaries == 65 &&
            fixture.Transport.Attempts.Count(a => a.Type == PacketType.CurrencyReceipt && a.Accepted) == 1,
            "Retry after local write recovery must apply once and issue one receipt.");

        router.ProcessPacket(A, frame);
        Require(fixture.Vitals.SharedRosaries == 65 &&
            fixture.Transport.Attempts.Count(a => a.Type == PacketType.CurrencyReceipt && a.Accepted) == 2,
            "Duplicate replay after apply must not double-credit and may re-acknowledge.");
    }

    private static void InitialJoinDoesNotSwapFragments()
    {
        var previousHero = HeroController.instance;
        var previousScene = SceneData.instance;
        var previousPd = PlayerData.instance;
        HeroController.instance = new HeroController();
        try
        {
            var hostPd = new PlayerData { maxHealthBase = 5, heartPieces = 3, silkMax = 9, silkSpoolParts = 1 };
            var hostScene = new SceneData();
            var guestPd = new PlayerData { maxHealthBase = 5, heartPieces = 1, silkMax = 9, silkSpoolParts = 0 };
            var guestScene = new SceneData();

            PlayerData.instance = hostPd;
            SceneData.instance = hostScene;
            using var host = new Fixture(host: true, sharing: SaveSharing.Inventory);
            using var hostRouter = MakeSharingRouter(host);

            PlayerData.instance = guestPd;
            SceneData.instance = guestScene;
            using var guest = new Fixture(host: false, sharing: SaveSharing.Inventory);
            using var guestRouter = MakeSharingRouter(guest);

            SyncTwoInventoryInstances(host, hostRouter, hostPd, hostScene, guest, guestRouter, guestPd, guestScene, out int hostSent, out int guestSent);

            Require(hostPd.maxHealthBase == 5 && hostPd.heartPieces == 3 && hostPd.silkMax == 9 && hostPd.silkSpoolParts == 1,
                "Initial join must not lower or swap host's local fragments.");
            Require(guestPd.maxHealthBase == 5 && guestPd.heartPieces == 3 && guestPd.silkMax == 9 && guestPd.silkSpoolParts == 1,
                "Initial join must converge guest upward without swapping fragments.");
        }
        finally
        {
            HeroController.instance = previousHero;
            SceneData.instance = previousScene;
            PlayerData.instance = previousPd;
        }
    }

    private static void FragmentOverflowAndParallelPickupsConverge()
    {
        var previousHero = HeroController.instance;
        var previousScene = SceneData.instance;
        var previousPd = PlayerData.instance;
        HeroController.instance = new HeroController();
        try
        {
            // Both start with 3 pre-mod heart pieces and 1 pre-mod silk spool part.
            var hostPd = new PlayerData { maxHealthBase = 5, heartPieces = 3, silkMax = 9, silkSpoolParts = 1 };
            var hostScene = new SceneData();
            var guestPd = new PlayerData { maxHealthBase = 5, heartPieces = 3, silkMax = 9, silkSpoolParts = 1 };
            var guestScene = new SceneData();

            PlayerData.instance = hostPd;
            SceneData.instance = hostScene;
            using var host = new Fixture(host: true, sharing: SaveSharing.Inventory);
            using var hostRouter = MakeSharingRouter(host);

            PlayerData.instance = guestPd;
            SceneData.instance = guestScene;
            using var guest = new Fixture(host: false, sharing: SaveSharing.Inventory);
            using var guestRouter = MakeSharingRouter(guest);

            SyncTwoInventoryInstances(host, hostRouter, hostPd, hostScene, guest, guestRouter, guestPd, guestScene, out int hostSent, out int guestSent);

            // Parallel pickups on BOTH instances, each overflowing 3->4->0 (mask) and 1->2->0 (silk)!
            PlayerData.instance = hostPd;
            SceneData.instance = hostScene;
            host.Inventory.NoteLocalFragment(hostPd, health: true, previous: 3, current: 4, source: 0xAAAA000000000001UL);
            hostPd.heartPieces = 0;
            hostPd.maxHealthBase = 6;
            host.Inventory.NoteLocalHealthUpgrade(1);
            host.Inventory.NoteLocalFragment(hostPd, health: false, previous: 1, current: 2, source: 0xBBBB000000000001UL);
            hostPd.silkSpoolParts = 0;
            hostPd.silkMax = 10;
            host.Inventory.NoteLocalSilkUpgrade(1);

            PlayerData.instance = guestPd;
            SceneData.instance = guestScene;
            guest.Inventory.NoteLocalFragment(guestPd, health: true, previous: 3, current: 4, source: 0xAAAA000000000002UL);
            guestPd.heartPieces = 0;
            guestPd.maxHealthBase = 6;
            guest.Inventory.NoteLocalHealthUpgrade(1);
            guest.Inventory.NoteLocalFragment(guestPd, health: false, previous: 1, current: 2, source: 0xBBBB000000000002UL);
            guestPd.silkSpoolParts = 0;
            guestPd.silkMax = 10;
            guest.Inventory.NoteLocalSilkUpgrade(1);

            PumpTwoInventoryInstances(host, hostRouter, hostPd, hostScene, guest, guestRouter, guestPd, guestScene, ref hostSent, ref guestSent);

            // Both collected 1 distinct keyed heart piece (on top of 3 shared baseline = 5 -> 6 masks, 1 piece)
            // and 1 distinct keyed silk part (on top of 1 shared baseline = 3 -> 10 silkMax, 1 spool part).
            Require(hostPd.maxHealthBase == 6 && hostPd.heartPieces == 1 &&
                guestPd.maxHealthBase == 6 && guestPd.heartPieces == 1,
                $"Parallel heart overflow pickups failed to converge: host=({hostPd.maxHealthBase},{hostPd.heartPieces}) guest=({guestPd.maxHealthBase},{guestPd.heartPieces}).");
            Require(hostPd.silkMax == 10 && hostPd.silkSpoolParts == 1 &&
                guestPd.silkMax == 10 && guestPd.silkSpoolParts == 1,
                $"Parallel silk overflow pickups failed to converge: host=({hostPd.silkMax},{hostPd.silkSpoolParts}) guest=({guestPd.silkMax},{guestPd.silkSpoolParts}).");
        }
        finally
        {
            HeroController.instance = previousHero;
            SceneData.instance = previousScene;
            PlayerData.instance = previousPd;
        }
    }

    private static void StaleFragmentSnapshotIgnored()
    {
        var previousHero = HeroController.instance;
        var previousScene = SceneData.instance;
        var previousPd = PlayerData.instance;
        HeroController.instance = new HeroController();
        try
        {
            var hostPd = new PlayerData { maxHealthBase = 6, heartPieces = 2, silkMax = 10, silkSpoolParts = 1 };
            var hostScene = new SceneData();
            PlayerData.instance = hostPd;
            SceneData.instance = hostScene;
            using var host = new Fixture(host: true, sharing: SaveSharing.Inventory);
            using var hostRouter = MakeSharingRouter(host);
            host.Ready(A);

            // Stale baseline snapshot lower than host progress + invalid negative/oversized baseline.
            Receive(hostRouter, new ItemUnlockPacket
            {
                Header = new PacketHeader(PacketType.ItemUnlockSync, NetworkChannels.Currency, 1, 0),
                ItemId = "heartFragmentBase:1",
                Category = ItemCategory.KeyItem,
                TransactionId = Guid.NewGuid()
            });
            Receive(hostRouter, new ItemUnlockPacket
            {
                Header = new PacketHeader(PacketType.ItemUnlockSync, NetworkChannels.Currency, 2, 0),
                ItemId = "heartFragmentBase:999999",
                Category = ItemCategory.KeyItem,
                TransactionId = Guid.NewGuid()
            });
            Receive(hostRouter, new ItemUnlockPacket
            {
                Header = new PacketHeader(PacketType.ItemUnlockSync, NetworkChannels.Currency, 3, 0),
                ItemId = "heartFragment:nothex",
                Category = ItemCategory.KeyItem,
                TransactionId = Guid.NewGuid()
            });

            Require(hostPd.maxHealthBase == 6 && hostPd.heartPieces == 2,
                "Stale or malformed fragment packets must not alter local progression.");
        }
        finally
        {
            HeroController.instance = previousHero;
            SceneData.instance = previousScene;
            PlayerData.instance = previousPd;
        }
    }

    private static void SyncTwoInventoryInstances(
        Fixture host, IncomingPacketRouter hostRouter, PlayerData hostPd, SceneData hostScene,
        Fixture guest, IncomingPacketRouter guestRouter, PlayerData guestPd, SceneData guestScene,
        out int hostSent, out int guestSent)
    {
        hostSent = 0;
        guestSent = 0;
        PumpTwoInventoryInstances(host, hostRouter, hostPd, hostScene, guest, guestRouter, guestPd, guestScene, ref hostSent, ref guestSent);
    }

    private static void PumpTwoInventoryInstances(
        Fixture host, IncomingPacketRouter hostRouter, PlayerData hostPd, SceneData hostScene,
        Fixture guest, IncomingPacketRouter guestRouter, PlayerData guestPd, SceneData guestScene,
        ref int hostSent, ref int guestSent)
    {
        for (int round = 0; round < 6; round++)
        {
            PlayerData.instance = hostPd;
            SceneData.instance = hostScene;
            host.Step(0.3f * (round + 1));
            host.Coordinator.Update();
            host.Inventory.Update();
            while (hostSent < host.Transport.Attempts.Count)
            {
                var attempt = host.Transport.Attempts[hostSent++];
                if (!attempt.Accepted) continue;
                PlayerData.instance = guestPd;
                SceneData.instance = guestScene;
                guestRouter.ProcessPacket(A, attempt.Data);
            }

            PlayerData.instance = guestPd;
            SceneData.instance = guestScene;
            guest.Step(0.3f * (round + 1));
            guest.Coordinator.Update();
            guest.Inventory.Update();
            while (guestSent < guest.Transport.Attempts.Count)
            {
                var attempt = guest.Transport.Attempts[guestSent++];
                if (!attempt.Accepted) continue;
                PlayerData.instance = hostPd;
                SceneData.instance = hostScene;
                hostRouter.ProcessPacket(A, attempt.Data);
            }
        }
    }

    private static IncomingPacketRouter MakeSharingRouter(Fixture fixture, EnemySyncController? enemy = null) =>
        new(fixture.Session, fixture.Coordinator, new ReviveLifecycleCoordinator(), fixture.Inventory, fixture.Vitals,
            fixture.Death, fixture.Quests, enemy, () => null, () => null, () => null, () => fixture.Sender,
            () => true, () => true, () => fixture.Transport, reason =>
            {
                fixture.Disconnects.Add(reason);
                fixture.Session.Disconnect(reason);
            }, () => null);

    private static void ConnectionHistoryExcludesSecretsAndClears()
    {
        UnityEngine.PlayerPrefs.Reset();
        var secretCode = RoomCodeCodec.Encode(System.Net.IPAddress.Loopback, 7777, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 });
        var history = new SilksongCoop.Mod.UI.ConnectionHistory { PersistEnabled = true };

        history.Add(secretCode);
        history.Add("SK-MALFORMED-LITERAL-SECRET");
        for (int i = 1; i <= 6; i++)
            history.Add($"192.168.1.{i}:7777");
        history.Add("109775241000000001"); // Steam lobby ID

        string raw = UnityEngine.PlayerPrefs.GetString("SilksongCoop.RecentConnections");
        Require(!string.IsNullOrEmpty(raw), "Enabled connection history must persist non-secret targets to PlayerPrefs.");
        Require(!raw.Contains("SK-", StringComparison.OrdinalIgnoreCase) && !raw.Contains(secretCode, StringComparison.Ordinal),
            "Persisted history must exclude room code secrets.");
        Require(history.GetAll().Count == 5 && history.GetAll()[0] == "109775241000000001",
            "History must retain at most 5 newest entries.");

        UnityEngine.PlayerPrefs.SetString("SilksongCoop.RecentConnections", $"{secretCode}|SK-FAKE|10.0.0.5:7777");
        var reloaded = new SilksongCoop.Mod.UI.ConnectionHistory { PersistEnabled = true };
        Require(reloaded.GetAll().SequenceEqual(new[] { "10.0.0.5:7777" }),
            "Load must strip any room codes or SK- secrets present in PlayerPrefs.");

        reloaded.PersistEnabled = false;
        Require(!UnityEngine.PlayerPrefs.HasKey("SilksongCoop.RecentConnections"),
            "Disabling PersistEnabled must delete persisted PlayerPrefs entries immediately.");

        reloaded.PersistEnabled = true;
        reloaded.Add("10.0.0.8:7777");
        reloaded.Clear();
        Require(reloaded.GetAll().Count == 0 && !UnityEngine.PlayerPrefs.HasKey("SilksongCoop.RecentConnections"),
            "Clear must wipe both memory and PlayerPrefs.");
    }

    private static void Receive<T>(IncomingPacketRouter router, T packet) where T : struct, IPacket
    {
        var writer = new PacketWriter(new byte[8192]);
        packet.Serialize(ref writer);
        router.ProcessPacket(A, writer.WrittenSpan);
    }

    private static void SaveReadyHandshakeTimesOut()
    {
        using var fixture = new Fixture(host: false, sharing: SaveSharing.Currency);
        var save = PlayerData.instance;
        try
        {
            PlayerData.instance = null;
            fixture.Step(25f);
            Require(fixture.Disconnects.Count == 0 &&
                fixture.Coordinator.GetLocalStage(A) == PeerHandshakeCoordinator.LocalSyncStage.WaitingForSave,
                "Peer waiting on local save before SaveReady must not hit post-save timeout prematurely.");

            PlayerData.instance = save;
            fixture.Step(26f); // Transitions WaitingForSave -> SaveReady, arming 40s deadline.
            fixture.Step(65f);
            Require(fixture.Disconnects.Count == 0 &&
                fixture.Coordinator.GetLocalStage(A) == PeerHandshakeCoordinator.LocalSyncStage.WaitingForPeer,
                "Peer must stay connected while SaveReady handshake deadline has not elapsed.");

            fixture.Step(67f);
            Require(fixture.Disconnects.Contains(DisconnectReason.ConnectionFailed) &&
                !fixture.Coordinator.IsPeerReady(A),
                "Stalled peer in SaveReady must time out cleanly rather than hanging indefinitely.");
        }
        finally
        {
            PlayerData.instance = save;
        }
    }

    private static void RouterCurrencySequenceShiftAndTimeout()
    {
        using var fixture = new Fixture(host: false, sharing: SaveSharing.Currency);
        bool allowWrite = false;
        fixture.Vitals.LocalCurrencyWriter = (_, _) => allowWrite ? CurrencyWriteStatus.Applied : CurrencyWriteStatus.Failed;
        fixture.Ready(A);
        using var router = MakeSharingRouter(fixture);

        UnityEngine.Time.unscaledTime = 1f;
        router.ProcessPacket(A, CurrencyDelta(1, 25));
        router.ProcessPacket(A, CurrencyDelta(2, 15));
        Require(fixture.Vitals.SharedRosaries == 40 &&
            fixture.Transport.Attempts.All(a => a.Type != PacketType.CurrencyReceipt),
            "Failed delta seq 1 and queued seq 2 must neither apply nor advance wallet.");

        allowWrite = true;
        UnityEngine.Time.unscaledTime = 2f;
        router.DrainDeferredPackets();
        Require(fixture.Vitals.SharedRosaries == 80 &&
            fixture.Transport.Attempts.Count(a => a.Type == PacketType.CurrencyReceipt && a.Accepted) == 2,
            "Bounded router retry must apply queued deltas in strict FIFO order.");

        // Unrecoverable write failure must isolate the peer after the 30s retry deadline.
        allowWrite = false;
        router.ProcessPacket(A, CurrencyDelta(3, 10));
        UnityEngine.Time.unscaledTime = 33f;
        router.DrainDeferredPackets();
        Require(fixture.Disconnects.Contains(DisconnectReason.ConnectionFailed),
            "Persistently failing currency write must time out cleanly instead of spinning forever.");
    }

    private static void StagedCurrencyReconnectRollback()
    {
        using var fixture = new Fixture(host: false, sharing: SaveSharing.Currency);
        CurrencyWriteStatus mode = CurrencyWriteStatus.Deferred;
        fixture.Vitals.LocalCurrencyWriter = (_, _) => mode;
        Guid save = fixture.Ready(A);
        using var router = MakeSharingRouter(fixture);

        router.ProcessPacket(A, CurrencyDelta(1, 30));
        Require(fixture.Vitals.HasStagedCurrency &&
            fixture.Vitals.SharedRosaries == 70 &&
            fixture.Vitals.GetCommittedWalletBalances().Rosaries == 40,
            "Deferred write must stage wallet preview without advancing committed save balance.");

        // Same-save reconnect triggers staged rollback before catch-up restarts.
        fixture.Vitals.RollbackStagedCurrency();
        fixture.Coordinator.ResetPeerState(A);
        Require(!fixture.Vitals.HasStagedCurrency && fixture.Vitals.SharedRosaries == 40,
            "Staged rollback on disconnect/reconnect must revert uncommitted delta.");

        mode = CurrencyWriteStatus.Applied;
        fixture.Coordinator.HandlePeerReady(A, save, SaveSharing.Currency);
        router.ProcessPacket(A, CurrencyDelta(1, 30));
        Require(fixture.Vitals.GetCommittedWalletBalances().Rosaries == 70 &&
            fixture.Transport.Attempts.Any(a => a.Type == PacketType.CurrencyReceipt && a.Accepted),
            "Replayed transaction after rollback must apply and issue receipt once save commits.");
    }

    private static void QuestJournalMonotonicRegressionCheck()
    {
        using var fixture = new Fixture(host: true, syncQuests: true, sharing: SaveSharing.QuestFlags);
        fixture.Ready(A);
        PlayerData.instance!.QuestSampleComplete = true;
        PlayerData.instance.QuestSampleStage = 5;
        fixture.Quests!.Poll();

        // Simulate local regression (e.g. partial save/stale value) and confirm replay never drops.
        PlayerData.instance.QuestSampleComplete = false;
        PlayerData.instance.QuestSampleStage = 2;
        fixture.Quests.Poll();

        int beforeAttempts = fixture.Transport.Attempts.Count;
        fixture.Quests.ReplayAuthoredChanges(B);
        var questPackets = fixture.Transport.Attempts
            .Skip(beforeAttempts)
            .Where(a => a.Type == PacketType.QuestState)
            .Select(a =>
            {
                var reader = new PacketReader(a.Data);
                return QuestStatePacket.Deserialize(ref reader);
            })
            .SelectMany(p => p.Entries ?? Array.Empty<QuestFlagEntry>())
            .ToArray();

        Require(questPackets.Any(e => e.Key == nameof(PlayerData.QuestSampleComplete) && e.BoolValue),
            "Monotonic quest journal must preserve completed bool flag.");
        Require(questPackets.Any(e => e.Key == nameof(PlayerData.QuestSampleStage) && e.IntValue >= 5) &&
            !questPackets.Any(e => e.Key == nameof(PlayerData.QuestSampleStage) && e.IntValue < 5),
            "Monotonic quest journal must never replay a regressed int stage.");
    }
}
