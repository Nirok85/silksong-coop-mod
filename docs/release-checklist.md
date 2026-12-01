# Release checklist

## Current beta

The current prerelease is [v4.0.4-beta.2](https://github.com/Nirok85/silksong-coop-mod/releases/tag/v4.0.4-beta.2), built from [`6f3779c656b665e339057be6f660659256670d4e`](https://github.com/Nirok85/silksong-coop-mod/commit/6f3779c656b665e339057be6f660659256670d4e) with [protocol v15](protocol-v15.md). The release notes report preflight against Steam build 22479045 on Linux. Live Steam P2P, LAN/VPN and the full in-game matrix remain pending for this tagged beta.

## Pre-release

- [ ] `pwsh ./scripts/preflight-release.ps1 -ManagedDir '<managed-dir>' -AllowDirty` passes while preparing the release commit.
- [ ] After the release commit, rerun full preflight on a clean tree without `-AllowDirty`. Check versions, changelog, both READMEs, roadmap, build and tests.
- [ ] All tests pass and none are unexpectedly skipped (do not gate on a hard-coded count).
- [ ] Core and Mod build with 0 compiler warnings (TreatWarningsAsErrors=true; NU1900 is a NuGet network warning).
- [ ] Protocol version is unchanged or bumped and documented in the [current wire specification](README.md#maintainer-references) and [state authority model](state-authority.md).
- [ ] Plugin version and assembly versions bumped to the next numeric version in both csproj files and `PluginVersion`.
- [ ] The candidate has a new mod version in metadata and archive names before distribution. Keep the previously published archives and their hashes available for rollback.
- [ ] Release commit SHA recorded together with the version.
- [ ] Upgrade and rollback guidance updated in the current protocol specification and release notes; add a dedicated migration guide if needed.
- [ ] CHANGELOG.md has a dated `[X.Y.Z]` or `[X.Y.Z-beta.N]` section with the protocol, breaking changes and verification limits.
- [ ] README.md / README.ru.md updated - limits section matches what is implemented.

## Build

- [ ] Clean checkout build (`dotnet build` from scratch).
- [ ] `pwsh ./scripts/package-release.ps1 -ManagedDir '<managed-dir>'` produced the full, plugin-only and Thunderstore ZIPs plus `SilksongCoop_v<version>_SHA256SUMS.txt`. Supply a SHA-256 pin if you provide a custom BepInEx ZIP.
- [ ] `pwsh ./scripts/verify-artifacts.ps1 -Version <version>` passes: hashes, layouts, DLL versions and PDB identities match, and unpacking preserves the active configuration.
- [ ] `pwsh ./scripts/release-notes.ps1 -Version <version> -OutputPath dist/<version>/release-notes.md` produces the GitHub release body from CHANGELOG.md.
- [ ] Run the packager twice and confirm the second run does not keep files removed from staging (no stale ZIP entries).
- [ ] Extract the archives on Windows and Unix and confirm entry names use `/`, required docs/licenses are present, and no `bin/`/`obj/` or secrets are included.
- [ ] Verify the DLL `ProductVersion` equals the release version, including the exact tagged commit after `+` for stable.
- [ ] Re-download the published assets and compare their SHA256 with the manifest.
- [ ] Optional: `dotnet run --project tools/SilksongCoop.Benchmarks -c Release -- --filter "*" --job dry` succeeds.

## CI

- [ ] Core job green.
- [ ] Stable tag CI passed, including **Mod build status** and the protected game-backed Mod job. A skipped job, offline runner or missing `silksong-stable` artifact blocks stable publication.
- [ ] Both packaged DLLs have a ProductVersion with the exact stable tag SHA.
- [ ] The CI build evidence records the exact tag SHA, Steam Build ID matched against the installed Steam app manifest, CI run and attempt, runner platform, build and test outcomes, and checksum manifest hash. Runtime compatibility checks use the Unity game version.
- [ ] No workflow scope issues (the workflow file needs a token with the `workflow` scope to push).

## Required stable release matrix

Run each check on the three archives from the stable tag's CI artifact. Use disposable save copies. Record results in a copy of the [live evidence template](live-verification.example.json). Copy the CI run ID and attempt into the evidence. Include both OS versions, the UTC time after CI packaged the archives, and the observed outcome for each relevant client. Mark a case `blocked` when equipment or accounts are missing. Every case requires `pass` to publish stable.

| Case | Expected observation |
| --- | --- |
| `steam_p2p` | Two distinct Steam accounts host and join through an invite. Both show Ready and see each other. |
| `udp_lan_or_vpn` | Two clients join via room code on separate machines on LAN or VPN. Both show Ready. Record which network was used. |
| `reconnect` | Same-room reconnect restores readiness. An enabled wallet transaction made during the outage appears once on each peer. |
| `scene_change` | Players enter separate rooms and reunite. The correct clones reappear and deferred world state applies to its own scene. |
| `death_revive` | Death starts spectator mode. A safe same-scene revive works, and a cross-scene revive falls back to the bench. |
| `pickup_during_join` | Collect a pickup during save load/catch-up. With sharing enabled, the session converges without duplicate credit. |
| `save_before_after` | Reopen both saves and compare balances, unlocks, quest flags and expected world changes against the baseline. Verify recovery from a disposable backup. |
| `save_sharing_permissions` | Host and Join are blocked before backup confirmation. Default sessions preserve separate balances, inventory and supported quest flags. Verify each opt-in separately and a mismatched client is rejected. |
| `windows_full_install` | A clean Windows x64 install loads the bundled BepInEx and both plugin DLLs from the full ZIP. Verify the startup version. |
| `plugin_only_upgrade` | Upgrade an existing BepInEx installation, move old DLLs out of the plugins tree, preserve the active config and verify the startup version and rollback. |

## Additional smoke checks

- [ ] Version mismatch rejected.
- [ ] Dual join rejected on host.
- [ ] Death/revive visibility, including a partner who dies immediately after a bench respawn.
- [ ] Simultaneous hits: both players hit the same enemy and the combined damage is not lost.
- [ ] Snapshot + late hit: a hit that is already in the host snapshot is not counted twice.
- [ ] Pending world state: a door/chest changed while the other player is in another room does not roll back after that player enters.
- [ ] Scene transition + cross-scene revive falls back to the local bench.
- [ ] Reconnect to the same host after a graceful disconnect and after a timeout.
- [ ] Late joiner catch-up: third player sees existing enemy HP/deaths, opened doors and inventory.
- [ ] Steam 3+ lobby (`SteamMaxPlayers=3`): all peers see each other, per-peer vitals/HUD work, death/revive affects only the correct player, a quiet peer is not timed out, and primary promotion keeps the session alive.
- [ ] Quest interaction: offer/progress a quest and verify the partner sees the same quest state; no duplicate flags are re-sent.
- [ ] Diagnostics bundle writes a file and the room code is redacted.
- [ ] Inspect the beta UI in game at 1280×720 and 1024×600: F10 frame, text and tabs; F11 overlap; HUD labels and bars; page rotation with multiple peers; notification clipping.
- [ ] Verify the UI font and Cyrillic labels on each supported operating system; the menu uses the game's GUI font.

## Publish

- [ ] Tag the tested commit SHA as `vX.Y.Z` for a stable release or
      `vX.Y.Z-beta.N` for a beta.
- [ ] Use the [protected Publish stable workflow](RELEASING.md#5-verify-the-live-scenarios-and-publish) from protected master with a successful tag CI run and completed live evidence. Confirm it attaches all three archives, the SHA-256 manifest and both evidence files.
- [ ] For a beta, set `--prerelease --latest=false`. State the wire protocol, tested scenarios and pending live checks in the notes.
- [ ] Announce breaking changes (Steam compares the full mod version).

## Rollback

- [ ] Keep the previous release artifacts and checksums available.
- [ ] Document rollback steps.


## Live checks against the installed game

Use disposable copies of saves on both clients.

- Connect during scene loading. Check initial vitals, inventory, wallet and checkpoint after the save loads.
- Switch rooms in quick succession and revive while the partner changes scenes. Check clone visibility and spawn position.
- Spend currency during an outage, reconnect to the same room and check each expense appears once on both peers.
- Open inventory and collect an upgrade remotely. Check the apply hook emits no echo.
- Invite, cancel, rejoin and disconnect in Steam. Verify stale lobby callbacks, timeout, kick, clone cleanup and plugin unload.
- Exercise a real three-player lobby, then remove one guest and check surviving peers.
