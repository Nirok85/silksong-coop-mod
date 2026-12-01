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
        #region Sending and Event Polling

        /// <summary>
        /// Sends data to all connected peers. Single-peer transports iterate their one peer.
        /// </summary>
        public bool Broadcast(byte[] data, int offset, int length, DeliveryMethod method, byte channel)
        {
            // This transport holds a single remote peer; send directly instead of
            // materializing a ConnectedPeers snapshot on every broadcast.
            NetworkPeerId? peer = _remotePeerId;
            return peer.HasValue && Send(peer.Value, data, offset, length, method, channel);
        }

        /// <summary>Legacy UDP transport holds one remote peer at a time.</summary>
        public int MaxRemotePeers => 1;

        /// <summary>Client-to-client UDP relay is not implemented yet.</summary>
        public bool SupportsHostRelay => false;

        /// <summary>
        /// Sends data to the specified target peer.
        /// </summary>
        /// <param name="target">The target peer to send to.</param>
        /// <param name="data">The data buffer to send.</param>
        /// <param name="offset">The offset within the buffer to start from.</param>
        /// <param name="length">The number of bytes to send.</param>
        /// <param name="method">The delivery method to use.</param>
        /// <param name="channel">The channel to send on.</param>
        public bool Send(NetworkPeerId target, byte[] data, int offset, int length, DeliveryMethod method, byte channel)
        {
            return SendInternal(target, data, offset, length, method, channel, allowQueue: true);
        }

        private bool SendImmediate(NetworkPeerId target, byte[] data, int offset, int length, DeliveryMethod method, byte channel)
        {
            return SendInternal(target, data, offset, length, method, channel, allowQueue: false);
        }

        private bool SendInternal(NetworkPeerId target, byte[] data, int offset, int length, DeliveryMethod method, byte channel, bool allowQueue)
        {
            lock (_lock)
            {
                if (!IsConnected || _remoteEndPoint == null || _socket == null) return false;
                if (data == null) return false;
                if (offset < 0 || length < 0 || offset > data.Length - length) return false;
                if (_remotePeerId.HasValue && target != _remotePeerId.Value) return false;

                bool includeMac = _sessionKey != null;
                if (length > MaxDatagramSize - 8 - (includeMac ? MacSizeBytes : 0))
                {
                    CoopLog.Warn($"[UDP] Payload too large for a single datagram ({length} bytes).");
                    return false;
                }

                // Backpressure instead of evicting the oldest unacknowledged packet: the
                // receiver is still waiting for that sequence, and dropping it from the
                // retransmit list leaves a permanent hole that blocks every later packet
                // on the channel. Dropping the NEW packet (and not consuming a sequence
                // number) keeps the reliable stream contiguous; the heartbeat will tear
                // the session down if the backlog never drains.
                bool isReliable = method == DeliveryMethod.ReliableOrdered ||
                                  method == DeliveryMethod.ReliableUnordered;
                if (isReliable && allowQueue && QueueReliableWhenBusy &&
                    (_reliableQueue.Count > 0 || _unacknowledged.Count >= MaxUnacknowledgedPackets))
                {
                    if (_reliableQueue.Count >= ReliableQueueCapacity)
                    {
                        CoopLog.Warn("[UDP] Reliable queue exhausted; disconnecting to avoid silent state loss.");
                        if (IsHost)
                        {
                            Span<byte> reason = stackalloc byte[1] { (byte)DisconnectReason.ReliableQueueExhausted };
                            SendEnvelope(UdpFrameType.Disconnect, 0, 0, DeliveryMethod.Unreliable, reason);
                            DropPeerWhileHosting(DisconnectReason.ReliableQueueExhausted);
                        }
                        else Disconnect(DisconnectReason.ConnectionFailed);
                        return false;
                    }

                    _reliableQueue.Enqueue((target, data.AsSpan(offset, length).ToArray(), method, channel));
                    return true;
                }

                if (isReliable && _unacknowledged.Count >= MaxUnacknowledgedPackets)
                {
                    System.Threading.Interlocked.Increment(ref _droppedReliablePackets);

                    // Throttle: a saturated link would otherwise write one line per packet
                    // per frame and drown the log.
                    long now = GetTimestampMs();
                    if (unchecked(now - _lastBacklogWarningMs) >= 1000)
                    {
                        _lastBacklogWarningMs = now;
                        CoopLog.Warn(
                            $"[LiteNetLibTransport] Reliable backlog full ({MaxUnacknowledgedPackets}); " +
                            $"dropping new packet on channel {channel} " +
                            $"(total dropped: {DroppedReliablePackets})");
                    }
                    return false;
                }

                uint seq;
                var sequenceKey = (channel, method);
                if (!_sendSequences.TryGetValue(sequenceKey, out seq))
                    seq = 0;

                // Build envelope into a pooled buffer to avoid per-packet heap allocations
                // (BUG-P16). The rented buffer is returned immediately for unreliable
                // traffic; reliable traffic keeps it until the packet is acked/dropped.
                int envelopeLength = 8 + length + (includeMac ? MacSizeBytes : 0);
                byte[] envelope = ArrayPool<byte>.Shared.Rent(envelopeLength);
                try
                {
                    envelope[0] = (byte)UdpFrameType.Data;
                    envelope[1] = channel;
                    envelope[2] = (byte)method;
                    BinaryPrimitives.WriteUInt32LittleEndian(envelope.AsSpan(3, 4), seq);
                    envelope[7] = includeMac ? FlagMacPresent : (byte)0;
                    data.AsSpan(offset, length).CopyTo(envelope.AsSpan(8));
                    if (includeMac)
                    {
                        AppendMac(envelope, 8 + length);
                    }
                }
                catch (Exception ex)
                {
                    // A reliable ordered stream must not contain a sequence hole: consume
                    // the sequence only after the envelope was built successfully.
                    CoopLog.Warn($"[LiteNetLibTransport] Failed to build envelope: {ex.Message}");
                    ReturnPooledBuffer(envelope);
                    return false;
                }

                // Consume the sequence only after the packet has left the socket. A failed
                // SendTo must not leave a permanent hole in the reliable ordered stream.
                bool sent = false;
                try
                {
                    sent = _socket.SendTo(envelope, 0, envelopeLength, SocketFlags.None, _remoteEndPoint) == envelopeLength;
                }
                catch (SocketException ex) { CoopLog.Warn($"Socket error: {ex.Message}"); }
                catch (ObjectDisposedException ex) { CoopLog.Warn($"Socket disposed: {ex.Message}"); }
                catch (Exception ex) { CoopLog.Warn($"Send error: {ex.Message}"); }

                if (!sent)
                {
                    // Failed to leave the socket; do not consume the sequence or arm
                    // retransmission for a packet that never entered the network.
                    ReturnPooledBuffer(envelope);
                    return false;
                }

                _sendSequences[sequenceKey] = seq + 1;

                if (isReliable)
                {
                    var node = _unacknowledged.AddLast(new SentReliablePacket
                    {
                        Sequence = seq,
                        Channel = channel,
                        Method = method,
                        Envelope = envelope,
                        EnvelopeLength = envelopeLength,
                        LastSentTimeMs = GetTimestampMs(),
                        Retries = 0
                    });
                    _unacknowledgedIndex[(channel, method, seq)] = node;
                }
                else
                {
                    // Unreliable/sequenced: buffer is no longer needed after SendTo.
                    ReturnPooledBuffer(envelope);
                }
                return true;
            }
        }

        /// <summary>
        /// Polls for incoming network events and processes them.
        /// </summary>
        public void PollEvents()
        {
            // BUG-02/BUG-03: socket I/O runs under _lock, but transport events are
            // delivered OUTSIDE the lock (see DrainPendingEvents) so handler callbacks
            // can re-enter the transport (Send / Disconnect / orchestration) without
            // reentrant locking.
            PollEventsLocked();
            DrainPendingEvents();
        }

        /// <summary>
        /// Polls socket I/O and connection state under <see cref="_lock"/>.
        /// Transport events raised here are queued for deferred delivery.
        /// </summary>
        private void PollEventsLocked()
        {
            lock (_lock)
            {
                if (_socket != null)
                {
                    long now = GetTimestampMs();

                    // 1. Receive incoming datagrams - reuse pre-allocated buffer.
                    // Bound the work per frame: a flood must not stall the Unity main thread.
                    int processedDatagrams = 0;

                    while (processedDatagrams < MaxDatagramsPerPoll)
                    {
                        Socket? socket = _socket;
                        if (socket == null) break;

                        int available;
                        try
                        {
                            available = socket.Available;
                        }
                        catch (SocketException)
                        {
                            break;
                        }
                        catch (ObjectDisposedException)
                        {
                            break;
                        }

                        if (available <= 0) break;

                        // Connected data traffic only compares the endpoint, so one instance
                        // can be reused. Handshake/disconnected paths keep a fresh object
                        // because a successful proof can retain it as the session endpoint.
                        EndPoint senderEp = IsConnected
                            ? _connectedSenderEndPoint
                            : new IPEndPoint(IPAddress.Any, 0);

                        try
                        {
                            int received = socket.ReceiveFrom(_recvBuffer, ref senderEp);
                            processedDatagrams++;
                            if (received < 0) break;
                            if (received > MaxDatagramSize) continue;
                            if (received >= 8) // Minimum envelope header
                            {
                                // Basic sanity check on frame type range
                                byte frameTypeByte = _recvBuffer[0];
                                if (frameTypeByte > 20)
                                {
                                    continue;
                                }
                                ProcessIncomingDatagram(_recvBuffer.AsSpan(0, received), senderEp);
                            }
                        }
                        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.MessageSize)
                        {
                            processedDatagrams++;
                        }
                        catch (SocketException)
                        {
                            break;
                        }
                        catch (ObjectDisposedException)
                        {
                            break;
                        }
                    }

                    // Client-side connection timeout: avoid stuck "Connecting" state (UX)
                    if (!IsHost && !IsConnected && _remoteEndPoint != null && _socket != null && _connectionAttemptStartMs > 0)
                    {
                        if (GetTimestampMs() - _connectionAttemptStartMs > ConnectionTimeoutMs)
                        {
                            var peer = _remotePeerId ?? new NetworkPeerId(0);
                            _connectionAttemptStartMs = 0;
                            _remoteEndPoint = null;
                            _remotePeerId = null;
                            ResetSessionState();
                            CloseSocket();
                            _pendingEvents.Enqueue(new DeferredEvent(DeferredEventKind.PeerDisconnected, peer, DisconnectReason.Timeout, generation: _sessionGeneration));
                            return;
                        }
                    }

                    // BUG-A3: retransmit the handshake every 500 ms while connecting — both
                    // the client's Handshake and the host's HandshakeAck travel unreliably,
                    // so losing either one used to stall the handshake until the timeout.
                    if (!IsHost && !IsConnected && _connectionAttemptStartMs > 0 && _socket != null)
                    {
                        if (now - _lastHandshakeSentMs >= 500)
                        {
                            _lastHandshakeSentMs = now;
                            SendEnvelope(UdpFrameType.Handshake, 0, 0, DeliveryMethod.Unreliable, BuildHandshakePayload());
                        }
                    }

                    // Heartbeat timeout: detect peer disappearance (host AND client —
                    // BUG-B1: a client whose host crashed or dropped previously never
                    // timed out and stayed "Connected" forever)
                    if (IsConnected && _remoteEndPoint != null && _socket != null && _lastReceivedMs > 0)
                    {
                        if (GetTimestampMs() - _lastReceivedMs > HeartbeatTimeoutMs)
                        {
                            // BUG-N13: a host must keep listening so the partner can reconnect.
                            if (IsHost) DropPeerWhileHosting(DisconnectReason.Timeout);
                            else Disconnect(DisconnectReason.Timeout);
                            return;
                        }
                    }

                    // Roll the unreliable packet-loss window (diagnostics overlay).
                    UpdatePacketLossWindow(now);

                    // Early exit if disconnected or socket closed during datagram processing
                    if (_socket == null || !IsConnected || _remoteEndPoint == null)
                    {
                        return;
                    }

                    // 2. Retransmit unacknowledged reliable packets
                    bool connectionLost = false;
                    var node = _unacknowledged.First;
                    while (node != null)
                    {
                        var next = node.Next;
                        var item = node.Value;
                        // Exponential backoff: base = max(100, RTT), doubled per retry, capped at 2000ms.
                        // BUG-N16: the fixed 100 ms base starved the first retry on WAN links whose
                        // RTT alone exceeds 100 ms, so a single lost packet took 100 ms + 200 ms + ...
                        // before the first retransmission even had a chance to land.
                        int baseBackoffMs = Math.Max(100, _rttMs);
                        int backoffMs = Math.Min(baseBackoffMs * (1 << Math.Min(item.Retries, 4)), 2000);
                        if (now - item.LastSentTimeMs > backoffMs)
                        {
                            if (item.Retries >= 10)
                            {
                                // Connection lost - mark for disconnect after loop
                                connectionLost = true;
                                break;
                            }

                            item.Retries++;
                            item.LastSentTimeMs = now;
                            node.Value = item;

                            if (_remoteEndPoint != null && _socket != null)
                            {
                                try
                                {
                                    _socket.SendTo(item.Envelope, 0, item.EnvelopeLength, SocketFlags.None, _remoteEndPoint);
                                }
                                catch (SocketException ex) { CoopLog.Warn($"Socket error: {ex.Message}"); }
                                catch (ObjectDisposedException ex) { CoopLog.Warn($"Socket disposed: {ex.Message}"); }
                            }
                        }
                        node = next;
                    }

                    if (connectionLost)
                    {
                        // BUG-N13: keep the host listening for a reconnect.
                        if (IsHost) DropPeerWhileHosting(DisconnectReason.Timeout);
                        else Disconnect(DisconnectReason.Timeout);
                        return;
                    }

                    while (_reliableQueue.Count > 0 && _unacknowledged.Count < MaxUnacknowledgedPackets)
                    {
                        var item = _reliableQueue.Peek();
                        if (!SendImmediate(item.Peer, item.Data, 0, item.Data.Length, item.Method, item.Channel))
                        {
                            // Send failed; keep the item at the head of the FIFO queue so ReliableOrdered packets remain in order.
                            break;
                        }
                        _reliableQueue.Dequeue();
                    }

                    // 3. Heartbeat ping
                    if (IsConnected && _remoteEndPoint != null && _socket != null)
                    {
                        if (now - _lastPingSentMs > 1000)
                        {
                            _lastPingSentMs = now;
                            Span<byte> timestampPayload = stackalloc byte[8];
                            BinaryPrimitives.WriteInt64LittleEndian(timestampPayload, now);
                            SendEnvelope(UdpFrameType.Ping, 0, 0, DeliveryMethod.Unreliable, timestampPayload);
                        }
                    }
                }
            }
        }

        #endregion
    }
}
