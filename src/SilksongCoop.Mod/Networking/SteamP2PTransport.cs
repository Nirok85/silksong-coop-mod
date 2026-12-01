// SteamP2PTransport.cs — Steamworks.NET P2P network transport using lobbies and SteamNetworking.
// Handles lobby creation/joining, friend invites, P2P packet streaming, and connection lifecycle.
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using SilksongCoop.Core.Networking;
using Steamworks;

namespace SilksongCoop.Mod.Networking
{
    /// <summary>
    /// Steamworks.NET P2P network transport utilizing SteamMatchmaking lobbies,
    /// Steam Friends overlay invites, and SteamNetworking P2P packet streaming.
    /// </summary>
    public partial class SteamP2PTransport : INetworkTransport, IMultiPeerTransport
    {
        #region Fields and State

        private CSteamID _lobbyId = CSteamID.Nil;
        private CSteamID _remoteSteamId = CSteamID.Nil;

        /// <summary>
        /// Additional lobby members beyond the primary peer. The primary peer keeps the
        /// original single-peer code path (RTT probes, heartbeat, reconnect) intact; these
        /// entries turn the transport into a full-mesh 3+ player transport.
        /// </summary>
        private sealed class AdditionalPeer
        {
            public CSteamID SteamId;
            public NetworkPeerId PeerId;
            public bool Validated;
            public bool Notified;
            public long LastSeenMs;
        }

        private readonly Dictionary<ulong, AdditionalPeer> _additionalPeers =
            new Dictionary<ulong, AdditionalPeer>();
        private readonly HashSet<ulong> _additionalRejectedPeers = new HashSet<ulong>();
        private readonly int _maxPlayers = 2;

        // A peer that failed protocol validation is kept out until it leaves the lobby.
        // Otherwise the next datagram would re-adopt it and restart the reject/disconnect
        // cycle several times per second.
        private CSteamID _protocolRejectedPeer = CSteamID.Nil;
        private long _connectionAttemptStartMs;

        // Async CreateLobby/JoinLobby callbacks may arrive after the user has switched
        // transports. The indexed call results drive each request. The generation also
        // invalidates queued reliable sends from the previous session.
        private int _sessionGeneration;
        private ulong _requestedLobbyId;

        private bool _creatingLobby;
        private long _lobbyCreateStartedMs;
        private readonly HashSet<CSteamID> _earlyHostLobbyEntries = new();
        // Monotonic clock: system-clock adjustments must not stretch or collapse the
        // Steam connection timeout.
        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private static long NowMs() => (long)(Clock.ElapsedTicks * 1000.0 / Stopwatch.Frequency);
        private const long SteamConnectionTimeoutMs = 15000;
        private readonly CallResult<LobbyCreated_t> _lobbyCreatedResult;
        private readonly CallResult<LobbyEnter_t> _lobbyJoinResult;
        private readonly Callback<LobbyEnter_t> _lobbyEnteredCallback;
        private readonly Callback<P2PSessionRequest_t> _p2pSessionRequestCallback;
        private readonly Callback<GameLobbyJoinRequested_t> _gameLobbyJoinRequestedCallback;
        private readonly Callback<LobbyChatUpdate_t> _lobbyChatUpdateCallback;
        private bool _disposed;
        
        // Fix: Reuse buffer to avoid allocation in hot path
        private byte[] _readBuffer = new byte[4096];

        // Steam has no wire-level protocol negotiation, so every game datagram is prefixed
        // with the protocol revision. A peer that does not speak the same revision is
        // disconnected instead of appearing "connected" while all packets are unusable.
        private byte[] _sendBuffer = new byte[4096];
        private const int ProtocolPrefixSize = sizeof(ushort) + sizeof(ulong);
        private readonly byte[] _protocolPrefix = new byte[ProtocolPrefixSize];
        private readonly string _gameVersion = UnityEngine.Application.version;
        private const string LobbyProtocolKey = "protocol_version";
        private const string LobbyGameVersionKey = "game_version";
        private const string LobbyMaxPlayersKey = "max_players";
        
        // Channels actually used by the protocol. The RTT probes live on the dedicated
        // control channel; channel 1 carries ActionTrigger/SceneTransition game data and
        // must be dispatched, not swallowed as transport control.
        private const int MinChannel = NetworkChannels.Min;
        private const int MaxChannel = NetworkChannels.Max;
        private const byte RttChannel = NetworkChannels.Control;

        // Guards against firing OnPeerConnected more than once when both the lobby
        // membership callback and the P2P session/packet paths observe the same peer.
        private bool _peerConnectNotified;

        // Application-level ping/pong on the dedicated control channel. The legacy Steam
        // P2P API exposes no RTT/loss counters, so this is the only portable way to feed the
        // diagnostics overlay and adaptive interpolation.
        private const byte RttPing = 0x50;
        private const byte RttPong = 0x51;
        private const int RttPingIntervalMs = 1000;
        private const int RttLossWindowMs = 5000;
        private const int SteamHeartbeatTimeoutMs = 15000;
        private const int MaxSteamDatagramsPerPoll = 256;
        // A single flooding channel used to consume the whole per-poll budget, delaying
        // game/control traffic on the channels after it. The poll is fair-share now.
        private const int MaxDatagramsPerChannelPerPoll = 64;
        // Legacy Steam P2P is documented around a 1 MiB payload ceiling. The discard cap
        // is deliberately above that so an oversized datagram can always be consumed and
        // its channel unblocked, while remaining bounded.
        private const int MaxSteamDiscardBytes = 8 * 1024 * 1024;
        // Upper bound for one P2P datagram. The reported size is untrusted, so the receive
        // buffer must never be resized to an attacker-controlled value.
        private const int MaxSteamDatagramBytes = 64 * 1024;
        private int _rttMs;
        private int _packetLossPercent;
        private long _lastPingSentMs;
        private long _lastPongReceivedMs;
        private long _lossWindowStartMs;
        private int _pingsSentInWindow;
        private int _pongsReceivedInWindow;
        private long _lastAdditionalHeartbeatMs;
        private int _pollChannelStart = MinChannel;
        private byte[] _discardBuffer = new byte[MaxSteamDatagramBytes];
        private readonly List<CSteamID> _stalePeersScratch = new();
        private readonly List<CSteamID> _failedReliablePeersScratch = new();
        private readonly byte[] _additionalHeartbeatBuffer = new byte[9];

