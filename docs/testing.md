# Testing guide

## Current beta

The current prerelease is [v4.0.4-beta.2](https://github.com/Nirok85/silksong-coop-mod/releases/tag/v4.0.4-beta.2), built from [`6f3779c656b665e339057be6f660659256670d4e`](https://github.com/Nirok85/silksong-coop-mod/commit/6f3779c656b665e339057be6f660659256670d4e) with [protocol v15](protocol-v15.md). The release notes report preflight against Steam build 22479045 on Linux. Live Steam P2P, LAN/VPN and the full in-game matrix remain pending for this tagged beta.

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
- `tests/SilksongCoop.WalletPumpChecks` compiles the production handshake, packet routing, inventory application and selected sync managers. It checks category-specific sharing, consent ordering, readiness, receipt recovery, reconnect snapshots and peer isolation.
- `tests/SilksongCoop.SolSessionChecks` compiles the production session lifecycle against shims. It also runs a UDP loopback reconnect check through the production transport.

Both the full solution and the headless filter include all four console checks.
CI builds the headless filter and runs each console check explicitly.
After the Release build, run a console check by its project directory.

```bash
dotnet run --project tests/SilksongCoop.SolSessionChecks -c Release --no-build
```

Full release preflight takes
`-ManagedDir` and checks the actual game bindings. An invalid configured path
fails the release build. For release metadata without game DLLs, use
`pwsh ./scripts/preflight-release.ps1 -MetadataOnly`. Add `-AllowDirty` for a
working-tree candidate.

The `Remediation/E2ETiers` helpers exercise models. Production Core regressions cover wallet snapshot capture, serialization, assembly and application, counter replay, lifecycle handshakes and deferred damage. Use game clients to verify Unity physics, pickup FSM interleaving and two-instance gameplay.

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

## Candidate verification

For the current status use [verification by build and layer](../README.md#verification-by-layer). The following run is historical.

On 2026-11-29, the local 4.0.3/v14 working-tree candidate passed Release
preflight with `-AllowDirty -NoRestore`. The build reported zero warnings and
errors. xUnit passed 1907 tests, WalletPumpChecks 31, SolSessionChecks 7,
RuntimeChecks 43 and ModSourceChecks 54. BindingCheck verified 41 method
bindings and 7 fields. The 15-second network soak returned `SMOKE_PASS`, and
`verify-artifacts.ps1` verified all three archives.

Two Windows Unity clients ran Silksong 1.0.30000 in `Tut_01` over UDP loopback
with separate test saves. Both reached Ready and synchronized an ability
unlock. One client refused wallet receipts before disconnecting. The host
spent currency during the outage, and both balances matched after rejoining
the same room. The live run also checked ancestor renaming, nested pickup
exception cleanup, failed clone cleanup and diagnostic export.

Real Steam P2P needs a second Steam account. LAN/VPN, wider scene and revive
coverage, and visual menu checks are still pending. Use the [release
checklist](release-checklist.md#required-stable-release-matrix) for those scenarios and the
[older stability report](stability-plan-verification-2026-11-23.md) as a
record template. Repeat the release gates on the exact commit before publishing.

## Coverage boundaries

| Area | Automated coverage | Live coverage to check |
|---|---|---|
| Core protocol/state/pure logic | Yes | - |
| Real UDP connect/reconnect/retransmit | Yes (loopback) | Yes (LAN/VPN) |
| Reliable backlog cap and drop diagnostics | Yes (loopback) | - |
| Unity Harmony hooks and patch targets | Binding metadata and selected adapter behavior against shims | Harmony installation and actual Unity calls |
| Steam lobby/P2P/full mesh | Fake transport and lifecycle shims | Real Steam sessions, including 3+ |
| Scene transitions, saves, boss phases | No | Yes |
| Pending world/quest state across scene loads | Core rules only (`RevisionLedger`, packet size) | Yes |
| Release archives | Packaging script checks | Install smoke |

A green Core test run does not prove that the Mod compiled against the current game
build or that Steam/Unity behaviour is correct. Record the game version, mod
version, release commit SHA, OS, transport and result for every manual run.

## Adding tests

- Keep the xUnit project independent of Unity. Put adapter boundary tests in a console check project.
- Use `MockNetworkTransport.CreatePair()` for network scenarios.
- Remote application (`RemoteApplyScope`) lives in the Mod assembly and cannot be
  used from this project; model the receive rule directly in Core instead, or
  verify it manually in game.
- Static-analysis tests must account for partial classes (check every
  `SilksongCoopPlugin*.cs` file).
