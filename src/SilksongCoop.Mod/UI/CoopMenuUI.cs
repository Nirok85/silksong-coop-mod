using System;
using System.Net;
using SilksongCoop.Core.Localization;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.State;
using SilksongCoop.Mod;
using SilksongCoop.Mod.Diagnostics;
using SilksongCoop.Mod.Networking;
using SilksongCoop.Mod.Services;
using SilksongCoop.Mod.Settings;
using UnityEngine;

namespace SilksongCoop.Mod.UI
{
    /// <summary>
    /// Redesigned in-game co-op menu (F10 toggle) with a tab-based layout, Silksong-themed
    /// visuals, toast notifications, partner vitals HUD, connection history, and network diagnostics.
    /// </summary>
    public partial class CoopMenuUI : MonoBehaviour
    {
        public bool IsVisible { get; set; }

        private enum Tab { Host, Join, Status, Settings }

        // ── Dependencies ───────────────────────────────────────────────────────
        private CoopSessionState? _sessionState;
        private SteamP2PTransport? _steamTransport;
        private LiteNetLibTransport? _udpTransport;
        private KeybindManager? _keybinds;
        private QualityPresetManager? _qualityPresets;
        private ISessionLifecycle? _sessionLifecycle;
        private GUISkin? _skin;

        private GUISkin Skin => _skin ?? throw new InvalidOperationException("Skin not initialized");

        // ── Subsystems ─────────────────────────────────────────────────────────
        private readonly ToastNotifier _toasts = new ToastNotifier();
        private readonly ConnectionHistory _history = new ConnectionHistory();
        private readonly NetworkDiagnostics _diagnostics = new NetworkDiagnostics();
        private DiagnosticsOverlay? _diagnosticsOverlay;

        // ── UI state ───────────────────────────────────────────────────────────
        private Tab _activeTab = Tab.Host;
        private Rect _windowRect = new Rect(40, 50, 460, 600);
        // Current adaptive window size. The content uses a scroll view, so shrinking the
        // window on small resolutions keeps every control reachable instead of drawing the
        // close button off-screen.
        private float _layoutWidth = 460f;
        private float _layoutHeight = 600f;
        private string _inputAddressOrCode = "";
        private string _currentHostAddress = "";
        private string _currentRoomCode = "";
        private string _udpPortInput = "";
        private bool _udpPortInputInitialized;
        private int _windowId;

        // Copy feedback
        private float _copyFlashUntil = 0f;
        private string _copyFlashText = "";

        // Watermark cache: the text/color are rebuilt in Update at most four times per
        // second (or when the connection identity changes), never on every OnGUI event.
        private const float WatermarkRefreshInterval = 0.25f;
        private string _watermarkText = "[F10] Silksong Co-op";
        private Color _watermarkColor = SilksongSkin.TextCream;
        private float _nextWatermarkRefreshTime;
        private bool _watermarkInitialized;
        private bool _watermarkConnected;
        private SessionStatus _watermarkStatus;
        private NetworkPeerId? _watermarkPeerId;
        private int _watermarkRtt;
        private string _watermarkMenuKey = "F10";
        private CoopLanguage _watermarkLanguage = Loc.Current;

        // Disconnect confirmation
        private bool _showDisconnectConfirm = false;

        // First-run guide; persisted through the [UI] OnboardingCompleted config.
        private bool _showOnboarding = true;

        // Session lifecycle tracking for async DNS join and async Steam lobby creation.
        private bool _expectingSteamHostAttempt;
        private long _pendingSteamHostAttemptId;
        private long _reportedStartedAttemptId;
        private long _reportedFailedAttemptId;

        // Independent scroll positions so a long Settings tab does not push the
        // Disconnect button out of the fixed-size window.
        private Vector2 _hostScroll;
        private Vector2 _joinScroll;
        private Vector2 _statusScroll;
        private Vector2 _settingsScroll;

        // Cached style refs (looked up once per OnGUI frame)
        private GUIStyle? _styleTitle;
        private GUIStyle? _styleSubtitle;
        private GUIStyle? _styleTab;
        private GUIStyle? _styleTabActive;
        private GUIStyle? _styleGood;
        private GUIStyle? _styleWarn;
        private GUIStyle? _styleBad;