        #endregion // Fields and State

        #region Events and Properties

        public event Action<NetworkPeerId>? OnPeerConnected;
        public event Action<NetworkPeerId, DisconnectReason>? OnPeerDisconnected;
        public event Action<NetworkPeerId, byte[], int, int>? OnDataReceived;

        public bool IsHost { get; private set; }
        public bool IsConnected { get; private set; }
        public NetworkPeerId LocalPeerId { get; private set; }

        // Lazily rebuilt snapshot for ConnectedPeers: primary peer (when connected) plus
        // every additional peer that already raised OnPeerConnected. Membership changes
        // mark it dirty; steady-state reads allocate nothing.
        private System.Collections.Generic.IReadOnlyList<NetworkPeerId> _connectedPeersSnapshot =
            Array.Empty<NetworkPeerId>();
        private bool _connectedPeersSnapshotDirty = true;

        public System.Collections.Generic.IReadOnlyList<NetworkPeerId> ConnectedPeers
        {
            get
            {
                if (_connectedPeersSnapshotDirty) RebuildConnectedPeersSnapshot();
                return _connectedPeersSnapshot;
            }
        }

        private void MarkConnectedPeersDirty()
        {
            _connectedPeersSnapshotDirty = true;
        }

        private void RebuildConnectedPeersSnapshot()
        {
            int count = (IsConnected && _remoteSteamId != CSteamID.Nil) ? 1 : 0;
            foreach (var pair in _additionalPeers)
            {
                if (pair.Value.Notified) count++;
            }

            if (count == 0)
            {
                _connectedPeersSnapshot = Array.Empty<NetworkPeerId>();
                _connectedPeersSnapshotDirty = false;
                return;
            }

            var snapshot = new NetworkPeerId[count];
            int index = 0;
            if (IsConnected && _remoteSteamId != CSteamID.Nil)
            {
                snapshot[index++] = new NetworkPeerId((ulong)_remoteSteamId);
            }
            foreach (var pair in _additionalPeers)
            {
                if (pair.Value.Notified) snapshot[index++] = pair.Value.PeerId;
            }

            _connectedPeersSnapshot = Array.AsReadOnly(snapshot);
            _connectedPeersSnapshotDirty = false;
        }

        public CSteamID CurrentLobbyId => _lobbyId;

        // Steamworks.NET's P2P API exposes no RTT/loss counters for lobby networking, so
        // these stay 0 (the UI treats 0 as "unknown" and hides the quality indicator).
        /// <inheritdoc />
        public int RoundTripTimeMs => _rttMs;
        /// <inheritdoc />
        public int PacketLossPercent => _packetLossPercent;

        /// <summary>
        /// Reliable sends refused by Steam are queued locally until the SDK accepts them.
        /// </summary>
        private readonly Dictionary<CSteamID, Queue<PendingSend>> _pendingReliable = new();
        private const int MaxPendingReliable = 4096;
        private readonly Dictionary<CSteamID, DisconnectReason> _failedReliablePeers = new();

        private readonly struct PendingSend
        {
            public readonly CSteamID Peer;
            public readonly byte[] Data;
            public readonly byte Channel;
            public readonly long Generation;
            public readonly long QueuedAtMs;

            public PendingSend(CSteamID peer, byte[] data, byte channel, long generation, long queuedAtMs)
            {
                Peer = peer;
                Data = data;
                Channel = channel;
                Generation = generation;
                QueuedAtMs = queuedAtMs;
            }
        }

        public int ReliableBacklogCount
        {
            get
            {
                int total = 0;
                foreach (var queue in _pendingReliable.Values) total += queue.Count;
                return total;
            }
        }

        public static BepInEx.Logging.ManualLogSource? Logger { get; set; }

        public static bool IsSteamAvailable
        {
            get
            {
                try
                {
                    return SteamAPI.IsSteamRunning();
                }
                catch
                {
                    return false;
                }
            }
        }

        internal static string InstalledGameBuild
        {
            get
            {
                try
                {
                    if (IsSteamAvailable && SteamApps.GetAppBuildId() is > 0 and var build)
                        return build.ToString(System.Globalization.CultureInfo.InvariantCulture);
                }
                catch
                {
                    // Steam may be unavailable before the game initializes its API.
                }

                return "unavailable";
            }
        }

        #endregion // Events and Properties

        #region Construction

        /// <summary>
        /// Initializes a new Steam P2P transport instance.
        /// </summary>
        /// <param name="maxPlayers">
        /// Total lobby size including the local player. Values below 2 fall back to 2.
        /// The default keeps the proven 2-player path; set 3..8 to enable the experimental
        /// full-mesh mode.
        /// </param>
        public SteamP2PTransport(int maxPlayers = 2)
        {
            _maxPlayers = Math.Clamp(maxPlayers, 2, 8);
            BinaryPrimitives.WriteUInt16LittleEndian(_protocolPrefix, NetworkProtocol.Version);
            BinaryPrimitives.WriteUInt64LittleEndian(_protocolPrefix.AsSpan(sizeof(ushort)), NetworkProtocol.GameVersionTag(_gameVersion));
            // BUG-14: never fall back to peer id 0 — the clone dictionaries key on
            // NetworkPeerId and a zero id could collide with the transport-default
            // sentinel. The Steam transport cannot connect without Steam anyway, but the
            // identity should stay well-formed.
            ulong localId = 1;
            string localName = "SteamPlayer";

            try
            {
                if (IsSteamAvailable)
                {
                    localId = SteamUser.GetSteamID().m_SteamID;
                    localName = SteamFriends.GetPersonaName();
                    SteamNetworking.AllowP2PPacketRelay(true);
                }
                else
                {
                    Logger?.LogWarning("Steam is not running; transport created with fallback peer identity (connection will not succeed until Steam is available)");
                }
            }
            catch (Exception ex)
            {
                Logger?.LogWarning($"Steam initialization error: {ex.Message}");
            }

            if (localId == 0)
            {
                localId = 1;
            }

            LocalPeerId = new NetworkPeerId(localId, localName);

            _lobbyCreatedResult = CallResult<LobbyCreated_t>.Create(OnLobbyCreated);
            _lobbyJoinResult = CallResult<LobbyEnter_t>.Create(OnLobbyJoinResult);
            _lobbyEnteredCallback = Callback<LobbyEnter_t>.Create(OnLobbyEntered);
            _p2pSessionRequestCallback = Callback<P2PSessionRequest_t>.Create(OnP2PSessionRequest);
            _gameLobbyJoinRequestedCallback = Callback<GameLobbyJoinRequested_t>.Create(OnGameLobbyJoinRequested);
            _lobbyChatUpdateCallback = Callback<LobbyChatUpdate_t>.Create(OnLobbyChatUpdate);
        }

