using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using SilksongCoop.Core.Networking;
using Steamworks;

namespace SilksongCoop.Mod.Networking
{
    public partial class SteamP2PTransport
    {
        #region Steam Callback Handlers

        private void CancelLobbyCreation()
        {
            if (_creatingLobby)
                _lobbyCreatedResult.Cancel();
            _creatingLobby = false;
            LeaveEarlyHostLobbies(CSteamID.Nil);
        }

        private void LeaveEarlyHostLobbies(CSteamID keep)
        {
            foreach (var lobby in _earlyHostLobbyEntries)
            {
                if (lobby == keep) continue;
                try { SteamMatchmaking.LeaveLobby(lobby); } catch { /* best-effort */ }
            }
            _earlyHostLobbyEntries.Clear();
        }

        private void OnLobbyCreated(LobbyCreated_t callback, bool ioFailure)
        {
            _creatingLobby = false;
            var createdLobby = new CSteamID(callback.m_ulSteamIDLobby);
            if (ioFailure || callback.m_eResult != EResult.k_EResultOK || createdLobby == CSteamID.Nil)
            {
                LeaveEarlyHostLobbies(CSteamID.Nil);
                IsHost = false;
                OnPeerDisconnected?.Invoke(new NetworkPeerId(0), DisconnectReason.ConnectionFailed);
                return;
            }

            LeaveEarlyHostLobbies(createdLobby);
            _lobbyId = createdLobby;
            _requestedLobbyId = createdLobby.m_SteamID;
            SteamMatchmaking.SetLobbyData(_lobbyId, "mod_name", "SilksongCoop");
            SteamMatchmaking.SetLobbyData(_lobbyId, "mod_version", SilksongCoopPlugin.PluginVersion);
            SteamMatchmaking.SetLobbyData(_lobbyId, LobbyProtocolKey, NetworkProtocol.Version.ToString());
            SteamMatchmaking.SetLobbyData(_lobbyId, LobbyGameVersionKey, _gameVersion);
            SteamMatchmaking.SetLobbyData(_lobbyId, LobbyMaxPlayersKey, _maxPlayers.ToString());
        }