        // BUG-10: dedicated derived styles for the HUD and overlays. Drawing code used to
        // mutate the shared cached styles (_styleTitle / Skin.label) in place, permanently
        // changing font sizes and alignment for every other element using them.
        private GUIStyle? _hudNameStyle;
        private GUIStyle? _barLabelStyle;
        private GUIStyle? _spectTitleStyle;
        private GUIStyle? _spectSubStyle;
        private GUIStyle? _wipeTitleStyle;
        private GUIStyle? _wipeSubStyle;
        private GUIStyle? _placeholderStyle;

        public ToastNotifier Toasts => _toasts;
        public NetworkDiagnostics Diagnostics => _diagnostics;
        public ConnectionHistory History => _history;

        /// <summary>
        /// Initializes a new instance of the CoopMenuUI class.
        /// </summary>
        public CoopMenuUI()
        {
            _windowId = 9842;
        }

        #region Unity Lifecycle

        private void Awake()
        {
            _windowId = 9842 + UnityEngine.Random.Range(0, 1000);
        }

        /// <summary>
        /// Initializes the menu UI with session state and transport references.
        /// </summary>
        /// <param name="sessionState">The co-op session state manager.</param>
        /// <param name="steamTransport">Steam P2P transport (can be null).</param>
        /// <param name="udpTransport">UDP transport (can be null).</param>
        /// <param name="keybinds">Keybind manager (optional).</param>
        /// <param name="qualityPresets">Quality preset manager (optional).</param>
        public void Initialize(CoopSessionState sessionState, SteamP2PTransport? steamTransport, LiteNetLibTransport? udpTransport, KeybindManager? keybinds = null, QualityPresetManager? qualityPresets = null)
        {
            _sessionState = sessionState;
            _diagnostics.SessionState = sessionState;
            _steamTransport = steamTransport;
            _udpTransport = udpTransport;
            _keybinds = keybinds;
            _qualityPresets = qualityPresets;
            _watermarkMenuKey = GetMenuKeyLabel();
            _watermarkText = $"[{_watermarkMenuKey}] Silksong Co-op";
            _diagnosticsOverlay = new DiagnosticsOverlay(
                _diagnostics,
                () => SilksongCoopPlugin.Instance?.CurrentTickHz ?? 0f,
                BuildPeerDiagnostics,
                GetDiagnosticsKeyLabel);

            // Issue #2.6: connection targets used to be written to the Windows registry
            // (PlayerPrefs) unconditionally, with no way to opt out.
            _history.PersistEnabled = SilksongCoopPlugin.Instance?.SaveConnectionHistoryConfig?.Value ?? false;

            // Only show the first-run card until the player dismisses it once.
            _showOnboarding = !(SilksongCoopPlugin.Instance?.OnboardingCompletedConfig?.Value ?? true);

            BindSessionLifecycle(SilksongCoopPlugin.Instance?.SessionLifecycle);
        }

        private void OnDestroy()
        {
            BindSessionLifecycle(null);
        }

        private string GetMenuKeyLabel() => _keybinds?.GetKeyLabel(KeybindManager.ToggleMenu, "F10") ?? "F10";
        private string GetDiagnosticsKeyLabel() => _keybinds?.GetKeyLabel(KeybindManager.ToggleDiagnostics, "F11") ?? "F11";

        private ISessionLifecycle? EnsureSessionLifecycle(SilksongCoopPlugin plugin)
        {
            var lifecycle = plugin.SessionLifecycle;
            if (!ReferenceEquals(lifecycle, _sessionLifecycle))
            {
                BindSessionLifecycle(lifecycle);
            }
            return _sessionLifecycle;
        }

        private void BindSessionLifecycle(ISessionLifecycle? lifecycle)
        {
            if (ReferenceEquals(_sessionLifecycle, lifecycle)) return;
            if (_sessionLifecycle != null)
            {
                _sessionLifecycle.AttemptChanged -= OnAttemptChanged;
            }
            _sessionLifecycle = lifecycle;
            if (_sessionLifecycle != null)
            {
                _sessionLifecycle.AttemptChanged += OnAttemptChanged;
            }
        }

