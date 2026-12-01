using System;
using SilksongCoop.Core.Networking;
using UnityEngine;

namespace SilksongCoop.Mod
{
    public partial class SilksongCoopPlugin
    {
        #region Spectator and Death Handling Facades

        public void EnterSpectatorMode() => ReviveCoordinator?.EnterSpectatorMode();
        internal bool TryEnterSpectatorMode() => ReviveCoordinator?.TryEnterSpectatorMode() ?? false;
        public void ExitSpectatorMode() => ReviveCoordinator?.ExitSpectatorMode();
        internal void RestoreSpectatorComponents() => ReviveCoordinator?.RestoreSpectatorComponents();

        public void ReviveAtPartner(float x, float y)
        {
            // GroundProber == null || !GroundProber.TryFindSafeGround -> FallbackFromPartnerRevive
            // Invariant ordering:
            // hero.cState.dead = false;
            // hero.RegainControl(allowInput: true);
            // ReviveInvulnerabilityRoutine(hero, duration);
            ReviveCoordinator?.ReviveAtPartner(x, y);
        }
        public bool TryReviveAtPartner(float x, float y, NetworkPeerId? targetPeer) =>
            ReviveCoordinator?.TryReviveAtPartner(x, y, targetPeer) ?? false;

        internal bool IsTeamWipeInProgress => ReviveCoordinator?.IsTeamWipeInProgress ?? false;
        internal void BeginPlayerDeadHook() => ReviveCoordinator?.BeginPlayerDeadHook();
        internal void EndPlayerDeadHook() => ReviveCoordinator?.EndPlayerDeadHook();
        public void TriggerTeamWipe() => ReviveCoordinator?.TriggerTeamWipe();

        #endregion
    }
}
