# Documentation Hub

Welcome to the Silksong Co-op documentation hub.

User-facing setup instructions and guides are located in the [English README](../README.md) and [Russian README](../README.ru.md).

## Release channels

| Channel | Version | Wire protocol | Package |
| --- | --- | --- | --- |
| Stable | v4.0.1 · `3df307fa0393` | [v12](protocol-v12.md) | [Stable downloads](https://github.com/Nirok85/silksong-coop-mod/releases/tag/v4.0.1) |
| Beta | v4.0.4-beta.2 · `6f3779c656b6` | [v15](protocol-v15.md) | [Beta downloads](https://github.com/Nirok85/silksong-coop-mod/releases/tag/v4.0.4-beta.2) |
| Development | **4.0.4** | [v15](protocol-v15.md) | Built from the current source tree |

Live validation for v4.0.4-beta.2 is incomplete. See the [tagged beta evidence](testing.md#current-beta) and [release checklist](release-checklist.md).

---

## Maintainer references

Core architectural and operational specifications governing current development:

| Document | Purpose |
|---|---|
| [Architecture](architecture.md) | System overview, module decomposition (`Core` vs `Mod`), transport abstraction, and data flow. |
| [Protocol v15](protocol-v15.md) | Current beta and development wire protocol with opt-in progress sharing. |
| [Protocol v14](protocol-v14.md) | Historical wire protocol for the 4.0.3 beta and its ordered World catch-up. |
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
| [Unified audit & closure registry](audit-2026-12-01.md) | 2026-12-01 | Hydrogen (H1–H4) & Sol (S1–S5) findings registry, base SHA comparison (`dac3359` vs `d2dd6f9` and `2603463`), test matrix, and beta/stable release gates. |
| [Sol audit closure report](audit-sol-2026-12-01.md) | 2026-12-01 | Sol team S1–S5 findings, `PairedTestTransport` two-coordinator tests, and live Unity checklist. |
| [Current verification](../README.md#verification-by-layer) | Current | Coverage and evidence by build, commit and platform. |
| [Historical candidate verification](testing.md#candidate-verification) | 2026-11-29 | Historical 4.0.3 working tree evidence. |
| [Audit](audit-2026-11-29.md) · [Sol plan](plan-sol-2026-11-29.md) · [Hydrogen plan](plan-hydrogen-2026-11-29.md) | 2026-11-29 | Historical audit findings and acceptance criteria for the 4.0.3 candidate. |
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
