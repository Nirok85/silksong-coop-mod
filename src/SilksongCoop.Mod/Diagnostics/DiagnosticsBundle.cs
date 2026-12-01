using SilksongCoop.Mod.Networking;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using BepInEx;
using SilksongCoop.Core.Diagnostics;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.State;
using UnityEngine;

namespace SilksongCoop.Mod.Diagnostics
{
    /// <summary>
    /// Builds a single text file that a player can attach to a bug report: environment,
    /// mod/session state, network metrics, sanitized config and the tail of BepInEx's log.
    /// Structured fields omit identities and local paths. The log tail is redacted before export.
    /// </summary>
    public static class DiagnosticsBundle
    {
        private const int LogTailLines = 400;

        /// <summary>
        /// Writes the bundle and returns its absolute path.
        /// </summary>
        /// <param name="plugin">Live plugin instance.</param>
        /// <exception cref="IOException">The destination cannot be created or written.</exception>
        public static string Save(SilksongCoopPlugin plugin)
        {
            if (plugin == null) throw new ArgumentNullException(nameof(plugin));

            string root = string.IsNullOrEmpty(Paths.BepInExRootPath)
                ? Directory.GetCurrentDirectory()
                : Paths.BepInExRootPath;
            string directory = Path.Combine(root, "SilksongCoop-diagnostics");
            Directory.CreateDirectory(directory);

            string stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
            string path = Path.Combine(directory, $"silksong-coop-{stamp}-{Guid.NewGuid():N}.txt");

            var text = new StringBuilder(32 * 1024);
            text.AppendLine("Silksong Co-op Mod diagnostics bundle");
            text.AppendLine("=====================================");
            text.AppendLine($"generated_utc: {DateTime.UtcNow:O}");
            text.AppendLine();

            AppendEnvironment(text);
            AppendSession(text, plugin);
            AppendConfig(text, plugin);
            AppendLogTail(text, root, plugin);
            AppendNote(text);

            File.WriteAllText(path, text.ToString(), new UTF8Encoding(false));
            SilksongCoopPlugin.LogInfo("[Diagnostics] Wrote diagnostics bundle.");
            return path;
        }

        private static void AppendEnvironment(StringBuilder text)
        {
            text.AppendLine("[environment]");
            text.AppendLine($"mod_version: {SilksongCoopPlugin.PluginVersion}");
            text.AppendLine($"protocol_version: {NetworkProtocol.Version}");
            text.AppendLine($"game_version: {Application.version}");
            text.AppendLine($"steam_build_id: {SteamP2PTransport.InstalledGameBuild}");
            text.AppendLine($"unity_version: {Application.unityVersion}");
            text.AppendLine($"platform: {Application.platform}");
            text.AppendLine($"os: {Environment.OSVersion}");
            text.AppendLine($"runtime: {Environment.Version}");

            text.AppendLine($"scene: {UnityEngine.SceneManagement.SceneManager.GetActiveScene().name}");
            text.AppendLine();
        }