        private void OnAttemptChanged(SessionAttempt attempt)
        {
            if (attempt.Id == 0) return;

            switch (attempt.Stage)
            {
                case SessionAttemptStage.Hosting:
                    if (_expectingSteamHostAttempt || attempt.Id == _pendingSteamHostAttemptId)
                    {
                        _pendingSteamHostAttemptId = 0;
                        _reportedStartedAttemptId = attempt.Id;
                        _currentRoomCode = "";
                        _currentHostAddress = "";
                        _diagnostics.OnSessionStarted();
                        _toasts.ShowSuccess(Loc.T("Steam lobby created — use Invite Friends"));
                        _activeTab = Tab.Host;
                    }
                    break;

                case SessionAttemptStage.Connecting:
                    if (_reportedStartedAttemptId != attempt.Id)
                    {
                        _reportedStartedAttemptId = attempt.Id;
                        if (!string.IsNullOrWhiteSpace(attempt.Address))
                        {
                            _history.Add(attempt.Address!);
                        }
                        _currentRoomCode = "";
                        _currentHostAddress = "";
                        bool isSteam = IsSteamLobbyTarget(attempt.Address ?? "");
                        _toasts.ShowInfo(isSteam
                            ? Loc.T("Joining Steam Lobby {0}...", attempt.Address ?? "")
                            : Loc.T("Connecting..."));
                        _activeTab = Tab.Status;
                    }
                    break;

                case SessionAttemptStage.Failed:
                    if (_reportedFailedAttemptId != attempt.Id)
                    {
                        _reportedFailedAttemptId = attempt.Id;
                        string error = string.IsNullOrWhiteSpace(attempt.Error)
                            ? Loc.T("Unknown")
                            : attempt.Error!;
                        if (_expectingSteamHostAttempt || attempt.Id == _pendingSteamHostAttemptId)
                        {
                            _pendingSteamHostAttemptId = 0;
                            _toasts.ShowError(Loc.T("Steam host failed: {0}", error));
                        }
                        else
                        {
                            _toasts.ShowError(Loc.T("Join error: {0}", error));
                        }
                    }
                    break;

                case SessionAttemptStage.Cancelled:
                    if (attempt.Id == _pendingSteamHostAttemptId)
                    {
                        _pendingSteamHostAttemptId = 0;
                    }
                    break;
            }
        }

        private static PeerDiagnosticsSnapshot _cachedPeerSnapshot;
        private static float _nextPeerDiagnosticsTime;
        private const float PeerDiagnosticsInterval = 0.25f;

        /// <summary>
        /// Snapshot of the partner's scene presence and interpolation delay for the F11
        /// overlay. Throttled to 250ms to eliminate per-frame querying allocations.
        /// </summary>
        private static PeerDiagnosticsSnapshot BuildPeerDiagnostics()
        {
            float now = Time.unscaledTime;
            if (now < _nextPeerDiagnosticsTime)
            {
                return _cachedPeerSnapshot;
            }
            _nextPeerDiagnosticsTime = now + PeerDiagnosticsInterval;

            var snapshot = new PeerDiagnosticsSnapshot();
            var plugin = SilksongCoopPlugin.Instance;
            var session = plugin?.SessionState;
            if (plugin == null || session == null || !session.IsConnected)
            {
                _cachedPeerSnapshot = snapshot;
                return snapshot;
            }

            snapshot.Connected = true;
            snapshot.PartnerAlive = plugin.DeathCoordinator?.IsPartnerAlive ?? true;

            var peerId = session.RemotePeerId;
            if (!peerId.HasValue)
            {
                _cachedPeerSnapshot = snapshot;
                return snapshot;
            }

            snapshot.SameScene = plugin.CloneSpawner?.IsRemotePeerInScene(peerId.Value) == true;
            if (plugin.CloneSpawner != null &&
                plugin.CloneSpawner.TryGetInterpolationDelayMs(peerId.Value, out float delayMs))
            {
                snapshot.HasInterpolationDelay = true;
                snapshot.InterpolationDelayMs = delayMs;
            }

            _cachedPeerSnapshot = snapshot;
            return snapshot;
        }

        /// <summary>
        /// Sets a status message to be displayed as an info toast.
        /// </summary>
        /// <param name="message">The message to display.</param>
        public void SetStatusMessage(string message)
        {
            _toasts.ShowInfo(message);
        }

