using System;
using System.Collections;
using System.Threading;
using BepInEx.Configuration;
using SilksongCoop.Core.Localization;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Revive;
using SilksongCoop.Core.State;
using SilksongCoop.Mod.Clones;
using SilksongCoop.Mod.Services;
using SilksongCoop.Mod.State;
using SilksongCoop.Mod.UI;
using UnityEngine;

namespace SilksongCoop.Mod.Coordinators
{
    /// <summary>
    /// Coordinates death lifecycle, spectator mode, partner revive, and team wipe flows.
    /// Implements IReviveGameplayActions to decouple revive logic from the main plugin.
    /// </summary>
    public sealed class ReviveLifecycleCoordinator : IReviveGameplayActions, ISyncOrchestrator, IDisposable
    {
        private readonly ISessionService _sessionService;
        private readonly DeathLifecycleCoordinator _deathCoordinator;
        private readonly IGroundProber _groundProber;
        private readonly Func<RemoteHornetSpawner?> _cloneSpawnerProvider;
        private readonly Func<CoopMenuUI?> _menuUIProvider;
        private readonly MonoBehaviour _coroutineRunner;
        private readonly ConfigEntry<float>? _reviveCooldownConfig;
        private readonly ConfigEntry<float>? _reviveHealthPercentConfig;
        private readonly ConfigEntry<float>? _reviveInvulnerabilityConfig;

        private readonly SpectatorState _spectator = new SpectatorState();
        private HeroController? _invulnerableHero;
        private Coroutine? _invulnerabilityRoutine;
        private int _recoveryGeneration;
        private bool _benchRoutineAttached;
        private bool _offlineBenchPending;
        private int _teamWipeInProgress;
        private bool _insidePlayerDeadHook;
        private bool _spectatorCameraFollow = true;
        private const float BenchControlReturnTimeoutSeconds = 20f;

        public SpectatorState Spectator => _spectator;
        public bool IsTeamWipeInProgress => Volatile.Read(ref _teamWipeInProgress) != 0;
        internal bool HasBenchRespawnRoutine => _benchRoutineAttached;

        public bool SpectatorCameraFollow
        {
            get => _spectatorCameraFollow;
            set => _spectatorCameraFollow = value;
        }

        public ReviveLifecycleCoordinator(
            ISessionService sessionService,
            DeathLifecycleCoordinator deathCoordinator,
            IGroundProber groundProber,
            Func<RemoteHornetSpawner?> cloneSpawnerProvider,
            Func<CoopMenuUI?> menuUIProvider,
            MonoBehaviour coroutineRunner,
            ConfigEntry<float>? reviveCooldownConfig = null,
            ConfigEntry<float>? reviveHealthPercentConfig = null,
            ConfigEntry<float>? reviveInvulnerabilityConfig = null)
        {
            _sessionService = sessionService ?? throw new ArgumentNullException(nameof(sessionService));
            _deathCoordinator = deathCoordinator ?? throw new ArgumentNullException(nameof(deathCoordinator));
            _groundProber = groundProber ?? throw new ArgumentNullException(nameof(groundProber));
            _cloneSpawnerProvider = cloneSpawnerProvider ?? throw new ArgumentNullException(nameof(cloneSpawnerProvider));
            _menuUIProvider = menuUIProvider ?? throw new ArgumentNullException(nameof(menuUIProvider));
            _coroutineRunner = coroutineRunner ?? throw new ArgumentNullException(nameof(coroutineRunner));
            _reviveCooldownConfig = reviveCooldownConfig;
            _reviveHealthPercentConfig = reviveHealthPercentConfig;
            _reviveInvulnerabilityConfig = reviveInvulnerabilityConfig;
        }

        public void Initialize() { }

        public void OnSessionStarted(bool isHost)
        {
            OnSessionEnded();
            _spectatorCameraFollow = true;
        }

        public void OnSessionEnded() => ResetRecovery(respawnSpectator: false);

        internal void EndSessionRecovery(bool respawnSpectator)
        {
            if (_sessionService.SessionState.IsConnected) return;
            ResetRecovery(respawnSpectator);
        }