        private void OnLobbyEntered(LobbyEnter_t callback)
        {
            Logger?.LogInfo($"[Steam] OnLobbyEntered: response={callback.m_EChatRoomEnterResponse}, lobby={callback.m_ulSteamIDLobby}");

            var enteredLobby = new CSteamID(callback.m_ulSteamIDLobby);
            if (IsHost && _creatingLobby)
            {
                // LobbyEnter has no call handle. Wait for the matching CreateLobby result
                // to select this lobby or leave it if it belonged to an expired request.
                if (callback.m_EChatRoomEnterResponse == (uint)EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess)
                    _earlyHostLobbyEntries.Add(enteredLobby);
                return;
            }
            bool isOwnHostLobby = IsHost && _lobbyId != CSteamID.Nil && _lobbyId == enteredLobby;
            if (!isOwnHostLobby)
            {
                // The user may have switched transports or started another join while
                // JoinLobby was in flight; never let an old callback switch transports
                // back or enter a lobby other than the one currently requested.
                if (_lobbyRequestGeneration != _sessionGeneration ||
                    (_requestedLobbyId != 0 && enteredLobby.m_SteamID != _requestedLobbyId))
                {
                    try { SteamMatchmaking.LeaveLobby(enteredLobby); } catch { /* best-effort */ }
                    return;
                }
                _lobbyRequestGeneration = -1;
            }

            if (callback.m_EChatRoomEnterResponse != (uint)EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess)
            {
                Logger?.LogWarning($"Failed to enter lobby: {callback.m_EChatRoomEnterResponse}");
                _lobbyRequestGeneration = -1;
                _requestedLobbyId = 0;
                _connectionAttemptStartMs = 0;
                try { SteamMatchmaking.LeaveLobby(enteredLobby); } catch { /* best-effort */ }
                OnPeerDisconnected?.Invoke(new NetworkPeerId(0), DisconnectReason.ConnectionFailed);
                return;
            }

            _lobbyId = enteredLobby;
            if (!IsHost)
            {
                // Refuse lobbies that were not created by this mod or that run a different
                // build. Previously `mod_version` was written as "1.0.0" and never read,
                // so 2.0.x and future incompatible builds joined each other blindly.
                string modName = SteamMatchmaking.GetLobbyData(_lobbyId, "mod_name");
                string modVersion = SteamMatchmaking.GetLobbyData(_lobbyId, "mod_version");
                string protocolText = SteamMatchmaking.GetLobbyData(_lobbyId, LobbyProtocolKey);
                string gameVersion = SteamMatchmaking.GetLobbyData(_lobbyId, LobbyGameVersionKey);
                string maxPlayersText = SteamMatchmaking.GetLobbyData(_lobbyId, LobbyMaxPlayersKey);
                bool protocolMatches = ushort.TryParse(protocolText, out ushort hostProtocol) &&
                                       hostProtocol == NetworkProtocol.Version;

                if (int.TryParse(maxPlayersText, out int hostMaxPlayers) &&
                    hostMaxPlayers > _maxPlayers)
                {
                    Logger?.LogWarning(
                        $"[Steam] Host lobby allows {hostMaxPlayers} players, local SteamMaxPlayers is {_maxPlayers}; " +
                        "additional peers may only see the host until every player uses the same limit.");
                }

                if (!string.Equals(modName, "SilksongCoop", StringComparison.Ordinal) ||
                    !string.Equals(modVersion, SilksongCoopPlugin.PluginVersion, StringComparison.Ordinal) ||
                    !protocolMatches || !string.Equals(gameVersion, _gameVersion, StringComparison.Ordinal))
                {
                    Logger?.LogWarning(
                        $"[Steam] Refusing incompatible lobby: mod='{modName}', version='{modVersion}', protocol='{protocolText}' (local {NetworkProtocol.Version})");
                    try { SteamMatchmaking.LeaveLobby(_lobbyId); } catch { /* best-effort */ }
                    _lobbyId = CSteamID.Nil;
                    _lobbyRequestGeneration = -1;
                    _requestedLobbyId = 0;
                    _connectionAttemptStartMs = 0;
                    OnPeerDisconnected?.Invoke(new NetworkPeerId(0), DisconnectReason.VersionMismatch);
                    return;
                }

                SilksongCoopPlugin.Instance?.SetActiveTransport(this);
                CSteamID hostId = SteamMatchmaking.GetLobbyOwner(_lobbyId);
                if (hostId == CSteamID.Nil)
                {
                    Logger?.LogWarning("[Steam] Lobby owner is nil - cannot connect");
                    _connectionAttemptStartMs = 0;
                    try { SteamMatchmaking.LeaveLobby(_lobbyId); } catch { /* best-effort */ }
                    _lobbyId = CSteamID.Nil;
                    _requestedLobbyId = 0;
                    OnPeerDisconnected?.Invoke(new NetworkPeerId(0), DisconnectReason.ConnectionFailed);
                    return;
                }

                _remoteSteamId = hostId;
                MarkConnectedPeersDirty();

                // Send the protocol revision to trigger P2P session acceptance on the host
                // and let it verify compatibility before marking the session connected.
                SendHandshake(hostId);

                // 3+ full mesh: connect to every other lobby member as well. The host and
                // other clients will do the same when they see this client join.
                try
                {
                    int memberCount = SteamMatchmaking.GetNumLobbyMembers(_lobbyId);
                    CSteamID self = SteamUser.GetSteamID();
                    for (int i = 0; i < memberCount; i++)
                    {
                        CSteamID member = SteamMatchmaking.GetLobbyMemberByIndex(_lobbyId, i);
                        if (member == CSteamID.Nil || member == self || member == hostId)
                            continue;

                        AddAdditionalPeer(member);
                    }
                }
                catch (Exception ex)
                {
                    Logger?.LogWarning($"[Steam] Failed to enumerate lobby members for full mesh: {ex.Message}");
                }
            }
        }

        private void OnP2PSessionRequest(P2PSessionRequest_t callback)
        {
            CSteamID remote = callback.m_steamIDRemote;

            // A peer rejected for an incompatible protocol must not be re-adopted by a
            // session request while it is still in the lobby.
            if ((_protocolRejectedPeer != CSteamID.Nil && _protocolRejectedPeer == remote) ||
                _additionalRejectedPeers.Contains(remote.m_SteamID))
            {
                SteamNetworking.CloseP2PSessionWithUser(remote);
                return;
            }

            if (_remoteSteamId != CSteamID.Nil && _remoteSteamId == remote)
            {
                SteamNetworking.AcceptP2PSessionWithUser(remote);
            }
            else if (IsLobbyMember(remote))
            {
                // Full mesh: any verified lobby member may be a peer. Only the host may
                // claim the primary slot here; a client waits for OnLobbyEntered to resolve
                // the host before accepting game data.
                SteamNetworking.AcceptP2PSessionWithUser(remote);
                if (_remoteSteamId == CSteamID.Nil && IsHost)
                {
                    _remoteSteamId = remote;
                    MarkConnectedPeersDirty();
                }
                else if (_remoteSteamId != CSteamID.Nil && _remoteSteamId != remote)
                {
                    AddAdditionalPeer(remote);
                }
            }
            else
            {
                // Reject session requests from unexpected peers.
                SteamNetworking.CloseP2PSessionWithUser(remote);
                Logger?.LogWarning($"Rejected P2P session request from unexpected peer: {remote.m_SteamID}");
            }
        }