        #endregion // Construction

        #region Connection Management
        internal event Action<int, ulong>? LobbyReady;
        internal int SessionGeneration => _sessionGeneration;

        internal static bool TryParseLobbyId(string? input, out ulong lobbyId) =>
            ulong.TryParse(input, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out lobbyId) &&
            new CSteamID(lobbyId).IsLobby() && new CSteamID(lobbyId).IsValid();

        /// <summary>
        /// Starts hosting a Steam lobby for other players to join.
        /// </summary>
        /// <param name="port">Unused for Steam transport (lobbies are identified by Steam ID).</param>
        public void StartHost(int port = 7777)
        {
            if (!IsSteamAvailable)
            {
                throw new InvalidOperationException("Steam is not initialized or offline.");
            }

            if (_creatingLobby) return;
            StartHostCore();
        }

        private void StartHostCore()
        {
            IsHost = true;
            IsConnected = false;
            _connectionAttemptStartMs = 0;

            // Re-hosting must not leak the previous lobby/P2P session: the fields are
            // about to be overwritten, so leave/close them explicitly first.
            ClearAdditionalPeers(DisconnectReason.GracefulDisconnect, notify: false);
            _additionalRejectedPeers.Clear();
            if (_lobbyId != CSteamID.Nil)
            {
                try { SteamMatchmaking.LeaveLobby(_lobbyId); } catch { /* best-effort */ }
            }
            if (_remoteSteamId != CSteamID.Nil)
            {
                try { SteamNetworking.CloseP2PSessionWithUser(_remoteSteamId); } catch { /* best-effort */ }
            }

            _remoteSteamId = CSteamID.Nil;
            _peerConnectNotified = false;
            _protocolRejectedPeer = CSteamID.Nil;
            _lobbyId = CSteamID.Nil;
            MarkConnectedPeersDirty();
            _requestedLobbyId = 0;
            ResetReliableQueues();
            _sessionGeneration++;
            _lobbyJoinResult.Cancel();
            var call = SteamMatchmaking.CreateLobby(ELobbyType.k_ELobbyTypeFriendsOnly, _maxPlayers);
            if (call == SteamAPICall_t.Invalid)
            {
                IsHost = false;
                throw new InvalidOperationException("Steam did not start lobby creation.");
            }
            _lobbyCreatedResult.Set(call);
            _lobbyCreateStartedMs = NowMs();
            _creatingLobby = true;
        }

        /// <summary>
        /// Connects to a Steam lobby using the provided lobby ID.
        /// </summary>
        /// <param name="addressOrCode">64-bit Steam Lobby ID as a string.</param>
        public void Connect(string addressOrCode)
        {
            if (!IsSteamAvailable)
            {
                throw new InvalidOperationException("Steam is not initialized or offline.");
            }

            // Parse BEFORE mutating transport/session state: an invalid lobby id must not
            // leave the previous session pointed at a half-switched Steam transport.
            if (!TryParseLobbyId(addressOrCode, out ulong lobbyIdVal))
            {
                throw new ArgumentException("Steam transport requires a valid 64-bit Steam Lobby ID.", nameof(addressOrCode));
            }

            ConnectLobby(lobbyIdVal);
        }

        internal void ConnectLobby(ulong lobbyIdVal)
        {
            CancelLobbyCreation();
            _lobbyJoinResult.Cancel();
            IsHost = false;
            // Drop the previous lobby/P2P session before joining a new one.
            ClearAdditionalPeers(DisconnectReason.GracefulDisconnect, notify: false);
            _additionalRejectedPeers.Clear();
            if (_lobbyId != CSteamID.Nil)
            {
                try { SteamMatchmaking.LeaveLobby(_lobbyId); } catch { /* best-effort */ }
            }
            if (_remoteSteamId != CSteamID.Nil)
            {
                try { SteamNetworking.CloseP2PSessionWithUser(_remoteSteamId); } catch { /* best-effort */ }
            }

            _remoteSteamId = CSteamID.Nil;
            _peerConnectNotified = false;
            _protocolRejectedPeer = CSteamID.Nil;
            _lobbyId = CSteamID.Nil;
            IsConnected = false;
            MarkConnectedPeersDirty();
            _connectionAttemptStartMs = NowMs();
            _requestedLobbyId = lobbyIdVal;
            ResetReliableQueues();
            _sessionGeneration++;
            var call = SteamMatchmaking.JoinLobby(new CSteamID(lobbyIdVal));
            if (call == SteamAPICall_t.Invalid)
                throw new InvalidOperationException("Steam did not start the lobby join.");
            _lobbyJoinResult.Set(call);
        }

        /// <summary>
        /// Opens the Steam overlay invite dialog for the current lobby.
        /// </summary>
        public void OpenInviteDialog()
        {
            if (IsSteamAvailable && _lobbyId != CSteamID.Nil)
            {
                SteamFriends.ActivateGameOverlayInviteDialog(_lobbyId);
            }
        }

