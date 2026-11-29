using System;
using System.Collections.Concurrent;
using System.Diagnostics;

namespace SilksongCoop.Core.Networking
{
    /// <summary>
    /// Token bucket rate limiter to prevent packet flooding and DoS attacks.
    /// Each peer gets a separate bucket that refills at a fixed rate.
    /// </summary>
    public class RateLimiter
    {
        // Monotonic clock: a system-clock adjustment must not freeze or over-fill buckets.
        private static readonly Stopwatch Clock = Stopwatch.StartNew();

        private readonly ConcurrentDictionary<NetworkPeerId, TokenBucket> _buckets = new();
        private readonly int _maxTokens;
        private readonly int _refillRate;

        // GetOrAdd stores the factory only when it has to insert, but the lambda argument
        // itself is still a delegate allocation on every call. Keep one cached delegate
        // for the lifetime of the limiter so the steady-state path allocates nothing.
        private readonly Func<NetworkPeerId, TokenBucket> _createBucket;

        /// <summary>
        /// Creates a rate limiter with specified capacity and refill rate.
        /// </summary>
        /// <param name="maxTokens">Maximum tokens per peer. Zero blocks every request.</param>
        /// <param name="refillRatePerSecond">Tokens added per second</param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxTokens"/> is negative.</exception>
        public RateLimiter(int maxTokens = 1000, int refillRatePerSecond = 100)
            : this(maxTokens, refillRatePerSecond, static () => Clock.ElapsedTicks) { }

        internal RateLimiter(int maxTokens, int refillRatePerSecond, Func<long> getTimestamp)
        {
            if (maxTokens < 0)
                throw new ArgumentOutOfRangeException(nameof(maxTokens));

            _maxTokens = maxTokens;
            _refillRate = Math.Max(0, refillRatePerSecond);
            _createBucket = _ => new TokenBucket(_maxTokens, _refillRate, getTimestamp);
        }

        /// <summary>
        /// Checks if a peer is allowed to send a packet.
        /// Consumes one token if allowed.
        /// </summary>
        public bool TryConsume(NetworkPeerId peerId)
        {
            var bucket = _buckets.GetOrAdd(peerId, _createBucket);
            return bucket.TryConsume();
        }

        /// <summary>
        /// Removes a peer's bucket (call on disconnect to free memory).
        /// </summary>
        public void RemovePeer(NetworkPeerId peerId)
        {
            _buckets.TryRemove(peerId, out _);
        }

        /// <summary>
        /// Number of live buckets. Used by callers that key buckets by an untrusted
        /// identifier (for example a source endpoint) and must keep the table bounded.
        /// </summary>
        public int BucketCount => _buckets.Count;

        /// <summary>
        /// Drops every bucket and resets the associated rate accounting.
        /// </summary>
        public void Clear()
        {
            _buckets.Clear();
        }

        /// <summary>
        /// Token bucket implementation with time-based refill.
        /// </summary>
        private class TokenBucket
        {
            private readonly int _maxTokens;
            private readonly int _refillRatePerSecond;
            private double _tokens;
            private long _lastRefillTimestamp;
            private readonly Func<long> _getTimestamp;
            private readonly object _lock = new();

            public TokenBucket(int maxTokens, int refillRatePerSecond, Func<long> getTimestamp)
            {
                _maxTokens = maxTokens;
                _refillRatePerSecond = refillRatePerSecond;
                _tokens = maxTokens;
                _getTimestamp = getTimestamp;
                _lastRefillTimestamp = _getTimestamp();
            }

            public bool TryConsume()
            {
                lock (_lock)
                {
                    Refill();

                    if (_tokens >= 1)
                    {
                        _tokens--;
                        return true;
                    }

                    return false;
                }
            }

            private void Refill()
            {
                long currentTimestamp = _getTimestamp();
                long elapsedTicks = currentTimestamp - _lastRefillTimestamp;
                if (elapsedTicks <= 0)
                    return;

                double earned = elapsedTicks * (double)_refillRatePerSecond / Stopwatch.Frequency;
                _tokens = Math.Min(_maxTokens, _tokens + earned);
                _lastRefillTimestamp = currentTimestamp;
            }
        }
    }
}