        private void OnGameLobbyJoinRequested(GameLobbyJoinRequested_t callback)
        {
            Logger?.LogInfo($"[Steam] OnGameLobbyJoinRequested: lobby={callback.m_steamIDLobby.m_SteamID}");
            // An invite to the lobby we are already in must not drop host state or re-join.
            if (_lobbyId != CSteamID.Nil && _lobbyId == callback.m_steamIDLobby)
                return;

            CancelLobbyCreation();
            IsHost = false;
            _protocolRejectedPeer = CSteamID.Nil;
            _additionalRejectedPeers.Clear();
            ClearAdditionalPeers(DisconnectReason.GracefulDisconnect, notify: false);
            _requestedLobbyId = callback.m_steamIDLobby.m_SteamID;
            ResetReliableQueues();
            _lobbyRequestGeneration = ++_sessionGeneration;
            SilksongCoopPlugin.Instance?.SetActiveTransport(this);
            SilksongCoopPlugin.Instance?.PrepareForNewSession();

            // Accepting an invite while hosting/connected must not leak the old lobby.
            if (_lobbyId != CSteamID.Nil && _lobbyId != callback.m_steamIDLobby)
            {
                try { SteamMatchmaking.LeaveLobby(_lobbyId); } catch { /* best-effort */ }
                _lobbyId = CSteamID.Nil;
            }
            if (_remoteSteamId != CSteamID.Nil)
            {
                try { SteamNetworking.CloseP2PSessionWithUser(_remoteSteamId); } catch { /* best-effort */ }
                _remoteSteamId = CSteamID.Nil;
            }
            _peerConnectNotified = false;
            IsConnected = false;
            MarkConnectedPeersDirty();

            SilksongCoopPlugin.Instance?.SessionState?.SetConnecting(LocalPeerId, callback.m_steamIDLobby.m_SteamID.ToString());
            _connectionAttemptStartMs = NowMs();
            SteamMatchmaking.JoinLobby(callback.m_steamIDLobby);
        }