        /// <summary>
        /// Disconnects from the current Steam lobby and closes all P2P sessions.
        /// </summary>
        public void Disconnect()
        {
            ResetReliableQueues();
            _sessionGeneration++;
            _lobbyJoinResult.Cancel();
            _requestedLobbyId = 0;
            CancelLobbyCreation();
            _protocolRejectedPeer = CSteamID.Nil;
            _additionalRejectedPeers.Clear();

            // Fire disconnect events for extra peers before the primary is cleared, so
            // the plugin can remove each clone independently.
            ClearAdditionalPeers(DisconnectReason.GracefulDisconnect, notify: true);

            if (_lobbyId != CSteamID.Nil)
            {
                try
                {
                    SteamMatchmaking.LeaveLobby(_lobbyId);
                }
                catch (Exception ex)
                {
                    Logger?.LogWarning($"Error leaving lobby: {ex.Message}");
                }
                _lobbyId = CSteamID.Nil;
            }
            _connectionAttemptStartMs = 0;

            if (_remoteSteamId != CSteamID.Nil)
            {
                try
                {
                    SteamNetworking.CloseP2PSessionWithUser(_remoteSteamId);
                }
                catch (Exception ex)
                {
                    Logger?.LogWarning($"Error closing P2P session: {ex.Message}");
                }

                NotifyPeerDisconnected(DisconnectReason.GracefulDisconnect);
            }
            else
            {
                IsConnected = false;
                _peerConnectNotified = false;
            }

            MarkConnectedPeersDirty();
        }

        #endregion // Connection Management

        #region Connection Notification Helpers

        /// <summary>
        /// Raises OnPeerConnected exactly once per session. Both the lobby-membership
        /// callback and the P2P packet path can discover the same peer, so this keeps
        /// the UI/clone spawner from being initialized twice.
        /// </summary>
        private void NotifyPeerConnected(CSteamID peer)
        {
            if (_peerConnectNotified) return;
            _peerConnectNotified = true;
            IsConnected = true;
            MarkConnectedPeersDirty();
            _connectionAttemptStartMs = 0;

            _rttMs = 0;
            _packetLossPercent = 0;
            _lastPingSentMs = 0;
            _lastPongReceivedMs = NowMs();
            _lossWindowStartMs = 0;
            _pingsSentInWindow = 0;
            _pongsReceivedInWindow = 0;

            string displayName = GetPersonaName(peer);

            try
            {
                OnPeerConnected?.Invoke(new NetworkPeerId(peer.m_SteamID, displayName));
            }
            catch (Exception ex)
            {
                Logger?.LogError($"[Steam] OnPeerConnected handler threw: {ex.Message}");
            }

            // Additional peers may have completed their handshake while the primary was
            // still pending; surface them only after the primary event above.
            NotifyPendingAdditionalPeers();
        }

        private void NotifyPeerDisconnected(DisconnectReason reason)
        {
            var peer = _remoteSteamId;
            RemoveQueuedReliable(peer);
            bool wasNotified = _peerConnectNotified;
            _remoteSteamId = CSteamID.Nil;
            MarkConnectedPeersDirty();
            _peerConnectNotified = false;
            _rttMs = 0;
            _packetLossPercent = 0;
            _lastPongReceivedMs = 0;

            if (wasNotified)
            {
                OnPeerDisconnected?.Invoke(new NetworkPeerId(peer.m_SteamID), reason);
            }

            // Keep a 3+ session alive if another validated peer remains.
            if (!PromoteAdditionalPeerToPrimary())
            {
                IsConnected = false;
            }
            MarkConnectedPeersDirty();
        }

        /// <summary>
        /// True when the given Steam user is a member of our current lobby. P2P session
        /// requests are only accepted from such users; "first packet wins" let any Steam
        /// user who knew the host's SteamID occupy the single co-op slot.
        /// </summary>
        private bool IsLobbyMember(CSteamID user)
        {
            if (user == CSteamID.Nil || _lobbyId == CSteamID.Nil) return false;

            try
            {
                int count = SteamMatchmaking.GetNumLobbyMembers(_lobbyId);
                for (int i = 0; i < count; i++)
                {
                    if (SteamMatchmaking.GetLobbyMemberByIndex(_lobbyId, i) == user)
                        return true;
                }
            }
            catch (Exception ex)
            {
                Logger?.LogWarning($"[Steam] Lobby membership check failed: {ex.Message}");
            }

            return false;
        }

        private static string GetPersonaName(CSteamID peer)
        {
            try
            {
                string persona = SteamFriends.GetFriendPersonaName(peer);
                if (!string.IsNullOrEmpty(persona)) return persona;
            }
            catch
            {
                // Cosmetic only.
            }
            return peer.m_SteamID.ToString();
        }

        private void SendHandshake(CSteamID peer)
        {
            try
            {
                if (!SteamNetworking.SendP2PPacket(
                        peer, _protocolPrefix, ProtocolPrefixSize,
                        EP2PSend.k_EP2PSendReliable, 2))
                {
                    Logger?.LogWarning($"[Steam] Failed to send handshake to {peer.m_SteamID}");
                }
            }
            catch (Exception ex)
            {
                Logger?.LogWarning($"[Steam] Failed to send handshake: {ex.Message}");
            }
        }

        /// <summary>
        /// Registers an extra lobby member and starts the full-mesh handshake. The primary
        /// peer keeps its original code path; this is only used when the lobby is larger
        /// than two players.
        /// </summary>
        private void AddAdditionalPeer(CSteamID peer)
        {
            if (peer == CSteamID.Nil || _additionalRejectedPeers.Contains(peer.m_SteamID))
                return;
            if (_additionalPeers.ContainsKey(peer.m_SteamID)) return;

            int remoteCount = (_remoteSteamId != CSteamID.Nil ? 1 : 0) + _additionalPeers.Count;
            if (remoteCount >= MaxRemotePeers)
            {
                Logger?.LogWarning($"[Steam] Lobby full; rejecting extra member {peer.m_SteamID}");
                try { SteamNetworking.CloseP2PSessionWithUser(peer); } catch { /* best-effort */ }
                return;
            }

            _additionalPeers[peer.m_SteamID] = new AdditionalPeer
            {
                SteamId = peer,
                PeerId = new NetworkPeerId(peer.m_SteamID, GetPersonaName(peer)),
                Notified = false,
                LastSeenMs = NowMs()
            };
            MarkConnectedPeersDirty();

            try
            {
                SteamNetworking.AcceptP2PSessionWithUser(peer);
                SendHandshake(peer);
            }
            catch (Exception ex)
            {
                Logger?.LogWarning($"[Steam] Failed to prepare additional peer {peer.m_SteamID}: {ex.Message}");
            }
        }

