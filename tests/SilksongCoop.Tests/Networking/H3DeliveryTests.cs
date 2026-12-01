using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Threading;
using SilksongCoop.Core.Networking;
using Xunit;

namespace SilksongCoop.Tests.Networking
{
    public sealed class H3DeliveryTests
    {
        private static void PumpUntilConnected(LiteNetLibTransport host, LiteNetLibTransport client)
        {
            for (int i = 0; i < 60 && (!host.IsConnected || !client.IsConnected); i++)
            {
                host.PollEvents();
                client.PollEvents();
                Thread.Sleep(5);
            }
            Assert.True(host.IsConnected);
            Assert.True(client.IsConnected);
        }

        [Fact]
        public void QueueReliableWhenBusy_PreservesFifoOrderAcrossSaturationAndRecovery()
        {
            using var host = new LiteNetLibTransport(1, "Host") { RequireRoomCode = false, QueueReliableWhenBusy = true };
            using var client = new LiteNetLibTransport(2, "Client") { RequireRoomCode = false };

            var received = new List<int>();
            client.OnDataReceived += (_, data, offset, length) =>
            {
                Assert.Equal(4, length);
                received.Add(BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset, length)));
            };

            host.StartHost(0);
            client.Connect($"127.0.0.1:{host.BoundPort}");
            PumpUntilConnected(host, client);

            // Saturate the 512-entry unacknowledged window AND queue 40 reliable items without letting client ACK yet.
            const int totalMessages = 552;
            byte[] payload = new byte[4];
            for (int i = 0; i < totalMessages; i++)
            {
                BinaryPrimitives.WriteInt32LittleEndian(payload, i);
                Assert.True(host.Send(client.LocalPeerId, payload, 0, payload.Length, DeliveryMethod.ReliableOrdered, 0));
            }
            Assert.True(host.ReliableBacklogCount >= 40);

            for (int i = 0; i < 200 && received.Count < totalMessages; i++)
            {
                host.PollEvents();
                client.PollEvents();
                Thread.Sleep(5);
            }

            Assert.Equal(totalMessages, received.Count);
            for (int i = 0; i < totalMessages; i++)
                Assert.Equal(i, received[i]);
        }

        [Fact]
        public void QueueReliableWhenBusy_ExhaustedCapacityDisconnectsSessionRatherThanDropping()
        {
            using var host = new LiteNetLibTransport(1, "Host") { RequireRoomCode = false };
            using var client = new LiteNetLibTransport(2, "Client") { RequireRoomCode = false, QueueReliableWhenBusy = true };

            host.StartHost(0);
            client.Connect($"127.0.0.1:{host.BoundPort}");
            PumpUntilConnected(host, client);

            byte[] payload = new byte[] { 1, 2, 3, 4 };
            // 512 unacked + 4096 queued fit; the 4609th triggers explicit disconnect instead of silent loss.
            int accepted = 0;
            for (int i = 0; i < 512 + 4096 + 1; i++)
            {
                if (client.Send(host.LocalPeerId, payload, 0, payload.Length, DeliveryMethod.ReliableOrdered, 0))
                    accepted++;
                else
                    break;
            }

            Assert.Equal(512 + 4096, accepted);
            Assert.False(client.IsConnected);
        }

        [Fact]
        public void NetworkClockAndRateLimiter_UseMonotonicProgress()
        {
            uint t0 = NetworkClock.NowMs;
            Thread.Sleep(15);
            uint t1 = NetworkClock.NowMs;
            Assert.True(unchecked((int)(t1 - t0)) >= 10);

            long ticks = 1_000_000;
            var limiter = new RateLimiter(2, 10, () => ticks);
            var peer = new NetworkPeerId(7);
            Assert.True(limiter.TryConsume(peer));
            Assert.True(limiter.TryConsume(peer));
            Assert.False(limiter.TryConsume(peer));

            ticks += System.Diagnostics.Stopwatch.Frequency / 5; // +200ms -> +2 tokens
            Assert.True(limiter.TryConsume(peer));
        }
    }
}
