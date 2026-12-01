# Game compatibility checks

## Implemented today

Published `v4.0.1` uses [protocol v12](protocol-v12.md). The 4.0.3 beta uses [v14](protocol-v14.md). The development build
`4.0.4` uses [v15](protocol-v15.md). See [verification by build and layer](../README.md#verification-by-layer)
for the tested versions, operating systems and live scenarios.

- The mod targets the installed game via `ManagedDir` at build time: the Mod
  project references the game assemblies (`Assembly-CSharp`, `UnityEngine`,
  `TeamCherry.TK2D`, Steamworks and others), so it cannot be compiled without them.
- Steam and UDP compare the Unity game version (`Application.version`) and wire protocol revision.
  Steam also checks the full mod version on lobby entry.
- Startup writes a compatibility banner to `BepInEx/LogOutput.log`:
  `[Coop] Compatibility: game <version>, Unity <version>, mod <version>, protocol v<revision>,
  runtime <version>`. Attach that line to any bug report; it identifies the game version reported by Unity. Record the Steam Build ID separately when identifying an exact installation.
- Missing Steamworks → the Steam transport reports itself unavailable and logs why;
  UDP remains usable.

## Game bindings

Development builds validate the declared method signatures and fields before
applying Harmony patches. A missing required binding disables co-op. A failure
while patching a required binding removes this plugin's installed Harmony
patches. Optional failures appear in the startup log under the affected feature.

BindingCheck verified 41 method signatures and 7 fields against Steam build
22479045. Record the compatibility banner and a two-client smoke result when
validating a game update. BindingCheck reads the installed assemblies. In-game
validation also exercises Harmony patch installation and the Unity call paths.
