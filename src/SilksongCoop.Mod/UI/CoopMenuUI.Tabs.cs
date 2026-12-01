using System;
using SilksongCoop.Core.Localization;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.State;
using SilksongCoop.Mod;
using SilksongCoop.Mod.Diagnostics;
using SilksongCoop.Mod.Networking;
using SilksongCoop.Mod.Settings;
using SilksongCoop.Mod.Services;
using UnityEngine;

namespace SilksongCoop.Mod.UI
{
    public partial class CoopMenuUI
    {
        #region Main Window and Tab Drawing

        /// <summary>
        /// Fits the window inside the current screen. The preferred 460x600 layout is kept
        /// when there is room; on smaller resolutions the window shrinks and the content
        /// scroll view still provides access to every tab.
        /// </summary>
        private void UpdateWindowLayout()
        {
            float width = Mathf.Min(460f, Mathf.Max(1f, Screen.width - 24f));
            float height = Mathf.Min(600f, Mathf.Max(1f, Screen.height - 24f));

            if (!Mathf.Approximately(width, _layoutWidth) ||
                !Mathf.Approximately(height, _layoutHeight))
            {
                _layoutWidth = width;
                _layoutHeight = height;
                _windowRect.width = width;
                _windowRect.height = height;
            }
        }

        // ─── Main window ──────────────────────────────────────────────────────
        private void DrawWindowContents(int windowId)
        {
            GUI.DragWindow(new Rect(0, 0, _layoutWidth, 24));

            // A fine border gives the panel a quiet frame without obscuring the game.
            if (Event.current.type == EventType.Repaint)
            {
                SilksongSkin.DrawFrame(new Rect(0, 0, _layoutWidth, _layoutHeight), SilksongSkin.GoldDim);
                SilksongSkin.DrawFrame(new Rect(4, 4, _layoutWidth - 8, _layoutHeight - 8),
                    new Color(SilksongSkin.GoldDim.r, SilksongSkin.GoldDim.g, SilksongSkin.GoldDim.b, 0.35f));
                SilksongSkin.DrawNeedle(new Vector2(_layoutWidth * 0.5f, _layoutHeight - 4f));
            }

            // Title bar
            GUI.color = SilksongSkin.Gold;
            var titleStyle = _styleTitle ?? Skin.label;
            GUI.Label(new Rect(12, 4, Mathf.Max(120f, _layoutWidth - 48f), 20),
                "SILKSONG CO-OP", titleStyle);

            // Close button
            GUI.color = Color.white;
            if (GUI.Button(new Rect(_layoutWidth - 28, 3, 24, 18), "×"))
            {
                IsVisible = false;
            }

            GUILayout.Space(26);

            // ── Tab bar ────────────────────────────────────────────────────────
            DrawTabBar();

            SilksongSkin.DrawDivider(1f, 4f, 6f);

            // Always-visible connection strip: the player can see hosting/connected
            // state without switching to the Status tab.
            DrawConnectionStrip();
            SilksongSkin.DrawDivider(1f, 2f, 4f);

            // ── Tab content ────────────────────────────────────────────────────
            Vector2 scroll = GetActiveScroll();
            scroll = GUILayout.BeginScrollView(scroll, false, false);
            DrawOnboardingPanel();
            if (SilksongCoopPlugin.Instance is { } plugin &&
                (!plugin.SaveBackupConfirmed || _activeTab == Tab.Settings))
                DrawSaveSharingPanel(plugin);
            switch (_activeTab)
            {
                case Tab.Host: DrawHostTab(); break;
                case Tab.Join: DrawJoinTab(); break;
                case Tab.Status: DrawStatusTab(); break;
                case Tab.Settings: DrawSettingsTab(); break;
            }
            GUILayout.EndScrollView();
            SetActiveScroll(scroll);
        }

        /// <summary>
        /// Compact status line shown on every tab: connection state plus, while hosting,
        /// a reminder that the partner has not joined yet.
        /// </summary>
        private void DrawConnectionStrip()
        {
            if (_sessionState == null) return;

            GUILayout.BeginHorizontal();
            GUILayout.Space(8);
            DrawStatusDot();
            GUILayout.Label(GetStatusDisplay(), GUILayout.ExpandWidth(true));

            if (_sessionState.IsConnected)
            {
                var stage = _sessionState.RemotePeerId is NetworkPeerId peer
                    ? SilksongCoopPlugin.Instance?.HandshakeCoordinator?.GetLocalStage(peer)
                    : null;
                string label = stage switch
                {
                    Coordinators.PeerHandshakeCoordinator.LocalSyncStage.WaitingForSave => "Load a save to start co-op",
                    Coordinators.PeerHandshakeCoordinator.LocalSyncStage.WaitingForPeer => "Waiting for partner's save",
                    Coordinators.PeerHandshakeCoordinator.LocalSyncStage.SynchronizingWallet => "Synchronizing shared wallet",
                    Coordinators.PeerHandshakeCoordinator.LocalSyncStage.QueueingInitialState => "Sending initial state",
                    Coordinators.PeerHandshakeCoordinator.LocalSyncStage.InitialStateQueued => "Initial state queued",
                    _ => "Partner online"
                };
                GUILayout.Label(Loc.T(label), _styleSubtitle ?? Skin.label);
            }
            else if (_sessionState.Status == SessionStatus.Hosting)
            {
                GUILayout.Label(Loc.T("Waiting for partner..."), _styleSubtitle ?? Skin.label);
            }

            GUILayout.Space(8);
            GUILayout.EndHorizontal();
        }

