using System;
using System.Collections.Generic;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using SilksongCoop.Core.State;
using Xunit;

namespace SilksongCoop.Tests.State
{
    public sealed class H2SaveWriteAndCurrencyTests
    {
        private static readonly NetworkPeerId Host = new NetworkPeerId(1);
        private static readonly NetworkPeerId Guest = new NetworkPeerId(2);

        private static VitalsSyncService Wallet(int rosaries = 100, int shards = 20)
        {
            var wallet = new VitalsSyncService();
            wallet.InitializeState(5, 5, 9, 1, 0, rosaries, shards);
            return wallet;
        }

        private static CurrencySyncPacket Transaction(int delta, uint sequence,
            CurrencyType currency = CurrencyType.Rosaries) => new CurrencySyncPacket
        {
            Header = new PacketHeader(PacketType.CurrencySync, NetworkChannels.Currency, sequence, 100),
            Currency = currency,
            DeltaAmount = delta,
            PickupUniqueId = sequence,
            TransactionId = Guid.NewGuid()
        };

        [Fact]
        public void TryHandleCurrencyPacket_FailedWriteDoesNotMutateWalletOrSequence_AndAllowsRetry()
        {
            var wallet = Wallet(100, 20);
            bool allowWrite = false;
            int localWrites = 0;
            wallet.LocalCurrencyWriter = (_, _) =>
            {
                localWrites++;
                return allowWrite ? CurrencyWriteStatus.Applied : CurrencyWriteStatus.Failed;
            };

            var tx = Transaction(25, 1);
            Assert.Equal(CurrencyApplyResult.Failed, wallet.TryHandleCurrencyPacket(Host, tx));
            Assert.Equal(100, wallet.SharedRosaries);
            Assert.Equal(1, localWrites);

            // Recovery retry with the exact same packet + sequence must apply once.
            allowWrite = true;
            Assert.Equal(CurrencyApplyResult.Applied, wallet.TryHandleCurrencyPacket(Host, tx));
            Assert.Equal(125, wallet.SharedRosaries);
            Assert.Equal(2, localWrites);

            // Duplicate after commit must not double-credit or call writer again.
            Assert.Equal(CurrencyApplyResult.AlreadyProcessed, wallet.TryHandleCurrencyPacket(Host, tx));
            Assert.Equal(125, wallet.SharedRosaries);
            Assert.Equal(2, localWrites);
        }

        [Fact]
        public void TryHandleCurrencyPacket_WriterExceptionRollsBackAndRejectsOutOfRangeDelta()
        {
            var wallet = Wallet(100, 20);
            wallet.LocalCurrencyWriter = (_, _) => throw new InvalidOperationException("save unavailable");

            var validTx = Transaction(15, 1);
            Assert.Equal(CurrencyApplyResult.Failed, wallet.TryHandleCurrencyPacket(Host, validTx));
            Assert.Equal(100, wallet.SharedRosaries);

            var emptyTx = new CurrencySyncPacket
            {
                Header = new PacketHeader(PacketType.CurrencySync, NetworkChannels.Currency, 2, 100),
                Currency = CurrencyType.Rosaries,
                DeltaAmount = 10,
                PickupUniqueId = 2,
                TransactionId = Guid.Empty
            };
            Assert.Equal(CurrencyApplyResult.Rejected, wallet.TryHandleCurrencyPacket(Host, emptyTx));

            wallet.LocalCurrencyWriter = (_, _) => CurrencyWriteStatus.Deferred;
            Assert.Equal(CurrencyApplyResult.Deferred, wallet.TryHandleCurrencyPacket(Host, validTx));
            Assert.Equal(115, wallet.SharedRosaries);

            var staleTx = Transaction(5, 1); // sequence <= last applied sequence (1) with new TransactionId
            Assert.Equal(CurrencyApplyResult.Rejected, wallet.TryHandleCurrencyPacket(Host, staleTx));
            Assert.Equal(115, wallet.SharedRosaries);
        }

        [Fact]
        public void ApplyWalletSeed_WriteFailureOrExceptionKeepsSeedIncompleteForRetry()
        {
            var host = Wallet(250, 40);
            var client = Wallet(50, 10);
            client.BeginWalletSeed();

            bool allowWrite = false;
            bool throwOnWrite = true;
            var written = new List<(CurrencyType Currency, int Amount)>();
            client.LocalCurrencyWriter = (currency, amount) =>
            {
                if (throwOnWrite) throw new InvalidOperationException("save not ready");
                if (!allowWrite) return CurrencyWriteStatus.Failed;
                written.Add((currency, amount));
                return CurrencyWriteStatus.Applied;
            };

            var seed = host.CaptureWalletSeed(Host, new[] { Guest });

            // Exception during write must not clear seed collection or mutate shared wallet.
            Assert.Throws<InvalidOperationException>(() =>
                client.ApplyWalletSeed(seed, Guest, Array.Empty<CurrencySyncPacket>()));
            Assert.Equal(50, client.SharedRosaries);
            Assert.Equal(10, client.SharedShellShards);

            // Returning Failed without throwing must also leave wallet unseeded for retry.
            throwOnWrite = false;
            Assert.Throws<InvalidOperationException>(() =>
                client.ApplyWalletSeed(seed, Guest, Array.Empty<CurrencySyncPacket>()));
            Assert.Equal(50, client.SharedRosaries);
            Assert.Equal(10, client.SharedShellShards);

            // Recovery apply succeeds once both currencies apply cleanly.
            allowWrite = true;
            client.ApplyWalletSeed(seed, Guest, Array.Empty<CurrencySyncPacket>());
            Assert.Equal(250, client.SharedRosaries);
            Assert.Equal(40, client.SharedShellShards);
            Assert.Equal(new[] { (CurrencyType.Rosaries, 250), (CurrencyType.ShellShards, 40) }, written);
        }

