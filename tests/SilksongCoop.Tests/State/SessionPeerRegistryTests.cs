using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.State;
using Xunit;

namespace SilksongCoop.Tests.State
{
    public class SessionPeerRegistryTests
    {
        [Fact]
        public void SetConnected_RegistersAuthenticatedPeer()
        {
            var session = new CoopSessionState();
            var peer = new NetworkPeerId(2, "Partner");

            session.SetConnected(peer, SessionRole.Client);

            Assert.Equal(1, session.Peers.Count);
            Assert.Empty(session.Peers.ReadyPeers);
            Assert.True(session.Peers.TryGet(peer, out var record));
            Assert.Equal(PeerState.Authenticated, record.State);
        }

        [Fact]
        public void AddAndRemoveRemotePeer_KeepRegistryInSync()
        {
            var session = new CoopSessionState();
            var first = new NetworkPeerId(2);
            var second = new NetworkPeerId(3);

            session.AddRemotePeer(first);
            session.AddRemotePeer(second);

            Assert.Equal(2, session.Peers.Count);
            Assert.Equal(2, session.RemotePeerIds.Count);

            session.RemoveRemotePeer(first);

            Assert.Equal(1, session.Peers.Count);
            Assert.False(session.Peers.TryGet(first, out _));
            Assert.True(session.Peers.TryGet(second, out _));
        }

        [Fact]
        public void SetDisconnected_ClearsRegistry()
        {
            var session = new CoopSessionState();
            session.SetConnected(new NetworkPeerId(2), SessionRole.Host);
            Assert.Equal(1, session.Peers.Count);

            session.SetDisconnected();

            Assert.Equal(0, session.Peers.Count);
            Assert.Empty(session.RemotePeerIds);
        }

        [Fact]
        public void DisplayNameRefreshKeepsReadinessUntilPeerReconnects()
        {
            var session = new CoopSessionState();
            var peer = new NetworkPeerId(2, "Before");
            var renamed = new NetworkPeerId(2, "After");

            session.SetConnected(peer, SessionRole.Host);
            session.SetRemotePeerState(peer, PeerState.Ready);
            session.AddRemotePeer(renamed);

            Assert.Equal("After", Assert.Single(session.Peers.ReadyPeers).DisplayName);
            session.RemoveRemotePeer(renamed);
            session.AddRemotePeer(renamed);
            Assert.Empty(session.Peers.ReadyPeers);
        }

        [Fact]
        public async Task ConcurrentRemovalCommitsWhileAddNotificationIsRunning()
        {
            var session = new CoopSessionState();
            var peer = new NetworkPeerId(2);
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var events = new ConcurrentQueue<string>();
            session.Peers.OnPeerAdded += _ =>
            {
                events.Enqueue("added");
                entered.TrySetResult(true);
                release.Task.GetAwaiter().GetResult();
            };
            session.OnStatusChanged += (_, status) => events.Enqueue(status.ToString());
            session.OnPeerJoined += _ => events.Enqueue("joined");
            session.Peers.OnPeerRemoved += _ => events.Enqueue("removed");
            session.OnPeerLeft += (_, _) => events.Enqueue("left");

            // The add callback blocks deliberately. Give both session operations
            // dedicated threads so other parallel tests cannot starve them.
            var connect = StartOperation(() => session.SetConnected(peer, SessionRole.Host));
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await StartOperation(() => session.SetDisconnected()).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Empty(session.RemotePeerIds);
                Assert.Empty(session.Peers.Peers);
            }
            finally
            {
                release.TrySetResult(true);
            }
            await connect.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(new[] { "added", "Connected", "joined", "removed", "Disconnected", "left" }, events.ToArray());

            static Task StartOperation(Action action) =>
                Task.Factory.StartNew(action, CancellationToken.None,
                    TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        [Fact]
        public void StartingNewSession_ClearsPreviousPeers()
        {
            var session = new CoopSessionState();
            session.SetConnected(new NetworkPeerId(2), SessionRole.Host);
            Assert.Equal(1, session.Peers.Count);

            session.SetHosting(new NetworkPeerId(1), "room");

            Assert.Equal(0, session.Peers.Count);
        }
    }
}