        private Vector2 GetActiveScroll()
        {
            return _activeTab switch
            {
                Tab.Host => _hostScroll,
                Tab.Join => _joinScroll,
                Tab.Status => _statusScroll,
                _ => _settingsScroll
            };
        }

        private void SetActiveScroll(Vector2 value)
        {
            switch (_activeTab)
            {
                case Tab.Host: _hostScroll = value; break;
                case Tab.Join: _joinScroll = value; break;
                case Tab.Status: _statusScroll = value; break;
                default: _settingsScroll = value; break;
            }
        }

        /// <summary>
        /// First-run card: explains the two hotkeys and the shortest host/join path.
        /// Dismissing it writes [UI] OnboardingCompleted=true.
        /// </summary>
        private void DrawOnboardingPanel()
        {
            if (!_showOnboarding) return;

            GUILayout.BeginVertical(Skin.box);
            GUILayout.Label(Loc.T("GETTING STARTED"), _styleTitle ?? Skin.label);
            GUILayout.Label(Loc.T("1. One player hosts a game: UDP for LAN/VPN, Steam for friends."));
            GUILayout.Label(Loc.T("2. The other player joins with the room code, IP:port or Steam lobby."));
            GUILayout.Label(Loc.T("3. {0} shows live network diagnostics; Settings can save a diagnostics file.", GetDiagnosticsKeyLabel()));
            GUILayout.Space(4);
            if (GUILayout.Button(Loc.T("Got it"), GUILayout.Height(24)))
            {
                _showOnboarding = false;
                var config = SilksongCoopPlugin.Instance?.OnboardingCompletedConfig;
                if (config != null) config.Value = true;
            }
            GUILayout.EndVertical();
            GUILayout.Space(8);
        }

        private void DrawSaveSharingPanel(SilksongCoopPlugin plugin)
        {
            GUILayout.BeginVertical(Skin.box);
            GUILayout.Label(Loc.T("Progress Sharing"), _styleTitle ?? Skin.label);
            var wrapped = new GUIStyle(Skin.label) { wordWrap = true };
            GUILayout.Label(Loc.T("Choose which progress to share with other players."), wrapped);
            GUILayout.Label(Loc.T("World changes and bench checkpoints can be saved separately from these settings."), wrapped);
            GUILayout.Label(Loc.T("Every player must choose the same options. Change them between sessions."), wrapped);

            var toggleStyle = new GUIStyle(Skin.toggle) { wordWrap = true };
            bool wasEnabled = GUI.enabled;
            var stage = plugin.SessionLifecycle?.CurrentAttempt.Stage;
            GUI.enabled = wasEnabled && (_sessionState?.IsConnected != true &&
                (stage is null or SessionAttemptStage.Idle or SessionAttemptStage.Failed or SessionAttemptStage.Cancelled));
            DrawSaveToggle(plugin.SaveBackupConfirmedConfig, "Save backup", "I made and checked a backup of my save", toggleStyle);
            GUILayout.Label(Loc.T("The mod does not create or verify the backup."), wrapped);
            DrawSaveToggle(plugin.SyncCurrencyConfig, "Currency sharing", "Share rosaries, shell shards and currency rewards from pickups and gameplay", toggleStyle);
            DrawSaveToggle(plugin.SyncInventoryConfig, "Inventory sharing", "Share unlocks, fragments and permanent upgrades", toggleStyle);
            DrawSaveToggle(plugin.SyncQuestFlagsConfig, "Quest flag sharing", "Share only allowlisted PlayerData flags", toggleStyle);
            GUI.enabled = wasEnabled;
            GUILayout.Label(Loc.T("These options do not disable world changes, bench checkpoints, ordinary gameplay, or saves outside the listed categories."), wrapped);

            GUILayout.EndVertical();
            GUILayout.Space(8);
        }