        private void NotifyAdditionalPeerConnected(CSteamID peer)
        {
            if (!_additionalPeers.TryGetValue(peer.m_SteamID, out var entry)) return;
            entry.Validated = true;
            entry.LastSeenMs = NowMs();

            // Keep the plugin's "first peer" path deterministic: the primary handshake
            // must reach the game layer before any additional OnPeerConnected event.
            if (!_peerConnectNotified) return;

            FireAdditionalPeerConnected(entry);
        }

        private void FireAdditionalPeerConnected(AdditionalPeer entry)
        {
            if (entry.Notified) return;
            entry.Notified = true;
            MarkConnectedPeersDirty();
            IsConnected = true;
            _connectionAttemptStartMs = 0;
            OnPeerConnected?.Invoke(entry.PeerId);
        }

        private void NotifyPendingAdditionalPeers()
        {
            List<AdditionalPeer>? pending = null;
            foreach (var pair in _additionalPeers)
            {
                if (pair.Value.Validated && !pair.Value.Notified)
                {
                    (pending ??= new List<AdditionalPeer>()).Add(pair.Value);
                }
            }

            if (pending == null) return;
            for (int i = 0; i < pending.Count; i++)
            {
                FireAdditionalPeerConnected(pending[i]);
            }
        }

        private void NotifyAdditionalPeerDisconnected(CSteamID peer, DisconnectReason reason)
        {
            if (!_additionalPeers.TryGetValue(peer.m_SteamID, out var entry)) return;
            RemoveQueuedReliable(peer);
            _additionalPeers.Remove(peer.m_SteamID);
            MarkConnectedPeersDirty();

            if (entry.Notified)
            {
                OnPeerDisconnected?.Invoke(entry.PeerId, reason);
            }

            if (_remoteSteamId == CSteamID.Nil && !HasNotifiedAdditionalPeer())
            {
                IsConnected = false;
            }
            MarkConnectedPeersDirty();
        }

        private bool HasNotifiedAdditionalPeer()
        {
            foreach (var pair in _additionalPeers)
            {
                if (pair.Value.Notified) return true;
            }
            return false;
        }

        /// <summary>
        /// When the primary peer leaves, keep the session alive by promoting the first
        /// already-validated additional peer to the primary slot. Its connection and clone
        /// already exist, so no second OnPeerConnected event is emitted.
        /// </summary>
        private bool PromoteAdditionalPeerToPrimary()
        {
            ulong promoteKey = 0;
            AdditionalPeer? promote = null;
            foreach (var pair in _additionalPeers)
            {
                if (pair.Value.Notified)
                {
                    promoteKey = pair.Key;
                    promote = pair.Value;
                    break;
                }
            }

            if (promote == null) return false;

            _additionalPeers.Remove(promoteKey);
            _remoteSteamId = promote.SteamId;
            MarkConnectedPeersDirty();
            _peerConnectNotified = true;
            IsConnected = true;
            _rttMs = 0;
            _packetLossPercent = 0;
            _lastPingSentMs = 0;
            _lastPongReceivedMs = NowMs();
            _lossWindowStartMs = 0;
            _pingsSentInWindow = 0;
            _pongsReceivedInWindow = 0;
            return true;
        }

        private void ClearAdditionalPeers(DisconnectReason reason, bool notify)
        {
            if (_additionalPeers.Count == 0) return;

            var removed = new List<AdditionalPeer>(_additionalPeers.Values);
            _additionalPeers.Clear();
            MarkConnectedPeersDirty();
            for (int i = 0; i < removed.Count; i++)
            {
                RemoveQueuedReliable(removed[i].SteamId);
                try { SteamNetworking.CloseP2PSessionWithUser(removed[i].SteamId); } catch { /* best-effort */ }
                if (notify && removed[i].Notified)
                {
                    OnPeerDisconnected?.Invoke(removed[i].PeerId, reason);
                }
            }
        }

        #endregion // Connection Notification Helpers

        #region Event Processing