        private void Update()
        {
            // Toggle menu using configurable keybind
            if (_keybinds != null && _keybinds.IsKeyDown(KeybindManager.ToggleMenu))
            {
                IsVisible = !IsVisible;
            }

            // Toggle diagnostics overlay with F11 (BUG-09: single keybinds-driven path —
            // the former `_keybinds == null` fallback branch was dead code, since Keybinds
            // is always initialized in Awake before CoopMenuUI ever updates)
            if (_keybinds != null && _keybinds.IsKeyDown(KeybindManager.ToggleDiagnostics))
            {
                if (_diagnosticsOverlay != null)
                {
                    _diagnosticsOverlay.IsVisible = !_diagnosticsOverlay.IsVisible;
                    _toasts.ShowInfo(_diagnosticsOverlay.IsVisible
                        ? Loc.T("Network diagnostics: ON ({0} - co-op menu)", GetMenuKeyLabel())
                        : Loc.T("Network diagnostics: OFF"));
                }
            }

            // Keep Steam lobby id in sync with the transport (lobby created asynchronously)
            if (_steamTransport != null && _sessionState != null)
            {
                ulong lobbyVal = _steamTransport.CurrentLobbyId.m_SteamID;
                if (lobbyVal != 0 && _sessionState.SteamLobbyId != lobbyVal)
                {
                    _sessionState.SteamLobbyId = lobbyVal;
                }
            }

            if (_sessionState?.Status == SessionStatus.Disconnected)
            {
                _currentRoomCode = string.Empty;
                _currentHostAddress = string.Empty;
                _copyFlashText = string.Empty;
            }

            // Update diagnostics
            _diagnostics.Update(Time.unscaledDeltaTime);
            RefreshWatermarkIfNeeded();

            // Auto-switch to Status tab when connection state changes
            if (_sessionState != null && _sessionState.IsConnected && _activeTab == Tab.Host)
            {
                _activeTab = Tab.Status;
            }
        }

        private void OnGUI()
        {
            bool isRepaint = Event.current.type == EventType.Repaint;

            // GUI.skin is process-global; restore the previous skin so other mods' OnGUI
            // passes are not rendered with the co-op skin.
            var previousSkin = GUI.skin;
            var previousColor = GUI.color;
            var previousContentColor = GUI.contentColor;
            var previousBackgroundColor = GUI.backgroundColor;
            try
            {
            // Lazy-load skin + styles
            if (_skin == null)
            {
                _skin = SilksongSkin.GetSkin();
                GUI.skin = _skin;
                _styleTitle = SilksongSkin.GetCustomStyle(_skin, "SilksongTitle");
                _styleSubtitle = SilksongSkin.GetCustomStyle(_skin, "SilksongSubtitle");
                _styleTab = SilksongSkin.GetCustomStyle(_skin, "SilksongTab");
                _styleTabActive = SilksongSkin.GetCustomStyle(_skin, "SilksongTabActive");
                _styleGood = SilksongSkin.GetCustomStyle(_skin, "SilksongGood");
                _styleWarn = SilksongSkin.GetCustomStyle(_skin, "SilksongWarn");
                _styleBad = SilksongSkin.GetCustomStyle(_skin, "SilksongBad");
            }

            GUI.skin = _skin;
            EnsureHudStyles();

            // Fixed-rect HUD elements, overlays and toasts only need to draw on Repaint.
            // The main window below still runs on Layout so GUILayout can measure it.
            if (isRepaint)
            {
                // ── Watermark ──────────────────────────────────────────────────
                DrawWatermark();

                // ── Partner vitals HUD ─────────────────────────────────────────
                if (_sessionState != null && _sessionState.IsConnected)
                {
                    DrawPartnerVitalsHud();
                }

                // ── Spectator overlay (death state) ────────────────────────────
                if (_sessionState != null && _sessionState.IsConnected)
                {
                    DrawSpectatorOverlay();
                }

                // ── Diagnostics overlay (F11 toggle) ───────────────────────────
                if (_diagnosticsOverlay != null)
                {
                    _diagnosticsOverlay.OnGUI();
                }

                // ── Toast notifications (always on top) ────────────────────────
                _toasts.Draw();
            }

            // ── Main window ────────────────────────────────────────────────────
            if (!IsVisible) return;

            UpdateWindowLayout();
            _windowRect = GUI.Window(_windowId, _windowRect, DrawWindowContents, "");

            // Keep the window fully on-screen so the close button stays reachable.
            if (_windowRect.x < 0) _windowRect.x = 0;
            if (_windowRect.y < 0) _windowRect.y = 0;
            if (_windowRect.x + _windowRect.width > Screen.width)
                _windowRect.x = Mathf.Max(0, Screen.width - _windowRect.width);
            if (_windowRect.y + _windowRect.height > Screen.height)
                _windowRect.y = Mathf.Max(0, Screen.height - _windowRect.height);
            }
            finally
            {
                GUI.skin = previousSkin;
                GUI.color = previousColor;
                GUI.contentColor = previousContentColor;
                GUI.backgroundColor = previousBackgroundColor;
            }
        }

        #endregion // Unity Lifecycle