        private static void DrawSaveToggle(BepInEx.Configuration.ConfigEntry<bool>? entry, string title, string label, GUIStyle style)
        {
            if (entry == null) return;
            GUILayout.Label(Loc.T(title));
            bool value = GUILayout.Toggle(entry.Value, Loc.T(label), style);
            if (value != entry.Value) entry.Value = value;
        }

        private void DrawTabBar()
        {
            GUILayout.BeginHorizontal();
            GUILayout.Space(8);
            DrawTabButton(Loc.T("HOST"), Tab.Host);
            DrawTabButton(Loc.T("JOIN"), Tab.Join);
            DrawTabButton(Loc.T("STATUS"), Tab.Status);
            DrawTabButton(Loc.T("SETTINGS"), Tab.Settings);
            GUILayout.Space(8);
            GUILayout.EndHorizontal();
        }

        private void DrawTabButton(string label, Tab tab)
        {
            var style = (_activeTab == tab ? _styleTabActive : _styleTab) ?? Skin.button;
            if (GUILayout.Button(label, style))
            {
                _activeTab = tab;
            }
        }

        // ─── HOST TAB ─────────────────────────────────────────────────────────
        private void DrawHostTab()
        {
            bool isHosting = _sessionState != null && _sessionState.Status == SessionStatus.Hosting;
            bool isConnected = _sessionState != null && _sessionState.IsConnected;

            if (isConnected || isHosting)
            {
                DrawHostingSessionDetails();
            }
            else
            {
                var lifecycle = SilksongCoopPlugin.Instance?.SessionLifecycle;
                bool isCreatingLobby = lifecycle?.CurrentAttempt.Stage == Services.SessionAttemptStage.CreatingLobby;

                GUILayout.Label(Loc.T("START A SESSION"), _styleTitle ?? Skin.label);
                GUILayout.Space(4);
                GUILayout.Label(Loc.T("Host a game for your partner to join"), _styleSubtitle ?? Skin.label);
                GUILayout.Space(12);

                GUI.enabled = !isCreatingLobby;
                if (GUILayout.Button(Loc.T("HOST  Steam  P2P  Lobby"), GUILayout.Height(38)))
                {
                    HostSteamSession();
                }

                GUILayout.Label(Loc.T("Invite friends directly through Steam. Requires Steam running."), _styleSubtitle ?? Skin.label);
                GUILayout.Space(10);

                if (GUILayout.Button(Loc.T("HOST  UDP  (Room Code)"), GUILayout.Height(34)))
                {
                    HostUdpSession();
                }

                GUILayout.Label(Loc.T("Best with Radmin VPN or LAN. Share the full room code with your partner."), _styleSubtitle ?? Skin.label);
                GUI.enabled = true;

                if (isCreatingLobby && lifecycle != null)
                {
                    GUILayout.Space(8);
                    GUILayout.BeginHorizontal(Skin.box);
                    GUILayout.Label(Loc.T("Creating Steam lobby..."), GUILayout.ExpandWidth(true));
                    if (GUILayout.Button(Loc.T("Cancel"), GUILayout.Width(80), GUILayout.Height(22)))
                    {
                        lifecycle.CancelAttempt(lifecycle.CurrentAttempt.Id);
                        _toasts.ShowInfo(Loc.T("Connection cancelled"));
                    }
                    GUILayout.EndHorizontal();
                }
            }
        }

