using System;
using System.Collections.Generic;

namespace SilksongCoop.Core.Progression
{
    /// <summary>Tracks identified fragments and reconciles them with saved totals.</summary>
    public sealed class FragmentAcquisitions
    {
        private readonly HashSet<ulong> _keys = new();
        private readonly int _unitsPerUpgrade;
        private readonly int _startingMaximum;
        private readonly int _maxReasonable;
        private IReadOnlyCollection<ulong>? _keysSnapshot;

        public FragmentAcquisitions(int unitsPerUpgrade, int startingMaximum, int maxReasonable)
        {
            if (unitsPerUpgrade < 1 || unitsPerUpgrade > 64)
                throw new ArgumentOutOfRangeException(nameof(unitsPerUpgrade));
            if (startingMaximum < 0) throw new ArgumentOutOfRangeException(nameof(startingMaximum));
            if (maxReasonable <= 0 || maxReasonable < startingMaximum ||
                ((long)maxReasonable - startingMaximum) * unitsPerUpgrade > int.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(maxReasonable));

            _unitsPerUpgrade = unitsPerUpgrade;
            _startingMaximum = startingMaximum;
            _maxReasonable = maxReasonable;
        }

        public IReadOnlyCollection<ulong> Keys
        {
            get
            {
                if (_keysSnapshot != null) return _keysSnapshot;
                var keys = new ulong[_keys.Count];
                _keys.CopyTo(keys);
                return _keysSnapshot = Array.AsReadOnly(keys);
            }
        }
        public bool Contains(ulong key) => _keys.Contains(key);
        public bool HasCapacity => _keys.Count < (_maxReasonable - _startingMaximum) * _unitsPerUpgrade;
        public void Clear()
        {
            _keys.Clear();
            _keysSnapshot = null;
        }

        public bool Record(ulong key)
        {
            if (key == 0 || !HasCapacity || !_keys.Add(key)) return false;
            _keysSnapshot = null;
            return true;
        }

        public int TotalUnits(int earnedMaximum, int partial) =>
            System.Math.Max(0, (earnedMaximum - _startingMaximum) * _unitsPerUpgrade + partial);

        public bool TryMergeTotal(ref int earnedMaximum, int currentPartial, int remoteUnits,
            int currentMaximum, int sharedMaximum, out FragmentProgressUpdate progress)
        {
            progress = default;
            int unitLimit = (_maxReasonable - _startingMaximum) * _unitsPerUpgrade;
            if (remoteUnits < 0 || remoteUnits > unitLimit) return false;
            return FragmentProgress.TryMergeBaseline(ref earnedMaximum, currentPartial,
                _startingMaximum + remoteUnits / _unitsPerUpgrade, remoteUnits % _unitsPerUpgrade,
                _unitsPerUpgrade, currentMaximum, sharedMaximum, _maxReasonable, out progress);
        }

        // An incoming key may identify a unit already included in a saved total.
        // The union of known keys establishes its own lower bound on progress.
        public bool TryMergeNewKey(ref int earnedMaximum, int currentPartial, int currentMaximum,
            int sharedMaximum, out FragmentProgressUpdate progress) =>
            TryMergeTotal(ref earnedMaximum, currentPartial, _keys.Count + 1,
                currentMaximum, sharedMaximum, out progress);
    }
}