        private static void AppendSession(StringBuilder text, SilksongCoopPlugin plugin)
        {
            var session = plugin.SessionState;
            text.AppendLine("[session]");
            if (session == null)
            {
                text.AppendLine("state: unavailable");
                text.AppendLine();
                return;
            }

            text.AppendLine($"status: {session.Status}");
            text.AppendLine($"role: {session.Role}");
            text.AppendLine($"room_code: {(string.IsNullOrEmpty(session.CurrentRoomCode) ? "unset" : "set (redacted)")}");
            text.AppendLine($"steam_lobby: {(session.SteamLobbyId.HasValue ? "present" : "none")}");
            text.AppendLine($"remote_peer: {(session.RemotePeerId.HasValue ? "present" : "none")}");
            text.AppendLine($"rtt_ms: {session.RoundTripTimeMs}");
            text.AppendLine("sent_metric: application payload accepted per recipient since mod startup, excluding transport overhead and retransmissions");
            text.AppendLine($"sent_packets: {session.SentPackets}");
            text.AppendLine($"received_packets: {session.ReceivedPackets}");
            text.AppendLine($"sent_bytes: {session.SentBytes}");
            text.AppendLine($"received_bytes: {session.ReceivedBytes}");
            text.AppendLine($"tick: {session.CurrentTick}");
            text.AppendLine($"tick_hz: {plugin.CurrentTickHz:F1}");

            var peers = session.Peers.Peers;
            text.AppendLine($"peer_registry_count: {peers.Count}");
            text.AppendLine($"peer_registry_ready: {session.Peers.ReadyPeers.Count}");
            for (int i = 0; i < peers.Count; i++)
            {
                var peer = peers[i];
                text.AppendLine(
                    $"peer[{i}]: state={peer.State} role={peer.Role} " +
                    $"local_sync={plugin.HandshakeCoordinator?.GetLocalStage(peer.Peer)} " +
                    $"connected_utc={peer.ConnectedAtUtc:O} registry_updated_utc={peer.LastSeenUtc:O}");
            }

            if (session.RemotePeerId.HasValue &&
                plugin.CloneSpawner != null &&
                plugin.CloneSpawner.TryGetInterpolationDelayMs(session.RemotePeerId.Value, out float interpDelayMs))
            {
                text.AppendLine($"interpolation_delay_ms: {interpDelayMs:F1}");
            }

            var transport = plugin.ActiveTransport;
            if (transport != null)
            {
                text.AppendLine($"transport: {transport.GetType().Name}");
                text.AppendLine($"transport_connected: {transport.IsConnected}");
                text.AppendLine($"transport_reliable_backlog: {transport.ReliableBacklogCount}");
                if (transport is IReliableDropDiagnostics drops)
                    text.AppendLine($"transport_reliable_refused: {drops.DroppedReliablePackets}");
                text.AppendLine($"transport_rtt_ms: {transport.RoundTripTimeMs:F2}");
                text.AppendLine($"transport_loss_percent: {transport.PacketLossPercent:F2}");
                if (transport is IMultiPeerTransport multiPeer)
                {
                    text.AppendLine($"transport_max_remote_peers: {multiPeer.MaxRemotePeers}");
                    text.AppendLine($"transport_host_relay: {multiPeer.SupportsHostRelay}");
                }
            }
            else
            {
                text.AppendLine("transport: none");
            }

            text.AppendLine($"diagnostics: {plugin.MenuUI?.Diagnostics?.ExportSnapshot() ?? "unavailable"}");
            text.AppendLine();
        }

        private static void AppendConfig(StringBuilder text, SilksongCoopPlugin plugin)
        {
            text.AppendLine("[config]");
            text.AppendLine($"ReviveCooldownSeconds: {plugin.ReviveCooldownConfig?.Value}");
            text.AppendLine($"ReviveHealthPercent: {plugin.ReviveHealthPercentConfig?.Value}");
            text.AppendLine($"ReviveInvulnerabilitySeconds: {plugin.ReviveInvulnerabilityConfig?.Value}");
            text.AppendLine($"SaveSharing: {plugin.SessionSaveSharing}");
            text.AppendLine($"SyncCurrency: {plugin.SyncCurrencyConfig?.Value}");
            text.AppendLine($"SyncInventory: {plugin.SyncInventoryConfig?.Value}");
            text.AppendLine($"SyncQuestFlags: {plugin.SyncQuestFlagsConfig?.Value}");
            text.AppendLine($"EnablePlayer2DashTrail: {plugin.EnablePlayer2DashTrailConfig?.Value}");
            text.AppendLine($"Player2HueShift: {plugin.Player2HueShiftConfig?.Value}");
            text.AppendLine($"DefaultUdpPort: {plugin.DefaultUdpPortConfig?.Value}");
            text.AppendLine($"TickRateHz: {plugin.TickRateHzConfig?.Value}");
            text.AppendLine($"AutoReconnect: {plugin.AutoReconnectConfig?.Value}");
            text.AppendLine($"MaxReconnectAttempts: {plugin.MaxReconnectAttemptsConfig?.Value}");
            text.AppendLine($"SteamMaxPlayers: {plugin.SteamMaxPlayersConfig?.Value}");
            text.AppendLine($"SaveConnectionHistory: {plugin.SaveConnectionHistoryConfig?.Value}");
            text.AppendLine($"Language: {plugin.LanguageConfig?.Value}");
            text.AppendLine($"OnboardingCompleted: {plugin.OnboardingCompletedConfig?.Value}");
            text.AppendLine();
        }

