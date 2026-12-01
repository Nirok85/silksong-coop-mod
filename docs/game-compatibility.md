# Game compatibility checks

## Implemented today

Stable `v4.0.1` uses [protocol v12](protocol-v12.md). Beta `v4.0.4-beta.2` and development `4.0.4` use [v15](protocol-v15.md). See [verification by build and layer](../README.md#verification-by-layer).

- The mod targets the installed game via `ManagedDir` at build time: the Mod
  project references the game assemblies (`Assembly-CSharp`, `UnityEngine`,
  `TeamCherry.TK2D`, Steamworks and others), so it cannot be compiled without them.
- Steam and UDP compare the Unity game version (`Application.version`) and wire protocol revision.
  Steam also checks the full mod version on lobby entry.
- The Steam Build ID is diagnostic metadata and a stable CI input. Connections use the Unity game version above.
- The startup log and diagnostic bundle record the Unity game version, mod version, protocol revision and Steam Build ID. An unavailable Steam API reports the Build ID as `unavailable`. Stable CI verifies the installed Steam app manifest against the configured build ID and records the game assembly SHA-256.
- Missing Steamworks → the Steam transport reports itself unavailable and logs why;
  UDP remains usable.

## Game bindings

Development builds validate the declared method signatures and fields before
applying Harmony patches. A missing required binding disables co-op. A failure
while patching a required binding removes this plugin's installed Harmony
patches. Optional failures appear in the startup log under the affected feature.

BindingCheck verified 43 method signatures and 7 fields against Steam build
22479045. Record the compatibility banner and a two-client smoke result when
validating a game update. BindingCheck reads the installed assemblies. In-game
validation also exercises Harmony patch installation and the Unity call paths.
