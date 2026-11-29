using System;
using System.IO;
using System.Linq;
using Xunit;

namespace SilksongCoop.Tests.Diagnostics
{
    /// <summary>
    /// Source-contract and structural regression tests for Hydrogen audit items
    /// (binding/death guard, async menu join, history snapshot, spectator camera
    /// delegation, Steam lobby readiness, soak error preservation, and keybind hints).
    /// </summary>
    public class HydrogenAuditRegressionTests
    {
        [Fact]
        public void No4_GameBindingsValidatesRequiredBeforePatching_AndDeathHookGuardsReviveCoordinator()
        {
            string bindings = ReadRepoFile("src/SilksongCoop.Mod/SilksongCoopPlugin.GameBindings.cs");
            string deathHooks = ReadRepoFile("src/SilksongCoop.Mod/Hooks/DeathHooks.cs");
            string reviveFlow = ReadRepoFile("src/SilksongCoop.Mod/SilksongCoopPlugin.ReviveFlow.cs");

            // InstallGameBindings must evaluate SessionBindingError before calling InstallBindingPatches.
            int errorCheckIdx = bindings.IndexOf("SessionBindingError == null", StringComparison.Ordinal);
            int installPatchCallIdx = bindings.IndexOf("InstallBindingPatches(harmony, method, binding);", StringComparison.Ordinal);
            Assert.True(errorCheckIdx > 0 && installPatchCallIdx > errorCheckIdx,
                "InstallGameBindings must validate all required bindings before installing Harmony patches.");
            Assert.Contains("harmony.UnpatchSelf();", bindings);

            // PrefixPlayerDead must check connection and ReviveCoordinator before BeginPlayerDeadHook.
            int guardIdx = deathHooks.IndexOf("plugin.ReviveCoordinator == null", StringComparison.Ordinal);
            int beginHookIdx = deathHooks.IndexOf("plugin.BeginPlayerDeadHook();", StringComparison.Ordinal);
            Assert.True(guardIdx > 0 && beginHookIdx > guardIdx,
                "PrefixPlayerDead must guard SessionState.IsConnected and ReviveCoordinator before calling BeginPlayerDeadHook.");

            Assert.Contains("ReviveCoordinator?.BeginPlayerDeadHook();", reviveFlow);
            Assert.Contains("ReviveCoordinator?.EndPlayerDeadHook();", reviveFlow);
            Assert.Contains("ReviveCoordinator?.IsTeamWipeInProgress ?? false;", reviveFlow);
        }

        [Fact]
        public void No8AndNo11_CoopMenuUiDelegatesJoinAndSteamHostToSessionLifecycle()
        {
            string menuUi = ReadRepoFile("src/SilksongCoop.Mod/UI/CoopMenuUI.cs");

            Assert.DoesNotContain("_udpTransport.Connect(", menuUi);
            Assert.DoesNotContain("_steamTransport.StartHost(", menuUi);
            Assert.DoesNotContain("_steamTransport.Connect(", menuUi);
            Assert.Contains("lifecycle.JoinUdp(", menuUi);
            Assert.Contains("lifecycle.HostSteam(", menuUi);
            Assert.Contains("SessionAttemptStage.CreatingLobby", menuUi);
            Assert.Contains("SessionAttemptStage.ResolvingAddress", menuUi);
        }

        [Fact]
        public void No9_ConnectionHistoryGetAllReturnsSnapshot()
        {
            string history = ReadRepoFile("src/SilksongCoop.Mod/UI/ConnectionHistory.cs");

            Assert.Contains("_snapshot", history);
            Assert.Contains("Array.AsReadOnly(_entries.ToArray())", history);
        }

        [Fact]
        public void No10_PluginSpectatorCameraFollowDelegatesToReviveCoordinator()
        {
            string plugin = ReadRepoFile("src/SilksongCoop.Mod/SilksongCoopPlugin.cs");

            Assert.DoesNotContain("private bool _spectatorCameraFollow = true;", plugin);
            Assert.Contains("ReviveCoordinator?.SpectatorCameraFollow", plugin);
            Assert.Contains("ReviveCoordinator.SpectatorCameraFollow = value", plugin);
        }

        [Fact]
        public void No15_SoakSaveFailureInFinallyPreservesOriginalError()
        {
            string soak = ReadRepoFile("tools/SilksongCoop.Soak/Program.cs");

            int finallyIdx = soak.IndexOf("finally", StringComparison.Ordinal);
            Assert.True(finallyIdx >= 0);
            string finallyBlock = soak.Substring(finallyIdx);
            Assert.Contains("catch (Exception saveEx)", finallyBlock);
            Assert.Contains("Original soak failure preserved", finallyBlock);
        }