        private static void AppendLogTail(StringBuilder text, string root, SilksongCoopPlugin plugin)
        {
            text.AppendLine("[log_tail]");
            string? logPath = FindLogPath(root);
            if (logPath == null)
            {
                text.AppendLine("LogOutput.log not found");
                text.AppendLine();
                return;
            }

            text.AppendLine("source: LogOutput.log");
            try
            {
                const int maxTailBytes = 1024 * 1024;
                using var input = new FileStream(logPath, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                long end = input.Length;
                int count = (int)Math.Min(end, maxTailBytes);
                long start = end - count;
                bool partial = false;
                if (start > 0)
                {
                    input.Position = start - 1;
                    partial = input.ReadByte() != '\n';
                }

                byte[] data = new byte[count];
                int used = 0;
                while (used < count)
                {
                    int n = input.Read(data, used, count - used);
                    if (n == 0) break;
                    used += n;
                }

                if (start > 0)
                {
                    text.AppendLine($"log_tail_truncated: omitted_bytes={start}");
                }

                using var reader = new StreamReader(new MemoryStream(data, 0, used), Encoding.UTF8);
                if (partial) reader.ReadLine();
                var tail = new Queue<string>(LogTailLines);
                while (reader.ReadLine() is string line)
                {
                    if (tail.Count == LogTailLines) tail.Dequeue();
                    tail.Enqueue(line);
                }

                var (privatePattern, smallPeerIdPattern) = BuildLogRedactionPatterns(root, logPath, plugin);
                foreach (string line in tail)
                {
                    text.AppendLine(LogRedactor.RedactLogLine(line, privatePattern, smallPeerIdPattern));
                }
            }
            catch (Exception ex)
            {
                text.AppendLine($"failed to read log: {ex.GetType().Name}");
            }

            text.AppendLine();
        }

        private static (Regex? LiteralPattern, Regex? SmallPeerIdPattern) BuildLogRedactionPatterns(
            string root, string logPath, SilksongCoopPlugin plugin)
        {
            var literalValues = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var smallPeerIds = new HashSet<ulong>();
            var contextualNumericNames = new HashSet<string>(StringComparer.Ordinal);
            AddPath(root);
            AddPath(Paths.PluginPath);
            AddPath(logPath);
            AddPath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

            bool isUdpTransport = plugin.ActiveTransport is LiteNetLibTransport;
            var session = plugin.SessionState;
            if (session != null)
            {
                Add(session.CurrentRoomCode);
                Add(session.SteamLobbyId?.ToString(System.Globalization.CultureInfo.InvariantCulture));
                foreach (ulong lobbyId in session.ObservedSteamLobbyIds)
                    Add(lobbyId.ToString(System.Globalization.CultureInfo.InvariantCulture));
                if (session.RemotePeerId.HasValue)
                    AddPeer(session.RemotePeerId.Value);
                foreach (var peer in session.Peers.Peers)
                    AddPeer(peer.Peer);
                foreach (var peer in session.ObservedPeers)
                    AddPeer(peer);
            }
            if (plugin.ActiveTransport != null)
                AddPeer(plugin.ActiveTransport.LocalPeerId);
            if (plugin.SteamTransport != null)
                AddPeer(plugin.SteamTransport.LocalPeerId);
            if (plugin.UdpTransport != null)
                AddPeer(plugin.UdpTransport.LocalPeerId);

            return (
                LogRedactor.BuildLiteralRegex(literalValues),
                LogRedactor.BuildSmallPeerIdRegex(smallPeerIds, contextualNumericNames)
            );

            void Add(string? value)
            {
                if (!string.IsNullOrWhiteSpace(value)) literalValues.Add(value);
            }

            void AddPath(string? path)
            {
                // Skip a drive or filesystem root to avoid removing separators throughout the log.
                if (string.IsNullOrEmpty(path) || path.Length <= 3) return;
                Add(path);
                Add(path.Replace(Path.DirectorySeparatorChar, '/'));
            }

            void AddPeer(NetworkPeerId peer)
            {
                LogRedactor.CollectPeerRedactionTargets(peer, isUdpTransport, literalValues, smallPeerIds, contextualNumericNames);
            }
        }

        private static string? FindLogPath(string bepinexRoot)
        {
            string[] candidates =
            {
                Path.Combine(bepinexRoot, "LogOutput.log"),
                Path.Combine(Environment.CurrentDirectory, "LogOutput.log")
            };

            for (int i = 0; i < candidates.Length; i++)
            {
                if (File.Exists(candidates[i])) return candidates[i];
            }

            return null;
        }

        private static void AppendNote(StringBuilder text)
        {
            text.AppendLine("[note]");
            text.AppendLine("Review the redacted log tail before sharing this file with a bug report.");
        }
    }
}
