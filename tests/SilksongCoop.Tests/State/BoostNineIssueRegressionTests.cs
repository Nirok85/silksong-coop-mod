using System;
using System.Collections.Generic;
using System.IO;
using SilksongCoop.Core.Events;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Protocol.Packets;
using SilksongCoop.Core.State;
using Xunit;

namespace SilksongCoop.Tests.State
{
    public class BoostNineIssueRegressionTests
    {
        [Fact]
        public void Issue1_InventorySyncService_OutgoingSenderFailure_RollsBackUnlockAndAllowsRetry()
        {
            var service = new InventorySyncService();
            int unlockedEvents = 0;
            service.OnItemUnlocked += (_, _) => unlockedEvents++;

            bool accept = false;
            int sendAttempts = 0;
            service.OutgoingItemUnlockSender = (_, _) =>
            {
                sendAttempts++;
                return accept;
            };

            service.OnLocalItemDiscovered("hasWalljump", ItemCategory.Ability);
            Assert.Equal(1, sendAttempts);
            Assert.False(service.IsItemUnlocked("hasWalljump"));
            Assert.Equal(0, unlockedEvents);

            accept = true;
            service.OnLocalItemDiscovered("hasWalljump", ItemCategory.Ability);
            Assert.Equal(2, sendAttempts);
            Assert.True(service.IsItemUnlocked("hasWalljump"));
            Assert.Equal(1, unlockedEvents);

            // Duplicate after accepted send is still deduplicated.
            service.OnLocalItemDiscovered("hasWalljump", ItemCategory.Ability);
            Assert.Equal(2, sendAttempts);
        }

        [Fact]
        public void Issue1_InventorySyncService_CounterFailure_RollsBackTransactionForRetry()
        {
            var service = new InventorySyncService();
            var tx = Guid.NewGuid();
            bool accept = false;
            service.OutgoingItemUnlockSender = (_, _) => accept;

            service.OnLocalCounterChanged("heartPieces:1", ItemCategory.KeyItem, tx);
            Assert.False(service.IsTransactionProcessed(tx));

            accept = true;
            service.OnLocalCounterChanged("heartPieces:1", ItemCategory.KeyItem, tx);
            Assert.True(service.IsTransactionProcessed(tx));
        }

        [Fact]
        public void Issue1_InventorySyncService_RolledBackTransactions_DoNotPoisonEvictionQueue()
        {
            var service = new InventorySyncService();
            var tx = Guid.NewGuid();
            bool accept = false;
            service.OutgoingItemUnlockSender = (_, _) => accept;

            service.OnLocalCounterChanged("heartPieces:1", ItemCategory.KeyItem, tx);
            Assert.False(service.IsTransactionProcessed(tx));

            accept = true;
            service.OnLocalCounterChanged("heartPieces:1", ItemCategory.KeyItem, tx);
            Assert.True(service.IsTransactionProcessed(tx));

            // 499 more counter transactions keep the live entry in the 500-slot window.
            // If the rolled-back failure had been enqueued into _counterTransactionOrder,
            // evicting the first slot at #500 would prematurely drop tx.
            for (int i = 0; i < 499; i++)
                service.OnLocalCounterChanged($"heartPieces:{(i % 3) + 1}", ItemCategory.KeyItem, Guid.NewGuid());

            Assert.True(service.IsTransactionProcessed(tx));
        }

        [Fact]
        public void Issue1_InventorySyncService_BroadcastInitialInventory_RefusedSendDoesNotMarkPeerKnown()
        {
            var service = new InventorySyncService();
            var peer = new NetworkPeerId(77);
            bool accept = true;
            service.OutgoingItemUnlockSender = (target, _) => target == null || accept;

            service.OnLocalItemDiscovered("hasDash", ItemCategory.Ability);
            Assert.True(service.IsItemUnlocked("hasDash"));
            Assert.False(service.HasPeerReceivedItem(peer, "hasDash"));

            accept = false;
            service.BroadcastInitialInventory(peer);
            Assert.False(service.HasPeerReceivedItem(peer, "hasDash"));

            accept = true;
            service.BroadcastInitialInventory(peer);
            Assert.True(service.HasPeerReceivedItem(peer, "hasDash"));
        }

        [Fact]
        public void Issue7_VitalsSyncService_OnLocalHealthGained_UpdatesLocalHealthAndBroadcastsAfterZero()
        {
            var service = new VitalsSyncService();
            service.InitializeState(5, 8, 9, 9, 0, 0, 0);

            VitalsSyncPacket? lastBroadcast = null;
            service.OnOutgoingVitalsBroadcast += packet => lastBroadcast = packet;

            service.OnLocalDamageTaken(5, 0);
            Assert.Equal(0, service.LocalHealth);
            Assert.Equal((byte)0, lastBroadcast?.CurrentHealth);

            service.OnLocalHealthGained(4, 4);
            Assert.Equal(4, service.LocalHealth);
            Assert.Equal((byte)4, lastBroadcast?.CurrentHealth);

            // Clamps negative and above SharedMaxHealth safely.
            service.OnLocalHealthGained(0, -3);
            Assert.Equal(0, service.LocalHealth);
            service.OnLocalHealthGained(10, 99);
            Assert.Equal(8, service.LocalHealth);
        }