        [Fact]
        public void No16_UiHintsUseConfiguredKeybindLabels()
        {
            string hud = ReadRepoFile("src/SilksongCoop.Mod/UI/CoopMenuUI.Hud.cs");
            string tabs = ReadRepoFile("src/SilksongCoop.Mod/UI/CoopMenuUI.Tabs.cs");
            string menu = ReadRepoFile("src/SilksongCoop.Mod/UI/CoopMenuUI.cs");
            string overlay = ReadRepoFile("src/SilksongCoop.Mod/UI/DiagnosticsOverlay.cs");
            string plugin = ReadRepoFile("src/SilksongCoop.Mod/SilksongCoopPlugin.cs");

            Assert.DoesNotContain("\"[F10] Silksong Co-op\"", hud);
            Assert.DoesNotContain("3. F11 shows live network diagnostics", tabs);
            Assert.DoesNotContain("Network diagnostics: ON (F10 - co-op menu)", menu);
            Assert.DoesNotContain("Network Diagnostics [F11]", overlay);
            Assert.DoesNotContain("Press F10 for the co-op menu. F11 shows network diagnostics.", plugin);

            Assert.Contains("GetMenuKeyLabel()", hud);
            Assert.Contains("GetDiagnosticsKeyLabel()", tabs);
        }

        [Fact]
        public void AuditNo6_DoCollectUsesFinalizerAndRestoresPickupContext()
        {
            string hooks = ReadRepoFile("src/SilksongCoop.Mod/Hooks/WorldSyncHooks.cs");
            string contract = ReadRepoFile("src/SilksongCoop.Mod/Hooks/GameBindingContract.cs");

            Assert.Contains("out (ulong Key, float X, float Y) __state", hooks);
            Assert.Contains("FinishDoCollect((ulong Key, float X, float Y) __state)", hooks);
            Assert.Contains("[HarmonyFinalizer]", hooks);
            Assert.Contains("\"WorldSyncHooks.FinishDoCollect\"", contract);
            Assert.DoesNotContain("PostfixDoCollect", contract);
        }

        [Fact]
        public void AuditNo8_No11_No12_ProbeHidesTargetFixesSilkMaxAndReturnsExitStatus()
        {
            string probe = ReadRepoFile("tools/SilksongCoop.Probe/Program.cs");

            Assert.DoesNotContain("Connecting to {target}", probe);
            Assert.Contains("Connecting for {seconds}s...", probe);
            Assert.Contains("MaxSilkSpools = 9", probe);
            Assert.Contains("if (transport.Send(", probe);
            Assert.Contains("return connected && sentVitals ? 0 : 1;", probe);
        }

        [Fact]
        public void AuditNo15_RemoteHornetSpawnerDestroysPartialCloneOnFailure()
        {
            string spawner = ReadRepoFile("src/SilksongCoop.Mod/Clones/RemoteHornetSpawner.cs");

            Assert.Contains("GameObject? cloneGo = null;", spawner);
            Assert.Contains("if (cloneGo != null) Destroy(cloneGo);", spawner);
        }

        [Fact]
        public void AuditNo24_No25_No37_DiagnosticsBundleBoundsTailUniqueNameAndRegistryLabel()
        {
            string bundle = ReadRepoFile("src/SilksongCoop.Mod/Diagnostics/DiagnosticsBundle.cs");

            Assert.Contains("silksong-coop-{stamp}-{Guid.NewGuid():N}.txt", bundle);
            Assert.Contains("registry_updated_utc={peer.LastSeenUtc:O}", bundle);
            Assert.DoesNotContain("last_seen_utc=", bundle);
            Assert.Contains("const int maxTailBytes = 1024 * 1024;", bundle);
            Assert.Contains("log_tail_truncated: omitted_bytes=", bundle);
        }

        [Fact]
        public void AuditNo34_SoloBenchRespawnToastRequiresAliveTransition()
        {
            string router = ReadRepoFile("src/SilksongCoop.Mod/Coordinators/IncomingPacketRouter.cs");

            Assert.Contains("death.EventType == DeathEventType.SoloBenchRespawn && !wasAlive && isAlive", router);
        }

        private static string ReadRepoFile(string relativePath)
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory != null)
            {
                if (File.Exists(Path.Combine(directory.FullName, "SilksongCoop.sln")))
                {
                    string fullPath = Path.Combine(directory.FullName, relativePath.Replace('/', Path.DirectorySeparatorChar));
                    Assert.True(File.Exists(fullPath), $"Expected file at {fullPath}");
                    return File.ReadAllText(fullPath);
                }
                directory = directory.Parent;
            }
            throw new InvalidOperationException("Could not find repository root.");
        }
    }
}
