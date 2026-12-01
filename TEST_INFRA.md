# Headless Test Suite Architecture & Infrastructure

> This document describes the test harness and its models. See [verification by build and layer](README.md#verification-by-layer) for verified game and release scenarios.
**Project**: Hollow Knight: Silksong Co-op Mod (`SilksongCoop`)  
**Specification Version**: 2.0.0  
**Target Runtime**: .NET 8.0 (`net8.0`), C# 12  
**Test Framework**: xUnit 2.9.2 (`Microsoft.NET.Test.Sdk` 17.11.1)  
**Execution Environment**: Headless CI / Deterministic Virtual Simulation  

---

## 1. Test Philosophy

The `SilksongCoop` automated test suite enforces an **opaque-box, requirement-driven, deterministic test philosophy**. The system treats the mod's assemblies as black-box or opaque-box components: verification is governed strictly by behavioral contracts, protocol specifications, state invariants, and public interfaces, rather than internal implementation details.

### Four-Tier Testing Methodology
The suite is structured into four complementary verification tiers:

1. **Tier 1: Category-Partition Functional Coverage**  
   - Every feature from the project specifications is partitioned into distinct input/state equivalence classes and happy paths.
   - **Threshold**: At least **5 isolated unit/regression tests per feature** ($\ge 5 \times 25 = 125$ tests).
   - **Focus**: Verifies primary functional behavior, correct state transitions, and contract adherence under nominal conditions.

2. **Tier 2: Boundary Value Analysis (BVA) & Error Handling**  
   - Exercises boundary limits, buffer limits, arithmetic overflow/wraparound, concurrency contention, malformed packets, and network loss.
   - **Threshold**: At least **5 boundary/negative tests per feature** ($\ge 5 \times 25 = 125$ tests).
   - **Focus**: Zero unhandled exceptions, bounded memory usage, graceful degradation, and invariant enforcement under hostile or degraded conditions.

3. **Tier 3: Pairwise Cross-Feature Interactions**  
   - Systematically pairs interacting features across subsystems (e.g., combat action triggering during transform replication, ground probing during spectator timeout, multi-peer discovery during batch inventory replication).
   - **Threshold**: Combinatorial interaction coverage across critical operational pairings.
   - **Focus**: Elimination of cross-feature race conditions, lock contention, and state corruption.

4. **Tier 4: Real-World Application Workload Scenarios**  
   - Simulates complete, end-to-end cooperative gameplay sessions mimicking human co-op experiences over simulated network transports.
   - **Threshold**: At least **5 comprehensive real-world scenarios**.
   - **Focus**: Validates multi-minute gameplay sequences, boss battles, mutual wipes, reconnects, and severe network degradation (latency, jitter, packet loss).

---

## 2. Feature Inventory (Project Specification Mapping)

The 25 features and defect contracts defined in the project specifications are mapped across all four testing tiers:

| # | Feature Code | Severity / Area | Feature Description | Tier 1 | Tier 2 | Tier 3 | Tier 4 |
|---|--------------|-----------------|---------------------|:------:|:------:|:------:|:------:|
| 1 | **CRIT-01** | Critical / Lifecycle | Eliminate epoch race condition in `DeathLifecycleCoordinator.cs` (`advanceEpoch` / `CurrentEpoch` synchronization with `AdoptHigherEpoch`) | 5 | 5 | P01 | S03 |
| 2 | **CRIT-02** | Critical / Lifecycle | Prevent duplicate bench reloads / `TriggerTeamWipe()` in `SilksongCoopPlugin.cs` on disconnect when wipe or recovery is active | 5 | 5 | P02 | S03, S04 |
| 3 | **HIGH-01** | High / Ground Probing | Fix fallback spawn logic on revive in `SilksongCoopPlugin.cs` and `UnityGroundProber.cs` when raycast finds no floor | 5 | 5 | P03 | S02 |
| 4 | **HIGH-02** | High / Transport | Prevent `LocalPeerId` collision (`Id=0`) in `SteamP2PTransport.cs` when Steam is offline (defaults to `localId = 1`) | 5 | 5 | P03 | S04 |
| 5 | **HIGH-03** | High / Transport | Eliminate O(n) enumerator allocation in `LiteNetLibTransport.cs` on channel buffer trimming | 5 | 5 | P08 | S05 |
| 6 | **HIGH-04** | High / Interpolation | Add thread-safe synchronization to `SnapshotBuffer.cs` for concurrent updates and circular integrity | 5 | 5 | P01 | S01, S05 |
| 7 | **MED-01** | Medium / Lifecycle | Protect `_pendingSoloBenchRespawn` against lost respawn packets during repeated deaths in `DeathLifecycleCoordinator.cs` | 5 | 5 | P02 | S02 |
| 8 | **MED-02** | Medium / Session | Reset `_reviveInvulnerabilityActive` in `PrepareForNewSession` and session disconnect cleanup | 5 | 5 | P02 | S02, S04 |
| 9 | **MED-03** | Medium / Spectator | Suppress spectator F9 camera toggle and status toasts when spectator mode is inactive | 5 | 5 | P03 | S02 |
| 10 | **MED-04** | Medium / Inventory | Batch initial inventory packets in `BroadcastInitialInventory` to prevent transport queue saturation | 5 | 5 | P04 | S01, S04 |
| 11 | **MED-05** | Medium / UI | Use scaled time or pause-safe timing (`Time.unscaledDeltaTime`) for HUD pagination and watermark in `CoopMenuUI.cs` | 5 | 5 | P05 | S01 |
| 12 | **MED-06** | Medium / Services | Log target peer IDs on transmission failures in `PacketSender.cs` | 5 | 5 | P08 | S04, S05 |
| 13 | **LOW-01** | Low / Transport | Optimize initial pending entry lookup in `LiteNetLibTransport.cs` | 5 | 5 | P08 | S05 |
| 14 | **LOW-02** | Low / Vitals | Prevent struct torn reads in `VitalsSyncService.cs` by using immutable `RemotePeerVitals` | 5 | 5 | P05 | S01 |
| 15 | **LOW-03** | Low / UI | Cap maximum entries (5) and add early break in `ConnectionHistory.cs` | 5 | 5 | P06 | S04 |
| 16 | **LOW-04** | Low / Settings | Validate tick rate against game frame rate in `QualityPresetManager.cs` | 5 | 5 | P07 | S01 |
| 17 | **LOW-05** | Low / Enemy Sync | Clear `_authorityMap` and enemy tracked state on session reset in `EnemySyncController.cs` | 5 | 5 | P06 | S01, S04 |
| 18 | **LOW-06** | Low / UI | Remove RTT watermark update latency in `CoopMenuUI.cs` by including RTT in `identityChanged` | 5 | 5 | P05 | S01, S05 |
| 19 | **LOW-07** | Low / Localization | Handle missing localization key and `FormatException` fallbacks in `Loc.cs` | 5 | 5 | P06 | S01 |
| 20 | **PERF-01** | Perf / Visuals | Avoid redundant calls to `ApplyPaletteSwap` for Player 1 in `PaletteSwapController.cs` | 5 | 5 | P07 | S01 |
| 21 | **PERF-02** | Perf / UI | Eliminate per-frame allocations from `BuildPeerDiagnostics` in `CoopMenuUI.cs:OnGUI` | 5 | 5 | P05 | S01 |
| 22 | **PERF-03** | Perf / Transport | Eliminate per-tick `List<CSteamID>` allocations in `SteamP2PTransport.cs:PollEvents` | 5 | 5 | P08 | S05 |
| 23 | **ARCH-01** | Arch / Inventory | Reconcile multi-peer API contracts (3+ player support) in `InventorySyncService.cs` | 5 | 5 | P04 | S01 |
| 24 | **ARCH-02** | Arch / Coordinators | Decompose monolithic plugin by extracting discrete coordinators and managers | 5 | 5 | P02 | S01..S05 |
| 25 | **ARCH-03** | Arch / Interfaces | Decouple `IGameplayActions` from concrete Unity plugin objects for headless testability | 5 | 5 | P03 | S02, S03 |

---

## 3. Test Architecture & Execution Semantics

### Test Suite Domain Hierarchy
The primary test suite (`tests/SilksongCoop.Tests/`) is organized by domain without altering test class names, namespaces, or test discovery filters:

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

### Test fixtures and timing

| Fixture | Mechanism | Scope |
|---|---|---|
| `DualClientTestHarness` | Two production Core service sets over paired `MockNetworkTransport` links, stepped by virtual time. | Shared state and per-peer invariants under optional latency, jitter and loss. |
| `DefectTestHarness` | Test doubles for selected components and small state models. Tier scenarios may also use the paired harness. | A model assertion does not run the corresponding Unity or Steam code. |
| `RemediationTestHarness` | Pure models and test doubles for cross-feature scenarios. | Scenarios named “RealWorld” are still headless. |
| `Integration/RealUdpLifecycleTests.cs`, `Integration/EndToEndUdpReliabilityTests.cs` | Real local sockets and elapsed time. | Checks UDP delivery, reconnect and backpressure. Timing depends on the host. |
| Runtime, ModSource and WalletPump console checks | Selected production adapter source compiled against shims. | Checks production decisions at the adapter boundary. Unity physics and Steam callbacks are outside the fixture. |
| SolSessionChecks | Production session lifecycle compiled against shims, with a real UDP loopback scenario. | Checks session transitions, binding failures and reconnect with the same room code. |

Run the headless suite as described in [the testing guide](docs/testing.md).
Keep xUnit, console adapter, UDP loopback and in-game results distinct.

## 4. Scenario coverage for consolidation

The following scenarios protect different guarantees. Match the actual assertions
and the fixture before replacing any of them.

| Scenario | Source test | Evidence to preserve |
|---|---|---|
| 3-peer combat state | `Tier4_DefectApplicationScenarios.S01_TriClientBossEncounter_MultiPeerReplication` | Per-peer HP and silk, tool unlock, expected wallet totals and palette color in a headless scenario. |
| Solo death | `Tier4_DefectApplicationScenarios.S02_SoloDeath_SpectatorMode_SafeGroundRevival` | Spectator toggle, model probe coordinates, revive HP and living host state. |
| Team wipe | `Tier4_DefectApplicationScenarios.S03_DualWipe_SimultaneousFatalStrike_SynchronizedReload` | A single trigger accepted by the atomic wipe model and both coordinators moving to epoch 2. |
| Reconnect model | `Tier4_DefectApplicationScenarios.S04_MidSessionDisconnect_SeamlessReconnectionCatchUp` | Enemy authority clears, two inventory broadcasts repeat and connection history stays intact. Wallet seeding uses a separate fixture. |
| Lagged mock link | `Tier4_DefectApplicationScenarios.S05_HighLatencyDegradation_And_Recovery` | At 75 ms configured latency, 15 ms jitter and 10% model loss, all expected actions arrive in order and the test sender reports no failures. |
| Seed and reconnect | `BeamSessionScenarios.SeedReproducesDeliveryAndSharedWallet` | Repeatable delivery trace for 2–4 nodes, dropped and retried events agree, replaced guest receives the wallet snapshot. |
| Wallet marker | `WalletPumpChecks.OrdinaryJoin` and `WalletPumpChecks.SeedRetry` | Production handshake through shims. Check save token, seed counts, retry interval and marker ordering. |
| UDP channels | `RealUdpLifecycleTests.RealUdp_AllGameChannels_DeliverPayloadsBothWays` | Real loopback delivery and payload bytes in both directions. |
| UDP backpressure | `EndToEndUdpReliabilityTests.AuthenticatedBackpressure_RetriesDroppedFramesAndDrainsInOrder` | Real loopback queue drains in order after controlled loss. The soak runner reuses this scenario. |

The test runner discovery list and TRX describe the complete suite. Table rows
above document selected scenarios and are not a test count.

## 5. Historical campaign metrics

The counts below are from the test consolidation campaign. See the historical [4.0.3
candidate verification](docs/testing.md#candidate-verification) for a later run.

| Suite / Tier | Category | Minimum Required | Delivered Count | Status |
|:------------:|----------|:----------------:|:---------------:|:------:|
| **`SilksongCoop.Tests` Tier 1** | Category-Partition Feature Tests | $\ge 5$ per feature ($\ge 125$) | **125** | PASS |
| **`SilksongCoop.Tests` Tier 2** | Boundary Value & Error Handling Tests | $\ge 5$ per feature ($\ge 125$) | **125** | PASS |
| **`SilksongCoop.Tests` Tier 3** | Pairwise Cross-Feature Tests | Combinatorial pairs ($\ge 8$) | **8** | PASS |
| **`SilksongCoop.Tests` Tier 4** | Real-World Application Workload Scenarios | $\ge 5$ end-to-end scenarios | **5** | PASS |
| **`SilksongCoop.Tests`** | Total xUnit Tests (10 Domain Directories) | $\ge 1836$ | **1846** | **PASS** |
| **`ModSourceChecks`** | Source-level `InventoryHooks` checks | $\ge 54$ | **54** | **PASS** |
| **`RuntimeChecks`** | Unity prober & object match checks | $\ge 17$ | **41** | **PASS** |
| **`WalletPumpChecks`** | Handshake coordinator boundary checks | $\ge 10$ | **10** | **PASS** |
| **Total Automated Checks** | **Full Verification Surface** | **$\ge 1920$** | **1951** | **VERIFIED** |