        [Fact]
        public void Issue8_DesyncDetector_TwoEarlyGuestsInSameRound_PreservesMismatchRegardlessOfOrder()
        {
            foreach (bool mismatchFirst in new[] { true, false })
            {
                var bus = new EventBus();
                var detector = new DesyncDetector(bus) { ReportCooldownSeconds = 0f };
                var events = new List<DesyncDetector.DesyncDetectedEvent>();
                bus.Subscribe<DesyncDetector.DesyncDetectedEvent>(e => events.Add(e));

                var guestA = new NetworkPeerId(101);
                var guestB = new NetworkPeerId(102);

                if (mismatchFirst)
                {
                    Assert.False(detector.OnRemoteChecksumReceived(guestA, 0xBAD00001u, round: 5, now: 1.0f));
                    Assert.False(detector.OnRemoteChecksumReceived(guestB, 0x600D0001u, round: 5, now: 1.1f));
                }
                else
                {
                    Assert.False(detector.OnRemoteChecksumReceived(guestB, 0x600D0001u, round: 5, now: 1.0f));
                    Assert.False(detector.OnRemoteChecksumReceived(guestA, 0xBAD00001u, round: 5, now: 1.1f));
                }

                detector.Update(now: 1.2f, localChecksum: 0x600D0001u, round: 5);

                Assert.Single(events);
                Assert.Equal("600D0001", events[0].LocalChecksum);
                Assert.Equal("BAD00001", events[0].RemoteChecksum);
            }
        }

        [Fact]
        public void Issue8_DesyncDetector_ResetClearsMultiPeerPendingAndLateComparisonWorks()
        {
            var bus = new EventBus();
            var detector = new DesyncDetector(bus) { ReportCooldownSeconds = 0f };
            int events = 0;
            bus.Subscribe<DesyncDetector.DesyncDetectedEvent>(_ => events++);

            var guestA = new NetworkPeerId(201);
            var guestB = new NetworkPeerId(202);

            detector.OnRemoteChecksumReceived(guestA, 0x11111111u, round: 7, now: 1.0f);
            detector.Reset();
            detector.Update(now: 2.0f, localChecksum: 0x22222222u, round: 7);
            Assert.Equal(0, events);

            // After Update has recorded round 7 locally, late mismatched checksum from guestB still fires.
            Assert.True(detector.OnRemoteChecksumReceived(guestB, 0x33333333u, round: 7, now: 2.1f));
            Assert.Equal(1, events);
        }

        [Fact]
        public void Issues4_5_6_7_9_ModSourceContractsHold()
        {
            string heroVitalsHooks = ReadRepoFile("src/SilksongCoop.Mod/Hooks/HeroVitalsHooks.cs");
            Assert.DoesNotContain("_lastNailUpgradeLevel", heroVitalsHooks);
            Assert.Contains("OnLocalNeedleUpgrade(value)", heroVitalsHooks);
            Assert.Contains("OnLocalNeedleUpgrade(pd.nailUpgrades)", heroVitalsHooks);

            string invCoord = ReadRepoFile("src/SilksongCoop.Mod/Coordinators/InventoryApplicationCoordinator.cs");
            int toolsCatchIdx = invCoord.IndexOf("Failed enumerating unlocked tools", StringComparison.Ordinal);
            int crestsCatchIdx = invCoord.IndexOf("Failed enumerating unlocked crests", StringComparison.Ordinal);
            Assert.True(toolsCatchIdx > 0 && crestsCatchIdx > toolsCatchIdx);
            Assert.Contains("return false;", invCoord.Substring(toolsCatchIdx, crestsCatchIdx - toolsCatchIdx));
            int loopIdx = invCoord.IndexOf("foreach (var item in itemsToBroadcast)", StringComparison.Ordinal);
            Assert.True(loopIdx > crestsCatchIdx);
            Assert.Contains("return false;", invCoord.Substring(crestsCatchIdx, loopIdx - crestsCatchIdx));

            string vitalsManager = ReadRepoFile("src/SilksongCoop.Mod/Services/VitalsSyncManager.cs");
            Assert.DoesNotContain("{pair.Key}", vitalsManager);
            Assert.Contains("peer {pair.Key.Value}", vitalsManager);

            string reviveCoord = ReadRepoFile("src/SilksongCoop.Mod/Coordinators/ReviveLifecycleCoordinator.cs");
            Assert.Contains("OnLocalHealthGained(reviveHp, pd.health)", reviveCoord);
            Assert.Contains("OnLocalHealthGained(pd.health, pd.health)", reviveCoord);

            string plugin = ReadRepoFile("src/SilksongCoop.Mod/SilksongCoopPlugin.cs");
            Assert.Contains("_inventorySyncManager?.OnSessionEnded();", plugin);

            string transportEvents = ReadRepoFile("src/SilksongCoop.Mod/SilksongCoopPlugin.TransportEvents.cs");
            Assert.Contains("_inventorySyncManager?.OnSessionStarted(transport.IsHost);", transportEvents);
            Assert.Contains("_inventorySyncManager?.OnSessionEnded();", transportEvents);

            string keybindManager = ReadRepoFile("src/SilksongCoop.Mod/Settings/KeybindManager.cs");
            Assert.Contains("KeyCode.KeypadEnter => \"numpadEnterKey\"", keybindManager);
            Assert.Contains("KeyCode.Return => \"enterKey\"", keybindManager);
        }

        private static string ReadRepoFile(string relativePath)
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory != null)
            {
                if (File.Exists(Path.Combine(directory.FullName, "SilksongCoop.sln")))
                {
                    string fullPath = Path.Combine(directory.FullName, relativePath.Replace('/', Path.DirectorySeparatorChar));
                    Assert.True(File.Exists(fullPath), $"Expected file at {fullPath}");
                    return File.ReadAllText(fullPath);
                }
                directory = directory.Parent;
            }
            throw new InvalidOperationException("Could not find repository root.");
        }
    }
}
