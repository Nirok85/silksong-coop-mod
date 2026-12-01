# Hollow Knight: Silksong Co-op

![Version](https://img.shields.io/badge/Beta-4.0.4--beta.1-orange)
[![Core and Mod CI status](https://github.com/Nirok85/silksong-coop-mod/actions/workflows/ci.yml/badge.svg)](https://github.com/Nirok85/silksong-coop-mod/actions/workflows/ci.yml)

[Русская версия](README.ru.md)

Explore Pharloom together in a two-player co-op mod for the Steam PC version of Silksong. Fight enemies together and choose which progress to share. Each player manages their own health, silk, and equipped gear.

## Compatibility and status

Use the same mod release on every client. The handshake compares the wire protocol and Unity game version (`Application.version`). Steam also compares the mod version. Steam Build ID is recorded for diagnostics and recorded in stable build CI. Direct UDP supports two players. Steam 3+ is experimental. See the [verification table](#verification-by-layer) for tested operating systems, transports and remaining checks.

| Channel | Version | Wire protocol | Package |
| --- | --- | --- | --- |
| Stable | v4.0.1 · `3df307fa0393` | [v12](docs/protocol-v12.md) | [Stable downloads](https://github.com/Nirok85/silksong-coop-mod/releases/tag/v4.0.1) |
| Beta | v4.0.4-beta.1 · `2603463b5d46` | [v15](docs/protocol-v15.md) | [Beta downloads](https://github.com/Nirok85/silksong-coop-mod/releases/tag/v4.0.4-beta.1) |
| Development | **4.0.4** | [v15](docs/protocol-v15.md) | Built from the current source tree as `SilksongCoop_v4.0.4.zip` |

Change versions together. If you roll back, reinstall the same earlier release on each client and restore the corresponding save backup if needed.

## Verification by layer

| Layer | Result | Date and revision | Scope |
| --- | --- | --- | --- |
| Stable v4.0.1 archives | Published · protocol v12 | 2026-11-22 · `3df307fa03939ab3048bce4a4f4073c0cf7e6724` | Downloaded full Windows and plugin-only ZIPs. Both matched their published hashes. Their DLLs report build commit `6c4efc997283e9a76bc31ce279cbc4d02137bce9` and the full ZIP includes an active config. |
| Beta v4.0.4-beta.1 | Published prerelease · protocol v15 | 2026-12-01 · [2603463b5d46](https://github.com/Nirok85/silksong-coop-mod/commit/2603463b5d4665e339057be6f660659256670d4e) | Release notes report preflight against Steam build 22479045 on Linux. See [tagged beta evidence](docs/testing.md#current-beta). |
| Historical Core and adapter baseline | 1,916 xUnit tests, 138 adapter checks and network smoke passed | 2026-12-01 · 4.0.4 working tree based on `fb697f344c70f12e3727137df97211cfb096ca6e` | Linux, .NET 8. Includes real UDP loopback and selected Unity integration code compiled against shims. |
| Historical Mod and game binding baseline | Release build passed with zero warnings and errors. 41 method bindings and 7 fields verified. | 2026-12-01 · Same 4.0.4 working tree | Linux with installed Steam build 22479045. |
| Two-client game smoke | Ready, inventory unlock and wallet recovery observed | 2026-11-29 · Historical 4.0.3 candidate working tree. Exact SHA unavailable. | Two Windows clients, Silksong 1.0.30000, UDP loopback, disposable saves in `Tut_01`. Historical candidate evidence. |
| Historical development installation | Three ZIPs passed layout, hash, DLL/PDB and config-preservation checks | 2026-12-01 · Same 4.0.4 working tree | Windows x64 full, plugin-only and Thunderstore packages. |
| Live Steam P2P, LAN/VPN, scene, save and installation matrix | Pending for v4.0.4-beta.1 | Tagged at `2603463b5d46` | See the [stable release matrix](docs/release-checklist.md#required-stable-release-matrix). Three-plus Steam remains experimental. |

The installation guide covers Windows x64 with the bundled loader and Linux or macOS with platform-specific BepInEx. The runtime evidence above is specific to the tested configurations. On pull requests and beta tags, check **Mod build status** to see whether the protected runner compiled the mod. A successful game-backed build is required on stable tags.

## Installation & Updates

The filenames below are for stable. For beta, download the corresponding archive from the [v4.0.4-beta.1 release](https://github.com/Nirok85/silksong-coop-mod/releases/tag/v4.0.4-beta.1). To build the current source tree, follow the [build guide](docs/RELEASING.md).

- **Windows x64 (Full package):** Close the game and extract `SilksongCoop_v4.0.1.zip` into the game installation folder. BepInEx 5.4.21 is included. Keep `winhttp.dll` next to the game executable.
- **Existing BepInEx 5.4.x install:** Download `SilksongCoop_v4.0.1_plugin-only.zip` and place the mod DLLs in `BepInEx/plugins/SilksongCoop/`. On Linux or macOS, use the BepInEx loader appropriate for your platform.
- **Existing settings:** Back up `BepInEx/config/com.silksong.coop.cfg` before updating from the published v4.0.1 archives. The published full ZIP contains that active file. Packages built from the current source include only `com.silksong.coop.cfg.example` in the plugin folder.

**Updating:** With the game closed, move the previous `SilksongCoop` plugin folder outside `BepInEx/plugins/`. Check for loose `SilksongCoop.Mod.dll` and `SilksongCoop.Core.dll` from older installs inside the plugins tree. Move those copies out too. Install both DLLs from the same archive, and keep the active configuration in `BepInEx/config/`. See the [archive installation guide](assets/INSTALL.txt).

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

In v15, currency (rosaries, shell shards and currency rewards), inventory (unlocks, fragments and permanent upgrades), and allowlisted quest flags are off by default. Choose matching options under **F10 → Settings → Progress Sharing**. Before your first session, confirm that you made and checked a save backup. The mod only records your acknowledgment.

World state, enemies, bench checkpoints, ordinary gameplay, and native save fields outside those categories can change with any sharing settings. Older releases use their original sharing behavior. Play with people you trust. Use a disposable save or [make a backup](SECURITY.md#save-protection).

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