        [Fact]
        public void ApplyWalletSeed_PartialShellShardFailure_RollsBackRosariesAndPreservesCommittedWallet()
        {
            var host = Wallet(250, 40);
            var client = Wallet(50, 10);
            var written = new List<(CurrencyType Currency, int Amount)>();
            bool failShards = true;
            client.LocalCurrencyWriter = (currency, amount) =>
            {
                written.Add((currency, amount));
                if (currency == CurrencyType.ShellShards && failShards)
                    return CurrencyWriteStatus.Failed;
                return CurrencyWriteStatus.Applied;
            };

            var seed = host.CaptureWalletSeed(Host, new[] { Guest });
            client.BeginWalletSeed();

            Assert.Throws<InvalidOperationException>(() =>
                client.ApplyWalletSeed(seed, Guest, Array.Empty<CurrencySyncPacket>()));
            Assert.Equal((50, 10), client.GetCommittedWalletBalances());
            Assert.Equal(50, client.SharedRosaries);
            Assert.Equal(10, client.SharedShellShards);
            Assert.Contains((CurrencyType.Rosaries, 250), written);
            Assert.Contains((CurrencyType.Rosaries, 50), written);

            failShards = false;
            client.ApplyWalletSeed(seed, Guest, Array.Empty<CurrencySyncPacket>());
            Assert.Equal((250, 40), client.GetCommittedWalletBalances());
            Assert.Equal(250, client.SharedRosaries);
            Assert.Equal(40, client.SharedShellShards);
        }

        [Fact]
        public void TryHandleCurrencyPacket_FailedWriteBlocksLaterSequenceWithoutShiftingSequence()
        {
            var wallet = Wallet(100, 20);
            bool allowWrite = false;
            wallet.LocalCurrencyWriter = (_, _) =>
                allowWrite ? CurrencyWriteStatus.Applied : CurrencyWriteStatus.Failed;

            var tx1 = Transaction(25, 1);
            var tx2 = Transaction(15, 2);

            Assert.Equal(CurrencyApplyResult.Failed, wallet.TryHandleCurrencyPacket(Guest, tx1));
            // Subsequent delta with higher sequence must remain blocked while tx1 is unresolved.
            Assert.Equal(CurrencyApplyResult.Failed, wallet.TryHandleCurrencyPacket(Guest, tx2));
            Assert.Equal(100, wallet.SharedRosaries);

            allowWrite = true;
            Assert.Equal(CurrencyApplyResult.Applied, wallet.TryHandleCurrencyPacket(Guest, tx1));
            Assert.Equal(CurrencyApplyResult.Applied, wallet.TryHandleCurrencyPacket(Guest, tx2));
            Assert.Equal(140, wallet.SharedRosaries);
        }

        [Fact]
        public void StagedCurrency_PreservesCommittedWalletAndRollsBackCleanly()
        {
            var wallet = Wallet(100, 20);
            CurrencyWriteStatus mode = CurrencyWriteStatus.Deferred;
            wallet.LocalCurrencyWriter = (_, _) => mode;

            var tx = Transaction(30, 1);
            Assert.Equal(CurrencyApplyResult.Deferred, wallet.TryHandleCurrencyPacket(Guest, tx));
            Assert.True(wallet.HasStagedCurrency);
            Assert.Equal(130, wallet.SharedRosaries);
            Assert.Equal((100, 20), wallet.GetCommittedWalletBalances());
            // Replaying staged tx before commit keeps Deferred status rather than reporting AlreadyProcessed.
            Assert.Equal(CurrencyApplyResult.Deferred, wallet.TryHandleCurrencyPacket(Guest, tx));

            wallet.RollbackStagedCurrency();
            Assert.False(wallet.HasStagedCurrency);
            Assert.Equal(100, wallet.SharedRosaries);
            Assert.Equal((100, 20), wallet.GetCommittedWalletBalances());

            // Rolled-back transaction can be cleanly re-applied on reconnect.
            mode = CurrencyWriteStatus.Applied;
            Assert.Equal(CurrencyApplyResult.Applied, wallet.TryHandleCurrencyPacket(Guest, tx));
            Assert.Equal((130, 20), wallet.GetCommittedWalletBalances());
        }
    }
}
