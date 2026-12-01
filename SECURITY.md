# Security Policy

## Supported Versions

| Version | Supported |
| --- | --- |
| 4.0.x | :white_check_mark: |
| < 4.0.0 | :x: (no security updates; upgrade to 4.0.x) |

## Multiplayer Trust Model & Threat Model

Silksong Co-op is a **trust-based peer-to-peer** cooperative mod without dedicated central servers. Connections are established either directly between peers via UDP or through Steam P2P matchmaking lobbies.

### What can affect a save

- Silksong can persist world state, bench checkpoints and ordinary gameplay after a co-op session. Enabled sharing categories can also change the active save.
- Room-code authentication and Steam identity help verify a connection. Play only with people you trust. A connected player can affect gameplay and any categories you chose to share.

### Save protection

For protocol v15, **F10 → Settings → Progress Sharing** controls three opt-in categories. Every player must choose the same options.

- **Currency** covers rosaries, shell shards and currency rewards.
- **Inventory** covers unlocks, fragments and permanent health, silk and needle upgrades.
- **Quest flags** covers allowlisted `PlayerData` fields.

World state, enemies, bench checkpoints, ordinary gameplay and native save fields outside those categories may still change with all three options off. Older releases use their original sharing behavior.

Use a disposable save or make a copy with the game closed. Confirm in the co-op menu that you created and checked your backup. The mod records your acknowledgment. You create, check and restore the backup yourself.

Save locations

- **Windows:** `%USERPROFILE%\AppData\LocalLow\Team Cherry\Hollow Knight Silksong\`
- **Linux:** `~/.config/unity3d/Team Cherry/Hollow Knight Silksong/`
- **macOS:** `~/Library/Application Support/Team Cherry/Hollow Knight Silksong/`

Close the game on all clients before restoring a backup.

## Transport Security

- UDP sessions hosted with a full room code use HMAC-SHA256 challenge-response keyed by the code's pre-shared secret.
- After authentication, UDP uses directional 128-bit MACs for packet integrity and sequence checks against replays. Payloads remain readable on the network.
- Steam P2P relies on Steamworks for peer identity and transport.

### Room Code Hygiene
- **Use room codes with secrets:** Prefer full room codes (`SK-XXXX-XXXX-XXXX-YYYY-YYYY-YYYY-YYYY` containing an 80-bit pre-shared secret). Legacy address-only codes lack cryptographic authentication.
- **Keep codes private:** Do not share room codes on public livestreams, public Discord channels, or screenshots.
- **Avoid direct IP joins:** Joining via raw IP without a room code bypasses authentication barriers.
- **Firewall and port forwarding:** Allow the configured host port, `7777/UDP` by default, on networks where you accept incoming peer traffic.

## Reporting a Vulnerability

If you believe you have discovered a security vulnerability in Silksong Co-op:
1. **Do not** open a public issue or discuss exploit details publicly.
2. Use GitHub's private vulnerability reporting for this repository (`Security` tab → `Report a vulnerability`). If that feature is unavailable, contact the maintainer privately through GitHub profile (`Nirok85`).
3. Include a detailed description, reproduction steps, affected version, and potential impact.
4. Allow reasonable time for remediation before public disclosure.

## Known Limitations (By Design)

- The host authors world state and enemy snapshots. Peers author their own vitals and their opted-in progression changes.
- With quest sharing enabled, Silksong can persist the received allowlisted `PlayerData` flag changes.
- **No centralized revocation:** Room codes serve as symmetric pre-shared keys. If a room code is leaked, host a new room with a newly generated code.
