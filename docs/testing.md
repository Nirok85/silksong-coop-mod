# Testing guide

## Running tests

```bash
dotnet test tests/SilksongCoop.Tests/SilksongCoop.Tests.csproj -c Release
dotnet build tests/SilksongCoop.Tests/SilksongCoop.Tests.csproj -c Release -p:TreatWarningsAsErrors=true
```

The test project references `SilksongCoop.Core` only — it must not reference
`SilksongCoop.Mod` (the Mod needs the game's managed assemblies).

## Production adapter checks

Production adapter checks compile production code against small shims:

- `tests/SilksongCoop.RuntimeChecks` compiles the production revive prober and pickup adapter. It checks body bounds, bounded queries, support surfaces, drop identity, scene handles and ambiguity.
- `tests/SilksongCoop.ModSourceChecks` compiles production `InventoryHooks.cs` and `RemoteApplyScope.cs` and checks the save-bool whitelist, hook guards and category forwarding.
- `tests/SilksongCoop.WalletPumpChecks` compiles the production `PeerHandshakeCoordinator` and `PacketSender`. Its boundary shims exercise marker retry, interrupted and duplicate snapshots, local stages, and per-peer isolation on timeout.

CI and release preflight run all three separately from the Core suite. With `-NoRestore`, restore these projects beforehand because they are outside the solution.

The `Remediation/E2ETiers` simulation helpers are model tests, not actual Unity end-to-end tests. Production Core regressions cover wallet snapshot capture/serialization/assembly/application, counter replay, lifecycle handshakes and deferred damage. Real Unity physics, pickup FSM interleaving and two-instance gameplay still require in-game verification.

## Test Suite Architecture & Domain Layout

The test suite (`tests/SilksongCoop.Tests/`) is partitioned into 10 domain directories, isolating subsystem concerns while strictly preserving test class names, namespaces, and xUnit runner filters:

```text
tests/SilksongCoop.Tests/
├── Core/                      # Base infrastructure, property-based tests, clock & service container
├── Diagnostics/               # Log redaction and diagnostic export tests
├── Gameplay/                  # Animation, visual effects, dash trail, palette swaps
├── Integration/               # Multi-client, loopback UDP, end-to-end integration (including former EndToEnd/)
├── Lifecycle/                 # Player death state machine, team wipe, safe ground revive
├── Localization/              # Loc catalog validation, pluralization, formatting
├── Networking/                # Transports (LiteNetLib, Steam, Mock), handshakes, peer registries
├── Performance/               # Memory allocation limits, buffer pooling, rate limiters
├── Progression/               # Inventory sync, quest state, save-bool policies, replay safety
├── Protocol/                  # Binary serialization, packet security, room codes, stress fuzzing
├── Reliability/               # Session soak simulation, chaos monkey, sequence wrapping
├── Remediation/               # Historical audit suites & tiered remediation contracts
│   ├── Challengers/           # Challenger stress and invariant verification suites (9 files)
│   ├── DefectTiers/           # Tier 1-4 defect remediation tests (CRIT-01 to ARCH-03)
│   │   ├── LegacyTier1/       # Legacy category-partition feature tests
│   │   ├── LegacyTier2/       # Legacy boundary tests
│   │   ├── LegacyTier3/       # Legacy pairwise tests
│   │   └── LegacyTier4/       # Legacy application scenario tests
│   ├── E2ETiers/              # Tier 1-4 E2E cross-feature coverage tests
│   └── Milestones/            # Milestone 1-5 defect and remediation tests (13 files)
├── State/                     # Authority, enemy sync, pickup sync, revision ledger, snapshots
└── TestHarness/               # Shared doubles, mock transports, headless clones (no tests)
```

## Test Harness Comparison Matrix

The test architecture provides three complementary test harness families tailored for different simulation fidelity requirements:

| Dimension | `DualClientTestHarness` / `MockNetworkTransport` | `DefectTestHarness` | `RemediationTestHarness` / Real Socket UDP |
|---|---|---|---|
| **Primary Location** | `tests/SilksongCoop.Tests/TestHarness/` | `tests/SilksongCoop.Tests/Remediation/DefectTiers/` | `tests/SilksongCoop.Tests/Remediation/E2ETiers/` & `Integration/` |
| **Simulation Fidelity** | Deterministic paired/multi-node mock mesh | Discrete event fixture & atomic contract models | Full cross-tier E2E simulation & real OS loopback socket |
| **Virtual Time Control** | Manual discrete stepping (`AdvanceTime`, `DeliverAll`, `Tick`) | Tick-based prober stepping & manual timeout countdown | Deterministic 10ms–16ms virtual ticks or real wall-clock socket IO |
| **Network Impairments** | Configurable latency, jitter, loss %, refusal rate, reordering | Direct packet drop injection, epoch tampering, failure logging | Sequence wrap (65535), burst drop, socket backpressure, OS drops |
| **Transport Modes** | In-memory decoupled channels (`CreatePair()`, multi-node) | Decoupled coordinator doubles (`HeadlessSpectatorController`) | Real UDP loopback sockets (`127.0.0.1:port`) & paired virtual links |
| **Concurrency & Threading** | Deterministic single-threaded dispatch via `ConcurrentQueue` | Highly concurrent multithreading (`Parallel.For`, atomic CAS) | Asynchronous network IO tasks (`Task.Run`), background receiver threads |
| **Unity Dependency** | 100% headless, zero Unity / BepInEx dependencies | 100% headless, synthetic state doubles | 100% headless, synthetic state doubles |

## Scenario Mapping Table & Consolidation Taxonomy

The following structured scenario inventory maps all high-level multi-peer scenarios (`SCN-*`) across channels, timing constraints, network impairments, and invariants to guide safe test consolidation without losing unique coverage:

| Scenario ID | Source Suite / Method | Channels | Timing / Freq | Impairment | Unique Invariants & Assertions | Consolidation Group |
|---|---|---|---|---|---|---|
| `SCN-BOSS-01` | `Tier4_DefectApplicationScenarios.S01_TriClientBossEncounter` | 2 (World), 5 (Enemy), 3 (Currency) | 100 steps @ 16ms | None | 3-node boss HP convergence; pickup uniqueness across 3 peers; no double-spend | Multi-Peer Combat |
| `SCN-BOSS-02` | `Tier4ApplicationScenarios.S01_DualClientBossEncounter_FullCombatAndRewardSimulation` | 2 (World), 5 (Enemy), 3 (Currency) | 60 steps @ 16ms | None | 2-node boss phase transition; kill credited once; reward drops in both views | Multi-Peer Combat |
| `SCN-BOSS-03` | `Tier4RealWorldScenarioTests.Scenario01_LateJoinCatchUpInActiveBossArena` | 1 (Control), 5 (Enemy), 3 (Currency) | Dynamic step | 20ms latency | Late joiner catches up mid-boss fight; receives accurate boss HP and stage | Late Join / Reconnect |
| `SCN-WIPE-01` | `Tier4_DefectApplicationScenarios.S03_DualWipe_SimultaneousFatalStrike` | 4 (Lifecycle), 2 (World) | Same-frame fatal hit | None | Atomic CAS team wipe; multi-peer reload trigger; invulnerability reset on bench | Death / Team Wipe |
| `SCN-WIPE-02` | `Tier4ApplicationScenarios.S02_MutualWipeBenchReload_SimultaneousFatalEncounter` | 4 (Lifecycle), 2 (World) | Same-frame fatal hit | None | Synchronized reload at bench; death epoch incremented atomically | Death / Team Wipe |
| `SCN-WIPE-03` | `Tier4RealWorldScenarioTests.Scenario08_TotalPartyWipeAndMultiEpochBenchCheckpointRespawn` | 4 (Lifecycle), 2 (World) | Multi-epoch cycles | None | Multi-cycle wipe/respawn stability; spectator state cleared on all peers | Death / Team Wipe |
| `SCN-REVIVE-01` | `Tier4_DefectApplicationScenarios.S02_SoloDeath_SpectatorMode_SafeGroundRevival` | 4 (Lifecycle) | 20.0s revive timer, 0.5s ticks | None | Solo death enters spectator; partner floor prober finds valid ground; 20s auto-revive | Solo Death & Revive |
| `SCN-REVIVE-02` | `Tier4ApplicationScenarios.S04_SoloDeathSpectatorAndSafeGroundRevival_Sequence` | 4 (Lifecycle) | 20.0s revive timer | None | Spectator follow camera toggle (F9); safe revive point coordinates verified | Solo Death & Revive |
| `SCN-REVIVE-03` | `Tier4RealWorldScenarioTests.Scenario04_ReviveInDenseHazardAndSolidGeometryDungeon` | 4 (Lifecycle) | 20.0s timer | Dense hazard triggers | Safe ground solver rejects hazard zones and falls back to bench respawn | Solo Death & Revive |
| `SCN-RECON-01` | `Tier4_DefectApplicationScenarios.S04_MidSessionDisconnect_SeamlessReconnectionCatchUp` | 1 (Control), 3 (Currency), 4 (Lifecycle) | Disconnect @ t=5s, rejoin @ t=8s | Synthetic disconnect | Rejoining guest receives delta seed; catch-up marker issued; wallet matches host | Reconnection Catch-Up |
| `SCN-RECON-02` | `Reliability.BeamSessionScenarios.SeedReproducesDeliveryAndSharedWallet` | 3 (Currency), 1 (Control) | 300 steps @ 10ms | 50ms lat, 30ms jit, 5% loss, 10% refusal | Deterministic trace equality; dropped == retries; multi-node re-join wallet equality | Seeded Network Soak |
| `SCN-RECON-03` | `WalletPumpChecks.OrdinaryJoin` | 3 (Currency), 1 (Control) | 3.0s step | None | Save instance token marker on channel 3; exactly one seed and one marker queued | Wallet Pump Handshake |
| `SCN-RECON-04` | `WalletPumpChecks.SeedRetry` | 3 (Currency) | 0.25s retry throttled | Refused send | Refused seed preserves wallet state; retry is rate-limited; marker delayed | Wallet Pump Handshake |
| `SCN-LOSS-01` | `Tier4_DefectApplicationScenarios.S05_HighLatencyDegradation_And_Recovery` | 0 (Unreliable), 1 (Reliable), 5 (Enemy) | 250ms lat, 125ms jit | 10% packet drop | Interpolation buffer catches up; extrapolation clamped to 500ms; zero packet leak | Network Degradation |
| `SCN-LOSS-02` | `Tier4RealWorldScenarioTests.Scenario05_HighPacketLossNetworkSessionWithSequenceWrap` | 0, 1, 2, 3, 4, 5 | Sequence 65535 wrap | 15% packet drop | Sequence rollover handled seamlessly; sliding window drops duplicates safely | Network Degradation |
| `SCN-UDP-01` | `Integration.RealUdpLifecycleTests.RealUdp_AllGameChannels_DeliverPayloadsBothWays` | All (0–5) | Real UDP loopback | Real socket IO | Full duplex delivery across all 6 channels; payload integrity verified | Real UDP Loopback |
| `SCN-UDP-02` | `EndToEndUdpReliabilityTests.AuthenticatedBackpressure_RetriesDroppedFrames` | 1 (ReliableControl) | Saturated socket | Burst drop | Backpressure queue drains in order without memory leak or connection drop | Real UDP Loopback |
| `SCN-MIGRATE-01` | `Tier4RealWorldScenarioTests.Scenario02_CrossRoomMultiHitBossWithHostMigration` | 2 (World), 5 (Enemy) | Variable transition | None | Authority handoff across room transitions during active combat without state wipe | Host Migration & Room Sync |
| `SCN-UPGRADE-01` | `Tier4RealWorldScenarioTests.Scenario03_SimultaneousHeartPieceCompletionAndVitalsUpgrade` | 3 (Currency/Progression), 4 (Lifecycle) | Concurrent event | None | Concurrent heart piece pickup and max health increase preserves atomic vitals | Progression & Vitals |
| `SCN-INVENTORY-01`| `Tier4RealWorldScenarioTests.Scenario06_RapidInventoryDiscoveryWithSimulatedHandlerFailure` | 1 (Control), 3 (Currency) | Burst delivery | Simulated exception | Fault-tolerant inventory queue recovers from handler exceptions without desync | Progression Robustness |
| `SCN-ADAPT-01` | `Tier4RealWorldScenarioTests.Scenario07_DynamicPerformanceAdaptationUnderHeavyDashCombat` | 0 (Unreliable), 2 (World) | High-rate dash events | Load spike | Adaptive tick throttling maintains smooth clone replication under CPU/network spike | Dynamic Performance |
| `SCN-SOAK-01` | `Tier4RealWorldScenarioTests.Scenario09_LongDurationCoOpSessionMemoryStability` | All (0–5) | Extended virtual simulation | None | Zero memory leak; pooled buffer recycling verified over extended multi-minute session | Memory Stability |
| `SCN-TRANSITION-01`| `Tier4ApplicationScenarios.S03_RoomTransitionDiscovery_LoadoutIsolationAndMirroring` | 1 (Control), 2 (World) | Scene transition | None | Loadout isolation preserved across scene bounds; remote player clone persists cleanly | Room Transition & Cloning |

## Test harness

- `MockNetworkTransport` — in-memory transport with configurable latency, jitter,
  loss and virtual time; a real UDP loopback transport is used by the integration
  tests.
- `FakeSteamTransport` — in-memory `INetworkTransport` with a paired host/client,
  channel recording and disconnect events. It does **not** exercise
  `SteamP2PTransport` itself; Steam handshake, lobby and P2P behaviour is only
  verified manually in game.
- `DualClientTestHarness`, `HeadlessPlayerCloneManager` — engine-agnostic helpers
  for multi-side scenarios.

## Reliability soak

From the repository root, use the same runner for the 15-second smoke and the 45-minute run. Record the full commit and a source manifest for a dirty candidate.

~~~powershell
dotnet restore tools/SilksongCoop.Soak/SilksongCoop.Soak.csproj --locked-mode
dotnet run --project tools/SilksongCoop.Soak -c Release --no-restore -- 1337 15 "$env:TEMP/soak-smoke.json" '<candidate-id>'
dotnet run --project tools/SilksongCoop.Soak -c Release --no-restore -- 1337 2700 "$env:TEMP/soak-long.json" '<candidate-id>'
~~~

The long run uses three 15-minute phases. The first runs real UDP on loopback with reconnect and backpressure. The other two use virtual time and seeded loss, delay, and send refusals on two and then three to four nodes. Use `Replay` from a failed report to repeat the failing scenario. The optional fifth argument selects a single scenario in `udp`, `two` or `group`.

UDP reports the unacknowledged backlog. The virtual profiles report per-link receive and reorder queues. Timing percentiles and allocation totals describe the runner and its driving thread. They do not measure frame time in Unity. Hosted CI runs the smoke. Invoke **Nightly reliability** with `run_soak=true` for the long profile.

## Categories

Protocol serialization/validation, session state, vitals/currency, death lifecycle,
enemy/pickup sync, interpolation, room codes, safe ground, adversarial/stress,
property-based invariants, integration/E2E over UDP loopback.

See the [stability candidate report](stability-plan-verification-2026-11-23.md) for the baseline, exact DLL hashes and the live test matrix.

## Coverage boundaries

| Area | Automated | Manual in game |
|---|---|---|
| Core protocol/state/pure logic | Yes | - |
| Real UDP connect/reconnect/retransmit | Yes (loopback) | Yes (LAN/VPN) |
| Reliable backlog cap and drop diagnostics | Yes (loopback) | - |
| Unity Harmony hooks and patch targets | No | Yes |
| Steam lobby/P2P/full mesh | No (fake transport only; the create-callback sequencing is code-reviewed) | Yes, including 3+ |
| Scene transitions, saves, boss phases | No | Yes |
| Pending world/quest state across scene loads | Core rules only (`RevisionLedger`, packet size) | Yes |
| Release archives | Packaging script checks | Install smoke |

A green Core test run does not prove that the Mod compiled against the current game
build or that Steam/Unity behaviour is correct. Record the game version, mod
version, release commit SHA, OS, transport and result for every manual run.

## Adding tests

- Core tests only (no Unity dependency).
- Use `MockNetworkTransport.CreatePair()` for network scenarios.
- Remote application (`RemoteApplyScope`) lives in the Mod assembly and cannot be
  used from this project; model the receive rule directly in Core instead, or
  verify it manually in game.
- Static-analysis tests must account for partial classes (check every
  `SilksongCoopPlugin*.cs` file).