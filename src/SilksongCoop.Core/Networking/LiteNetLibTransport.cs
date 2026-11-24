using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace SilksongCoop.Core.Networking
{
    /// <summary>
    /// High-performance UDP socket network transport supporting unreliable, sequenced,
    /// reliable ordered and reliable unordered delivery with room-code and direct IP:port
    /// connection.
    /// </summary>
    public partial class LiteNetLibTransport : INetworkTransport, IMultiPeerTransport, IReliableDropDiagnostics
    {
        /// <summary>
        /// Wire protocol revision. Bumped when packet layouts change incompatibly; both
        /// peers must match or the handshake is refused.
        /// </summary>
        public const ushort ProtocolVersion = NetworkProtocol.Version;

        private const byte FlagMacPresent = 0x01;
        private const int MacSizeBytes = 16;

        #region Nested Types

        private enum UdpFrameType : byte
        {
            Handshake = 0x01,
            HandshakeAck = 0x02,
            Data = 0x03,
            Ack = 0x04,
            Ping = 0x05,
            Pong = 0x06,
            Disconnect = 0x07,
            Challenge = 0x08,
            ChallengeResponse = 0x09
        }

        private struct SentReliablePacket
        {
            public uint Sequence;
            public byte Channel;
            public DeliveryMethod Method;
            public byte[] Envelope;
            public int EnvelopeLength;
            public long LastSentTimeMs;
            public int Retries;
        }

        /// <summary>
        /// Kind of deferred transport event queued for delivery outside the transport lock.
        /// </summary>
        private enum DeferredEventKind
        {
            PeerConnected,
            PeerDisconnected,
            DataReceived
        }

        /// <summary>
        /// A transport event queued under <see cref="_lock"/> and delivered after the lock
        /// is released (see <see cref="DrainPendingEvents"/>). Handler callbacks re-enter
        /// the transport (Send / Disconnect / session orchestration), so they must never
        /// execute while the lock is held.
        /// </summary>
        private readonly struct DeferredEvent
        {
            public readonly DeferredEventKind Kind;
            public readonly NetworkPeerId Peer;
            public readonly DisconnectReason Reason;
            public readonly byte[]? Data;
            public readonly int DataLength;
            public readonly bool DataPooled;
            public readonly long Generation;

            // Legacy five-parameter shape is used by existing reflection-based tests and
            // by peer lifecycle events. Data-payload events use the overload below.
            public DeferredEvent(DeferredEventKind kind, NetworkPeerId peer,
                DisconnectReason reason = DisconnectReason.None, byte[]? data = null,
                long generation = 0)
                : this(kind, peer, reason, data, data?.Length ?? 0, dataPooled: false, generation)
            {
            }

            public DeferredEvent(DeferredEventKind kind, NetworkPeerId peer,
                DisconnectReason reason, byte[]? data, int dataLength, bool dataPooled,
                long generation)
            {
                Kind = kind;
                Peer = peer;
                Reason = reason;
                Data = data;
                DataLength = dataLength >= 0 ? dataLength : data?.Length ?? 0;
                DataPooled = dataPooled;
                Generation = generation;
            }
        }

        #endregion

        #region Fields and Constants

        private Socket? _socket;
        private EndPoint? _remoteEndPoint;
        private NetworkPeerId? _remotePeerId;

        // Identity announced by the last unauthenticated handshake. The endpoint is NOT
        // committed until the HMAC challenge succeeds: otherwise the first datagram from an
        // unauthenticated sender permanently owned the single slot and blocked every other
        // client (issue #1.1). Each endpoint gets its own nonce, so a spoofed handshake
        // cannot replace the real client's pending challenge.
        private readonly byte[] _challengeKey = new byte[32];
        private byte[]? _clientChallenge;
        private long _clientChallengeReceivedAt;
        private const int ChallengeBytes = 16;
        private const int ChallengeResponseBytes = ChallengeBytes + sizeof(ulong) + 32;
        private const int ChallengeBucketMs = 5000;
        private readonly object _lock = new();
        // Serializes deferred-event drains across concurrent PollEvents callers. The same
        // object is reentrant on one thread, which preserves the handler re-entrancy guard.
        private readonly object _drainLock = new();
        private bool _drainRequested;
        private HMACSHA256? _hmac;
        private HMACSHA256? _receiveHmac;
        private uint _controlSequence;
        private readonly Dictionary<UdpFrameType, uint> _latestControl = new();
        private readonly Dictionary<byte, (uint Latest, ulong Seen)> _unreliableReplay = new();
        private readonly Queue<(NetworkPeerId Peer, byte[] Data, DeliveryMethod Method, byte Channel)> _reliableQueue = new();
        private const int ReliableQueueCapacity = 4096;

        /// <summary>Queues reliable application messages while the retransmit window is full.</summary>
        public bool QueueReliableWhenBusy { get; set; }
        private const int HmacHashBytes = 32;
        // Reused drain batch: ToArray() allocated once per PollEvents frame with events.
        private readonly List<DeferredEvent> _drainBatch = new List<DeferredEvent>(64);
        private bool _drainingEvents;
        private readonly RateLimiter _rateLimiter = new RateLimiter(maxTokens: 4096, refillRatePerSecond: 256);
        // Pre-authentication traffic cannot be keyed by a peer id yet. Buckets are keyed
        // by source endpoint so one flooding sender cannot starve a legitimate client's
        // handshake. The table is cleared if spoofed sources grow it past the cap.
        private readonly RateLimiter _preAuthLimiter = new RateLimiter(maxTokens: 32, refillRatePerSecond: 16);
        private const int MaxPreAuthBuckets = 1024;
        private const int MaxDatagramsPerPoll = 256;
        private readonly ConnectionAuthenticator _authenticator = new ConnectionAuthenticator();
        private readonly ulong _gameVersionTag;
        // Derived after the HMAC challenge; authenticates every post-handshake datagram
        // (data, ACK, ping/pong, disconnect). Null for legacy direct-IP no-code sessions.
        private byte[]? _sessionKey;
        private string? _roomCode;
        private bool _requireRoomCode = true;

        /// <summary>
        /// Defaults to true. Set false explicitly to allow unauthenticated direct-IP
        /// clients on a trusted private network.
        /// </summary>
        public bool RequireRoomCode
        {
            get => _requireRoomCode;
            set => _requireRoomCode = value;
        }

        // BUG-N1: sequence spaces are per (channel, delivery method). Unreliable and
        // ReliableOrdered traffic share a channel in this protocol (channel 0 carries the
        // 30 Hz unreliable transform stream and the reliable bench-checkpoint packet).
        // With a single per-channel counter the first reliable packet on channel 0 got a
        // sequence in the hundreds/thousands while the receiver still expected 0, so it
        // was buffered as "future" forever and the bench checkpoint was never applied.
        private readonly Dictionary<(byte Channel, DeliveryMethod Method), uint> _sendSequences = new();
        private readonly Dictionary<byte, uint> _expectedReceiveSequences = new();
        private readonly Dictionary<byte, uint> _latestSequencedReceived = new();
        private readonly HashSet<byte> _sequencedInitialized = new();
        private readonly Dictionary<byte, SortedDictionary<uint, byte[]>> _pendingReliable = new();
        private readonly List<uint> _staleKeysScratch = new();
        private readonly LinkedList<SentReliablePacket> _unacknowledged = new();
        private readonly Dictionary<(byte channel, DeliveryMethod method, uint sequence), LinkedListNode<SentReliablePacket>> _unacknowledgedIndex = new();
        private const int MaxUnacknowledgedPackets = NetworkLimits.ReliableBacklogCap;

        private long _lastPingSentMs;
        private long _lastReceivedMs;
        // Connection attempt tracking for client-side timeout (UX: avoid stuck "Connecting" state)
        private long _connectionAttemptStartMs;
        private const long ConnectionTimeoutMs = 10000;
        private const long HeartbeatTimeoutMs = 15000;

        /// <summary>
        /// BUG-P6: timeouts scale with the measured RTT so a WAN peer with a 300 ms ping
        /// is not falsely declared dead (fixed 15 s was too short) and a LAN peer is not
        /// kept waiting the full 15 s after a real outage (fixed was too long). Base values
        /// are floors; the adaptive value is <c>max(base, rtt * 4 + margin)</c>.
        /// </summary>
        private long AdaptiveConnectionTimeoutMs => Math.Max(ConnectionTimeoutMs, (long)_rttMs * 4 + 5000);
        private long AdaptiveHeartbeatTimeoutMs => Math.Max(HeartbeatTimeoutMs, (long)_rttMs * 4 + 5000);

        // BUG-02/BUG-03: transport events are enqueued under _lock and drained after the
        // lock is released, because handler callbacks re-enter the transport
        // (Send / Disconnect / death-state chains) and must not run while it is held.
        private readonly Queue<DeferredEvent> _pendingEvents = new();
        private long _sessionGeneration;

        // ReliableUnordered delivers immediately within a bounded window rooted at the
        // oldest missing sequence. Future packets beyond that window are not ACKed, so
        // advancing traffic cannot evict an undelivered reliable packet permanently.
        private readonly Dictionary<byte, UnorderedReplayWindow> _receivedUnordered = new();

        internal enum ReplayStatus
        {
            Accepted,
            Duplicate,
            Stale
        }

        internal sealed class UnorderedReplayWindow
        {
            private const uint Capacity = 4096;
            private readonly bool[] _seen = new bool[Capacity];
            private uint _nextExpected;

            internal UnorderedReplayWindow(uint initialSequence = 0)
            {
                _nextExpected = initialSequence;
            }

            public ReplayStatus Process(uint sequence)
            {
                // Everything below the contiguous watermark has already been delivered.
                // ACK duplicates even after their individual ring slots are reclaimed.
                if (IsSequenceOlder(sequence, _nextExpected)) return ReplayStatus.Duplicate;

                // Keep a hole reachable forever. Reject far-future packets without ACK
                // rather than letting them advance the window past a missing delivery.
                if (unchecked(sequence - _nextExpected) >= Capacity) return ReplayStatus.Stale;

                uint slot = sequence % Capacity;
                if (_seen[slot]) return ReplayStatus.Duplicate;
                _seen[slot] = true;

                while (_seen[_nextExpected % Capacity])
                {
                    _seen[_nextExpected % Capacity] = false;
                    _nextExpected = unchecked(_nextExpected + 1);
                }
                return ReplayStatus.Accepted;
            }

            public bool IsNew(uint sequence)
            {
                return !IsSequenceOlder(sequence, _nextExpected) &&
                    unchecked(sequence - _nextExpected) < Capacity &&
                    !_seen[sequence % Capacity];
            }

            public bool Accept(uint sequence) => Process(sequence) == ReplayStatus.Accepted;
        }

        // BUG-A3: last time the client sent its Handshake frame. The initial datagram and
        // the host's HandshakeAck both travel unreliably, so the client must retransmit
        // while the handshake is still pending.
        private long _lastHandshakeSentMs;

        // Pre-allocated receive buffer to avoid per-poll GC pressure
        private const int MaxDatagramSize = 2048;
        // Leave one extra byte to identify truncation on platforms that return a prefix.
        private readonly byte[] _recvBuffer = new byte[MaxDatagramSize + 1];
        // Reused only while connected: handshake frames may store the endpoint as a
        // dictionary key, so those paths keep a fresh IPEndPoint.
        private readonly IPEndPoint _connectedSenderEndPoint = new IPEndPoint(IPAddress.Any, 0);

        // BUG-N2: heartbeat spoof protection — a packet from an unknown endpoint used to
        // refresh _lastReceivedMs before sender validation, letting an off-path attacker
        // keep a dead session "alive" forever.

        // Diagnostics: last unreliable sequence per channel is used to estimate packet loss.
        // Unreliable frames are never retransmitted, so sequence gaps are a genuine loss
        // signal (unlike reliable frames, which are repaired by retries).
        private readonly Dictionary<byte, uint> _lastUnreliableSequences = new();
        private long _lossWindowStartMs;
        private long _lossPacketsExpected;
        private long _lossPacketsLost;
        private volatile int _packetLossPercent;

        // Monotonic clock: DateTime.UtcNow jumps when the system clock is adjusted
        // (NTP/VPN/manual change) and broke RTT, heartbeat and retry timers. Stopwatch
        // is unaffected by wall-clock changes.
        private static readonly Stopwatch _clock = Stopwatch.StartNew();
        private static long GetTimestampMs() => _clock.ElapsedMilliseconds;

        #endregion

        #region Events and Properties

        public event Action<NetworkPeerId>? OnPeerConnected;
        public event Action<NetworkPeerId, DisconnectReason>? OnPeerDisconnected;
        public event Action<NetworkPeerId, byte[], int, int>? OnDataReceived;

        private volatile bool _isHost;
        private volatile bool _isConnected;
        private NetworkPeerId _localPeerId;
        private volatile int _rttMs = 30;
        private volatile int _boundPort;

        public bool IsHost => _isHost;
        public bool IsConnected => _isConnected;
        public NetworkPeerId LocalPeerId => _localPeerId;
        public NetworkPeerId? RemotePeerId => _remotePeerId;

        // Cached single-peer snapshot for ConnectedPeers. The UDP transport holds one
        // remote peer at a time, so the read-only view is reused until the peer id changes.
        private IReadOnlyList<NetworkPeerId> _connectedPeersSnapshot = System.Array.Empty<NetworkPeerId>();
        private NetworkPeerId? _connectedPeersSnapshotPeer;

        public System.Collections.Generic.IReadOnlyList<NetworkPeerId> ConnectedPeers
        {
            get
            {
                // Connection state is mutated under _lock; take the same lock so a peer
                // change cannot pair one peer id with another peer's cached snapshot.
                lock (_lock)
                {
                    NetworkPeerId? peer = _remotePeerId;
                    if (!peer.HasValue) return System.Array.Empty<NetworkPeerId>();

                    NetworkPeerId? cachedPeer = _connectedPeersSnapshotPeer;
                    if (cachedPeer.HasValue &&
                        cachedPeer.Value.Value == peer.Value.Value &&
                        string.Equals(cachedPeer.Value.DisplayName, peer.Value.DisplayName, StringComparison.Ordinal))
                    {
                        return _connectedPeersSnapshot;
                    }

                    var snapshot = System.Array.AsReadOnly(new[] { peer.Value });
                    _connectedPeersSnapshot = snapshot;
                    _connectedPeersSnapshotPeer = peer;
                    return snapshot;
                }
            }
        }
        public int RoundTripTimeMs => _rttMs;
        /// <summary>
        /// Unreliable packet loss estimate (0-100) over the last few seconds, based on
        /// sequence gaps on the unreliable channel.
        /// </summary>
        public int PacketLossPercent => _packetLossPercent;
        public int BoundPort => _boundPort;

        /// <inheritdoc />
        public int ReliableBacklogCount
        {
            get { lock (_lock) { return _unacknowledged.Count; } }
        }

        private long _droppedReliablePackets;
        private long _lastBacklogWarningMs;

        /// <inheritdoc />
        public long DroppedReliablePackets => System.Threading.Interlocked.Read(ref _droppedReliablePackets);

        #endregion

        #region Connection Management

        /// <summary>
        /// Initializes a new instance of the LiteNetLibTransport class.
        /// </summary>
        /// <param name="peerId">The unique identifier for this peer.</param>
        /// <param name="displayName">Optional display name for this peer.</param>
        /// <param name="gameVersion">Exact game build expected by this transport, when used in-game.</param>
        public LiteNetLibTransport(ulong peerId = 1, string displayName = "Player", string? gameVersion = null)
        {
            _localPeerId = new NetworkPeerId(peerId, displayName);
            _gameVersionTag = NetworkProtocol.GameVersionTag(gameVersion);
        }

        /// <summary>
        /// Assigns the local peer identity used in handshakes and in the
        /// <c>OriginPeerId</c> field of world-state packets. The menu calls this before
        /// hosting (id 1) and before joining (id 2): without it both sides used id 1 and
        /// revision tracking could not distinguish the origin.
        /// </summary>
        public void SetLocalPeerId(ulong peerId, string displayName = "Player")
        {
            if (peerId == 0)
                throw new ArgumentOutOfRangeException(nameof(peerId), "Peer id 0 is reserved");

            _localPeerId = new NetworkPeerId(peerId, displayName);
        }

        /// <summary>
        /// Sets the room code for connection authentication.
        /// Must be called before StartHost or Connect.
        /// </summary>
        public void SetRoomCode(string roomCode)
        {
            _roomCode = roomCode;
        }

        private void ResetSessionState()
        {
            // Any event already queued belongs to the session being torn down. It must not
            // be delivered after a new StartHost/Connect (for example a stale disconnect
            // event tearing down a freshly started session).
            ClearPendingEvents();
            _sessionGeneration++;

            foreach (var node in _unacknowledged)
            {
                ReturnPooledBuffer(node.Envelope);
            }
            _reliableQueue.Clear();
            _latestControl.Clear();
            _unreliableReplay.Clear();
            _controlSequence = 0;
            _sendSequences.Clear();
            _expectedReceiveSequences.Clear();
            _latestSequencedReceived.Clear();
            _sequencedInitialized.Clear();
            _pendingReliable.Clear();
            _staleKeysScratch.Clear();
            _unacknowledged.Clear();
            _unacknowledgedIndex.Clear();
            _receivedUnordered.Clear();
            _lastUnreliableSequences.Clear();
            _lossWindowStartMs = 0;
            _lossPacketsExpected = 0;
            _lossPacketsLost = 0;
            _packetLossPercent = 0;
            _lastPingSentMs = 0;
            _lastReceivedMs = 0;
            _lastHandshakeSentMs = 0;
            _rttMs = 30;
            _connectionAttemptStartMs = 0;
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(_challengeKey);
            _clientChallenge = null;
            _clientChallengeReceivedAt = 0;
            ClearSessionKey();
            _authenticator.Reset();
        }

        /// <summary>
        /// Starts hosting a game session on the specified port.
        /// </summary>
        /// <param name="port">The UDP port to bind to.</param>
        public void StartHost(int port = 7777)
        {
            lock (_lock)
            {
                CloseSocket();
                ResetSessionState();

                Socket? socket = null;
                try
                {
                    socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)
                    {
                        Blocking = false
                    };

                    // Enable socket reuse and avoid ICMP unreachable errors on Windows
                    socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                    const int SIO_UDP_CONNRESET = -1744830452;
                    try
                    {
                        socket.IOControl(SIO_UDP_CONNRESET, new byte[] { 0 }, null);
                    }
                    catch (Exception ex)
                    {
                        // Log but don't fail - this is Windows-specific optimization
                        CoopLog.Warn($"Failed to set SIO_UDP_CONNRESET: {ex.Message}");
                    }

                    socket.Bind(new IPEndPoint(IPAddress.Any, port));
                    _boundPort = ((IPEndPoint)socket.LocalEndPoint!).Port;
                    _socket = socket;
                    _remoteEndPoint = null;
                    _remotePeerId = null;
                    _isHost = true;
                    _isConnected = false;
                }
                catch
                {
                    if (socket != null)
                    {
                        try { socket.Close(); } catch { /* best effort */ }
                    }
                    _socket = null;
                    _boundPort = 0;
                    _remoteEndPoint = null;
                    _remotePeerId = null;
                    _isHost = false;
                    _isConnected = false;
                    throw;
                }
            }
        }

        /// <summary>
        /// Connects to a remote host using the specified address or room code.
        /// </summary>
        /// <param name="addressOrCode">The IP address:port or room code to connect to.</param>
        public void Connect(string addressOrCode)
        {
            IPAddress targetIp;
            int targetPort;

            // Reject deprecated 8-character compact codes (weak 2-bit CRC)
            if (RoomCodeCodec.IsDeprecatedCode(addressOrCode))
            {
                throw new ArgumentException(
                    "8-character room codes are deprecated due to weak security. " +
                    "Please use the 12-character code format (SK-XXXX-XXXX-XXXX).",
                    nameof(addressOrCode));
            }

            if (RoomCodeCodec.TryCanonicalize(addressOrCode, out string canonicalCode))
            {
                RoomCodeCodec.TryDecode(canonicalCode, out IPAddress decodedIp, out int decodedPort);
                targetIp = decodedIp;
                targetPort = decodedPort;
                // BUG-B2: store the CANONICAL code form — the host HMACs against its own
                // Encode() output, so both sides must key the challenge-response on the
                // exact same string (the raw input may differ in case/hyphenation).
                // TryCanonicalize preserves the random secret suffix (issue #1.1): the
                // legacy 12-character code is derivable from IP:port and is not a secret.
                _roomCode = canonicalCode;
            }
            else
            {
                // BUG-N3: direct IP:port connection — drop any room code left over from a
                // previous hosting/join attempt. Otherwise the client advertises "I have a
                // code" in the handshake and the host challenges it with its own code, so
                // the HMAC never matches and the connection is refused forever.
                _roomCode = null;

                // Parse standard host:port or IP:port
                string[] parts = addressOrCode.Split(':');
                if (parts.Length == 2 && int.TryParse(parts[1], out int p))
                {
                    targetPort = p;
                    if (!IPAddress.TryParse(parts[0], out targetIp!))
                    {
                        try
                        {
                            var addresses = Dns.GetHostAddresses(parts[0]);
                            if (addresses.Length == 0)
                                throw new ArgumentException($"DNS resolution returned no addresses for: {parts[0]}");
                            targetIp = addresses[0];
                        }
                        catch (Exception ex) when (ex is SocketException || ex is ArgumentException)
                        {
                            throw new ArgumentException($"Failed to resolve hostname '{parts[0]}': {ex.Message}", nameof(addressOrCode), ex);
                        }
                    }
                }
                else if (IPAddress.TryParse(addressOrCode, out targetIp!))
                {
                    targetPort = 7777;
                }
                else
                {
                    throw new ArgumentException("Invalid address or room code.", nameof(addressOrCode));
                }
            }

            lock (_lock)
            {
                CloseSocket();
                ResetSessionState();

                Socket? socket = null;
                try
                {
                    socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)
                    {
                        Blocking = false
                    };

                    // Enable socket reuse and avoid ICMP unreachable errors on Windows
                    const int SIO_UDP_CONNRESET = -1744830452;
                    try
                    {
                        socket.IOControl(SIO_UDP_CONNRESET, new byte[] { 0 }, null);
                    }
                    catch (Exception ex)
                    {
                        // Log but don't fail - this is Windows-specific optimization
                        CoopLog.Warn($"Failed to set SIO_UDP_CONNRESET: {ex.Message}");
                    }

                    socket.Bind(new IPEndPoint(IPAddress.Any, 0));
                    _boundPort = ((IPEndPoint)socket.LocalEndPoint!).Port;
                    _socket = socket;

                    _remoteEndPoint = new IPEndPoint(targetIp, targetPort);
                    _remotePeerId = null;
                    _isHost = false;
                    _isConnected = false;
                    _connectionAttemptStartMs = GetTimestampMs();
                    _lastHandshakeSentMs = 0;

                    // Send initial handshake
                    SendEnvelope(UdpFrameType.Handshake, channel: 0, sequence: 0, method: DeliveryMethod.Unreliable, payload: BuildHandshakePayload());
                }
                catch
                {
                    if (socket != null)
                    {
                        try { socket.Close(); } catch { /* best effort */ }
                    }
                    _socket = null;
                    _boundPort = 0;
                    _remoteEndPoint = null;
                    _remotePeerId = null;
                    _isHost = false;
                    _isConnected = false;
                    _connectionAttemptStartMs = 0;
                    throw;
                }
            }
        }

        /// <summary>
        /// BUG-B2: builds the Handshake payload — peer id (8 bytes) plus a flag byte telling
        /// the host whether this client carries a room code for HMAC challenge-response.
        /// Direct-IP clients (no code) keep the legacy unauthenticated path; the host must
        /// not challenge a client that cannot answer.
        /// </summary>
        private byte[] BuildHandshakePayload()
        {
            byte[] payload = new byte[_gameVersionTag == 0 ? 11 : 19];
            Buffer.BlockCopy(BitConverter.GetBytes(LocalPeerId.Value), 0, payload, 0, 8);
            payload[8] = (byte)(_roomCode != null ? 1 : 0);
            Buffer.BlockCopy(BitConverter.GetBytes(ProtocolVersion), 0, payload, 9, 2);
            if (_gameVersionTag != 0)
                BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(11), _gameVersionTag);
            return payload;
        }

        private byte[] BuildHandshakeAckPayload()
        {
            byte[] payload = new byte[_gameVersionTag == 0 ? 10 : 18];
            Buffer.BlockCopy(BitConverter.GetBytes(LocalPeerId.Value), 0, payload, 0, 8);
            Buffer.BlockCopy(BitConverter.GetBytes(ProtocolVersion), 0, payload, 8, 2);
            if (_gameVersionTag != 0)
                BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(10), _gameVersionTag);
            return payload;
        }

        private bool MatchesGameVersion(ReadOnlySpan<byte> payload, int offset) => _gameVersionTag == 0
            ? payload.Length == offset
            : payload.Length == offset + sizeof(ulong) &&
              BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(offset)) == _gameVersionTag;

        /// <summary>
        /// Drops the current peer but keeps the listening socket open (host only), so the
        /// partner can reconnect without the host having to re-open the session.
        /// BUG-N13: timeouts used to call <see cref="Disconnect(DisconnectReason)"/>, which
        /// closed the socket — the host stopped listening, so the client's advertised
        /// auto-reconnect could never complete after a transient outage.
        /// </summary>
        private void DropPeerForTimeout(DisconnectReason reason)
        {
            lock (_lock)
            {
                if (_socket == null) return;

                bool wasConnected = IsConnected;
                var peer = _remotePeerId ?? new NetworkPeerId(0);
                _isConnected = false;
                _remoteEndPoint = null;
                _remotePeerId = null;
                _authenticator.Reset();
                _rateLimiter.RemovePeer(peer);
                ResetSessionState();

                if (wasConnected)
                {
                    _pendingEvents.Enqueue(new DeferredEvent(DeferredEventKind.PeerDisconnected, peer, reason, generation: _sessionGeneration));
                }
            }
        }

        /// <summary>
        /// Disconnects gracefully from the current session.
        /// </summary>
        public void Disconnect() => Disconnect(DisconnectReason.GracefulDisconnect);

        /// <summary>
        /// Disconnects from the current session with the specified reason.
        /// </summary>
        /// <param name="reason">The reason for disconnection.</param>
        public void Disconnect(DisconnectReason reason)
        {
            lock (_lock)
            {
                // If socket is null, we're already fully disconnected
                if (_socket == null)
                {
                    return;
                }

                // Send disconnect packet if we have a remote endpoint
                if (_remoteEndPoint != null)
                {
                    try
                    {
                        SendEnvelope(UdpFrameType.Disconnect, 0, 0, DeliveryMethod.Unreliable, ReadOnlySpan<byte>.Empty);
                    }
                    catch (Exception ex)
                    {
                        // Log but don't fail - we're disconnecting anyway
                        CoopLog.Warn($"[LiteNetLibTransport] Failed to send disconnect packet: {ex.Message}");
                    }
                }

                bool wasConnected = IsConnected;
                var peer = _remotePeerId ?? new NetworkPeerId(0);
                _isConnected = false;
                _remoteEndPoint = null;
                _remotePeerId = null;

                _rateLimiter.RemovePeer(peer);
                ResetSessionState();
                CloseSocket();

                if (wasConnected)
                {
                    // BUG-02: defer the event - handlers re-enter the transport (Send /
                    // Disconnect / session teardown) and must not run while _lock is held.
                    _pendingEvents.Enqueue(new DeferredEvent(DeferredEventKind.PeerDisconnected, peer, reason, generation: _sessionGeneration));
                }
            }
        }

        #endregion

        #region Helper Methods

        private void ClearPendingEvents()
        {
            while (_pendingEvents.Count > 0)
            {
                var e = _pendingEvents.Dequeue();
                if (e.DataPooled) ReturnPooledBuffer(e.Data);
            }
        }

        private static void ReturnPooledBuffer(byte[]? buffer)
        {
            if (buffer != null)
            {
                // Clear on return: pooled arrays may be handed to another subsystem that
                // reads past the current envelope length. Wiping prevents stale packet data
                // (including room-code-authenticated frames) from leaking into later traffic.
                ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            }
        }

        private void WriteChallenge(Span<byte> cookie, IPEndPoint endpoint, ulong peerId, uint bucket)
        {
            Span<byte> input = stackalloc byte[18];
            if (!endpoint.Address.TryWriteBytes(input.Slice(0, 4), out int written) || written != 4)
                throw new ArgumentException("An IPv4 endpoint is required.", nameof(endpoint));
            BinaryPrimitives.WriteUInt16LittleEndian(input.Slice(4), (ushort)endpoint.Port);
            BinaryPrimitives.WriteUInt64LittleEndian(input.Slice(6), peerId);
            BinaryPrimitives.WriteUInt32LittleEndian(input.Slice(14), bucket);

            Span<byte> hash = stackalloc byte[32];
            using var hmac = new HMACSHA256(_challengeKey);
            if (!hmac.TryComputeHash(input, hash, out _))
                throw new InvalidOperationException("Challenge generation failed.");

            BinaryPrimitives.WriteUInt32LittleEndian(cookie, bucket);
            hash.Slice(0, ChallengeBytes - sizeof(uint)).CopyTo(cookie.Slice(sizeof(uint)));
        }

        private void SendEnvelope(UdpFrameType type, byte channel, uint sequence, DeliveryMethod method, ReadOnlySpan<byte> payload)
        {
            SendEnvelopeTo(_remoteEndPoint, type, channel, sequence, method, payload);
        }

        private void SendEnvelopeTo(EndPoint? target, UdpFrameType type, byte channel, uint sequence, DeliveryMethod method, ReadOnlySpan<byte> payload)
        {
            if (_socket == null || target == null) return;

            bool includeMac = _sessionKey != null && NeedsMac(type);
            if (includeMac && (type == UdpFrameType.Ping || type == UdpFrameType.Pong || type == UdpFrameType.Disconnect))
                sequence = ++_controlSequence;
            int envelopeLength = 8 + payload.Length + (includeMac ? MacSizeBytes : 0);
            byte[] envelope = ArrayPool<byte>.Shared.Rent(envelopeLength);
            try
            {
                WriteEnvelope(envelope, type, channel, sequence, method, payload, includeMac);
                _socket.SendTo(envelope, 0, envelopeLength, SocketFlags.None, target);
            }
            catch (SocketException ex) { CoopLog.Warn($"Socket error: {ex.Message}"); }
            catch (ObjectDisposedException ex) { CoopLog.Warn($"Socket disposed: {ex.Message}"); }
            catch (Exception ex) { CoopLog.Warn($"SendEnvelope error: {ex.Message}"); }
            finally
            {
                ReturnPooledBuffer(envelope);
            }
        }

        private void WriteEnvelope(
            byte[] buffer,
            UdpFrameType type,
            byte channel,
            uint sequence,
            DeliveryMethod method,
            ReadOnlySpan<byte> payload,
            bool includeMac)
        {
            buffer[0] = (byte)type;
            buffer[1] = channel;
            buffer[2] = (byte)method;
            BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(3, 4), sequence);
            buffer[7] = includeMac ? FlagMacPresent : (byte)0;
            payload.CopyTo(buffer.AsSpan(8));
            if (includeMac)
            {
                AppendMac(buffer, 8 + payload.Length);
            }
        }

        /// <summary>
        /// Frames exchanged before the challenge completes have no session key yet.
        /// Everything else is authenticated with a truncated HMAC.
        /// </summary>
        private static bool RequiresMac(UdpFrameType type) =>
            type == UdpFrameType.Data ||
            type == UdpFrameType.Ack ||
            type == UdpFrameType.Ping ||
            type == UdpFrameType.Pong ||
            type == UdpFrameType.Disconnect;

        /// <summary>
        /// The handshake ack is normally a pre-auth frame, but once the challenge has
        /// derived a session key it must be authenticated as well.
        /// </summary>
        private bool NeedsMac(UdpFrameType type) =>
            RequiresMac(type) ||
            (type == UdpFrameType.HandshakeAck && _sessionKey != null);

        private void SetSessionKey(byte[]? key)
        {
            _hmac?.Dispose();
            _receiveHmac?.Dispose();
            _sessionKey = key;
            _hmac = null;
            _receiveHmac = null;
            if (key == null || key.Length == 0) return;

            using var derivation = new HMACSHA256(key);
            var clientToHost = derivation.ComputeHash(new byte[] { 0 });
            var hostToClient = derivation.ComputeHash(new byte[] { 1 });
            _hmac = new HMACSHA256(IsHost ? hostToClient : clientToHost);
            _receiveHmac = new HMACSHA256(IsHost ? clientToHost : hostToClient);
        }

        private void ClearSessionKey() => SetSessionKey(null);

        private void AppendMac(byte[] buffer, int headerAndPayloadLength)
        {
            if (_hmac == null)
            {
                throw new InvalidOperationException("Cannot append a MAC without a session key");
            }

            Span<byte> hash = stackalloc byte[HmacHashBytes];
            if (!_hmac.TryComputeHash(
                    buffer.AsSpan(0, headerAndPayloadLength),
                    hash,
                    out int written) ||
                written < MacSizeBytes)
            {
                throw new InvalidOperationException("HMAC computation failed");
            }

            hash.Slice(0, MacSizeBytes).CopyTo(buffer.AsSpan(headerAndPayloadLength, MacSizeBytes));
        }

        private bool ValidateMac(ReadOnlySpan<byte> headerAndPayload, ReadOnlySpan<byte> receivedMac)
        {
            if (_receiveHmac == null || receivedMac.Length != MacSizeBytes) return false;

            Span<byte> hash = stackalloc byte[HmacHashBytes];
            if (!_receiveHmac.TryComputeHash(headerAndPayload, hash, out int written) ||
                written < MacSizeBytes)
            {
                return false;
            }

            int diff = 0;
            for (int i = 0; i < MacSizeBytes; i++)
            {
                diff |= hash[i] ^ receivedMac[i];
            }
            return diff == 0;
        }

        private void CloseSocket()
        {
            var socket = _socket;
            _socket = null; // Clear reference first to prevent use-after-close
            if (socket != null)
            {
                try
                {
                    socket.Shutdown(SocketShutdown.Both);
                }
                catch (Exception) { /* Socket may not be connected */ }
                try
                {
                    socket.Close();
                }
                catch (Exception ex) { CoopLog.Warn($"Socket close error: {ex.Message}"); }
            }
            _boundPort = 0;
        }

        /// <summary>
        /// Disposes the transport and releases all resources.
        /// </summary>
        public void Dispose()
        {
            Disconnect();
        }

        #endregion
    }
}