        /// <summary>
        /// Processes Steam callbacks and polls for incoming P2P packets.
        /// </summary>
        public void PollEvents()
        {
            if (_disposed || !IsSteamAvailable) return;

            // 1. Process Steam callbacks
            try
            {
                SteamAPI.RunCallbacks();
            }
            catch (Exception ex)
            {
                Logger?.LogError($"[Steam] RunCallbacks threw: {ex.Message}");
            }

            if (_creatingLobby && NowMs() - _lobbyCreateStartedMs > SteamConnectionTimeoutMs)
            {
                Logger?.LogWarning("[Steam] Lobby creation timed out");
                CancelLobbyCreation();
                IsHost = false;
                OnPeerDisconnected?.Invoke(new NetworkPeerId(0), DisconnectReason.ConnectionFailed);
            }

            if (!IsConnected && _connectionAttemptStartMs > 0 && !IsHost)
            {
                long elapsed = NowMs() - _connectionAttemptStartMs;
                if (elapsed > SteamConnectionTimeoutMs)
                {
                    _connectionAttemptStartMs = 0;
                    Logger?.LogWarning("[Steam] Connection timeout");

                    // Invalidate the in-flight lobby operation. Without this, a late
                    // LobbyEnter callback after the timeout was still accepted and could
                    // connect the player to a lobby the session had already abandoned.
                    _lobbyJoinResult.Cancel();
                    _requestedLobbyId = 0;

                    // NotifyPeerDisconnected() suppresses the event when no peer was ever
                    // accepted, which left the UI stuck on "Connecting" forever. A failed
                    // attempt is a real disconnect for the session.
                    if (_lobbyId != CSteamID.Nil)
                    {
                        try { SteamMatchmaking.LeaveLobby(_lobbyId); } catch { /* best-effort */ }
                        _lobbyId = CSteamID.Nil;
                    }

                    // Leaving the lobby is not enough: the P2P session and the remembered
                    // peer id survived the timeout. A delayed protocol-valid datagram from
                    // the abandoned host then bypassed the lobby-membership check and
                    // resurrected the connection after the user had already left.
                    ClearAdditionalPeers(DisconnectReason.Timeout, notify: true);
                    if (_remoteSteamId != CSteamID.Nil)
                    {
                        try { SteamNetworking.CloseP2PSessionWithUser(_remoteSteamId); } catch { /* best-effort */ }
                        _remoteSteamId = CSteamID.Nil;
                    }

                    IsConnected = false;
                    _peerConnectNotified = false;
                    _protocolRejectedPeer = CSteamID.Nil;
                    _lastPongReceivedMs = 0;
                    MarkConnectedPeersDirty();
                    OnPeerDisconnected?.Invoke(new NetworkPeerId(0), DisconnectReason.Timeout);
                }
            }

            // Drain incoming packet queue before checking heartbeat timeout so queued
            // pongs and data packets refresh liveness timestamps first.
            DrainIncomingP2PPackets();

            // Application-level RTT/loss probes (legacy Steam P2P has no counters).
            if (IsConnected && _remoteSteamId != CSteamID.Nil)
            {
                long now = NowMs();
                if (_lossWindowStartMs == 0) _lossWindowStartMs = now;

                if (now - _lastPingSentMs >= RttPingIntervalMs)
                {
                    _lastPingSentMs = now;
                    SendRttPing();
                }

                if (now - _lossWindowStartMs >= RttLossWindowMs)
                {
                    int sent = _pingsSentInWindow;
                    int received = _pongsReceivedInWindow;
                    _packetLossPercent = sent > 0
                        ? Math.Clamp((int)Math.Round((sent - received) * 100.0 / sent), 0, 100)
                        : 0;
                    _pingsSentInWindow = 0;
                    _pongsReceivedInWindow = 0;
                    _lossWindowStartMs = now;
                }

                if (_lastPongReceivedMs == 0) _lastPongReceivedMs = now;
                if (now - _lastPongReceivedMs > SteamHeartbeatTimeoutMs)
                {
                    Logger?.LogWarning("[Steam] Peer heartbeat timed out");

                    // The host keeps its lobby so the partner can rejoin.
                    ClosePrimaryPeerSession(DisconnectReason.Timeout);
                    return;
                }
            }

            // Additional full-mesh peers do not run RTT probes, but they must not stay
            // "connected" forever after a crash or network loss.
            if (_additionalPeers.Count > 0)
            {
                long now = NowMs();

                // Additional peers are not part of the primary RTT path. Without their own
                // pings a quiet peer (pause menu, long spectator session) looks dead after
                // 15 seconds even though its connection is healthy.
                if (now - _lastAdditionalHeartbeatMs >= RttPingIntervalMs)
                {
                    _lastAdditionalHeartbeatMs = now;
                    SendAdditionalPeerHeartbeats(now);
                }

                _stalePeersScratch.Clear();
                foreach (var pair in _additionalPeers)
                {
                    if (now - pair.Value.LastSeenMs > SteamHeartbeatTimeoutMs)
                    {
                        _stalePeersScratch.Add(pair.Value.SteamId);
                    }
                }

                if (_stalePeersScratch.Count > 0)
                {
                    for (int i = 0; i < _stalePeersScratch.Count; i++)
                    {
                        var peer = _stalePeersScratch[i];
                        Logger?.LogWarning($"[Steam] Additional peer heartbeat timed out: {peer.m_SteamID}");
                        try { SteamNetworking.CloseP2PSessionWithUser(peer); } catch { /* best-effort */ }
                        NotifyAdditionalPeerDisconnected(peer, DisconnectReason.Timeout);
                    }
                    _stalePeersScratch.Clear();
                }
            }

            DisconnectFailedReliablePeers();
            FlushReliableQueue();
        }

