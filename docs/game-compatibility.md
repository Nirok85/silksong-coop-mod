# Game compatibility checks

## Implemented today

Published `v4.0.1` uses [protocol v12](protocol-v12.md). The development build
`4.0.3` uses [v14](protocol-v14.md). See [candidate verification](testing.md#candidate-verification)
for the live UDP run on Silksong 1.0.30000 and the remaining Steam and Unity checks.

- The mod targets the installed game via `ManagedDir` at build time: the Mod
  project references the game assemblies (`Assembly-CSharp`, `UnityEngine`,
  `TeamCherry.TK2D`, Steamworks and others), so it cannot be compiled without them.
- Steam and UDP require matching game versions and protocol revisions.
  Steam also checks the full mod version on lobby entry.
- Startup writes a compatibility banner to `BepInEx/LogOutput.log`:
  `[Coop] Compatibility: game <version>, Unity <version>, mod <version>, protocol v<revision>,
  runtime <version>`. Attach that line to any bug report; it identifies the exact
  game build the mod ran against.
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