        #region UI Helper Methods

        // ─── Disconnect ───────────────────────────────────────────────────────
        private void DrawDisconnectButton()
        {
            if (_showDisconnectConfirm)
            {
                GUILayout.BeginVertical(Skin.box);
                GUILayout.Label(Loc.T("Are you sure you want to disconnect?"));
                GUILayout.Space(4);
                GUILayout.BeginHorizontal();
                if (GUILayout.Button(Loc.T("Disconnect"), GUILayout.Height(26)))
                {
                    _showDisconnectConfirm = false;
                    DisconnectSession();
                }
                if (GUILayout.Button(Loc.T("Cancel"), GUILayout.Height(26)))
                {
                    _showDisconnectConfirm = false;
                }
                GUILayout.EndHorizontal();
                GUILayout.EndVertical();
            }
            else
            {
                GUI.color = new Color(0.9f, 0.35f, 0.35f, 1f);
                if (GUILayout.Button(Loc.T("DISCONNECT"), GUILayout.Height(30)))
                {
                    _showDisconnectConfirm = true;
                }
                GUI.color = Color.white;
            }
        }

        // ─── Helpers ──────────────────────────────────────────────────────────

        private void DrawStatusDot()
        {
            if (_sessionState == null) return;
            float dotSize = 12f;
            var rect = GUILayoutUtility.GetRect(dotSize, dotSize);
            if (Event.current.type == EventType.Repaint)
            {
                Color dotColor = _sessionState.IsConnected
                    ? SilksongSkin.GreenOk
                    : _sessionState.Status == SessionStatus.Connecting
                        ? SilksongSkin.BlueInfo
                        : _sessionState.Status == SessionStatus.Hosting
                            ? SilksongSkin.Gold
                            : SilksongSkin.RedError;
                GUI.color = dotColor;
                GUI.DrawTexture(rect, SilksongSkin.WhitePixel);
                GUI.color = Color.white;
            }
        }

        private void DrawPingBars(int rtt)
        {
            int bars = rtt <= 0 ? 0 : rtt < 30 ? 5 : rtt < 60 ? 4 : rtt < 100 ? 3 : rtt < 150 ? 2 : 1;
            Color barColor = rtt < 60 ? SilksongSkin.GreenOk : rtt < 150 ? SilksongSkin.YellowWarn : SilksongSkin.RedError;

            for (int i = 0; i < 5; i++)
            {
                var rect = GUILayoutUtility.GetRect(6, 14);
                if (Event.current.type == EventType.Repaint)
                {
                    float h = 4f + i * 2f;
                    var barRect = new Rect(rect.x, rect.y + (14f - h), 4f, h);
                    GUI.color = i < bars ? barColor : new Color(0.2f, 0.18f, 0.25f, 0.5f);
                    GUI.DrawTexture(barRect, SilksongSkin.WhitePixel);
                    GUI.color = Color.white;
                }
            }
        }

        private void DrawCopyButton(string text, string label)
        {
            bool isFlashing = _copyFlashText == text && Time.unscaledTime < _copyFlashUntil;

            if (isFlashing)
            {
                GUI.backgroundColor = SilksongSkin.GreenOk;
            }
            if (GUILayout.Button(isFlashing ? Loc.T("✓ Copied") : label, GUILayout.Width(90)))
            {
                CopyToClipboard(text);
            }
            if (isFlashing)
            {
                GUI.backgroundColor = Color.white;
            }
        }

        /// <summary>
        /// Copies <paramref name="text"/> and shows the shared success toast. Used by both
        /// the compact copy button and the large room-code block.
        /// </summary>
        private void CopyToClipboard(string text)
        {
            GUIUtility.systemCopyBuffer = text;
            _copyFlashUntil = Time.unscaledTime + 1.5f;
            _copyFlashText = text;
            _toasts.ShowSuccess(Loc.T("Copied to clipboard!"));
        }

        private string GetStatusDisplay()
        {
            if (_sessionState == null) return $"<color=#998877>{Loc.T("Uninitialized")}</color>";
            return _sessionState.Status switch
            {
                SessionStatus.Disconnected => $"<color=#DD5555>{Loc.T("Disconnected")}</color>",
                SessionStatus.Hosting => $"<color=#D4A843>{Loc.T("Hosting (Waiting...)")}</color>",
                SessionStatus.Connecting => $"<color=#66AAEE>{Loc.T("Connecting...")}</color>",
                SessionStatus.Connected => $"<color=#66DD66>{Loc.T("Connected")}</color>",
                SessionStatus.Spectating => $"<color=#DDAA33>{Loc.T("Spectating")}</color>",
                SessionStatus.TeamWipe => $"<color=#DD3333>{Loc.T("Team Wipe")}</color>",
                _ => _sessionState.Status.ToString()
            };
        }

