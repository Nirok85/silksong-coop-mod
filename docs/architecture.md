# Architecture

## Projects

- `SilksongCoop.Core` — engine-agnostic domain, networking, state, interpolation. Unit-testable, no Unity dependency.
- `SilksongCoop.Mod` — BepInEx plugin, Unity/Harmony integration, Steam transport, UI.
- `SilksongCoop.Tests` — xUnit tests against Core only.

## Key abstractions

- `INetworkTransport` — transport contract (UDP, Steam, mock). Exposes
  `ConnectedPeers`; single-peer transports report one entry.
- `ISessionService` / `ITransportService` — session and transport lifecycle.
- `ISyncOrchestrator` — per-subsystem sync managers.
- `IPlayerCloneManager` — remote clone management.
- `IGameplayActions` — narrow gameplay surface for sync managers (no god object).
- `INetworkDiagnostics` — narrow diagnostics surface.
- `ICoopLogger` (via `CoopLog`) — level-aware logging hook.
- `StateFlagReader` (Core) — resolves and caches the game's controller-state flags
  without reflection on the transform hot path.
- `EnemySnapshotSendPolicy` (Core) — pure rule for first-seen/damaged/changed/dead
  snapshot entries, testable without Unity.
- `PeerRegistry` / `CoopSessionState.RemotePeerIds` — N-player peer foundation;
  `VitalsSyncService` and clone storage are already per-peer.

## Service composition

Composition happens in `SilksongCoopPlugin.Awake()`:

1. Core services: `CoopSessionState`, `VitalsSyncService`, `DeathLifecycleCoordinator`, `InventorySyncService`.
2. Transports: `LiteNetLibTransport`, optional `SteamP2PTransport`, wrapped by `TransportService`.
3. Sync managers: `NetworkOrchestrator`, `VitalsSyncManager`, `InventorySyncManager`, `DeathSyncManager`, `DesyncDetector`.
4. UI: `CoopMenuUI`.

Managers such as `InventorySyncManager` accept session and transport interfaces.
Gameplay actions are exposed via `IGameplayActions`. Unity adapters such as
`QuestStateSyncManager` also use `SilksongCoopPlugin` directly.

## Authority model

- Player position: each player owns and replicates their own; remote values are validated.
- Death/revive: `DeathLifecycleCoordinator`; a dead partner is never revived by transform traffic.
- Shared progression (max HP, silk, needle): monotonic upgrades only.
- Enemy HP: the host sends an authoritative snapshot roughly once per second and
  merges client hits against its own simulated HP. A client death claim is only a
  damage claim until the combined damage is lethal. Snapshots cannot resurrect a
  dead enemy and cannot raise HP before a newer local hit is acknowledged.
- Pickups: claimed idempotently per item key.
- World events / persistent values: `StateRevision` + `OriginPeerId`, idempotent per key. World events also carry their origin scene. See [protocol v15](protocol-v15.md).

There is **no** vote-based conflict resolution. Enemy HP and death use the host
as the authority described in `docs/state-authority.md`; world objects use
revision ordering. UDP still accepts exactly one remote peer. Steam has an
experimental full-mesh path; see `docs/multiplayer-3plus-analysis.md`.

## Reconnect / resync

- Catch-up is a full replay of the registered world state (`PumpWorldReplay`), throttled and bounded.
- `EnemySyncController.ResetSession()` clears revision bookkeeping and pending caches for the new session.
- Peers agree on opt-in save-sharing categories before catch-up. Peer readiness waits for the ordered Currency, Death and World markers.
  The wallet can replay unconfirmed transactions after a same-save reconnect.
  See [reconnect and resync](reconnect-and-resync.md).

## Logging

`CoopLog` (Core) exposes `Debug/Info/Warn/Error`. The plugin implements `ICoopLogger`
and installs itself as `CoopLog.Logger`, so every Core log line reaches BepInEx
`LogOutput.log` with its severity.
