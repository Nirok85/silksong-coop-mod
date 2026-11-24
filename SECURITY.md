# Security Policy

## Supported Versions

| Version | Supported |
| --- | --- |
| 4.0.x | :white_check_mark: |
| < 4.0.0 | :x: (no security updates; upgrade to 4.0.x) |

## Multiplayer Trust Model & Threat Model

Silksong Co-op is a **trust-based peer-to-peer** cooperative mod without dedicated central servers. Connections are established either directly between peers via UDP or through Steam P2P matchmaking lobbies.

### Peer Mutation & Save File Impact
- **Shared state replication:** In the Silksong runtime, cooperative synchronization involves replicating currencies (rosaries, shell shards), inventory unlocks, tool slots, crest upgrades, and allowlisted quest flags across participants.
- **Save persistence:** Because Silksong's native save management periodically writes the active `PlayerData` state to disk (at benches, scene transitions, and milestone pickups), **actions taken by connected peers directly mutate your local disk save file**.
- **No anti-cheat:** The mod does not implement anti-cheat verification or sandboxed state isolation. An adversarial or modified client connected to your session can send arbitrary validly formatted packets mutating your currency, inventory, or quest flags.

### Save Protection & Best Practices
1. **Play only with trusted peers:** Only host sessions for or connect to players you know and trust. Treat any authenticated peer as having write access to your game save.
2. **Back up your save files:** We strongly urge all players to create backups of their Silksong save directory before multiplayer sessions:
   - **Windows:** `%USERPROFILE%\AppData\LocalLow\Team Cherry\Hollow Knight Silksong\`
   - **Linux:** `~/.config/unity3d/Team Cherry/Hollow Knight Silksong/`
   - **macOS:** `~/Library/Application Support/Team Cherry/Hollow Knight Silksong/`
3. **Opt out of quest flag synchronization:** If you want to engage in cooperative combat and exploration without risking your narrative and quest progress, set `SyncQuestFlags = false` in `BepInEx/config/com.silksong.coop.cfg`:
   ```ini
   [Gameplay]
   ## Replicate quest-related PlayerData bool/int flags changed during NPC dialogue (best-effort)
   SyncQuestFlags = false
   ```
   When disabled, peer dialogue choices and quest completions will not alter your local quest state.

## Transport Security

- **Handshake authentication:** Direct UDP sessions use an HMAC-SHA256 challenge-response exchange keyed by the room code's pre-shared secret.
- **Post-handshake encryption:** Authenticated UDP sessions enforce directional 128-bit MACs and packet sequence replay protection.
- **Steam P2P:** Relies on Steam's authenticated transport and end-to-end P2P channels.

### Room Code Hygiene
- **Use room codes with secrets:** Prefer full room codes (`SK-XXXX-XXXX-XXXX-YYYY-YYYY-YYYY-YYYY` containing an 80-bit pre-shared secret). Legacy address-only codes lack cryptographic authentication.
- **Keep codes private:** Do not share room codes on public livestreams, public Discord channels, or screenshots.
- **Avoid direct IP joins:** Joining via raw IP without a room code bypasses authentication barriers.
- **Firewall and port forwarding:** When hosting over UDP, only forward port `7777/UDP` on networks where you accept incoming peer traffic.

## Reporting a Vulnerability

If you believe you have discovered a security vulnerability in Silksong Co-op:
1. **Do not** open a public issue or discuss exploit details publicly.
2. Use GitHub's private vulnerability reporting for this repository (`Security` tab → `Report a vulnerability`). If that feature is unavailable, contact the maintainer privately through GitHub profile (`Nirok85`).
3. Include a detailed description, reproduction steps, affected version, and potential impact.
4. Allow reasonable time for remediation before public disclosure.

## Known Limitations (By Design)

- **Scoped host authority:** Only the host peer authors world state, enemy authority, and persistent room scene drops. However, vitals, currency, and inventory replication intentionally trust authenticated peers.
- **Quest flags persistence:** Native `PlayerData` quest variables are updated in-place when received from peers unless `[Gameplay] SyncQuestFlags = false` is configured.
- **No centralized revocation:** Room codes serve as symmetric pre-shared keys. If a room code is leaked, host a new room with a newly generated code.
