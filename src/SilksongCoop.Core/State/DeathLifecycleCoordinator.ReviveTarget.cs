using System;
using System.Collections.Generic;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;

namespace SilksongCoop.Core.State
{
    public partial class DeathLifecycleCoordinator
    {
        #region Revive target

        /// <summary>
        /// Peer selected for the revive that is currently in progress, or null for a
        /// legacy single-partner session that never registered a peer.
        /// </summary>
        public NetworkPeerId? ReviveTargetPeer
        {
            get { lock (_lock) { return _reviveTargetPeer; } }
        }

        /// <summary>
        /// Position selected for the revive that is currently in progress.
        /// </summary>
        public (float X, float Y) ReviveTargetPosition
        {
            get { lock (_lock) { return _reviveTargetPosition; } }
        }

        /// <summary>
        /// Picks the nearest living peer (or the stored legacy partner position when no
        /// peers are registered). Returns false only when no living target exists.
        /// </summary>
        public bool TryGetReviveTarget(out NetworkPeerId? peer, out float x, out float y)
        {
            lock (_lock)
            {
                return TrySelectReviveTargetLocked(out peer, out x, out y);
            }
        }

        private bool TrySelectReviveTargetLocked(out NetworkPeerId? peer, out float x, out float y)
        {
            peer = null;
            x = 0f;
            y = 0f;

            if (_partners.Count == 0)
            {
                if (!_isPartnerAlive) return false;
                x = _lastPartnerPosition.X;
                y = _lastPartnerPosition.Y;
                return true;
            }

            NetworkPeerId? bestSameScenePeer = null;
            PartnerState? bestSameSceneState = null;
            float bestSameSceneDistanceSq = float.MaxValue;
            NetworkPeerId? bestAnyPeer = null;
            PartnerState? bestAnyState = null;
            float bestAnyDistanceSq = float.MaxValue;

            foreach (var pair in _partners)
            {
                var partner = pair.Value;
                if (!partner.Alive) continue;

                float dx = partner.X - _localDeathPosition.X;
                float dy = partner.Y - _localDeathPosition.Y;
                float distanceSq = dx * dx + dy * dy;

                if (distanceSq < bestAnyDistanceSq)
                {
                    bestAnyDistanceSq = distanceSq;
                    bestAnyPeer = pair.Key;
                    bestAnyState = partner;
                }

                if (_sameScenePeers.Contains(pair.Key) && distanceSq < bestSameSceneDistanceSq)
                {
                    bestSameSceneDistanceSq = distanceSq;
                    bestSameScenePeer = pair.Key;
                    bestSameSceneState = partner;
                }
            }

            // A same-scene target is reachable without a scene transition; only fall back
            // to a living peer elsewhere when no same-scene peer is available (the plugin
            // will then use the bench fallback).
            var bestPeer = bestSameScenePeer ?? bestAnyPeer;
            var bestState = bestSameSceneState ?? bestAnyState;
            if (bestState == null) return false;

            peer = bestPeer;
            x = bestState.X;
            y = bestState.Y;
            return true;
        }

        #endregion
    }
}
