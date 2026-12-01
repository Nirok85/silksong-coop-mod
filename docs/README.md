# Documentation Hub

Welcome to the Silksong Co-op documentation hub.

User-facing setup instructions and guides are located in the [English README](../README.md) and [Russian README](../README.ru.md).

## Current Release Status (v4.0.1 / Protocol v12)

- **Mod Version**: `4.0.1`
- **Protocol**: [v12](protocol-v12.md) (binary wire format)
- **Target Game**: Steam PC release of *Hollow Knight: Silksong* (see [Game Compatibility](game-compatibility.md))
- **Release Notes**: [CHANGELOG.md](../CHANGELOG.md)
- **Release Preflight**: [Release Checklist](release-checklist.md) and [Packaging Guide](RELEASING.md)

The development build is `4.0.4` and uses [protocol v15](protocol-v15.md). See [verification by build and layer](../README.md#verification-by-layer) for all current results.

---

## Maintainer references

Core architectural and operational specifications governing current development:

| Document | Purpose |
|---|---|
| [Architecture](architecture.md) | System overview, module decomposition (`Core` vs `Mod`), transport abstraction, and data flow. |
| [Protocol v15](protocol-v15.md) | Development wire protocol and opt-in save sharing. |
| [Protocol v14](protocol-v14.md) | Wire protocol for the 4.0.3 beta and its ordered World catch-up. |
| [Protocol v12](protocol-v12.md) | Wire protocol for published versions 4.0.0 and 4.0.1. |
| [State Authority](state-authority.md) | Host authority model, distributed entity replication, pickup deduplication, and revision ledgers. |
| [Co-op Invariants](coop-invariants.md) | Historical implementation checklist with links to the current rules. |
| [Game Compatibility](game-compatibility.md) | Compatibility matrix, game assembly dependencies, and runtime environment checks. |
| [Testing Guide](testing.md) | Automated testing architecture, test tiers, deterministic mock simulations, and live game checks. |
| [Reconnect and Resync](reconnect-and-resync.md) | Reconnection, state replay, wallet recovery and readiness. |
| [3+ Player Scaling Analysis](multiplayer-3plus-analysis.md) | Analysis and operational bounds for 3+ player Steam sessions. |
| [CI Mod Runner Job](ci-mod-job.md) | GitHub Actions CI runner matrix, headless execution, and secrets handling. |
| [Packaging & Release Process](RELEASING.md) | Release packaging scripts, PDB path mapping and verification of published artifacts. |
| [Release Checklist](release-checklist.md) | Operational pre-flight checklist for publishing releases. |
| [Localization & Translating](translating.md) | XML string catalogs, localization workflow, and translation fallbacks. |
| [Security Policy](../SECURITY.md) | Multiplayer trust model, save file mutation impact, and vulnerability disclosure. |
| [Third-Party Notices](../THIRD-PARTY-NOTICES.md) | Licensing information for BepInEx, HarmonyX, and third-party dependencies. |

---

## Active Plans & Verification Records

Recent verification milestones, test infrastructure specifications, and active checklists:

| Document | Date | Description |
|---|---|---|
| [Current verification](../README.md#verification-by-layer) | Current | Coverage and evidence by build, commit and platform. |
| [Candidate verification](testing.md#candidate-verification) | 2026-11-29 | Historical 4.0.3 working tree evidence. |
| [Audit](audit-2026-11-29.md) · [Sol plan](plan-sol-2026-11-29.md) · [Hydrogen plan](plan-hydrogen-2026-11-29.md) | 2026-11-29 | Audit findings and acceptance criteria for the 4.0.3 candidate. |
| [Audit findings registry](audit-findings-2026-11-28.md) | 2026-11-28 | Findings and verification from the prior audit. |
| [Stability Integration Review](stability-integration-review-2026-11-24.md) | 2026-11-24 | Branch integration, release gate fixes and test evidence. |
| [Stability Plan Verification](stability-plan-verification-2026-11-23.md) | 2026-11-23 | Earlier stability verification and a template for the live test matrix. |
| [Full Repository Audit Campaign Report](audit-campaign-report.md) | 2026-11-18 | Consolidated findings and remediation roadmap across all subsystems. |
| [Audit Campaign Execution Log](audit-campaign-log.md) | 2026-11-18 | Campaign execution checkpoints and milestone progression log. |
| [Beam Max Execution Log](beam-max-execution.md) | 2026-11-18 | BEAM_MAX implementation execution and verification checkpoint log. |
| [Beam Max Milestones](beam-max-milestones.md) | 2026-11-18 | Milestone status and task completion registry for BEAM_MAX. |
| [Teamwork Spec](teamwork-spec.md) | 2026-11-18 | Teamwork campaign specification and operational boundaries. |
| [Verification Status (2026-11-16)](verification-2026-11-16.md) | 2026-11-16 | Automated preflight and test run records for protocol v12 development. |
| [Verification Status (2026-11-14)](verification-2026-11-14.md) | 2026-11-14 | Initial automated verification records and test baseline. |
| [Test Infrastructure Spec](../TEST_INFRA.md) | — | Four-tier test suite architecture, headless CI, and deterministic virtual timing. |
| [Test Readiness Record](../TEST_READY.md) | 2026-11-18 | Historical headless test campaign sign-off. |
| [Environment Work Checklist](../TODO.md) | — | Runtime visual effects, clone geometry, and physics prober tasks. |

---

## Historical records

The following documents represent historical records, superseded improvement plans, earlier wire protocol versions, and older audit logs preserved for reference:

### Historical Wire Protocols
- [Protocol v13](protocol-v13.md) — Development version 4.0.2 with scene-scoped world events and identified fragments.
- [Protocol v11](protocol-v11.md) — Used in v3.3.x beta builds.
- [Protocol v10](protocol-v10.md) — Legacy packet layout and serialization.
- [Protocol v8](protocol-v8.md) — Early cooperative networking format.
- [Migration Guide 2.x to 3.0](migration-2.x-to-3.0.md) — Architectural transition notes from v2.x to v3.0.

### Historical Audits & Reviews
- [Read-Only Audit (2026-11-16)](audit-2026-11-16.md) — Static review and bounded task list.
- [Audit Fixes for v3.3.4](audit-fixes-3.3.4.md) — Fixes applied for release v3.3.4.
- [Code Review (2026-10-28)](code-review-2026-10-28.md) — Early code review and defect analysis.
- [Copilot Remediation Status](copilot-remediation-status.md) — Status log of early automated remediations.

### Historical Smoke Tests & Execution Logs
- [Smoke Test v3.3.3](smoke-3.3.3.md) — Verification results for release v3.3.3.
- [Smoke Test v3.3.2](smoke-3.3.2.md) — Verification results for release v3.3.2.
- [Campaign Log (2026-11-08)](campaign-log-2026-11-08.md) — Historical milestone tracking log.
- [Execution Log (2026-11-09)](execution-log-2026-11-09.md) — Release build execution log.

### Superseded Plans & Baselines
- [Global Improvement Plan (2026-11)](global-improvement-plan-2026-11.md) — High-level backlog and task categorization.
- [Improvement Plan (2026-11)](improvement-plan-2026-11.md) — Subsystem improvement planning.
- [Original Improvement Plan](improvement-plan.md) — Initial roadmap for stabilization.
- [Quality and Stability Plan](quality-stability-plan.md) — Architectural stabilization guidelines.
- [Performance Baseline (2026-11)](perf-baseline-2026-11.md) — Early benchmark measurements.
