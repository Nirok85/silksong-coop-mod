using System;
using System.Collections.Generic;
using SilksongCoop.Core.State;
using UnityEngine;

namespace SilksongCoop.Mod.UI
{
    /// <summary>
    /// Lightweight network diagnostics tracker computing rolling averages for bandwidth,
    /// packet rates, and session duration. Updated from the main Update loop each frame.
    /// Maintains 60-second rolling history for graph visualization.
    /// </summary>
    public class NetworkDiagnostics : SilksongCoop.Mod.Services.INetworkDiagnostics
    {
        #region Fields

        private const float WindowSeconds = 2.0f; // Rolling window for rate calculations
        private const float HistoryDuration = 60.0f; // 60-second history for graphs
        private const int HistorySampleInterval = 1; // Sample every 1 second

        private float _elapsed;
        private long _bytesOutAccumulator;
        private long _bytesInAccumulator;
        private int _packetsOutAccumulator;
        private int _packetsInAccumulator;

        private float _bytesOutPerSecond;
        private float _bytesInPerSecond;
        private float _packetsOutPerSecond;
        private float _packetsInPerSecond;

        // Session timer
        private bool _sessionActive;
        private float _sessionStartTime;
        private float _sessionDuration;

        // Packet loss tracking (based on sequence number gaps)
        private uint _lastExpectedInSeq = uint.MaxValue;
        private long _packetsExpected;
        private long _packetsReceived;

        // Externally supplied loss estimate (transport-level unreliable sequence gaps).
        private float _externalLossPercent;

        // Historical data for graphs (rolling 60s window)
        private readonly Queue<(float timestamp, float value)> _pingHistory = new Queue<(float, float)>();
        private readonly Queue<(float timestamp, float value)> _packetLossHistory = new Queue<(float, float)>();
        private readonly Queue<(float timestamp, float value)> _bandwidthHistory = new Queue<(float, float)>();
        private float _lastHistorySampleTime;
        private float _currentPing;
        private long _rejectedPackets;
        private long _decodeErrors;
        private long _handlerErrors;
        private string? _lastCompletedSnapshot;

        internal CoopSessionState? SessionState { private get; set; }

        #endregion

        #region Properties

        public long BytesOutPerSecond => (long)_bytesOutPerSecond;
        public long BytesInPerSecond => (long)_bytesInPerSecond;
        public long PacketsOutPerSecond => (long)_packetsOutPerSecond;
        public long PacketsInPerSecond => (long)_packetsInPerSecond;
        public float SessionDuration => _sessionActive ? (Time.unscaledTime - _sessionStartTime) : _sessionDuration;
        public float CurrentPing => _currentPing;
        public long RejectedPackets => _rejectedPackets;

        /// <summary>
        /// Estimated packet loss percentage (0–100). Returns the sequence-gap estimate when
        /// available, otherwise the value reported by the active transport (which measures
        /// gaps in the unreliable stream — the sequence-gap path is only fed when callers
        /// pass explicit sequence numbers).
        /// </summary>
        public float PacketLossPercent
        {
            get
            {
                if (_packetsExpected >= 10)
                {
                    long lost = Math.Max(0, _packetsExpected - _packetsReceived);
                    return (float)lost / _packetsExpected * 100f;
                }

                return _externalLossPercent;
            }
        }

        #endregion

        #region Public Methods

        /// <summary>
        /// Record ping (RTT) value in milliseconds.
        /// </summary>
        public void RecordPing(float pingMs)
        {
            _currentPing = pingMs;
        }

        /// <summary>
        /// Record the active transport's packet-loss estimate (0–100). Used for the F11
        /// overlay until/unless explicit sequence numbers are supplied to
        /// <see cref="RecordReceived"/>.
        /// </summary>
        public void RecordLossPercent(float percent)
        {
            _externalLossPercent = Math.Clamp(percent, 0f, 100f);
        }

        /// <summary>
        /// Record outgoing bytes. Call whenever a packet is sent.
        /// </summary>
        public void RecordSent(int byteCount)
        {
            SessionState?.RecordSent(byteCount);
            _bytesOutAccumulator += byteCount;
            _packetsOutAccumulator++;
        }

