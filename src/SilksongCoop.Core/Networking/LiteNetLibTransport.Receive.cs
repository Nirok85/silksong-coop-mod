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
    public partial class LiteNetLibTransport
    {
        #region Incoming Packet Processing

        /// <summary>
        /// Applies the pre-authentication handshake budgets per source address and globally.
        /// </summary>
        private bool IsPreAuthAllowed(EndPoint sender)
        {
            if (!(sender is IPEndPoint endpoint)) return false;

            ulong key = ComputeAddressBucketKey(endpoint.Address) % MaxPreAuthBuckets;
            return _preAuthLimiter.TryConsume(new NetworkPeerId(key, "pre-auth")) &&
                   _preAuthGlobal.TryConsume(PreAuthGlobalBucket);
        }

        /// <summary>
        /// FNV-1a hash over the address bytes, used only as a rate-limit bucket id.
        /// Addresses mapped to the same bucket share one handshake budget.
        /// </summary>
        private static ulong ComputeAddressBucketKey(IPAddress address)
        {
            unchecked
            {
                ulong hash = 14695981039346656037UL;
                Span<byte> bytes = stackalloc byte[16];
                if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
                address.TryWriteBytes(bytes, out int length);
                for (int i = 0; i < length; i++)
                {
                    hash ^= bytes[i];
                    hash *= 1099511628211UL;
                }

                return hash;
            }
        }

        private void ProcessIncomingDatagram(ReadOnlySpan<byte> datagram, EndPoint sender)
        {
            // Guard against malformed/tiny packets
            if (datagram.Length < 8) return;

            try
            {
                UdpFrameType frameType = (UdpFrameType)datagram[0];
                byte channel = datagram[1];
                DeliveryMethod method = (DeliveryMethod)datagram[2];
                uint sequence = BitConverter.ToUInt32(datagram.Slice(3, 4));
                byte flags = datagram[7];
                if ((flags & ~FlagMacPresent) != 0) return;
                bool hasMac = (flags & FlagMacPresent) != 0;
                int macOffset = datagram.Length - (hasMac ? MacSizeBytes : 0);
                if (macOffset < 8) return;
                ReadOnlySpan<byte> payload = datagram.Slice(8, macOffset - 8);

                // Validate enum ranges without reflection (per-datagram hot path).
                if ((uint)frameType < (uint)UdpFrameType.Handshake ||
                    (uint)frameType > (uint)UdpFrameType.ChallengeResponse) return;
                if ((uint)method > (uint)DeliveryMethod.ReliableUnordered) return;

                // Nothing is authenticated yet: rate-limit handshakes/challenges so an
                // attacker cannot brute-force the room-code HMAC or reflect challenges.
                // The bucket is per source endpoint so a single sender cannot exhaust the
                // budget that a real client needs to complete its handshake.
                if (!IsConnected)
                {
                    if (IsHost && frameType != UdpFrameType.Handshake && frameType != UdpFrameType.ChallengeResponse)
                        return;
                    if (!IsHost && frameType != UdpFrameType.Challenge && frameType != UdpFrameType.HandshakeAck)
                        return;
                    if (!IsPreAuthAllowed(sender)) return;
                }

                // Once a session key exists, every frame except the still-relevant
                // pre-connection handshake frames must be authenticated. Challenge and
                // ChallengeResponse are only pre-auth while the session is not connected:
                // accepting them later would let spoofed datagrams spend peer tokens, and
                // the switch ignores them anyway. Handshake stays unsigned for the lost-ack
                // retry path, but it never refreshes the heartbeat below.
                bool preAuthFrame = frameType == UdpFrameType.Handshake ||
                                    ((frameType == UdpFrameType.Challenge ||
                                      frameType == UdpFrameType.ChallengeResponse) &&
                                     !IsConnected);
                bool macRequired = _sessionKey != null && !preAuthFrame;

                // Sender validation FIRST: when connected, only accept from the known remote
                // endpoint. BUG-N2: this must run before the rate limiter and before
                // _lastReceivedMs is refreshed — otherwise an off-path/spoofed datagram
                // could drain the real peer's token bucket and keep a dead session alive.
                if (IsConnected && _remoteEndPoint != null)
                {
                    if (sender is IPEndPoint remoteEp && _remoteEndPoint is IPEndPoint knownEp)
                    {
                        if (!remoteEp.Address.Equals(knownEp.Address) || remoteEp.Port != knownEp.Port)
                            return; // Drop packet from unknown sender
                    }
                }

                // Authenticate before spending the peer's token bucket. Consuming tokens
                // first let a spoofed invalid-MAC flood drain the real peer's budget and
                // block its legitimate traffic. Handshake frames without a key (legacy
                // direct-IP sessions) still pass through the rate limiter below.
                if (hasMac)
                {
                    if (!ValidateMac(datagram.Slice(0, macOffset), datagram.Slice(macOffset, MacSizeBytes)))
                        return;
                }
                else if (macRequired)
                {
                    return;
                }

                // An unsigned duplicate handshake is unauthenticated even in a room-code
                // session, so it must not spend the live peer's tokens. Charge it to the
                // per-endpoint pre-auth budget instead.
                bool useEndpointBudget = !hasMac &&
                                         frameType == UdpFrameType.Handshake &&
                                         _remotePeerId.HasValue;
                if (useEndpointBudget)
                {
                    if (!IsPreAuthAllowed(sender))
                        return;
                }
                else if (_remotePeerId.HasValue && !_rateLimiter.TryConsume(_remotePeerId.Value))
                {
                    CoopLog.Warn($"[LiteNetLibTransport] Rate limit exceeded for peer {_remotePeerId.Value}");
                    return;
                }

                // An unsigned duplicate handshake is allowed for the lost-ack retry path,
                // but it must not refresh the heartbeat: only authenticated post-handshake
                // traffic proves the peer is still alive.
                if (IsConnected && hasMac)
                {
                    if (frameType == UdpFrameType.Data)
                    {
                        if (method == DeliveryMethod.Unreliable && !AcceptUnreliable(channel, sequence)) return;
                        if (method == DeliveryMethod.Unreliable ||
                            (method == DeliveryMethod.Sequenced &&
                             (!_latestSequencedReceived.TryGetValue(channel, out uint latest) ||
                              IsSequenceNewer(sequence, latest))) ||
                            (method == DeliveryMethod.ReliableOrdered && IsNewOrderedData(channel, sequence)) ||
                            (method == DeliveryMethod.ReliableUnordered &&
                             (!_receivedUnordered.TryGetValue(channel, out var unordered) || unordered.IsNew(sequence))))
                            _lastReceivedMs = GetTimestampMs();
                    }
                    else if (frameType == UdpFrameType.Ping || frameType == UdpFrameType.Pong ||
                             frameType == UdpFrameType.Disconnect)
                    {
                        if (_latestControl.TryGetValue(frameType, out uint latest) &&
                            !IsSequenceNewer(sequence, latest)) return;
                        _latestControl[frameType] = sequence;
                        _lastReceivedMs = GetTimestampMs();
                    }
                }
                else if (frameType != UdpFrameType.Handshake)
                {
                    _lastReceivedMs = GetTimestampMs();
                }

                switch (frameType)
                {
                    case UdpFrameType.Handshake:
                        if (IsHost && IsConnected)
                        {
                            // BUG-A3: our HandshakeAck travels unreliably and may have been
                            // lost — the client retried its handshake because it never
                            // connected. Re-send the ack so the session can complete.
                            SendEnvelope(UdpFrameType.HandshakeAck, 0, 0, DeliveryMethod.Unreliable, BuildHandshakeAckPayload());
                            break;
                        }

                        if (IsHost && !IsConnected)
                        {
                            // Validate sender is not ourselves
                            if (sender is IPEndPoint ep && ep.Port == BoundPort &&
                                (ep.Address.Equals(IPAddress.Loopback) || ep.Address.Equals(IPAddress.Any)))
                            {
                                // Only ignore if it's truly from ourselves
                                if (ep.Address.Equals(IPAddress.Loopback) && ep.Port == BoundPort)
                                    break; // Ignore self-handshake
                            }

                            // If we already have a remote endpoint, only accept from same sender
                            if (_remoteEndPoint != null)
                            {
                                if (_remoteEndPoint is IPEndPoint knownEp && sender is IPEndPoint remoteEp)
                                {
                                    if (!remoteEp.Address.Equals(knownEp.Address) || remoteEp.Port != knownEp.Port)
                                        break; // Drop handshake from different sender
                                }
                            }

                            // Protocol compatibility: reject pre-2.1 clients (9-byte
                            // handshake) and any future incompatible layout before the
                            // challenge is issued.
                            if (payload.Length < 11)
                                break;

                            ushort clientProtocol = (ushort)(payload[9] | (payload[10] << 8));
                            if (clientProtocol != ProtocolVersion)
                            {
                                CoopLog.Warn(
                                    $"[LiteNetLibTransport] Rejected client protocol {clientProtocol} (expected {ProtocolVersion})");
                                break;
                            }

                            if (!MatchesGameVersion(payload, 11))
                            {
                                CoopLog.Warn("[LiteNetLibTransport] Rejected client with a different game version");
                                break;
                            }
                            ulong clientPeerValue = BitConverter.ToUInt64(payload);
                            var candidatePeer = new NetworkPeerId(clientPeerValue, "Client");

                            // BUG-B2: only challenge clients that announced a room code (flag
                            // byte in the handshake payload). A direct-IP client has no shared
                            // secret and could never answer.
                            bool clientHasCode = payload.Length >= 9 && payload[8] != 0;
                            if (_requireRoomCode && (_roomCode == null || !clientHasCode))
                            {
                                break;
                            }
                            if (_roomCode != null && clientHasCode && sender is IPEndPoint handshakeEndpoint)
                            {
                                Span<byte> cookie = stackalloc byte[ChallengeBytes];
                                uint bucket = (uint)(GetTimestampMs() / ChallengeBucketMs);
                                WriteChallenge(cookie, handshakeEndpoint, clientPeerValue, bucket);
                                SendEnvelopeTo(sender, UdpFrameType.Challenge, 0, 0, DeliveryMethod.Unreliable, cookie);
                            }
                            else
                            {
                                // No room code on either side, fall back to old behavior (no authentication)
                                _remoteEndPoint = sender;
                                _remotePeerId = candidatePeer;
                                _lastReceivedMs = Math.Max(1, GetTimestampMs());
                                _isConnected = true;
                                SendEnvelope(UdpFrameType.HandshakeAck, 0, 0, DeliveryMethod.Unreliable, BuildHandshakeAckPayload());
                                _pendingEvents.Enqueue(new DeferredEvent(DeferredEventKind.PeerConnected, candidatePeer, generation: _sessionGeneration));
                            }
                        }
                        break;

                    case UdpFrameType.Challenge:
                        if (!IsHost && !IsConnected && _roomCode != null)
                        {
                            // Only the host we are dialling may challenge us. A challenge
                            // from any other endpoint would replace the session key with a
                            // nonce the real host never issued and break the MAC stream.
                            if (_remoteEndPoint is IPEndPoint expected &&
                                sender is IPEndPoint actual &&
                                (!expected.Address.Equals(actual.Address) || expected.Port != actual.Port))
                            {
                                break;
                            }

                            if (payload.Length != ChallengeBytes) break;
                            long now = GetTimestampMs();
                            if (_clientChallenge != null &&
                                now - _clientChallengeReceivedAt < ChallengeBucketMs * 2 &&
                                !payload.SequenceEqual(_clientChallenge)) break;

                            if (_clientChallenge == null || !payload.SequenceEqual(_clientChallenge))
                            {
                                _clientChallenge = payload.ToArray();
                                _clientChallengeReceivedAt = now;
                                SetSessionKey(_authenticator.ComputeSessionKey(_clientChallenge, _roomCode));
                            }

                            Span<byte> response = stackalloc byte[ChallengeResponseBytes];
                            payload.CopyTo(response);
                            BinaryPrimitives.WriteUInt64LittleEndian(response.Slice(ChallengeBytes), LocalPeerId.Value);
                            _authenticator.ComputeSignature(_clientChallenge, _roomCode)
                                .CopyTo(response.Slice(ChallengeBytes + sizeof(ulong)));
                            SendEnvelope(UdpFrameType.ChallengeResponse, 0, 0, DeliveryMethod.Unreliable, response);
                        }
                        break;

                    case UdpFrameType.ChallengeResponse:
                        if (IsHost && !IsConnected && _roomCode != null &&
                            sender is IPEndPoint responseEndpoint && payload.Length == ChallengeResponseBytes)
                        {
                            var cookie = payload.Slice(0, ChallengeBytes);
                            uint bucket = BinaryPrimitives.ReadUInt32LittleEndian(cookie);
                            uint current = (uint)(GetTimestampMs() / ChallengeBucketMs);
                            if (unchecked(current - bucket) > 1) break;

                            ulong clientId = BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(ChallengeBytes));
                            Span<byte> expected = stackalloc byte[ChallengeBytes];
                            WriteChallenge(expected, responseEndpoint, clientId, bucket);
                            if (!CryptographicOperations.FixedTimeEquals(cookie, expected)) break;

                            byte[] nonce = cookie.ToArray();
                            byte[] proof = _authenticator.ComputeSignature(nonce, _roomCode);
                            if (!CryptographicOperations.FixedTimeEquals(
                                    proof, payload.Slice(ChallengeBytes + sizeof(ulong)))) break;

                            SetSessionKey(_authenticator.ComputeSessionKey(nonce, _roomCode));
                            _remoteEndPoint = responseEndpoint;
                            _remotePeerId = new NetworkPeerId(clientId, "Client");
                            _lastReceivedMs = Math.Max(1, GetTimestampMs());
                            _isConnected = true;
                            SendEnvelopeTo(sender, UdpFrameType.HandshakeAck, 0, 0, DeliveryMethod.Unreliable, BuildHandshakeAckPayload());
                            _pendingEvents.Enqueue(new DeferredEvent(DeferredEventKind.PeerConnected, _remotePeerId.Value, generation: _sessionGeneration));
                        }
                        break;

                    case UdpFrameType.HandshakeAck:
                        if (!IsHost && !IsConnected)
                        {
                            // A room-code session is authenticated only by the HMAC challenge.
                            // Accepting an ack before the client derived _sessionKey would let
                            // a spoofed ack pin a false peer id and report "connected" while
                            // the real host never received a challenge response.
                            if (_roomCode != null && _sessionKey == null)
                            {
                                CoopLog.Warn("[LiteNetLibTransport] Ignored HandshakeAck before the challenge completed");
                                break;
                            }

                            // Validate sender matches expected remote endpoint
                            if (_remoteEndPoint != null)
                            {
                                if (_remoteEndPoint is IPEndPoint knownEp && sender is IPEndPoint remoteEp)
                                {
                                    if (!remoteEp.Address.Equals(knownEp.Address) || remoteEp.Port != knownEp.Port)
                                        break; // Drop ack from unknown sender
                                }
                            }
                            else
                            {
                                _remoteEndPoint = sender;
                            }

                            // 8-byte peer id + 2-byte protocol version. Old hosts send only
                            // the peer id and must not be accepted (their parser cannot read
                            // 2.1 packets).
                            if (payload.Length < 10)
                                break;

                            ushort hostProtocol = (ushort)(payload[8] | (payload[9] << 8));
                            if (hostProtocol != ProtocolVersion)
                            {
                                CoopLog.Warn(
                                    $"[LiteNetLibTransport] Rejected host protocol {hostProtocol} (expected {ProtocolVersion})");
                                break;
                            }

                            if (!MatchesGameVersion(payload, 10))
                            {
                                CoopLog.Warn("[LiteNetLibTransport] Rejected host with a different game version");
                                break;
                            }
                            ulong hostPeerValue = BitConverter.ToUInt64(payload);
                            _remotePeerId = new NetworkPeerId(hostPeerValue, "Host");
                            _isConnected = true;

                            _pendingEvents.Enqueue(new DeferredEvent(DeferredEventKind.PeerConnected, _remotePeerId.Value, generation: _sessionGeneration));
                        }
                        break;

                    case UdpFrameType.Data:
                        // Never accept game data before the peer is authenticated (or the
                        // legacy no-code handshake completed). Otherwise an unauthenticated
                        // datagram could advance the reliable sequence window and cause the
                        // real client's first packets to be dropped as duplicates.
                        if (!IsConnected || _remotePeerId == null || _remoteEndPoint == null)
                        {
                            break;
                        }

                        // Handle incoming data first
                        bool accepted = HandleIncomingData(channel, method, sequence, payload);

                        // ACK only after the packet was actually delivered or buffered.
                        // A reliable packet dropped because the reorder buffer was full must
                        // NOT be acknowledged: the sender still owns it and will retransmit
                        // once the missing sequence arrives.
                        if ((method == DeliveryMethod.ReliableOrdered ||
                             method == DeliveryMethod.ReliableUnordered) && IsConnected && accepted)
                        {
                            Span<byte> ackPayload = stackalloc byte[5];
                            ackPayload[0] = channel;
                            BinaryPrimitives.WriteUInt32LittleEndian(ackPayload.Slice(1, 4), sequence);
                            SendEnvelope(UdpFrameType.Ack, channel, sequence, method, ackPayload);
                        }
                        break;

                    case UdpFrameType.Ack:
                        if (payload.Length >= 5)
                        {
                            byte ackChannel = payload[0];
                            uint ackSeq = BitConverter.ToUInt32(payload.Slice(1, 4));

                            // O(1) removal using index. The ACK envelope carries the
                            // delivery method that owns the acknowledged sequence space.
                            if (TryRemoveAcknowledged(ackChannel, method, ackSeq))
                                _lastReceivedMs = GetTimestampMs();
                        }
                        break;

                    case UdpFrameType.Ping:
                        // Echo only the 8-byte timestamp to prevent amplification
                        if (payload.Length >= 8)
                        {
                            SendEnvelope(UdpFrameType.Pong, 0, 0, DeliveryMethod.Unreliable, payload.Slice(0, 8));
                        }
                        break;

                    case UdpFrameType.Pong:
                        if (payload.Length >= 8)
                        {
                            long sentTime = BitConverter.ToInt64(payload);
                            long rtt = GetTimestampMs() - sentTime;
                            if (rtt >= 0 && rtt < 2000)
                            {
                                _rttMs = (int)rtt;
                            }
                        }
                        break;

                    case UdpFrameType.Disconnect:
                        if (IsConnected)
                        {
                            var peer = _remotePeerId ?? new NetworkPeerId(0);
                            _isConnected = false;
                            _remoteEndPoint = null;
                            _remotePeerId = null;
                            var reason = !IsHost && payload.Length == 1 &&
                                payload[0] == (byte)DisconnectReason.ReliableQueueExhausted
                                ? DisconnectReason.ReliableQueueExhausted
                                : DisconnectReason.PeerDisconnected;
                            _rateLimiter.RemovePeer(peer);
                            ResetSessionState();
                            if (!IsHost) CloseSocket();
                            // BUG-02: defer the event - the handler re-enters the transport
                            // (TriggerTeamWipe -> ExitSpectatorMode -> Disconnect) and must
                            // not run while _lock is held.
                            _pendingEvents.Enqueue(new DeferredEvent(DeferredEventKind.PeerDisconnected, peer, reason, generation: _sessionGeneration));
                        }
                        break;
                }
            }
            catch (Exception ex)
            {
                CoopLog.Warn($"[LiteNetLibTransport] ProcessIncomingDatagram error: {ex.Message}");
            }
        }

        /// <summary>
        /// Wrap-aware sequence comparison: true when <paramref name="candidate"/> is ahead
        /// of <paramref name="reference"/> even if the 32-bit counter wrapped.
        /// </summary>
        private static bool IsSequenceNewer(uint candidate, uint reference) =>
            unchecked((int)(candidate - reference)) > 0;

        /// <summary>
        /// Wrap-aware counterpart of <see cref="IsSequenceNewer"/> for stale packets.
        /// </summary>
        private static bool IsSequenceOlder(uint candidate, uint reference) =>
            unchecked((int)(candidate - reference)) < 0;

        /// <summary>
        /// Buffers or dispatches an incoming data frame.
        /// </summary>
        /// <returns>
        /// True when the frame was delivered, buffered for ordered delivery, or was an
        /// already-delivered duplicate (safe to ACK). False when a future reliable frame
        /// had to be rejected because the reorder buffer is full — the caller must not ACK
        /// it so the sender retransmits later.
        /// </returns>
        private bool IsNewOrderedData(byte channel, uint sequence)
        {
            _expectedReceiveSequences.TryGetValue(channel, out uint expected);
            return sequence == expected ||
                   (IsSequenceNewer(sequence, expected) &&
                    (!_pendingReliable.TryGetValue(channel, out var pending) ||
                     (pending.Count < 256 && (pending.Count == 0 || !pending.ContainsKey(sequence)))));
        }

        private bool AcceptUnreliable(byte channel, uint sequence)
        {
            if (!_unreliableReplay.TryGetValue(channel, out var window))
            {
                _unreliableReplay[channel] = (sequence, 1);
                return true;
            }

            int distance = unchecked((int)(sequence - window.Latest));
            if (distance > 0)
            {
                _unreliableReplay[channel] = (sequence, distance >= 64 ? 1 : (window.Seen << distance) | 1);
                return true;
            }
            if (distance <= -64) return false;
            ulong bit = 1UL << -distance;
            if ((window.Seen & bit) != 0) return false;
            _unreliableReplay[channel] = (window.Latest, window.Seen | bit);
            return true;
        }

        private bool HandleIncomingData(byte channel, DeliveryMethod method, uint sequence, ReadOnlySpan<byte> payload)
        {
            try
            {
                if (method == DeliveryMethod.ReliableOrdered)
                {
                    if (!_pendingReliable.TryGetValue(channel, out var pending))
                    {
                        pending = new SortedDictionary<uint, byte[]>();
                        _pendingReliable[channel] = pending;
                    }

                    _expectedReceiveSequences.TryGetValue(channel, out uint expected);

                    // Cap pending buffer size to prevent unbounded growth under packet loss.
                    // Never evict a buffered future packet: the sender would have to
                    // retransmit it, but it already received our ACK (or worse, it was
                    // dropped from its own retransmit list). Instead, reject NEW future
                    // packets without ACKing them once the buffer is full.
                    const int MaxPendingPerChannel = 256;
                    if (pending.Count >= MaxPendingPerChannel && IsSequenceNewer(sequence, expected))
                    {
                        // Reclaim entries that can no longer be needed (stale duplicates).
                        _staleKeysScratch.Clear();
                        foreach (var pair in pending)
                        {
                            if (IsSequenceOlder(pair.Key, expected))
                                _staleKeysScratch.Add(pair.Key);
                        }
                        for (int i = 0; i < _staleKeysScratch.Count; i++)
                        {
                            pending.Remove(_staleKeysScratch[i]);
                        }
                        _staleKeysScratch.Clear();

                        if (pending.Count >= MaxPendingPerChannel)
                        {
                            CoopLog.Warn($"[LiteNetLibTransport] Reorder buffer full on channel {channel}; deferring sequence {sequence}");
                            return false;
                        }
                    }

                    if (sequence == expected)
                    {
                        DispatchData(payload.ToArray());
                        if (!IsConnected) return true;

                        expected++;
                        _expectedReceiveSequences[channel] = expected;

                        while (pending.Count > 0 && pending.TryGetValue(expected, out var nextData))
                        {
                            pending.Remove(expected);
                            DispatchData(nextData);
                            if (!IsConnected) return true;

                            expected++;
                            _expectedReceiveSequences[channel] = expected;
                        }
                    }
                    else if (IsSequenceNewer(sequence, expected))
                    {
                        pending[sequence] = payload.ToArray();
                    }
                    // If sequence < expected, it's a duplicate/old packet - drop silently
                    // but still ACK it so a sender that lost the original ACK can retire it.
                    return true;
                }

                if (method == DeliveryMethod.ReliableUnordered)
                {
                    if (!_receivedUnordered.TryGetValue(channel, out var window))
                        _receivedUnordered[channel] = window = new UnorderedReplayWindow();
                    var status = window.Process(sequence);
                    if (status == ReplayStatus.Duplicate) return true;
                    if (status == ReplayStatus.Stale) return false;
                    DispatchData(payload.ToArray());
                    return true;
                }

                if (method == DeliveryMethod.Sequenced)
                {
                    _latestSequencedReceived.TryGetValue(channel, out uint latest);
                    // BUG-N4: `latest == 0` made every sequence-0 packet look acceptable, so
                    // duplicates of the first packet were delivered repeatedly. Track whether
                    // the channel has seen any packet instead of using 0 as a sentinel.
                    if (!_sequencedInitialized.Contains(channel))
                    {
                        _sequencedInitialized.Add(channel);
                        _latestSequencedReceived[channel] = sequence;
                    }
                    else if (IsSequenceNewer(sequence, latest))
                    {
                        _latestSequencedReceived[channel] = sequence;
                    }
                    else
                    {
                        return true;
                    }

                    byte[] pooled = RentAndCopy(payload);
                    DispatchData(pooled, payload.Length, pooled: true);
                    return true;
                }

                TrackUnreliableSequences(channel, sequence);
                byte[] unreliable = RentAndCopy(payload);
                DispatchData(unreliable, payload.Length, pooled: true);
                return true;
            }
            catch (Exception ex)
            {
                CoopLog.Warn($"[LiteNetLibTransport] HandleIncomingData error: {ex.Message}");
                return false;
            }
        }

        private static byte[] RentAndCopy(ReadOnlySpan<byte> payload)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(payload.Length);
            payload.CopyTo(buffer);
            return buffer;
        }

        /// <summary>
        /// Tracks unreliable sequence gaps and credits late arrivals in the current loss window.
        /// </summary>
        /// <param name="channel">Channel the packet arrived on.</param>
        /// <param name="sequence">Sequence number carried by the packet.</param>
        internal void TrackUnreliableSequences(byte channel, uint sequence)
        {
            if (!_lastUnreliableSequences.TryGetValue(channel, out var last))
            {
                _lossPacketsExpected++;
                _lastUnreliableSequences[channel] = (sequence, 0, _lossWindowGeneration);
                return;
            }

            ulong missing = last.Window == _lossWindowGeneration ? last.Missing : 0;
            if (!IsSequenceNewer(sequence, last.Sequence))
            {
                uint age = unchecked(last.Sequence - sequence);
                if (age >= 64 || (missing & (1UL << (int)age)) == 0) return;
                _lossPacketsLost--;
                _lastUnreliableSequences[channel] = (last.Sequence, missing & ~(1UL << (int)age), _lossWindowGeneration);
                return;
            }

            uint delta = unchecked(sequence - last.Sequence);
            if (delta >= 256)
            {
                // A large discontinuity establishes a new baseline.
                _lossPacketsExpected++;
                missing = 0;
            }
            else
            {
                _lossPacketsExpected += delta;
                _lossPacketsLost += delta - 1;
                missing = delta >= 64 ? ~1UL : (missing << (int)delta) | ((1UL << (int)delta) - 2);
            }
            _lastUnreliableSequences[channel] = (sequence, missing, _lossWindowGeneration);
        }

        /// <summary>
        /// Rolls the packet-loss window forward (once every 5 seconds) and publishes the
        /// estimate used by the diagnostics overlay.
        /// </summary>
        internal void UpdatePacketLossWindow(long now)
        {
            if (_lossWindowStartMs == 0)
            {
                _lossWindowStartMs = now;
                return;
            }

            if (now - _lossWindowStartMs < 5000) return;

            if (_lossPacketsExpected > 0)
            {
                int percent = (int)Math.Round(_lossPacketsLost * 100.0 / _lossPacketsExpected);
                _packetLossPercent = Math.Clamp(percent, 0, 100);
            }
            else
            {
                _packetLossPercent = 0;
            }

            _lossPacketsExpected = 0;
            _lossPacketsLost = 0;
            _lossWindowStartMs = now;
            _lossWindowGeneration++;
        }

        private void DispatchData(byte[]? data, int length = -1, bool pooled = false)
        {
            int actualLength = length >= 0 ? length : data?.Length ?? 0;
            try
            {
                // Ensure we have a valid peer and connection before dispatching.
                if (!_remotePeerId.HasValue || !IsConnected || data == null || actualLength <= 0)
                {
                    if (pooled) ReturnPooledBuffer(data);
                    return;
                }

                var peer = _remotePeerId.Value;
                // BUG-03: defer dispatch - handlers call transport.Send() and must not
                // execute while _lock is held.
                _pendingEvents.Enqueue(new DeferredEvent(
                    DeferredEventKind.DataReceived,
                    peer,
                    reason: DisconnectReason.None,
                    data: data,
                    dataLength: actualLength,
                    dataPooled: pooled,
                    generation: _sessionGeneration));
            }
            catch (Exception ex)
            {
                if (pooled) ReturnPooledBuffer(data);
                CoopLog.Warn($"[LiteNetLibTransport] DispatchData error: {ex.Message}");
            }
        }

        /// <summary>
        /// Removes an acknowledged reliable packet. Older peers sent ACKs with the
        /// Unreliable method byte, so only that legacy form falls back to the reliable
        /// sequence spaces. A modern reliable ACK must retire exactly its own space;
        /// otherwise a delayed duplicate could remove an unrelated packet.
        /// </summary>
        private bool TryRemoveAcknowledged(byte channel, DeliveryMethod method, uint sequence)
        {
            if (_unacknowledgedIndex.TryGetValue((channel, method, sequence), out var node))
            {
                ReturnPooledBuffer(node.Value.Envelope);
                _unacknowledged.Remove(node);
                _unacknowledgedIndex.Remove((node.Value.Channel, node.Value.Method, node.Value.Sequence));
                return true;
            }

            if (method != DeliveryMethod.Unreliable) return false;

            if (!_unacknowledgedIndex.TryGetValue((channel, DeliveryMethod.ReliableOrdered, sequence), out node) &&
                !_unacknowledgedIndex.TryGetValue((channel, DeliveryMethod.ReliableUnordered, sequence), out node))
            {
                return false;
            }

            ReturnPooledBuffer(node.Value.Envelope);
            _unacknowledged.Remove(node);
            _unacknowledgedIndex.Remove((node.Value.Channel, node.Value.Method, node.Value.Sequence));
            return true;
        }

        /// <summary>
        /// Delivers queued transport events on the caller's thread, outside <see cref="_lock"/>.
        /// Handlers may re-enter the transport (Send / Disconnect / StartHost); any events they
        /// enqueue are picked up by the following drain iteration. Bounded to avoid pathological
        /// loops caused by handler feedback.
        /// </summary>
        private void DrainPendingEvents()
        {
            // Claim the drain under a short lock, but never hold it while user handlers
            // run: a handler may synchronously wait for another thread that calls
            // PollEvents(), and that thread must be able to return instead of blocking.
            lock (_drainLock)
            {
                if (_drainingEvents)
                {
                    // Do not wait: a handler may be waiting for this thread to return.
                    // Ask the active drain to run one more pass after its current batch.
                    _drainRequested = true;
                    return;
                }
                _drainingEvents = true;
            }

            const int MaxDrainPasses = 4;
            try
            {
                for (int pass = 0; pass < MaxDrainPasses; pass++)
                {
                    DrainPendingEventsCore();

                    // Clear the active flag and inspect the request atomically. Releasing
                    // _drainLock before clearing the flag would let a concurrent PollEvents
                    // set _drainRequested in the gap; that request would then be dropped.
                    lock (_drainLock)
                    {
                        if (!_drainRequested)
                        {
                            _drainingEvents = false;
                            return;
                        }
                        _drainRequested = false;
                    }
                }
            }
            catch
            {
                lock (_drainLock)
                {
                    _drainingEvents = false;
                    _drainRequested = false;
                }
                throw;
            }

            // Bounded feedback loop: leave any remaining queued events for the next poll.
            lock (_drainLock)
            {
                _drainingEvents = false;
                _drainRequested = false;
            }
        }

        private void DrainPendingEventsCore()
        {
            for (int guard = 0; guard < 1024; guard++)
            {
                    _drainBatch.Clear();
                    lock (_lock)
                    {
                        if (_pendingEvents.Count == 0) return;
                        while (_pendingEvents.Count > 0)
                        {
                            _drainBatch.Add(_pendingEvents.Dequeue());
                        }
                    }

                    int processedThrough = 0;
                    try
                    {
                        for (int i = 0; i < _drainBatch.Count; i++)
                        {
                            var e = _drainBatch[i];
                            try
                            {
                                ProcessDeferredEvent(e);
                            }
                            catch (Exception ex)
                            {
                                // A faulty game/plugin handler must not abort the transport
                                // drain and strand every later event in the batch.
                                CoopLog.Warn(
                                    $"[LiteNetLibTransport] Deferred event handler failed: {ex.Message}");
                            }
                            finally
                            {
                                // Pooled payload buffers are owned by this event until the
                                // handler has returned (or the event was discarded).
                                if (e.DataPooled) ReturnPooledBuffer(e.Data);
                                processedThrough = i + 1;
                            }
                        }
                    }
                    finally
                    {
                        // If a handler threw, return buffers from the unprocessed tail too.
                        for (int i = processedThrough; i < _drainBatch.Count; i++)
                        {
                            if (_drainBatch[i].DataPooled)
                                ReturnPooledBuffer(_drainBatch[i].Data);
                        }
                        _drainBatch.Clear();
                    }
                }
        }

        private void ProcessDeferredEvent(in DeferredEvent e)
        {
            // A handler in this batch may have started/stopped a session. Events
            // captured before that reset must never leak into the new session.
            if (e.Generation != _sessionGeneration) return;

            switch (e.Kind)
            {
                case DeferredEventKind.PeerConnected:
                    OnPeerConnected?.Invoke(e.Peer);
                    break;

                case DeferredEventKind.PeerDisconnected:
                    OnPeerDisconnected?.Invoke(e.Peer, e.Reason);
                    break;

                case DeferredEventKind.DataReceived:
                    // The connection may have been dropped by an earlier handler in this
                    // batch (e.g. Disconnect inside a data callback) - drop stale data.
                    if (!_isConnected || e.Data == null) break;
                    OnDataReceived?.Invoke(e.Peer, e.Data, 0, e.DataLength);
                    break;
            }
        }

        #endregion
    }
}