        /// <summary>
        /// Polls incoming P2P packets from Steam channels 2-4 and dispatches them.
        /// Must be called before checking heartbeat timeouts so queued pongs and
        /// data refresh liveness timestamps first.
        /// </summary>
        private void DrainIncomingP2PPackets()
        {
            // Poll only the channels used by the protocol (2-4) and reuse buffer.
            // Channels are visited round-robin with a per-channel cap, so a single noisy
            // channel cannot starve the others.
            int processedDatagrams = 0;
            int channelCount = MaxChannel - MinChannel + 1;
            int startChannel = _pollChannelStart;
            for (int channelIndex = 0;
                 channelIndex < channelCount && processedDatagrams < MaxSteamDatagramsPerPoll;
                 channelIndex++)
            {
                int channel = MinChannel + ((startChannel - MinChannel + channelIndex) % channelCount);
                int processedOnChannel = 0;

                while (processedDatagrams < MaxSteamDatagramsPerPoll &&
                       processedOnChannel < MaxDatagramsPerChannelPerPoll &&
                       SteamNetworking.IsP2PPacketAvailable(out uint msgSize, channel))
                {
                    // Oversized datagrams used to stay at the head of their channel forever,
                    // blocking every later packet on it. Drain and discard the datagram (the
                    // length is capped before allocating) and drop the offending session.
                    if (msgSize > MaxSteamDatagramBytes)
                    {
                        if (!DrainOversizedPacket(channel, msgSize)) break;
                        processedDatagrams++;
                        processedOnChannel++;
                        continue;
                    }

                    // Fix: Reuse buffer, expand only if necessary
                    if (msgSize > _readBuffer.Length)
                    {
                        _readBuffer = new byte[msgSize];
                    }

                    if (SteamNetworking.ReadP2PPacket(_readBuffer, msgSize, out uint bytesRead, out CSteamID remoteId, channel))
                    {
                        processedDatagrams++;
                        processedOnChannel++;
                        try
                        {
                            // A peer rejected for an incompatible protocol stays rejected for
                            // the rest of its lobby membership. Check before the RTT branch:
                            // otherwise its control pings would keep the heartbeat alive and
                            // mask a session whose game data is never accepted.
                            if ((_protocolRejectedPeer != CSteamID.Nil && remoteId == _protocolRejectedPeer) ||
                                _additionalRejectedPeers.Contains(remoteId.m_SteamID))
                            {
                                try { SteamNetworking.CloseP2PSessionWithUser(remoteId); } catch { /* best-effort */ }
                                if (_remoteSteamId == remoteId)
                                    NotifyPeerDisconnected(DisconnectReason.VersionMismatch);
                                else
                                    NotifyAdditionalPeerDisconnected(remoteId, DisconnectReason.VersionMismatch);
                                continue;
                            }

                            // The dedicated control channel is reserved for RTT probes.
                            if (channel == RttChannel)
                            {
                                HandleRttControl(remoteId, bytesRead);
                                continue;
                            }

                            // Legacy builds opened the P2P session with a one-byte ping on
                            // a game channel. It carries no usable payload; ignore it instead
                            // of treating it as a malformed game datagram.
                            if (bytesRead == 1 && _readBuffer[0] == 0x01)
                                continue;

                            if (bytesRead < ProtocolPrefixSize)
                            {
                                Logger?.LogWarning($"[Steam] Dropped undersized packet from {remoteId.m_SteamID} ({bytesRead} bytes)");
                                continue;
                            }

                            if (_lobbyId == CSteamID.Nil)
                            {
                                Logger?.LogWarning($"[Steam] Dropped packet from {remoteId.m_SteamID} outside an active lobby");
                                try { SteamNetworking.CloseP2PSessionWithUser(remoteId); } catch { /* best-effort */ }
                                continue;
                            }

                            // Fix: Validate that packets are from the expected remote peer
                            // BEFORE interpreting their payload. A packet from another
                            // lobby member must not be able to disconnect the real peer.
                            if (_remoteSteamId == CSteamID.Nil)
                            {
                                // BUG-N5: only a host may adopt the first peer it hears from.
                                // A client must never accept data before its lobby join has
                                // resolved to the lobby owner, otherwise any Steam user who
                                // learned the lobby id could hijack the session.
                                if (!IsHost)
                                {
                                    Logger?.LogWarning($"[Steam] Dropped packet from {remoteId.m_SteamID} before the host was known");
                                    continue;
                                }

                                // The host must only adopt a member of its own lobby.
                                if (!IsLobbyMember(remoteId))
                                {
                                    Logger?.LogWarning($"[Steam] Dropped packet from non-lobby user: {remoteId.m_SteamID}");
                                    SteamNetworking.CloseP2PSessionWithUser(remoteId);
                                    continue;
                                }
                            }
                            else if (_remoteSteamId != remoteId)
                            {
                                // 3+ full mesh: any other member of our lobby may become an
                                // additional peer. The primary slot keeps the original path.
                                if (!_additionalPeers.ContainsKey(remoteId.m_SteamID))
                                {
                                    if (!IsLobbyMember(remoteId))
                                    {
                                        Logger?.LogWarning($"[Steam] Rejected packet from non-lobby user: {remoteId.m_SteamID}");
                                        SteamNetworking.CloseP2PSessionWithUser(remoteId);
                                        continue;
                                    }

                                    AddAdditionalPeer(remoteId);
                                    if (!_additionalPeers.ContainsKey(remoteId.m_SteamID))
                                    {
                                        Logger?.LogWarning($"[Steam] Rejected packet from extra peer {remoteId.m_SteamID} (full or rejected)");
                                        continue;
                                    }
                                }
                            }

                            if (!_readBuffer.AsSpan(0, ProtocolPrefixSize).SequenceEqual(_protocolPrefix))
                            {
                                Logger?.LogWarning(
                                    $"[Steam] Peer protocol or game version mismatch; disconnecting {remoteId.m_SteamID}");

                                if (!IsHost && !_peerConnectNotified && _remoteSteamId == remoteId)
                                {
                                    // Disconnect suppresses the event for a peer that was never announced.
                                    Disconnect();
                                    OnPeerDisconnected?.Invoke(new NetworkPeerId(remoteId.m_SteamID), DisconnectReason.VersionMismatch);
                                    continue;
                                }

                                if (_remoteSteamId == remoteId)
                                {
                                    _protocolRejectedPeer = remoteId;
                                }
                                else
                                {
                                    _additionalRejectedPeers.Add(remoteId.m_SteamID);
                                }

                                try { SteamNetworking.CloseP2PSessionWithUser(remoteId); } catch { /* best-effort */ }
                                if (_remoteSteamId == remoteId)
                                    NotifyPeerDisconnected(DisconnectReason.VersionMismatch);
                                else
                                    NotifyAdditionalPeerDisconnected(remoteId, DisconnectReason.VersionMismatch);
                                continue;
                            }

                            // The host adopts the primary peer only after it passed both lobby
                            // and protocol validation. Other lobby members are already in
                            // _additionalPeers.
                            if (_remoteSteamId == CSteamID.Nil)
                            {
                                _remoteSteamId = remoteId;
                                MarkConnectedPeersDirty();
                            }

                            if (_remoteSteamId == remoteId)
                            {
                                if (!_peerConnectNotified)
                                {
                                    if (!IsLobbyMember(remoteId))
                                    {
                                        Logger?.LogWarning($"[Steam] Rejected handshake completion from non-lobby peer {remoteId.m_SteamID}");
                                        try { SteamNetworking.CloseP2PSessionWithUser(remoteId); } catch { /* best-effort */ }
                                        NotifyPeerDisconnected(DisconnectReason.ConnectionFailed);
                                        continue;
                                    }
                                    NotifyPeerConnected(remoteId);
                                }

                                // Any authenticated traffic proves the peer is alive; do not
                                // require the RTT probe specifically to succeed.
                                _lastPongReceivedMs = NowMs();
                            }
                            else if (_additionalPeers.TryGetValue(remoteId.m_SteamID, out var additionalPeer))
                            {
                                additionalPeer.LastSeenMs = NowMs();
                                if (!additionalPeer.Notified)
                                {
                                    if (!IsLobbyMember(remoteId))
                                    {
                                        Logger?.LogWarning($"[Steam] Rejected additional peer outside lobby: {remoteId.m_SteamID}");
                                        try { SteamNetworking.CloseP2PSessionWithUser(remoteId); } catch { /* best-effort */ }
                                        NotifyAdditionalPeerDisconnected(remoteId, DisconnectReason.ConnectionFailed);
                                        continue;
                                    }
                                    NotifyAdditionalPeerConnected(remoteId);
                                }
                            }

                            // Capture buffer reference to avoid aliasing if buffer is resized.
                            // Skip the protocol prefix: the game layer sees a bare packet.
                            byte[] dataBuffer = _readBuffer;
                            int dataLength = (int)bytesRead - ProtocolPrefixSize;
                            OnDataReceived?.Invoke(new NetworkPeerId(remoteId.m_SteamID), dataBuffer, ProtocolPrefixSize, dataLength);
                        }
                        catch (Exception ex)
                        {
                            Logger?.LogError($"[Steam] Error processing packet: {ex.Message}");
                        }
                    }
                    else
                    {
                        // The reported size was readable but the payload was not; retrying the
                        // same channel would spin forever inside this Update.
                        break;
                    }
                }
            }

            // Rotate the starting channel so every channel eventually gets the first slot.
            _pollChannelStart = MinChannel + ((startChannel - MinChannel + 1) % channelCount);
        }