        /// <summary>
        /// Record a packet that was dropped before it reached gameplay code (malformed
        /// header, failed field validation, wrong peer). Surfaced in the F11 overlay,
        /// the status tab and the diagnostics bundle.
        /// </summary>
        public void RecordRejected()
        {
            _rejectedPackets++;
        }

        public void RecordDecodeError()
        {
            _decodeErrors++;
            RecordRejected();
        }

        public void RecordHandlerError() => _handlerErrors++;

        /// <summary>
        /// Record incoming bytes. Call whenever a packet is received.
        /// Optionally pass the expected sequence number for loss tracking.
        /// </summary>
        public void RecordReceived(int byteCount, uint? sequenceNumber = null)
        {
            _bytesInAccumulator += byteCount;
            _packetsInAccumulator++;

            if (sequenceNumber.HasValue)
            {
                uint seq = sequenceNumber.Value;
                if (_lastExpectedInSeq != uint.MaxValue)
                {
                    // Count how many packets we expected to receive since last seen
                    uint expected = seq > _lastExpectedInSeq
                        ? seq - _lastExpectedInSeq
                        : 1; // Wrap-around or out-of-order; count as 1
                    _packetsExpected += expected;
                    _packetsReceived++;
                }
                _lastExpectedInSeq = seq;
            }
        }

        /// <summary>
        /// Mark session start (for session timer).
        /// </summary>
        public void OnSessionStarted()
        {
            _sessionActive = true;
            _sessionStartTime = Time.unscaledTime;
            _lastExpectedInSeq = uint.MaxValue;
            _packetsExpected = 0;
            _packetsReceived = 0;
            Reset();
            ClearHistory();
        }

        /// <summary>
        /// Mark session end.
        /// </summary>
        public void OnSessionEnded()
        {
            if (_sessionActive)
            {
                _sessionDuration = Time.unscaledTime - _sessionStartTime;
                _lastCompletedSnapshot = FormatSnapshot("last_completed");
            }
            _sessionActive = false;
            Reset();
        }

        /// <summary>
        /// Exports a compact diagnostic snapshot as text for bug reports.
        /// </summary>
        public string ExportSnapshot() => _sessionActive
            ? FormatSnapshot("active")
            : _lastCompletedSnapshot ?? FormatSnapshot("idle");

        private string FormatSnapshot(string scope)
        {
            return $"scope={scope} ping={CurrentPing:F1}ms loss={PacketLossPercent:F1}% " +
                   $"bps_out={BytesOutPerSecond} bps_in={BytesInPerSecond} " +
                   $"pps_out={PacketsOutPerSecond} pps_in={PacketsInPerSecond} " +
                   $"session={SessionDuration:F1}s rejected={_rejectedPackets} " +
                   $"decode_errors={_decodeErrors} handler_errors={_handlerErrors}";
        }

        /// <summary>
        /// Get ping history for graph rendering (oldest to newest).
        /// </summary>
        public IEnumerable<float> GetPingHistory()
        {
            foreach (var (_, value) in _pingHistory)
                yield return value;
        }

        /// <summary>
        /// Get packet loss history for graph rendering (oldest to newest).
        /// </summary>
        public IEnumerable<float> GetPacketLossHistory()
        {
            foreach (var (_, value) in _packetLossHistory)
                yield return value;
        }

        /// <summary>
        /// Get bandwidth history for graph rendering (oldest to newest).
        /// </summary>
        public IEnumerable<float> GetBandwidthHistory()
        {
            foreach (var (_, value) in _bandwidthHistory)
                yield return value;
        }

        /// <summary>
        /// Copies ping samples (oldest to newest) into <paramref name="destination"/>.
        /// Returns the number of samples written; performs no managed allocation.
        /// </summary>
        public int CopyPingHistory(float[] destination)
        {
            if (destination == null) throw new ArgumentNullException(nameof(destination));
            return CopyHistory(_pingHistory, destination);
        }