        private void OnLobbyChatUpdate(LobbyChatUpdate_t callback)
        {
            // Only handle updates for our lobby
            if (_lobbyId == CSteamID.Nil || callback.m_ulSteamIDLobby != _lobbyId.m_SteamID)
                return;

            // Check if a user entered the lobby
            if ((callback.m_rgfChatMemberStateChange & (uint)EChatMemberStateChange.k_EChatMemberStateChangeEntered) != 0)
            {
                CSteamID joinedUser = new CSteamID(callback.m_ulSteamIDUserChanged);

                // Ignore our own join event
                if (joinedUser == SteamUser.GetSteamID())
                    return;

                // Host: detect client joining the lobby. A client also connects to every
                // other member (full mesh) so a third player is visible to both existing
                // peers without a relay.
                if (IsHost)
                {
                    // This callback can arrive after the first game datagram, so the peer
                    // may already have been rejected for an incompatible protocol. Do not
                    // re-adopt it.
                    if ((_protocolRejectedPeer != CSteamID.Nil && _protocolRejectedPeer == joinedUser) ||
                        _additionalRejectedPeers.Contains(joinedUser.m_SteamID))
                    {
                        try { SteamNetworking.CloseP2PSessionWithUser(joinedUser); } catch { /* best-effort */ }
                        return;
                    }

                    if (_remoteSteamId == CSteamID.Nil)
                    {
                        _remoteSteamId = joinedUser;
                        MarkConnectedPeersDirty();
                        try { SteamNetworking.AcceptP2PSessionWithUser(joinedUser); } catch { /* best-effort */ }
                        SendHandshake(joinedUser);
                    }
                    else if (_remoteSteamId == joinedUser)
                    {
                        try { SteamNetworking.AcceptP2PSessionWithUser(joinedUser); } catch { /* best-effort */ }
                        SendHandshake(joinedUser);
                    }
                    else
                    {
                        AddAdditionalPeer(joinedUser);
                    }
                }
                else
                {
                    // Client: the host is the primary peer; every other member is an
                    // additional full-mesh peer.
                    CSteamID owner = CSteamID.Nil;
                    try { owner = SteamMatchmaking.GetLobbyOwner(_lobbyId); } catch { /* best-effort */ }

                    if (owner != CSteamID.Nil && joinedUser == owner)
                    {
                        if (_remoteSteamId != joinedUser)
                        {
                            _remoteSteamId = joinedUser;
                            MarkConnectedPeersDirty();
                            try { SteamNetworking.AcceptP2PSessionWithUser(joinedUser); } catch { /* best-effort */ }
                            SendHandshake(joinedUser);
                        }
                    }
                    else
                    {
                        AddAdditionalPeer(joinedUser);
                    }
                }
            }
            else if ((callback.m_rgfChatMemberStateChange & (uint)EChatMemberStateChange.k_EChatMemberStateChangeLeft) != 0 ||
                     (callback.m_rgfChatMemberStateChange & (uint)EChatMemberStateChange.k_EChatMemberStateChangeDisconnected) != 0 ||
                     // Kicked/Banned remove the member just as effectively as leaving;
                     // treating them as harmless left the peer registered and its future
                     // traffic accepted without another lobby-membership check.
                     (callback.m_rgfChatMemberStateChange & (uint)EChatMemberStateChange.k_EChatMemberStateChangeKicked) != 0 ||
                     (callback.m_rgfChatMemberStateChange & (uint)EChatMemberStateChange.k_EChatMemberStateChangeBanned) != 0)
            {
                CSteamID leftUser = new CSteamID(callback.m_ulSteamIDUserChanged);

                // Allow a peer that failed protocol validation to retry after it updates
                // and rejoins; the rejection is scoped to one lobby membership.
                if (_protocolRejectedPeer != CSteamID.Nil && _protocolRejectedPeer == leftUser)
                    _protocolRejectedPeer = CSteamID.Nil;
                _additionalRejectedPeers.Remove(leftUser.m_SteamID);

                if (_remoteSteamId != CSteamID.Nil && _remoteSteamId == leftUser)
                {
                    Logger?.LogInfo($"[Steam] Remote peer left lobby: {leftUser.m_SteamID}");

                    // A client's primary peer is the host. If the host leaves, the lobby
                    // is over for this client; remove every peer and leave the lobby.
                    bool hostLeft = !IsHost;
                    if (hostLeft)
                    {
                        ClearAdditionalPeers(DisconnectReason.PeerDisconnected, notify: true);
                        _remoteSteamId = CSteamID.Nil;
                        _peerConnectNotified = false;
                        IsConnected = false;
                        MarkConnectedPeersDirty();
                        if (_lobbyId != CSteamID.Nil)
                        {
                            try { SteamMatchmaking.LeaveLobby(_lobbyId); } catch { /* best-effort */ }
                            _lobbyId = CSteamID.Nil;
                        }
                        try { SteamNetworking.CloseP2PSessionWithUser(leftUser); } catch { /* best-effort */ }
                        OnPeerDisconnected?.Invoke(new NetworkPeerId(leftUser.m_SteamID), DisconnectReason.PeerDisconnected);
                    }
                    else
                    {
                        try { SteamNetworking.CloseP2PSessionWithUser(leftUser); } catch { /* best-effort */ }
                        NotifyPeerDisconnected(DisconnectReason.PeerDisconnected);
                    }
                }
                else if (_additionalPeers.ContainsKey(leftUser.m_SteamID))
                {
                    Logger?.LogInfo($"[Steam] Additional peer left lobby: {leftUser.m_SteamID}");
                    try { SteamNetworking.CloseP2PSessionWithUser(leftUser); } catch { /* best-effort */ }
                    NotifyAdditionalPeerDisconnected(leftUser, DisconnectReason.PeerDisconnected);
                }
            }
        }

        /// <summary>
        /// Disposes the transport, disconnecting and cleaning up resources.
        /// </summary>
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            Disconnect();

            // Steamworks keeps the registered callbacks alive until they are disposed.
            // Without this a recreated transport would still receive lobby/invite events
            // from the previous instance.
            _lobbyCreatedResult.Dispose();
            _lobbyEnteredCallback?.Dispose();
            _p2pSessionRequestCallback?.Dispose();
            _gameLobbyJoinRequestedCallback?.Dispose();
            _lobbyChatUpdateCallback?.Dispose();
        }

        #endregion // Steam Callback Handlers
    }
}