        private static string FormatBandwidth(long bytesPerSec)
        {
            if (bytesPerSec < 1024) return $"{bytesPerSec} B";
            if (bytesPerSec < 1024 * 1024) return $"{bytesPerSec / 1024.0:F1} KB";
            return $"{bytesPerSec / (1024.0 * 1024.0):F1} MB";
        }

        private static string FormatSessionTime(float seconds)
        {
            if (seconds < 0) return "—";
            int s = (int)seconds;
            int h = s / 3600;
            int m = (s % 3600) / 60;
            int sec = s % 60;
            if (h > 0) return $"{h}h {m:D2}m {sec:D2}s";
            if (m > 0) return $"{m}m {sec:D2}s";
            return $"{sec}s";
        }

        #endregion // UI Helper Methods

        #region Session Connection Actions

        // ─── Session actions ──────────────────────────────────────────────────

        private void HostUdpSession()
        {
            try
            {
                var plugin = SilksongCoopPlugin.Instance;
                if (plugin == null)
                {
                    _toasts.ShowError(Loc.T("Plugin not initialized"));
                    return;
                }

                var lifecycle = EnsureSessionLifecycle(plugin);
                _udpTransport = plugin.UdpTransport;
                if (_udpTransport == null || lifecycle == null)
                {
                    _toasts.ShowError(Loc.T("UDP transport not available"));
                    return;
                }

                // A manually edited config can contain 0/privileged/out-of-range values.
                // StartHost(0) would bind an ephemeral port while the code advertised port 0.
                int udpPort = Math.Clamp(plugin.DefaultUdpPortConfig?.Value ?? 7777, 1024, 65535);
                string localIp = GetLocalIpAddress();
                if (!IPAddress.TryParse(localIp, out var advertisedIp))
                {
                    advertisedIp = IPAddress.Loopback;
                }

                var attempt = lifecycle.HostUdp(udpPort, advertisedIp, requireRoomCode: true, bindAddress: advertisedIp);
                if (attempt.Stage == SessionAttemptStage.Failed)
                {
                    _reportedFailedAttemptId = attempt.Id;
                    _toasts.ShowError(Loc.T("Failed to host UDP: {0}", attempt.Error ?? Loc.T("Unknown")));
                    return;
                }

                _currentRoomCode = attempt.Address ?? "";
                _currentHostAddress = $"{localIp}:{udpPort}";

                _diagnostics.OnSessionStarted();
                _toasts.ShowSuccess(Loc.T("UDP room is ready."));
                _activeTab = Tab.Host;
            }
            catch (Exception ex)
            {
                _toasts.ShowError(Loc.T("Failed to host UDP: {0}", ex.Message));
                SilksongCoopPlugin.LogWarn($"[Coop] HostUdpSession error: {ex.Message}");
            }
        }

        private string GetLocalIpAddress()
        {
            // 1. Ask the OS which source address it would use for an outbound packet.
            //    A UDP "connect" sends nothing; it only performs a route lookup. This
            //    picks the adapter that actually has a route, instead of whichever
            //    address Dns.GetHostEntry happens to list first (Docker/WSL/Hyper-V
            //    virtual adapters used to win and produced an unreachable room code).
            try
            {
                using var probe = new System.Net.Sockets.Socket(
                    System.Net.Sockets.AddressFamily.InterNetwork,
                    System.Net.Sockets.SocketType.Dgram,
                    System.Net.Sockets.ProtocolType.Udp);
                probe.Connect(System.Net.IPAddress.Parse("8.8.8.8"), 65530);
                if (probe.LocalEndPoint is System.Net.IPEndPoint localEp &&
                    localEp.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
                    !System.Net.IPAddress.IsLoopback(localEp.Address) &&
                    !localEp.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal))
                {
                    return localEp.Address.ToString();
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"Route-based local IP detection failed: {ex.Message}");
            }

            // 2. Fallback: enumerate interfaces, prefer a private LAN address on an
            //    operational interface that has a gateway.
            try
            {
                string? fallback = null;
                foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up)
                        continue;
                    if (ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback ||
                        ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Tunnel)
                        continue;