        private void ResetRecovery(bool respawnSpectator)
        {
            bool wasSpectating = _spectator.IsActive ||
                _deathCoordinator.CurrentState == DeathState.Spectating ||
                _deathCoordinator.CurrentState == DeathState.RespawningAtPartner;
            bool recovering = wasSpectating || _offlineBenchPending || IsTeamWipeInProgress ||
                _deathCoordinator.CurrentState == DeathState.TeamWipe;

            // Invalidate all pending game coroutines before restoring the hero or resetting
            // the core state. A subsequent connection may reuse the same peer/transport.
            _recoveryGeneration++;
            ResetTeamWipeLatch();
            _benchRoutineAttached = false;
            _offlineBenchPending = false;
            _insidePlayerDeadHook = false;
            _deathCoordinator.SynchronizeEpochForNewSession();

            CancelInvulnerability();
            if (!recovering) return;
            RestoreSpectatorComponents();
            _spectator.IsActive = false;
            var gm = GameManager.instance;
            gm?.cameraCtrl?.camTarget?.EndFreeMode();
            if (gm != null && gm.IsInSceneTransition) return; // The game owns a load already in flight.
            if (respawnSpectator && wasSpectating && gm != null)
            {
                HeroController.instance?.AffectedByGravity(true);
                _offlineBenchPending = true;
                gm.StartCoroutine(RunBenchRespawn(gm, gm.PlayerDead(1.5f), _recoveryGeneration, syncSession: false));
                return;
            }

            var hero = HeroController.instance;
            if (hero == null || hero.gameObject == null) return;
            hero.cState.dead = false;
            hero.cState.hazardDeath = false;
            hero.cState.recoiling = false;
            hero.hero_state = GlobalEnums.ActorStates.idle;
            hero.heroBox?.HeroBoxNormal();
            hero.StartAnimationControlToIdle();
            var data = PlayerData.instance;
            if (data != null && data.health <= 0) hero.MaxHealthKeepBlue();
            hero.AffectedByGravity(true);
            hero.RegainControl(allowInput: true);
            gm?.cameraCtrl?.PositionToHero(forceDirect: false);
        }

        public void Dispose()
        {
            OnSessionEnded();
        }

