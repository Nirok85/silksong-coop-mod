# Testing guide

## Running tests

```bash
dotnet restore SilksongCoop.Headless.slnf --locked-mode
dotnet build SilksongCoop.Headless.slnf -c Release --no-restore -p:TreatWarningsAsErrors=true
dotnet test tests/SilksongCoop.Tests/SilksongCoop.Tests.csproj -c Release --no-build
```

The test project references `SilksongCoop.Core` only — it must not reference
`SilksongCoop.Mod` (the Mod needs the game's managed assemblies).

## Production adapter checks

Production adapter checks compile production code against small shims:

- `tests/SilksongCoop.RuntimeChecks` compiles the production revive prober and pickup adapter. It checks body bounds, bounded queries, support surfaces, drop identity, scene handles and ambiguity.
- `tests/SilksongCoop.ModSourceChecks` compiles production `InventoryHooks.cs` and `RemoteApplyScope.cs` and checks the save-bool whitelist, hook guards and category forwarding.
- `tests/SilksongCoop.WalletPumpChecks` compiles the production `PeerHandshakeCoordinator` and `PacketSender`. Its boundary shims exercise marker retry, interrupted and duplicate snapshots, local stages, and per-peer isolation on timeout.

Both solution files include the three console checks. CI builds the headless
filter, then runs each console check explicitly. Full release preflight takes
`-ManagedDir` and checks the actual game bindings. An invalid configured path
fails the release build. For release metadata without game DLLs, use
`./scripts/preflight-release.ps1 -MetadataOnly`.

The `Remediation/E2ETiers` simulation helpers are model tests, not actual Unity end-to-end tests. Production Core regressions cover wallet snapshot capture/serialization/assembly/application, counter replay, lifecycle handshakes and deferred damage. Real Unity physics, pickup FSM interleaving and two-instance gameplay still require in-game verification.

## Test harnesses

- `DualClientTestHarness` runs paired production Core services over virtual
  links. `MockNetworkTransport` can model latency, jitter and packet loss.
- `DefectTestHarness` and `RemediationTestHarness` provide scenario doubles and
  pure models. They do not run Steam, Unity or the production UDP socket.
- `Integration/` includes real UDP loopback cases. It also contains virtual
  integration cases. Check the fixture of each test for its actual transport.
- `FakeSteamTransport` is an in-memory double. The Steam lobby and callbacks
  still require a real client run.

See [TEST_INFRA.md](../TEST_INFRA.md) for the virtual and real-time fixtures,
test file locations and scenario coverage.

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