                    var props = ni.GetIPProperties();
                    bool hasGateway = false;
                    foreach (var gateway in props.GatewayAddresses)
                    {
                        if (gateway.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
                            !gateway.Address.Equals(System.Net.IPAddress.Any))
                        {
                            hasGateway = true;
                            break;
                        }
                    }

                    foreach (var unicast in props.UnicastAddresses)
                    {
                        if (unicast.Address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
                            continue;

                        string s = unicast.Address.ToString();
                        if (s == "127.0.0.1") continue;

                        if (hasGateway && IsPrivateLanIp(s))
                            return s;

                        fallback ??= s;
                    }
                }

                if (fallback != null) return fallback;
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"Interface-based local IP detection failed: {ex.Message}");
            }

            // 3. Last resort: the old DNS path.
            try
            {
                var host = System.Net.Dns.GetHostEntry(System.Net.Dns.GetHostName());
                string? fallback = null;
                foreach (var ip in host.AddressList)
                {
                    if (ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
                        continue;

                    string s = ip.ToString();
                    if (s == "127.0.0.1")
                    {
                        fallback ??= s;
                        continue;
                    }

                    if (IsPrivateLanIp(s)) return s;
                    fallback ??= s;
                }
                return fallback ?? "127.0.0.1";
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"Failed to detect local IP: {ex.Message}");
            }
            return "127.0.0.1";
        }

        /// <summary>
        /// Steam lobby IDs are 64-bit integers. Room codes always start with "SK-" (and
        /// contain letters when pasted without the prefix), while IP:port targets contain
        /// a dot or colon, so a numeric target of realistic lobby length is a Steam ID.
        /// </summary>
        private static bool IsSteamLobbyTarget(string target)
        {
            return !string.IsNullOrWhiteSpace(target) &&
                   target.Length >= 10 &&
                   ulong.TryParse(target, out ulong lobbyId) &&
                   lobbyId != 0;
        }

        private static bool IsPrivateLanIp(string ip)
        {
            if (ip.StartsWith("10.")) return true;
            if (ip.StartsWith("192.168.")) return true;
            if (ip.StartsWith("172."))
            {
                var parts = ip.Split('.');
                if (parts.Length >= 2 && int.TryParse(parts[1], out int octet))
                    return octet >= 16 && octet <= 31;
            }
            // CGNAT range 100.64.0.0/10 (RFC 6598) is commonly used by carriers and VPNs.
            if (ip.StartsWith("100."))
            {
                var parts = ip.Split('.');
                if (parts.Length >= 2 && int.TryParse(parts[1], out int octet))
                    return octet >= 64 && octet <= 127;
            }
            return false;
        }

        private void HostSteamSession()
        {
            try
            {
                var plugin = SilksongCoopPlugin.Instance;
                if (plugin == null) { _toasts.ShowError(Loc.T("Plugin not initialized")); return; }

                var lifecycle = EnsureSessionLifecycle(plugin);
                _steamTransport = plugin.SteamTransport;
                if (_steamTransport == null || lifecycle == null)
                {
                    _toasts.ShowError(Loc.T("Steam transport not available. Ensure Steam is running."));
                    return;
                }
                if (!SteamP2PTransport.IsSteamAvailable)
                {
                    // Check before switching transports: a failed StartHost would
                    // otherwise have already torn down the current UDP session.
                    _toasts.ShowError(Loc.T("Steam is offline. Start Steam and try again."));
                    return;
                }

                SessionAttempt attempt;
                _expectingSteamHostAttempt = true;
                try
                {
                    attempt = lifecycle.HostSteam();
                }
                finally
                {
                    _expectingSteamHostAttempt = false;
                }

                if (attempt.Stage == SessionAttemptStage.Failed)
                {
                    if (_reportedFailedAttemptId != attempt.Id || attempt.Id == 0)
                    {
                        _reportedFailedAttemptId = attempt.Id;
                        _toasts.ShowError(Loc.T("Steam host failed: {0}", attempt.Error ?? Loc.T("Unknown")));
                    }
                    return;
                }

                if (attempt.Stage == SessionAttemptStage.CreatingLobby)
                {
                    _pendingSteamHostAttemptId = attempt.Id;
                    _toasts.ShowInfo(Loc.T("Creating Steam lobby..."));
                }
            }
            catch (Exception ex)
            {
                _toasts.ShowError(Loc.T("Steam host failed: {0}", ex.Message));
                SilksongCoopPlugin.LogWarn($"[Coop] HostSteamSession error: {ex.Message}");
            }
        }

        private void JoinUdpSession(string addressOrCode)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(addressOrCode))
                {
                    _toasts.ShowWarning(Loc.T("Please enter an IP:port or Room Code"));
                    return;
                }

                var plugin = SilksongCoopPlugin.Instance;
                if (plugin == null) { _toasts.ShowError(Loc.T("Plugin not initialized")); return; }

                var lifecycle = EnsureSessionLifecycle(plugin);
                _udpTransport = plugin.UdpTransport;
                if (_udpTransport == null || lifecycle == null)
                {
                    _toasts.ShowError(Loc.T("UDP transport not available"));
                    return;
                }

                var attempt = lifecycle.JoinUdp(addressOrCode);
                if (attempt.Stage == SessionAttemptStage.Failed)
                {
                    if (_reportedFailedAttemptId != attempt.Id || attempt.Id == 0)
                    {
                        _reportedFailedAttemptId = attempt.Id;
                        _toasts.ShowError(Loc.T("Join error: {0}", attempt.Error ?? Loc.T("Unknown")));
                    }
                    return;
                }

                if (attempt.Stage == SessionAttemptStage.ResolvingAddress)
                {
                    _toasts.ShowInfo(Loc.T("Resolving host address..."));
                }
            }
            catch (Exception ex)
            {
                _toasts.ShowError(Loc.T("Join error: {0}", ex.Message));
                SilksongCoopPlugin.LogWarn($"[Coop] JoinUdpSession error: {ex.Message}");
            }
        }

        private void JoinSteamSession(string lobbyIdString)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(lobbyIdString))
                {
                    _toasts.ShowWarning(Loc.T("Please enter a Steam Lobby ID"));
                    return;
                }

                var plugin = SilksongCoopPlugin.Instance;
                if (plugin == null) { _toasts.ShowError(Loc.T("Plugin not initialized")); return; }

                var lifecycle = EnsureSessionLifecycle(plugin);
                _steamTransport = plugin.SteamTransport;
                if (_steamTransport == null || lifecycle == null)
                {
                    _toasts.ShowError(Loc.T("Steam transport not available"));
                    return;
                }
                if (!SteamP2PTransport.IsSteamAvailable)
                {
                    _toasts.ShowError(Loc.T("Steam is offline. Start Steam and try again."));
                    return;
                }

                var attempt = lifecycle.JoinSteam(lobbyIdString.Trim());
                if (attempt.Stage == SessionAttemptStage.Failed)
                {
                    if (_reportedFailedAttemptId != attempt.Id || attempt.Id == 0)
                    {
                        _reportedFailedAttemptId = attempt.Id;
                        _toasts.ShowError(Loc.T("Steam join error: {0}", attempt.Error ?? Loc.T("Unknown")));
                    }
                }
            }
            catch (Exception ex)
            {
                _toasts.ShowError(Loc.T("Steam join error: {0}", ex.Message));
                SilksongCoopPlugin.LogWarn($"[Coop] JoinSteamSession error: {ex.Message}");
            }
        }

        private void DisconnectSession()
        {
            try
            {
                var plugin = SilksongCoopPlugin.Instance;
                if (plugin != null)
                {
                    // Full gameplay teardown: the UDP disconnect event is delivered on a
                    // later frame and would be ignored after SetDisconnected, leaving the
                    // clone, death state and spectator mode behind.
                    plugin.DisconnectFromSession(DisconnectReason.GracefulDisconnect);
                    plugin.CancelReconnect();
                    if (plugin.UdpTransport != null)
                    {
                        plugin.SetActiveTransport(plugin.UdpTransport);
                    }
                }
                else
                {
                    _currentTransport?.Disconnect();
                    _sessionState?.SetDisconnected(DisconnectReason.GracefulDisconnect);
                }

                _currentHostAddress = "";
                _currentRoomCode = "";
                _diagnostics.OnSessionEnded();
                _toasts.ShowInfo(Loc.T("Disconnected"));
                _activeTab = Tab.Host;
            }
            catch (Exception ex)
            {
                _toasts.ShowError(Loc.T("Disconnect error: {0}", ex.Message));
                SilksongCoopPlugin.LogWarn($"[Coop] DisconnectSession error: {ex.Message}");
            }
        }

        #endregion // Session Connection Actions

        // Backing field for disconnect convenience
        private INetworkTransport? _currentTransport
        {
            get => SilksongCoopPlugin.Instance?.ActiveTransport;
        }
    }
}