        public void Update()
        {
            try
            {
                var session = _sessionService.SessionState;
                var remotePeers = session?.RemotePeerIds;

                // If spectating, tether the camera only to a living same-scene partner with
                // a confirmed fresh transform, avoiding camera jumps to stale coordinates or other rooms.
                if (_deathCoordinator != null &&
                    _deathCoordinator.CurrentState == DeathState.Spectating &&
                    _spectatorCameraFollow &&
                    remotePeers != null && remotePeers.Count > 0 &&
                    _deathCoordinator.TryGetSpectatorCameraTarget(out var targetPeer, out float targetX, out float targetY))
                {
                    var cloneSpawner = _cloneSpawnerProvider();
                    if (cloneSpawner != null &&
                        (!cloneSpawner.IsRemoteInSameScene(targetPeer) ||
                         !cloneSpawner.TryGetRemotePosition(targetPeer, out targetX, out targetY) ||
                         !float.IsFinite(targetX) || !float.IsFinite(targetY)))
                    {
                        return;
                    }

                    var camTarget = GameManager.instance?.cameraCtrl?.camTarget;
                    if (camTarget != null)
                    {
                        var curPos = camTarget.transform.position;
                        camTarget.transform.position = new Vector3(targetX, targetY, curPos.z);
                    }
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[ReviveCoordinator] Error updating spectator follow: {ex.Message}");
            }
        }

        private void ResetTeamWipeLatch()
        {
            Interlocked.Exchange(ref _teamWipeInProgress, 0);
        }

        internal void ArmTeamWipeLatch()
        {
            Interlocked.CompareExchange(ref _teamWipeInProgress, 1, 0);
        }

        internal void ReleaseUnattachedBenchLatch()
        {
            if (!_benchRoutineAttached)
            {
                ResetTeamWipeLatch();
            }
        }

        public void BeginPlayerDeadHook()
        {
            _insidePlayerDeadHook = true;
            float seconds = _reviveCooldownConfig?.Value ?? _deathCoordinator.ReviveCooldownDuration;
            _deathCoordinator.ReviveCooldownDuration = float.IsFinite(seconds) ? seconds : 20f;
        }
        public void EndPlayerDeadHook() => _insidePlayerDeadHook = false;

        public void EnterSpectatorMode() => TryEnterSpectatorMode();

        public bool TryEnterSpectatorMode()
        {
            try
            {
                var hero = HeroController.instance;
                if (hero == null || hero.gameObject == null) return false;

                hero.AffectedByGravity(false);
                hero.RelinquishControl();

                if (!_spectator.IsActive)
                {
                    _spectator.DisabledColliders.Clear();
                    _spectator.DisabledRenderers.Clear();
                }

                // HIGH-01: Disable colliders so invisible dead body doesn't block path or take hits
                foreach (var col in hero.gameObject.GetComponentsInChildren<Collider2D>())
                {
                    if (col != null && col.enabled)
                    {
                        col.enabled = false;
                        _spectator.DisabledColliders.Add(col);
                    }
                }

                foreach (var ren in hero.gameObject.GetComponentsInChildren<Renderer>())
                {
                    if (ren != null && ren.enabled)
                    {
                        ren.enabled = false;
                        _spectator.DisabledRenderers.Add(ren);
                    }
                }

                _spectator.IsActive = true;

                // Tether CameraTarget to free mode so it can smoothly follow remote partner
                var camTarget = GameManager.instance?.cameraCtrl?.camTarget;
                camTarget?.StartFreeMode(false);

                _sessionService.SessionState?.SetSpectating();
                return true;
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogError($"[ReviveCoordinator] Failed entering spectator mode: {ex.Message}\n{ex.StackTrace}");
                ExitSpectatorMode();
                return false;
            }
        }

        public void ExitSpectatorMode()
        {
            try
            {
                var hero = HeroController.instance;
                RestoreSpectatorComponents();
                _spectator.IsActive = false;
                if (hero != null && hero.gameObject != null)
                {
                    hero.AffectedByGravity(true);
                    hero.RegainControl(allowInput: true);
                }

                var camTarget = GameManager.instance?.cameraCtrl?.camTarget;
                camTarget?.EndFreeMode();
                GameManager.instance?.cameraCtrl?.PositionToHero(forceDirect: false);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[ReviveCoordinator] Failed exiting spectator mode: {ex.Message}");
            }
        }

        public void RestoreSpectatorComponents()
        {
            for (int i = 0; i < _spectator.DisabledColliders.Count; i++)
            {
                var col = _spectator.DisabledColliders[i];
                if (col != null) col.enabled = true;
            }
            _spectator.DisabledColliders.Clear();

            for (int i = 0; i < _spectator.DisabledRenderers.Count; i++)
            {
                var ren = _spectator.DisabledRenderers[i];
                if (ren != null) ren.enabled = true;
            }
            _spectator.DisabledRenderers.Clear();
        }

        public void ReviveAtPartner(float x, float y)
        {
            TryReviveAtPartner(x, y, targetPeer: null);
        }

        public bool TryReviveAtPartner(float x, float y, NetworkPeerId? targetPeer)
        {
            try
            {
                var hero = HeroController.instance;
                if (hero == null || hero.gameObject == null)
                {
                    return FallbackFromPartnerRevive(null, "HeroController or gameObject is null");
                }

                var session = _sessionService.SessionState;
                NetworkPeerId? scenePeer = targetPeer;
                if (!scenePeer.HasValue && session?.RemotePeerId != null)
                {
                    scenePeer = session.RemotePeerId.Value;
                }

                if (targetPeer.HasValue && !IsReviveTargetAvailable(targetPeer.Value))
                {
                    return FallbackFromPartnerRevive(
                        "Partner is unavailable — reviving at the last bench.",
                        $"selected peer {targetPeer.Value} is no longer alive/connected");
                }

                var cloneSpawner = _cloneSpawnerProvider();
                if (cloneSpawner != null && scenePeer.HasValue &&
                    !cloneSpawner.IsRemoteInSameScene(scenePeer.Value))
                {
                    return FallbackFromPartnerRevive(
                        "Partner is in another room — reviving at the last bench.",
                        $"partner {scenePeer.Value} is in a different scene");
                }

                if (_groundProber == null || !_groundProber.TryFindSafeGround(x, y, out float safeX, out float safeY))
                {
                    return FallbackFromPartnerRevive(
                        "No safe ground near partner — reviving at the last bench.",
                        $"Safe ground prober failed near ({x:F1}, {y:F1})");
                }

                Vector2 spawnPos = new Vector2(safeX, safeY);

                hero.transform.position = new Vector3(spawnPos.x, spawnPos.y, 0f);
                var rb = hero.GetComponent<Rigidbody2D>();
                if (rb != null)
                {
                    rb.linearVelocity = Vector2.zero;
                }

                var camTarget = GameManager.instance?.cameraCtrl?.camTarget;
                camTarget?.EndFreeMode();

                var pd = PlayerData.instance;
                if (pd != null)
                {
                    hero.MaxHealthKeepBlue();
                    float reviveHealthPercent = Math.Clamp(_reviveHealthPercentConfig?.Value ?? 0.5f, 0.1f, 1f);
                    int reviveHp = Math.Max(1, Math.Min(pd.maxHealth, (int)Math.Round(pd.maxHealth * reviveHealthPercent)));
                    pd.health = reviveHp;
                    pd.prevHealth = reviveHp;
                    pd.healthBlue = 0;
                    EventRegister.SendEvent(EventRegisterEvents.HeroHealed);
                    EventRegister.SendEvent(EventRegisterEvents.HealthUpdate);
                    SilksongCoopPlugin.Instance?.VitalsSync?.OnLocalHealthGained(reviveHp, pd.health);
                }

                RestoreSpectatorComponents();

                _spectator.IsActive = false;
                hero.cState.dead = false;
                hero.cState.hazardDeath = false;
                hero.cState.recoiling = false;
                hero.hero_state = GlobalEnums.ActorStates.idle;
                hero.heroBox?.HeroBoxNormal();
                hero.AffectedByGravity(true);
                hero.RegainControl(allowInput: true);
                hero.StartAnimationControlToIdle();

                GameManager.instance?.cameraCtrl?.PositionToHero(forceDirect: false);

                float invulnerabilitySeconds = Math.Clamp(
                    _reviveInvulnerabilityConfig?.Value ?? SafeGroundSolver.InvulnerabilityDuration,
                    0f, 10f);
                CancelInvulnerability();
                if (invulnerabilitySeconds > 0f)
                    _invulnerabilityRoutine = _coroutineRunner.StartCoroutine(ReviveInvulnerabilityRoutine(hero, invulnerabilitySeconds));

                _deathCoordinator.ConfirmReviveAtPartner(spawnPos.x, spawnPos.y);
                session?.ReturnToActive();
                return true;
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogError($"[ReviveCoordinator] Failed reviving at partner: {ex.Message}\n{ex.StackTrace}");
                return FallbackFromPartnerRevive(null, $"revive threw: {ex.Message}");
            }
        }

        public bool IsReviveTargetAvailable(NetworkPeerId peer)
        {
            if (_deathCoordinator != null && !_deathCoordinator.IsRemotePeerAlive(peer))
                return false;

            var session = _sessionService.SessionState;
            if (session?.IsConnected != true)
                return false;

            bool registered = false;
            var peers = session.RemotePeerIds;
            for (int i = 0; i < peers.Count; i++)
            {
                if (peers[i] == peer)
                {
                    registered = true;
                    break;
                }
            }
            if (!registered) return false;

            var cloneSpawner = _cloneSpawnerProvider();
            if (cloneSpawner != null && !cloneSpawner.IsRemoteInSameScene(peer))
                return false;

            return true;
        }

        public bool FallbackFromPartnerRevive(string? message, string reason)
        {
            SilksongCoopPlugin.LogWarn($"[ReviveCoordinator] Partner revive fallback: {reason}");
            if (message != null)
            {
                _menuUIProvider()?.SetStatusMessage(Loc.T(message));
            }

            _deathCoordinator.FailReviveAtPartner();
            _deathCoordinator.BeginSoloBenchRespawn();
            return false;
        }

        public void TriggerTeamWipe()
        {
            if (Interlocked.CompareExchange(ref _teamWipeInProgress, 1, 0) != 0) return;

            try
            {
                _sessionService.SessionState?.SetTeamWipe();

                var gm = GameManager.instance;
                if (gm != null)
                {
                    if (!_insidePlayerDeadHook)
                    {
                        gm.StartCoroutine(gm.PlayerDead(1.5f));
                        if (!HasBenchRespawnRoutine && IsTeamWipeInProgress)
                        {
                            ResetTeamWipeLatch();
                        }
                    }
                }
                else
                {
                    Interlocked.Exchange(ref _teamWipeInProgress, 0);
                    SilksongCoopPlugin.LogWarn("[ReviveCoordinator] GameManager.instance is null during team wipe");
                }
            }
            catch (Exception ex)
            {
                Interlocked.Exchange(ref _teamWipeInProgress, 0);
                SilksongCoopPlugin.LogError($"[ReviveCoordinator] Failed triggering team wipe: {ex.Message}\n{ex.StackTrace}");
            }
        }

        internal IEnumerator TrackBenchRespawn(GameManager gm, IEnumerator original)
        {
            if (!IsTeamWipeInProgress) return original;
            _benchRoutineAttached = true;
            if (_spectator.IsActive)
            {
                RestoreSpectatorComponents();
                HeroController.instance?.AffectedByGravity(true);
                gm.cameraCtrl?.camTarget?.EndFreeMode();
            }
            return RunBenchRespawn(gm, original, _recoveryGeneration, syncSession: true);
        }

        private IEnumerator RunBenchRespawn(GameManager gm, IEnumerator original, int generation, bool syncSession)
        {
            bool completed = false;
            try
            {
                try
                {
                    while (generation == _recoveryGeneration && original.MoveNext())
                        yield return original.Current;
                }
                finally
                {
                    (original as IDisposable)?.Dispose();
                }

                if (generation != _recoveryGeneration) yield break;
                if (!syncSession)
                {
                    _offlineBenchPending = false;
                    completed = true;
                    yield break;
                }

                // ReadyForRespawn starts the load. Wait for the game to restore the new
                // hero before publishing alive, including a reload of the same room.
                yield return null;
                float controlWaitElapsed = 0f;
                while (generation == _recoveryGeneration && gm != null &&
                    (gm.IsInSceneTransition || gm.RespawningHero || HeroController.instance?.CanInput() != true))
                {
                    float dt = Time.unscaledDeltaTime;
                    controlWaitElapsed += dt > 0f ? dt : (1f / 60f);
                    if (controlWaitElapsed >= BenchControlReturnTimeoutSeconds)
                    {
                        SilksongCoopPlugin.LogWarn("[ReviveCoordinator] Timed out waiting for hero control after bench respawn; releasing revive latch without marking hero alive.");
                        yield break;
                    }
                    yield return null;
                }

                if (generation == _recoveryGeneration && gm != null && _sessionService.SessionState.IsConnected &&
                    !gm.IsInSceneTransition && !gm.RespawningHero && HeroController.instance?.CanInput() == true)
                {
                    completed = true;
                    OnBenchRespawnCompleted();
                }
            }
            finally
            {
                if (!completed && generation == _recoveryGeneration)
                {
                    if (syncSession)
                    {
                        ResetTeamWipeLatch();
                        _benchRoutineAttached = false;
                    }
                    else
                    {
                        _offlineBenchPending = false;
                    }
                }
            }
        }

        private void OnBenchRespawnCompleted()
        {
            try
            {
                if (_spectator.IsActive) ExitSpectatorMode();
                ResetTeamWipeLatch();
                _benchRoutineAttached = false;
                _sessionService.SessionState.ReturnToActive();
                _deathCoordinator.ResetAfterBenchRespawn();
                _deathCoordinator.BroadcastEpochSync();

                var pd = PlayerData.instance;
                if (pd != null)
                    SilksongCoopPlugin.Instance?.VitalsSync?.OnLocalHealthGained(pd.health, pd.health);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogError($"[ReviveCoordinator] Failed on bench respawn completed: {ex.Message}\n{ex.StackTrace}");
            }
        }

        private IEnumerator ReviveInvulnerabilityRoutine(HeroController hero, float duration)
        {
            _invulnerableHero = hero;
            hero.SetDamageMode(GlobalEnums.DamageMode.HAZARD_ONLY);
            hero.cState.invulnerable = true;
            var pulse = hero.GetComponent<InvulnerablePulse>();
            try
            {
                pulse?.StartInvulnerablePulse();
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[ReviveCoordinator] Failed to start invulnerable pulse: {ex.Message}");
            }

            float elapsed = 0f;
            while (elapsed < duration && hero != null)
            {
                yield return null;
                elapsed += Time.unscaledDeltaTime;
            }
            _invulnerabilityRoutine = null;
            RestoreDamageMode();
        }

        private void CancelInvulnerability()
        {
            if (_invulnerabilityRoutine != null)
                _coroutineRunner.StopCoroutine(_invulnerabilityRoutine);
            _invulnerabilityRoutine = null;
            RestoreDamageMode();
        }

        private void RestoreDamageMode()
        {
            var hero = _invulnerableHero;
            _invulnerableHero = null;
            if (hero == null || hero.gameObject == null) return;
            hero.cState.invulnerable = false;
            hero.cState.recoiling = false;
            hero.SetDamageMode(GlobalEnums.DamageMode.FULL_DAMAGE);
            try
            {
                hero.GetComponent<InvulnerablePulse>()?.StopInvulnerablePulse();
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[ReviveCoordinator] Failed to stop invulnerable pulse: {ex.Message}");
            }
        }
    }
}