        // ─── JOIN TAB ─────────────────────────────────────────────────────────
        private void DrawJoinTab()
        {
            bool isConnected = _sessionState != null && _sessionState.IsConnected;
            bool isConnecting = _sessionState != null && _sessionState.Status == SessionStatus.Connecting;

            if (isConnected)
            {
                DrawStatusTab(); // Redirect to status if already connected
                return;
            }

            GUILayout.Label(Loc.T("JOIN A SESSION"), _styleTitle ?? Skin.label);
            GUILayout.Space(4);

            // Recent targets are the fastest path back into a session: one click per
            // row, before any text input.
            var recent = _history.GetAll();
            if (recent.Count > 0)
            {
                GUILayout.Label(Loc.T("RECENT"), _styleSubtitle ?? Skin.label);
                int roomNumber = 0;
                foreach (var entry in recent)
                {
                    bool steamEntry = IsSteamLobbyTarget(entry);
                    bool roomEntry = !steamEntry && RoomCodeCodec.TryDecode(entry, out _, out _);
                    string label = roomEntry
                        ? $"{Loc.T("Room Code")} #{++roomNumber}"
                        : steamEntry ? $"[Steam] {entry}" : entry;
                    if (GUILayout.Button(label, GUILayout.Height(24)))
                    {
                        _inputAddressOrCode = roomEntry ? string.Empty : entry;
                        if (steamEntry)
                            JoinSteamSession(entry);
                        else
                            JoinUdpSession(entry);
                    }
                }

                GUILayout.BeginHorizontal();
                GUILayout.FlexibleSpace();
                if (GUILayout.Button(Loc.T("Clear History"), GUILayout.Width(130), GUILayout.Height(18)))
                {
                    _history.Clear();
                    _toasts.ShowInfo(Loc.T("History cleared"));
                }
                GUILayout.EndHorizontal();

                SilksongSkin.DrawDivider(1f, 6f, 6f);
                GUILayout.Label(Loc.T("OR ENTER AN ADDRESS"), _styleSubtitle ?? Skin.label);
            }
            else
            {
                GUILayout.Label(Loc.T("Enter the host's IP:port or Room Code"), _styleSubtitle ?? Skin.label);
            }

            GUILayout.Space(8);

            // Input field with placeholder
            GUILayout.BeginHorizontal();
            GUILayout.Label(Loc.T("Address:"), GUILayout.Width(60));

            // BUG-U1: single named TextField for BOTH empty and non-empty states. The old
            // code switched to an unnamed GUILayout.TextField as soon as the value became
            // non-empty, which dropped keyboard focus after the first typed character.
            var fieldRect = GUILayoutUtility.GetRect(0f, 10000f, 24f, 24f);
            GUI.SetNextControlName("CoopAddrField");
            _inputAddressOrCode = GUI.TextField(fieldRect, _inputAddressOrCode, Skin.textField);

            if (string.IsNullOrEmpty(_inputAddressOrCode) && GUI.GetNameOfFocusedControl() != "CoopAddrField")
            {
                // Draw placeholder text on top of the empty, unfocused field
                GUI.color = SilksongSkin.TextMuted;
                GUI.Label(fieldRect, Loc.T("192.168.1.5:7777 or SK-..."), _placeholderStyle ?? Skin.textField);
                GUI.color = Color.white;
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(10);

            // Connect buttons
            var lifecycle = SilksongCoopPlugin.Instance?.SessionLifecycle;
            var currentAttempt = lifecycle?.CurrentAttempt ?? default;
            bool isResolving = currentAttempt.Stage == Services.SessionAttemptStage.ResolvingAddress;
            bool canConnect = !isConnecting && !string.IsNullOrWhiteSpace(_inputAddressOrCode);

            if (isResolving && lifecycle != null)
            {
                GUILayout.BeginHorizontal(Skin.box);
                GUILayout.Label(Loc.T("Resolving {0}...", currentAttempt.Address ?? ""), GUILayout.ExpandWidth(true));
                if (GUILayout.Button(Loc.T("Cancel"), GUILayout.Width(80), GUILayout.Height(22)))
                {
                    lifecycle.CancelAttempt(currentAttempt.Id);
                    _toasts.ShowInfo(Loc.T("Connection cancelled"));
                }
                GUILayout.EndHorizontal();
                GUILayout.Space(6);
            }

            GUI.enabled = canConnect;
            if (GUILayout.Button(Loc.T("JOIN  via  IP / Code"), GUILayout.Height(32)))
            {
                JoinUdpSession(_inputAddressOrCode);
            }
            if (GUILayout.Button(Loc.T("JOIN  via  Steam  ID"), GUILayout.Height(32)))
            {
                JoinSteamSession(_inputAddressOrCode);
            }

            GUI.enabled = true;

            // Paste from clipboard button
            GUILayout.Space(4);
            if (GUILayout.Button(Loc.T("Paste from Clipboard"), GUILayout.Height(22)))
            {
                _inputAddressOrCode = GUIUtility.systemCopyBuffer;
                _toasts.ShowInfo(Loc.T("Pasted from clipboard"));
            }
        }

        private void DrawHostingSessionDetails()
        {
            GUILayout.Label(
                _sessionState != null && _sessionState.Role == SessionRole.Host
                    ? Loc.T("YOUR SESSION")
                    : Loc.T("SESSION"),
                _styleTitle ?? Skin.label);
            GUILayout.Space(4);

            // The room code is the only thing the partner needs on the UDP path;
            // keep it in a large, one-click copy block instead of a small row.
            if (!string.IsNullOrEmpty(_currentRoomCode))
            {
                GUILayout.Label(Loc.T("SHARE THIS CODE"), _styleSubtitle ?? Skin.label);
                GUILayout.BeginVertical(Skin.box);
                GUILayout.Label($"<color=#D4A843><b>{_currentRoomCode}</b></color>");
                if (GUILayout.Button(Loc.T("COPY CODE"), GUILayout.Height(30)))
                {
                    CopyToClipboard(_currentRoomCode);
                }
                GUILayout.EndVertical();
                GUILayout.Label($"<color=#ffaa44><i>{Loc.T("Share the room code (with secret): it authenticates the session. Direct IP:port has no shared-secret barrier and should only be used with trusted peers on a private network.")}</i></color>");
            }

            if (!string.IsNullOrEmpty(_currentHostAddress))
            {
                GUILayout.BeginHorizontal();
                GUILayout.Label(Loc.T("<b>Address:</b>"), GUILayout.Width(70));
                GUILayout.Label($"<color=#D4A843><b>{_currentHostAddress}</b></color>");
                DrawCopyButton(_currentHostAddress, Loc.T("Copy"));
                GUILayout.EndHorizontal();
            }

            if (_sessionState != null && _sessionState.SteamLobbyId.HasValue)
            {
                GUILayout.Space(4);
                GUILayout.BeginHorizontal();
                GUILayout.Label(Loc.T("<b>Steam Lobby:</b>"), GUILayout.Width(90));
                GUILayout.Label($"{_sessionState.SteamLobbyId.Value}");
                DrawCopyButton(_sessionState.SteamLobbyId.Value.ToString(), Loc.T("Copy"));
                GUILayout.EndHorizontal();
            }

            if (_steamTransport != null && _sessionState != null &&
                _sessionState.Role == SessionRole.Host && _sessionState.SteamLobbyId.HasValue)
            {
                GUILayout.Space(8);
                if (GUILayout.Button(Loc.T("Invite Steam Friends..."), GUILayout.Height(30)))
                {
                    _steamTransport.OpenInviteDialog();
                    _toasts.ShowInfo(Loc.T("Steam invite dialog opened"));
                }
            }

            GUILayout.Space(8);
            DrawDisconnectButton();
        }

        // ─── STATUS TAB ───────────────────────────────────────────────────────
        private void DrawStatusTab()
        {
            bool isConnected = _sessionState != null && _sessionState.IsConnected;
            bool isHosting = _sessionState != null && _sessionState.Status == SessionStatus.Hosting;

            if (!isConnected && isHosting)
            {
                DrawHostingSessionDetails();
                return;
            }

            if (!isConnected)
            {
                GUILayout.Label(Loc.T("NOT CONNECTED"), _styleTitle ?? Skin.label);
                GUILayout.Space(6);
                GUILayout.Label(Loc.T("Start or join a session to see connection details."), _styleSubtitle ?? Skin.label);
                return;
            }

            // Connection status
            GUILayout.Label(Loc.T("SESSION STATUS"), _styleTitle ?? Skin.label);
            GUILayout.Space(4);

            // Status indicator
            GUILayout.BeginHorizontal();
            DrawStatusDot();
            GUILayout.Label(GetStatusDisplay(), GUILayout.ExpandWidth(true));
            GUILayout.EndHorizontal();

            GUILayout.Space(4);

            // Role
            if (_sessionState == null) return;
            string role = _sessionState.Role == SessionRole.Host ? Loc.T("Player 1 (Host)") : Loc.T("Player 2 (Client)");
            GUILayout.Label(Loc.T("<b>Role:</b>  {0}", role));

            // Peer
            string peerName = _sessionState.RemotePeerId?.ToString() ?? Loc.T("Unknown");
            GUILayout.Label(Loc.T("<b>Partner:</b>  {0}", peerName));

            // Scene presence is the gate for every position-based sync path; showing it
            // here makes "partner is invisible / hits do nothing" immediately diagnosable.
            var peerId = _sessionState.RemotePeerId;
            bool sameScene = peerId.HasValue &&
                             SilksongCoopPlugin.Instance?.CloneSpawner?.IsRemotePeerInScene(peerId.Value) == true;
            GUILayout.Label(sameScene
                ? Loc.T("<b>Partner scene:</b>  same room")
                : Loc.T("<b>Partner scene:</b>  other room / loading"));

            bool partnerAlive = SilksongCoopPlugin.Instance?.DeathCoordinator?.IsPartnerAlive ?? true;
            GUILayout.Label(partnerAlive
                ? Loc.T("<b>Partner state:</b>  alive")
                : Loc.T("<b>Partner state:</b>  dead / spectating"));

            // The peer registry becomes meaningful when a multi-peer transport lands.
            // Keep the single-player Status tab unchanged and only list extra peers.
            var peerRecords = _sessionState.Peers.Peers;
            if (peerRecords.Count > 1)
            {
                GUILayout.Space(4);
                GUILayout.Label(Loc.T("<b>Connected peers:</b>  {0}", peerRecords.Count));
                for (int i = 0; i < peerRecords.Count; i++)
                {
                    var peerRecord = peerRecords[i];
                    string state = peerRecord.State switch
                    {
                        PeerState.Connecting => Loc.T("Connecting"),
                        PeerState.Authenticated => Loc.T("Authenticated"),
                        _ => Loc.T("Ready")
                    };
                    bool peerAlive =
                        SilksongCoopPlugin.Instance?.DeathCoordinator?.IsRemotePeerAlive(peerRecord.Peer) ?? true;
                    string suffix = peerAlive ? string.Empty : $" — {Loc.T("DEAD")}";
                    GUILayout.Label($"  {peerRecord.Peer.DisplayName} — {state}{suffix}");
                }
            }

            if (peerId.HasValue &&
                SilksongCoopPlugin.Instance?.CloneSpawner != null &&
                SilksongCoopPlugin.Instance.CloneSpawner.TryGetInterpolationDelayMs(peerId.Value, out float interpDelay))
            {
                GUILayout.Label(Loc.T("<b>Interpolation:</b>  {0:F0} ms behind", interpDelay));
            }

            // Session duration
            float sessionTime = _diagnostics.SessionDuration;
            if (sessionTime > 0)
            {
                GUILayout.Label(Loc.T("<b>Session:</b>  {0}", FormatSessionTime(sessionTime)));
            }

            GUILayout.Space(8);
            SilksongSkin.DrawDivider(1f, 2f, 4f);

            // Network quality
            GUILayout.Label(Loc.T("NETWORK"), _styleTitle ?? Skin.label);
            GUILayout.Space(4);

            int rtt = _sessionState.RoundTripTimeMs;
            string rttColor = rtt <= 0 ? "#998877" : rtt < 50 ? "#66DD66" : rtt < 150 ? "#DDDD66" : "#DD6666";
            string rttText = rtt > 0 ? $"{rtt} ms" : Loc.T("n/a");

            GUILayout.BeginHorizontal();
            GUILayout.Label(Loc.T("<b>Ping:</b>  <color={0}>{1}</color>", rttColor, rttText), GUILayout.Width(180));
            DrawPingBars(rtt);
            GUILayout.EndHorizontal();

            float tickHz = SilksongCoopPlugin.Instance?.CurrentTickHz ?? 0f;
            if (tickHz > 0f)
            {
                GUILayout.Label(Loc.T("<b>Tick rate:</b>  {0:F0} Hz (adaptive)", tickHz));
            }

            // Packet stats
            long sent = _sessionState.SentPackets;
            long recv = _sessionState.ReceivedPackets;
            GUILayout.Label(Loc.T("<b>Packets:</b>  ↑ {0}  ↓ {1}", sent, recv));
            if (_diagnostics.RejectedPackets > 0)
            {
                GUILayout.Label(Loc.T("<b>Rejected:</b>  <color=#DD6666>{0}</color> (malformed or wrong peer)", _diagnostics.RejectedPackets));
            }

            // Bandwidth
            long bwOut = _diagnostics.BytesOutPerSecond;
            long bwIn = _diagnostics.BytesInPerSecond;
            GUILayout.Label(Loc.T("<b>Bandwidth:</b>  ↑ {0}/s  ↓ {1}/s", FormatBandwidth(bwOut), FormatBandwidth(bwIn)));

            // Packet loss
            float loss = _diagnostics.PacketLossPercent;
            if (loss > 0.1f)
            {
                string lossColor = loss < 2f ? "#DDDD66" : "#DD6666";
                GUILayout.Label(Loc.T("<b>Packet Loss:</b>  <color={0}>{1:F1}%</color>", lossColor, loss));
            }

            GUILayout.Space(8);
            SilksongSkin.DrawDivider(1f, 2f, 4f);

            // Host address (if hosting)
            if (!string.IsNullOrEmpty(_currentRoomCode))
            {
                GUILayout.BeginHorizontal();
                GUILayout.Label(Loc.T("<b>Room Code:</b>  {0}", _currentRoomCode), GUILayout.ExpandWidth(true));
                DrawCopyButton(_currentRoomCode, Loc.T("Copy"));
                GUILayout.EndHorizontal();
            }

            if (!string.IsNullOrEmpty(_currentHostAddress))
            {
                GUILayout.BeginHorizontal();
                GUILayout.Label(Loc.T("<b>Your Address:</b>  {0}", _currentHostAddress), GUILayout.ExpandWidth(true));
                DrawCopyButton(_currentHostAddress, Loc.T("Copy"));
                GUILayout.EndHorizontal();
            }

            // BUG-N11: hosting switches the active tab to STATUS, so the Steam invite button
            // (only drawn on the HOST tab) became unreachable right after the lobby was
            // created — the toast told the user to "use Invite Friends" but there was no
            // button on screen. Surface lobby sharing on the status tab too.
            if (_sessionState.SteamLobbyId.HasValue && _steamTransport != null)
            {
                GUILayout.Space(4);
                GUILayout.BeginHorizontal();
                GUILayout.Label(Loc.T("<b>Steam Lobby:</b>  {0}", _sessionState.SteamLobbyId.Value), GUILayout.ExpandWidth(true));
                DrawCopyButton(_sessionState.SteamLobbyId.Value.ToString(), Loc.T("Copy"));
                GUILayout.EndHorizontal();

                if (_sessionState.Role == SessionRole.Host)
                {
                    if (GUILayout.Button(Loc.T("Invite Steam Friends..."), GUILayout.Height(24)))
                    {
                        _steamTransport.OpenInviteDialog();
                        _toasts.ShowInfo(Loc.T("Steam invite dialog opened"));
                    }
                }
            }

            GUILayout.Space(12);
            DrawDisconnectButton();
        }

        // ─── SETTINGS TAB ─────────────────────────────────────────────────────
        private void DrawSettingsTab()
        {
            GUILayout.Label(Loc.T("SETTINGS"), _styleTitle ?? Skin.label);
            GUILayout.Space(6);

            var plugin = SilksongCoopPlugin.Instance;
            if (plugin == null)
            {
                GUILayout.Label(Loc.T("Plugin not initialized."), _styleSubtitle ?? Skin.label);
                return;
            }

            // Language
            GUILayout.Label(Loc.T("<b>Language</b>"));
            GUILayout.BeginHorizontal();
            DrawLanguageButton(Loc.T("Auto"), "Auto");
            DrawLanguageButton(Loc.T("English"), "English");
            DrawLanguageButton(Loc.T("Russian"), "Russian");
            GUILayout.EndHorizontal();
            GUILayout.Label(Loc.T("Language changes apply immediately."), _styleSubtitle ?? Skin.label);
            GUILayout.Label(
                Loc.T("Active language: {0}", Loc.Current == CoopLanguage.Russian ? "Русский" : "English"),
                _styleSubtitle ?? Skin.label);

            GUILayout.Space(10);

            // Tick rate
            GUILayout.Label(Loc.T("<b>Network Tick Rate</b>"));
            GUILayout.BeginHorizontal();
            int tickRate = plugin.TickRateHzConfig?.Value ?? 30;
            int newTickRate = (int)GUILayout.HorizontalSlider(tickRate, 20, 60, GUILayout.ExpandWidth(true));
            GUILayout.Label(Loc.T("{0} Hz", newTickRate), GUILayout.Width(50));
            GUILayout.EndHorizontal();
            if (newTickRate != tickRate && plugin.TickRateHzConfig != null)
            {
                plugin.TickRateHzConfig.Value = newTickRate;
                _qualityPresets?.MarkAsCustom();
            }
            GUILayout.Label(Loc.T("Higher = smoother but more bandwidth (20-60 Hz)"), _styleSubtitle ?? Skin.label);

            GUILayout.Space(10);

            // UDP port
            GUILayout.Label(Loc.T("<b>Default UDP Port</b>"));
            GUILayout.BeginHorizontal();
            int port = plugin.DefaultUdpPortConfig?.Value ?? 7777;
            if (!_udpPortInputInitialized)
            {
                _udpPortInput = port.ToString();
                _udpPortInputInitialized = true;
            }

            // Keep an editable buffer. Re-reading the config into the TextField every
            // frame made the field impossible to type into (issue #1 / #2).
            GUI.SetNextControlName("CoopUdpPort");
            string editedPort = GUILayout.TextField(_udpPortInput, GUILayout.Width(80));
            bool portFocused = GUI.GetNameOfFocusedControl() == "CoopUdpPort";
            if (portFocused)
            {
                _udpPortInput = editedPort;
            }

            if (int.TryParse(editedPort, out int newPort) && newPort >= 1024 && newPort <= 65535)
            {
                if (newPort != port && plugin.DefaultUdpPortConfig != null)
                {
                    plugin.DefaultUdpPortConfig.Value = newPort;
                }
            }
            else if (!portFocused)
            {
                _udpPortInput = port.ToString();
            }

            GUILayout.Label("(1024–65535)", _styleSubtitle ?? Skin.label);
            GUILayout.EndHorizontal();

            GUILayout.Space(10);

            // Player 2 hue shift
            GUILayout.Label(Loc.T("<b>Player 2 Color</b>"));
            GUILayout.BeginHorizontal();
            float hue = plugin.Player2HueShiftConfig?.Value ?? 0.58f;
            float newHue = GUILayout.HorizontalSlider(hue, 0f, 1f, GUILayout.ExpandWidth(true));
            // Preview color swatch
            var previewRect = GUILayoutUtility.GetRect(24, 24);
            if (Event.current.type == EventType.Repaint)
            {
                Color swatch = Color.HSVToRGB(newHue, 0.65f, 0.85f);
                GUI.DrawTexture(previewRect, SilksongSkin.WhitePixel);
                GUI.color = swatch;
                GUI.DrawTexture(new Rect(previewRect.x + 2, previewRect.y + 2, previewRect.width - 4, previewRect.height - 4), SilksongSkin.WhitePixel);
                GUI.color = Color.white;
            }
            GUILayout.EndHorizontal();
            if (Math.Abs(newHue - hue) > 0.001f && plugin.Player2HueShiftConfig != null)
            {
                plugin.Player2HueShiftConfig.Value = newHue;
                plugin.RefreshLocalVisuals(_sessionState != null && _sessionState.Role == SessionRole.Client);
            }
            GUILayout.Label(Loc.T("Shift the hue of Player 2's cloak color"), _styleSubtitle ?? Skin.label);

            GUILayout.Space(10);

            // Dash trail toggle
            GUILayout.Label(Loc.T("<b>Player 2 Dash Trail</b>"));
            bool trailEnabled = plugin.EnablePlayer2DashTrailConfig?.Value ?? true;
            bool newTrail = GUILayout.Toggle(trailEnabled, Loc.T("Enable cyan dash trail for Player 2"));
            if (newTrail != trailEnabled && plugin.EnablePlayer2DashTrailConfig != null)
            {
                plugin.EnablePlayer2DashTrailConfig.Value = newTrail;
                _qualityPresets?.MarkAsCustom();
            }

            GUILayout.Space(10);

            // Revive cooldown
            GUILayout.Label(Loc.T("<b>Revive Cooldown</b>"));
            GUILayout.BeginHorizontal();
            float reviveCd = plugin.ReviveCooldownConfig?.Value ?? 20f;
            float newReviveCd = GUILayout.HorizontalSlider(reviveCd, 15f, 30f, GUILayout.ExpandWidth(true));
            GUILayout.Label(Loc.T("{0:F0}s", newReviveCd), GUILayout.Width(40));
            GUILayout.EndHorizontal();
            if (Math.Abs(newReviveCd - reviveCd) > 0.1f && plugin.ReviveCooldownConfig != null)
            {
                plugin.ReviveCooldownConfig.Value = newReviveCd;
                if (plugin.DeathCoordinator != null)
                {
                    plugin.DeathCoordinator.ReviveCooldownDuration = Math.Clamp(newReviveCd, 15f, 30f);
                }
            }
            GUILayout.Label(Loc.T("Time before solo-death revive (15–30 seconds)"), _styleSubtitle ?? Skin.label);

            GUILayout.Space(16);
            SilksongSkin.DrawDivider(1f, 4f, 4f);

            // Diagnostics bundle: log tail + session/network/config snapshot in one file.
            GUILayout.Label(Loc.T("<b>Diagnostics</b>"));
            if (GUILayout.Button(Loc.T("Save Diagnostics File"), GUILayout.Height(24)))
            {
                try
                {
                    string path = DiagnosticsBundle.Save(plugin);
                    _toasts.ShowSuccess(Loc.T("Diagnostics saved: {0}", path), 4f);
                }
                catch (Exception ex)
                {
                    SilksongCoopPlugin.LogWarn($"[Diagnostics] Failed to save bundle: {ex.Message}");
                    _toasts.ShowError(Loc.T("Could not save diagnostics: {0}", ex.Message), 4f);
                }
            }
            GUILayout.Label(Loc.T("Writes BepInEx/SilksongCoop-diagnostics/ with the log tail, session state and config."),
                _styleSubtitle ?? Skin.label);

            GUILayout.Space(8);
            if (GUILayout.Button(Loc.T("Show the first-run guide again"), GUILayout.Height(22)))
            {
                _showOnboarding = true;
                if (plugin.OnboardingCompletedConfig != null) plugin.OnboardingCompletedConfig.Value = false;
                _toasts.ShowInfo(Loc.T("First-run guide enabled."));
            }

            GUILayout.Space(12);

            // Info
            GUILayout.Label($"<color=#998877>Silksong Co-op Mod v{SilksongCoopPlugin.PluginVersion}</color>", _styleSubtitle ?? Skin.label);
        }

        private void DrawLanguageButton(string label, string configValue)
        {
            var plugin = SilksongCoopPlugin.Instance;
            bool active = string.Equals(plugin?.LanguageConfig?.Value, configValue, StringComparison.OrdinalIgnoreCase);
            var style = (active ? _styleTabActive : _styleTab) ?? Skin.button;
            if (GUILayout.Button(label, style, GUILayout.Height(24)) && plugin?.LanguageConfig != null)
            {
                plugin.LanguageConfig.Value = configValue;
                plugin.ApplyUiLanguage();
            }
        }

        #endregion // Main Window and Tab Drawing
    }
}
