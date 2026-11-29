# Hollow Knight: Silksong Co-op

![Version](https://img.shields.io/badge/Version-4.0.1-success)
[![CI](https://github.com/Nirok85/silksong-coop-mod/actions/workflows/ci.yml/badge.svg)](https://github.com/Nirok85/silksong-coop-mod/actions/workflows/ci.yml)

[Русская версия](README.ru.md) · [Download stable v4.0.1](https://github.com/Nirok85/silksong-coop-mod/releases/tag/v4.0.1) · [Try v4.0.3-beta.2](https://github.com/Nirok85/silksong-coop-mod/releases/tag/v4.0.3-beta.2)

Explore Pharloom together in a two-player co-op mod for the Steam PC version of Silksong. Fight enemies together and share currency, upgrades, and inventory unlocks. Each player manages their own health, silk, and equipped gear.

## Compatibility & Verification Disclaimers

All players must use matching game and mod versions:
- **Published mod version:** 4.0.1 using [protocol v12](docs/protocol-v12.md). Development builds are **4.0.3** and use [v14](docs/protocol-v14.md). The full development archive is `SilksongCoop_v4.0.3.zip`. Update every peer together.
- **Game compatibility:** Hollow Knight: Silksong Steam PC release. See [game compatibility](docs/game-compatibility.md) for game assembly requirements and runtime compatibility checks.
- The 4.0.3 candidate passed a local UDP test with two game clients on Windows. Both peers reached Ready, shared an unlock, and recovered the wallet after reconnecting. Live Steam P2P, the full scene and revive matrix, and the visual menu pass remain open. See [testing](docs/testing.md#candidate-verification).

## Installation & Updates

- **Windows x64 (Full package):** Close the game and extract `SilksongCoop_v4.0.1.zip` into the game installation folder. BepInEx 5.4.21 is included. Keep `winhttp.dll` next to the game executable.
- **Existing BepInEx 5.4.x install:** Download `SilksongCoop_v4.0.1_plugin-only.zip` and place the mod DLLs in `BepInEx/plugins/SilksongCoop/`. On Linux or macOS, use the BepInEx loader appropriate for your platform.
- **Existing settings:** Back up `BepInEx/config/com.silksong.coop.cfg` before updating from the published v4.0.1 archives. The published full ZIP contains that active file. Packages built from the current source include only `com.silksong.coop.cfg.example` in the plugin folder.

Launch Silksong through Steam, load a save, and press **F10** to open the mod menu.

## Network Requirements & How to Play

- For **Steam P2P**, launch the game through Steam. Open **Host** → **HOST Steam P2P Lobby** → **Invite Steam Friends…**. Your partner accepts the invite in Steam. Enable the Steam Overlay to open the in-game invite dialog. Steam P2P handles NAT traversal.
- **Direct UDP (LAN, VPN, or Port Forwarding):** Open **Host** → **HOST UDP (Room Code)** and copy the room code. Your partner opens **Join**, enters the code, and selects **JOIN via IP / Code**.
  - Default port: `7777/UDP`.
  - The host must allow inbound UDP traffic on the configured port in their firewall.
  - When playing over the internet without a VPN, forward that UDP port on the host's router. For local testing, use the host's LAN address or a room code that advertises it.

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
- **Opt out of quest sync:** To turn off the exchange of quest flags, set `SyncQuestFlags = false` under `[Gameplay]` in `BepInEx/config/com.silksong.coop.cfg`:
  ```ini
  [Gameplay]
  SyncQuestFlags = false
  ```

## Gameplay Mechanics and Limits

- A fallen player enters spectator mode. After 20 seconds by default, they revive near a living partner in the same room if a safe spot is available. Otherwise they return to their bench. If both players fall, they respawn at the last bench.
- Steam sessions with three or more players are experimental and not verified in this release. UDP is designed for two players. Certain scripted doors and boss phases can diverge between peers.

## Troubleshooting

- **F10 menu does not appear:** Check `BepInEx/LogOutput.log` for plugin startup messages and errors.
- **Steam invite fails:** Ensure the game was launched through Steam and the Steam Overlay is enabled.
- **UDP connection fails.** Check the room code and verify that the firewall and any router forwarding rule use the host's configured UDP port. If you use a VPN, verify that both players are connected.
- **Uninstall:** Close the game and delete the `BepInEx/plugins/SilksongCoop/` directory.

## Project Links

[Documentation map](docs/README.md) · [Changelog](CHANGELOG.md) · [Architecture](docs/architecture.md) · [Testing](docs/testing.md) · [Game compatibility](docs/game-compatibility.md) · [Build and release](docs/RELEASING.md) · [Security policy](SECURITY.md)

Unofficial fan mod. [MIT license](LICENSE) · [Third-party notices](THIRD-PARTY-NOTICES.md)

The [testing guide](docs/testing.md) describes the development soak and the separate requirements for verification in game.