        /// <summary>
        /// Reads and discards one oversized datagram so it cannot block its channel. The
        /// sender is disconnected only after the payload was actually consumed.
        /// </summary>
        private bool DrainOversizedPacket(int channel, uint msgSize)
        {
            if (msgSize > MaxSteamDiscardBytes)
            {
                Logger?.LogWarning(
                    $"[Steam] Oversized packet on channel {channel} ({msgSize} bytes) exceeds the discard cap");
                return false;
            }

            if (_discardBuffer.Length < msgSize)
            {
                _discardBuffer = new byte[msgSize];
            }

            if (!SteamNetworking.ReadP2PPacket(
                    _discardBuffer, msgSize, out uint bytesRead, out CSteamID remoteId, channel))
            {
                return false;
            }

            Logger?.LogWarning(
                $"[Steam] Disconnected peer {remoteId.m_SteamID}: oversized packet on channel {channel} ({bytesRead} bytes)");
            try { SteamNetworking.CloseP2PSessionWithUser(remoteId); } catch { /* best-effort */ }

            if (_remoteSteamId == remoteId)
                NotifyPeerDisconnected(DisconnectReason.ConnectionFailed);
            else
                NotifyAdditionalPeerDisconnected(remoteId, DisconnectReason.ConnectionFailed);

            return true;
        }

        private void SendRttPing()
        {
            byte[] ping = new byte[9];
            ping[0] = RttPing;
            Buffer.BlockCopy(BitConverter.GetBytes(NowMs()), 0, ping, 1, 8);

            try
            {
                if (SteamNetworking.SendP2PPacket(
                        _remoteSteamId, ping, (uint)ping.Length,
                        EP2PSend.k_EP2PSendUnreliableNoDelay, RttChannel))
                {
                    _pingsSentInWindow++;
                }
            }
            catch (Exception ex)
            {
                Logger?.LogWarning($"[Steam] Failed to send RTT probe: {ex.Message}");
            }
        }

        /// <summary>
        /// Sends a lightweight ping to every validated additional peer. The pong is handled
        /// by <see cref="HandleRttControl"/>; only LastSeenMs is used for these peers, not
        /// the primary peer's RTT statistics.
        /// </summary>
        private void SendAdditionalPeerHeartbeats(long now)
        {
            _additionalHeartbeatBuffer[0] = RttPing;
            Buffer.BlockCopy(BitConverter.GetBytes(now), 0, _additionalHeartbeatBuffer, 1, 8);

            foreach (var pair in _additionalPeers)
            {
                var entry = pair.Value;
                if (!entry.Validated) continue;

                try
                {
                    SteamNetworking.SendP2PPacket(
                        entry.SteamId, _additionalHeartbeatBuffer, (uint)_additionalHeartbeatBuffer.Length,
                        EP2PSend.k_EP2PSendUnreliableNoDelay, RttChannel);
                }
                catch (Exception ex)
                {
                    Logger?.LogWarning($"[Steam] Failed to send heartbeat to additional peer: {ex.Message}");
                }
            }
        }

        private void HandleRttControl(CSteamID remoteId, uint bytesRead)
        {
            if (bytesRead < 9) return;

            // Full-mesh peers exchange control heartbeats too, otherwise their LastSeenMs
            // would only advance on game traffic and a quiet peer would be timed out.
            if (_remoteSteamId == CSteamID.Nil || remoteId != _remoteSteamId)
            {
                if (!_additionalPeers.TryGetValue(remoteId.m_SteamID, out var additional))
                    return;

                additional.LastSeenMs = NowMs();
                if (_readBuffer[0] == RttPing)
                {
                    _readBuffer[0] = RttPong;
                    try
                    {
                        SteamNetworking.SendP2PPacket(
                            remoteId, _readBuffer, 9,
                            EP2PSend.k_EP2PSendUnreliableNoDelay, RttChannel);
                    }
                    catch (Exception ex)
                    {
                        Logger?.LogWarning($"[Steam] Failed to reply to additional peer heartbeat: {ex.Message}");
                    }
                }
                return;
            }

            _lastPongReceivedMs = NowMs();
            byte type = _readBuffer[0];
            if (type == RttPing)
            {
                // Echo the sender's timestamp back unchanged (both clocks are on the sender).
                _readBuffer[0] = RttPong;
                try
                {
                    SteamNetworking.SendP2PPacket(
                        remoteId, _readBuffer, 9,
                        EP2PSend.k_EP2PSendUnreliableNoDelay, RttChannel);
                }
                catch (Exception ex)
                {
                    Logger?.LogWarning($"[Steam] Failed to reply to RTT probe: {ex.Message}");
                }
            }
            else if (type == RttPong)
            {
                _lastPongReceivedMs = NowMs();
                long sentMs = BitConverter.ToInt64(_readBuffer, 1);
                long rtt = NowMs() - sentMs;
                if (rtt >= 0 && rtt < 5000)
                {
                    _rttMs = (int)rtt;
                }
                _pongsReceivedInWindow++;
            }
        }

        #endregion // Event Processing

    }
}