        /// <summary>
        /// Copies packet-loss samples (oldest to newest) into <paramref name="destination"/>.
        /// Returns the number of samples written; performs no managed allocation.
        /// </summary>
        public int CopyPacketLossHistory(float[] destination)
        {
            if (destination == null) throw new ArgumentNullException(nameof(destination));
            return CopyHistory(_packetLossHistory, destination);
        }

        /// <summary>
        /// Copies bandwidth samples (oldest to newest) into <paramref name="destination"/>.
        /// Values are bytes per second; returns the number written and allocates nothing.
        /// </summary>
        public int CopyBandwidthHistory(float[] destination)
        {
            if (destination == null) throw new ArgumentNullException(nameof(destination));
            return CopyHistory(_bandwidthHistory, destination);
        }

        #endregion

        #region Private Methods

        private static int CopyHistory(Queue<(float timestamp, float value)> source, float[] destination)
        {
            int count = 0;
            foreach (var (_, value) in source)
            {
                if (count >= destination.Length) break;
                destination[count++] = value;
            }
            return count;
        }

        /// <summary>
        /// Update rolling averages. Call once per frame from Update().
        /// </summary>
        public void Update(float deltaTime)
        {
            _elapsed += deltaTime;

            if (_elapsed >= WindowSeconds)
            {
                float inv = 1f / _elapsed;
                _bytesOutPerSecond = _bytesOutAccumulator * inv;
                _bytesInPerSecond = _bytesInAccumulator * inv;
                _packetsOutPerSecond = _packetsOutAccumulator * inv;
                _packetsInPerSecond = _packetsInAccumulator * inv;

                _bytesOutAccumulator = 0;
                _bytesInAccumulator = 0;
                _packetsOutAccumulator = 0;
                _packetsInAccumulator = 0;
                _elapsed = 0f;
            }

            // Sample historical data every second. Unscaled time keeps the graph and
            // session timer running while the game is paused.
            float currentTime = Time.unscaledTime;
            if (currentTime - _lastHistorySampleTime >= HistorySampleInterval)
            {
                SampleHistory(currentTime);
                _lastHistorySampleTime = currentTime;
            }
        }

        /// <summary>
        /// Sample current metrics for historical graphs.
        /// </summary>
        private void SampleHistory(float timestamp)
        {
            // Record current metrics
            _pingHistory.Enqueue((timestamp, _currentPing));
            _packetLossHistory.Enqueue((timestamp, PacketLossPercent));
            _bandwidthHistory.Enqueue((timestamp, _bytesOutPerSecond + _bytesInPerSecond));

            // Remove old samples (older than 60 seconds)
            float cutoffTime = timestamp - HistoryDuration;
            while (_pingHistory.Count > 0 && _pingHistory.Peek().timestamp < cutoffTime)
                _pingHistory.Dequeue();
            while (_packetLossHistory.Count > 0 && _packetLossHistory.Peek().timestamp < cutoffTime)
                _packetLossHistory.Dequeue();
            while (_bandwidthHistory.Count > 0 && _bandwidthHistory.Peek().timestamp < cutoffTime)
                _bandwidthHistory.Dequeue();
        }

        /// <summary>
        /// Clear all historical data.
        /// </summary>
        private void ClearHistory()
        {
            _pingHistory.Clear();
            _packetLossHistory.Clear();
            _bandwidthHistory.Clear();
            _lastHistorySampleTime = 0f;
            _currentPing = 0f;
        }

        private void Reset()
        {
            _elapsed = 0f;
            _bytesOutAccumulator = 0;
            _bytesInAccumulator = 0;
            _packetsOutAccumulator = 0;
            _packetsInAccumulator = 0;
            _bytesOutPerSecond = 0f;
            _bytesInPerSecond = 0f;
            _packetsOutPerSecond = 0f;
            _packetsInPerSecond = 0f;
            _externalLossPercent = 0f;
            _rejectedPackets = 0;
            _decodeErrors = 0;
            _handlerErrors = 0;
        }

        #endregion
    }
}
