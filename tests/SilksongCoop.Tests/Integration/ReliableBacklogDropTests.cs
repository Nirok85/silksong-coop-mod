using System;
using System.Threading;
using SilksongCoop.Core.Networking;
using Xunit;

namespace SilksongCoop.Tests.EndToEnd
{
    /// <summary>
    /// The reliable backlog cap is a hard backpressure limit: packets above it are dropped.
    /// Before this counter existed the drop was only a log line and callers could not tell
    /// that a state update never left the machine. This test fills the backlog over a real
    /// loopback socket and verifies the diagnostic is observable.
    /// </summary>
    public class ReliableBacklogDropTests
    {
        [Fact]
        public void FilledBacklog_RejectsNewSendsAndIncrementsDiagnosticsCounter()
        {
            using var host = new LiteNetLibTransport(1, "Host") { RequireRoomCode = false };
            using var client = new LiteNetLibTransport(2, "Client") { RequireRoomCode = false };

            host.StartHost(0);
            client.Connect($"127.0.0.1:{host.BoundPort}");
            PumpUntil(() => host.IsConnected && client.IsConnected, host, client, maxMs: 3000);
            Assert.True(host.IsConnected);
            Assert.True(client.IsConnected);

            // Stop polling the host: it can no longer ACK, so the client's unacknowledged
            // queue grows until the cap is hit.
            byte[] payload = BitConverter.GetBytes(123456);
            for (int i = 0; i < 700; i++)
            {
                bool accepted = client.Send(host.LocalPeerId, payload, 0, payload.Length, DeliveryMethod.ReliableOrdered, 1);
                Assert.Equal(i < NetworkLimits.ReliableBacklogCap, accepted);
            }

            Assert.Equal(NetworkLimits.ReliableBacklogCap, client.ReliableBacklogCount);
            Assert.Equal(700 - NetworkLimits.ReliableBacklogCap, client.DroppedReliablePackets);
            Assert.True(client is IReliableDropDiagnostics);
        }

        [Fact]
        public void QueuedHostDisconnect_ReportsOverflowAndClosesGuestSocket()
        {
            using var host = new LiteNetLibTransport(1, "Host") { QueueReliableWhenBusy = true };
            using var client = new LiteNetLibTransport(2, "Client");
            host.StartHost(0);
            int port = host.BoundPort;
            string invite = RoomCodeCodec.EncodeWithSecret(System.Net.IPAddress.Loopback, port);
            host.SetRoomCode(invite);
            client.Connect(invite);
            PumpUntil(() => host.IsConnected && client.IsConnected, host, client, maxMs: 3000);
            Assert.True(host.IsConnected);
            Assert.True(client.IsConnected);

            var hostReason = DisconnectReason.None;
            var clientReason = DisconnectReason.None;
            host.OnPeerDisconnected += (_, reason) => hostReason = reason;
            client.OnPeerDisconnected += (_, reason) => clientReason = reason;

            byte[] payload = BitConverter.GetBytes(123456);
            for (int i = 0; i < NetworkLimits.ReliableBacklogCap; i++)
                Assert.True(host.Send(client.LocalPeerId, payload, 0, payload.Length, DeliveryMethod.ReliableOrdered, 1));
            // Drain the receive socket so the final control frame has room. The host
            // won't process the ACKs until the overflow has been handled.
            client.PollEvents();
            for (int i = 0; i < 8192; i++)
            {
                if (!host.Send(client.LocalPeerId, payload, 0, payload.Length, DeliveryMethod.ReliableOrdered, 1))
                    break;
            }

            PumpUntil(() => hostReason != DisconnectReason.None && clientReason != DisconnectReason.None,
                host, client, maxMs: 3000);
            Assert.Equal(DisconnectReason.ReliableQueueExhausted, hostReason);
            Assert.Equal(DisconnectReason.ReliableQueueExhausted, clientReason);
            Assert.Equal(0, client.BoundPort);
            Assert.Equal(port, host.BoundPort);
        }

        private static void PumpUntil(Func<bool> condition, LiteNetLibTransport host, LiteNetLibTransport client, int maxMs)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(maxMs);
            while (!condition() && DateTime.UtcNow < deadline)
            {
                try
                {
                    host.PollEvents();
                    client.PollEvents();
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                Thread.Sleep(10);
            }
        }
    }
}
