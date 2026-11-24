# Hollow Knight: Silksong Co-op

![Version](https://img.shields.io/badge/Version-4.0.1-success)
[![CI](https://github.com/Nirok85/silksong-coop-mod/actions/workflows/ci.yml/badge.svg)](https://github.com/Nirok85/silksong-coop-mod/actions/workflows/ci.yml)

[Русская версия](README.ru.md) · [Download v4.0.1](https://github.com/Nirok85/silksong-coop-mod/releases/tag/v4.0.1)

Explore Pharloom together in a two-player co-op mod for the Steam PC version of Silksong. Fight enemies together and share currency, upgrades, and inventory unlocks. Each player manages their own health, silk, and equipped gear.

## Compatibility & Verification Disclaimers

All players must use matching game and mod versions:
- **Mod version:** 4.0.1 using [protocol v12](docs/protocol-v12.md). Update every peer together.
- **Game compatibility:** Hollow Knight: Silksong Steam PC release. See [game compatibility](docs/game-compatibility.md) for game assembly requirements and runtime compatibility checks.
- **Verification status:** In-game menu visual appearance and co-op gameplay in real Steam sessions remain unverified for this release. Steam sessions with 3–4 players, scene transitions, and in-game revives remain experimental and open for community verification.

## Installation & Updates

- **Windows x64 (Full package):** Close the game and extract `SilksongCoop_v4.0.1.zip` into the game installation folder. BepInEx 5.4.21 is included. Keep `winhttp.dll` next to the game executable.
- **Existing BepInEx 5.4.x install:** Download `SilksongCoop_v4.0.1_plugin-only.zip` and place the mod DLLs in `BepInEx/plugins/SilksongCoop/`. On Linux or macOS, use the BepInEx loader appropriate for your platform.
- **Configuration upgrade preservation:** Release packages bundle a configuration template at `BepInEx/plugins/SilksongCoop/com.silksong.coop.cfg.example`. Upgrading by extracting new archives preserves your existing active configuration at `BepInEx/config/com.silksong.coop.cfg` without overwriting custom keybinds or settings.

Launch Silksong through Steam, load a save, and press **F10** to open the mod menu.

## Network Requirements & How to Play

- **Steam P2P (Recommended for internet play):** Open **Host** → **HOST Steam P2P Lobby** → **Invite Steam Friends…**. Your partner accepts the invite in Steam chat. Steam P2P handles NAT traversal automatically. Both players must launch the game through Steam with the Steam Overlay enabled.
- **Direct UDP (LAN, VPN, or Port Forwarding):** Open **Host** → **HOST UDP (Room Code)** and copy the room code. Your partner opens **Join**, enters the code, and selects **JOIN via IP / Code**.
  - Default port: `7777/UDP`.
  - The host must allow inbound UDP traffic on port 7777 in their firewall.
  - When playing over the internet without a VPN, the host must configure UDP port forwarding on port 7777 on their router. Verify NAT loopback if testing on the same local network.

### Hotkeys
- **F10**: Toggle co-op menu
- **F9**: Toggle spectator camera follow
- **F11**: Toggle network diagnostics overlay

Keybinds and gameplay options can be configured in `BepInEx/config/com.silksong.coop.cfg`.

## Save File Protection & Trust Model

Silksong Co-op uses a direct peer-to-peer architecture without dedicated servers.
- **Peer state mutation:** Connected peers influence shared currency, inventory, and allowlisted quest flags. The game automatically saves these modifications to disk.
- **Play only with trusted peers:** Only host or join sessions with players you trust.
- **Save backups:** We strongly urge players to back up their save directory (`%USERPROFILE%\AppData\LocalLow\Team Cherry\Hollow Knight Silksong\`) before multiplayer sessions.
- **Opt out of quest sync:** To prevent quest progression and story flags from being modified by peers, set `SyncQuestFlags = false` under `[Gameplay]` in `BepInEx/config/com.silksong.coop.cfg`:
  ```ini
  [Gameplay]
  SyncQuestFlags = false
  ```

## Gameplay Mechanics and Limits

- A fallen player enters spectator mode and revives beside their partner in the same room after 20 seconds by default. If both players fall, they respawn at the last bench.
- Steam sessions with three or more players are experimental and not verified in this release. UDP is designed for two players. Certain scripted doors and boss phases can diverge between peers.

## Troubleshooting

- **F10 menu does not appear:** Check `BepInEx/LogOutput.log` for plugin startup messages and errors.
- **Steam invite fails:** Ensure the game was launched through Steam and the Steam Overlay is enabled.
- **UDP connection fails:** Check the room code, verify the host firewall permits `7777/UDP`, and check router port forwarding or VPN connection.
- **Uninstall:** Close the game and delete the `BepInEx/plugins/SilksongCoop/` directory.

## Project Links

[Documentation map](docs/README.md) · [Changelog](CHANGELOG.md) · [Architecture](docs/architecture.md) · [Testing](docs/testing.md) · [Game compatibility](docs/game-compatibility.md) · [Build and release](docs/RELEASING.md) · [Security policy](SECURITY.md)

Unofficial fan mod. [MIT license](LICENSE) · [Third-party notices](THIRD-PARTY-NOTICES.md)

The [testing guide](docs/testing.md) describes the development soak and the separate requirements for verification in game.
