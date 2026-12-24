# 📜 Step 12.64C: Transitive Vulnerability Scanning, License Compliance Policy & Deterministic SBOM Generation

> **Feature Implementation Step — Full Dependency Graph Security, SPDX License Governance & Reproducible SBOMs**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Companion Steps:* [Step 12.64A: CI Workflows, Container Base Images & Toolchain Pin Maintenance](STEP_12_64A_CI_CONTAINER_AND_TOOLCHAIN_PIN_MAINTENANCE.md) | [Step 12.64B: Package Integrity, Cryptographic Signatures, Provenance Verification & Build-Hook Guardrails](STEP_12_64B_PACKAGE_INTEGRITY_SIGNATURES_AND_PROVENANCE.md) | [Step 12.65: Nightly Slow / E2E Test Suite & Deterministic Flaky-Test Watchdog](STEP_12_65_NIGHTLY_E2E_SUITE_AND_FLAKY_TEST_WATCHDOG.md)  
> *Prerequisite & Related Steps:* [Step 12.63A: Scheduled TaskKind, Cron Trigger Engine, Markdown Sync & Generic Check-and-Update Workflow](STEP_12_63A_SCHEDULED_TASK_KIND_CRON_ENGINE_AND_CHECK_WORKFLOW.md) | [Step 12.63B: Deterministic Dependency Scanner, Maturity/Vulnerability Policy Engine & Ecosystem Adapters](STEP_12_63B_DETERMINISTIC_DEPENDENCY_SCANNER_AND_POLICY_ENGINE.md) | [Step 12.63C: Conditional Pipeline Routing, Deterministic Upgrade Workflow & Mandatory Silent-Breaking-Change Review](STEP_12_63C_DEPENDENCY_UPGRADE_WORKFLOW_AND_BREAKING_CHANGE_REVIEW.md) | [Step 12.63D: Scheduled Tasks UI, Dependency Upgrade Policy Settings & Upgrade Review Diagnostics](STEP_12_63D_SCHEDULED_TASKS_UI_AND_DEPENDENCY_POLICY_SETTINGS.md) | [Step 12.7A: Unified Security Findings Foundation](../archive/phase-12/STEP_12_7A_UNIFIED_SECURITY_DOMAIN_AND_DEVSKIM_SAST_BACKEND.md)  
> *Source Policy:* [AGENTS.md](../../AGENTS.md)  
> *Project Target:* `src/NightCodeForge.Core`, `src/NightCodeForge.Infrastructure`, `src/NightCodeForge.Web`, `tests/NightCodeForge.Core.Tests`, `tests/NightCodeForge.Infrastructure.Tests`  
> *Status:* Planned (`v0.3`) | *Target Framework:* .NET 10 (C# 13)

> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Executive Objective & Problem Statement

Scanning only directly declared packages leaves repositories exposed to three common compliance and security blind spots:

1. **Hidden Transitive Vulnerabilities:** Most real-world CVEs live 2–5 levels deep inside transitive dependencies; without inspecting the resolved lockfile/restore graph and supporting safe transitive pinning, vulnerable packages persist unseen.
2. **Silent License Drift:** An otherwise harmless patch/minor upgrade or newly added package can introduce an incompatible copyleft (`GPL`/`AGPL`/`SSPL`), source-available (`BUSL`), or missing license deep in the dependency tree.
3. **Missing Software Bill of Materials (SBOM):** Enterprise and release audits increasingly require reproducible, machine-readable CycloneDX or SPDX SBOMs tied directly to the exact resolved dependency graph.

This step adds **`ITransitiveDependencyGraphExtractor`**, deterministic **transitive vulnerability remediation**, **`WorkspaceLicensePolicy`** enforcement across upgrades and PRs, and deterministic **CycloneDX 1.5 / SPDX 2.3 SBOM generation**.

---

## 2. Target Architecture

```mermaid
flowchart TB
    Lock["Resolved Lockfiles & Restore Outputs\n(project.assets.json / packages.lock.json,\npackage-lock.json / pnpm-lock.yaml / yarn.lock)"] --> Graph["ITransitiveDependencyGraphExtractor\n(Direct + Transitive Edges, PURLs, Hashes)"]

    Graph --> Vuln["Transitive Vulnerability Scanner\n(NuGet Vuln Index + OSV.dev)"]
    Graph --> Lic["ILicensePolicyEvaluator\n(SPDX Allowlist / Denylist / Exceptions)"]
    Graph --> Sbom["ISbomGenerator\n(CycloneDX 1.5 / SPDX 2.3 JSON)"]

    Vuln --> Remediate["Remediation Planner\n(1. Direct Parent Bump -> 2. Transitive Pin\n-> 3. Unfixable Advisory Report)"]
    Remediate --> Eval["Step 12.63B Policy Evaluator\n& dependency-upgrade Workflow"]
    Lic --> Gate["Upgrade Filter, Pre-Review supply-chain-guard (FailGate)\n& Post-Review security-guardrail (BlockAutoMerge)"]
    Sbom --> Export["On-Demand UI Download,\nIn-PR Upgrade Refresh, or\nScheduledTriggerKind.SbomRefresh"]
```

---

## 3. Required Behaviors & Constraints

### 3.1 Full Transitive Graph Extraction & Vulnerability Remediation (`ITransitiveDependencyGraphExtractor`)
1. **Resolved Graph Parsing:**
   - Deterministically extract the complete resolved dependency graph—every direct and transitive package node, version, parent-child edge, canonical Package URL (`pkg:nuget/...`, `pkg:npm/...`), and lockfile content hash—from:
     - **NuGet / .NET:** `packages.lock.json` and/or `obj/project.assets.json` (producing accurate transitive parent chains per target framework).
     - **npm / Node.js:** `package-lock.json` (v2/v3), `pnpm-lock.yaml`, and `yarn.lock`.
     - Extensible interface aligned for future `PyPI` (`uv.lock`/`poetry.lock`), `Cargo` (`Cargo.lock`), and `Go` (`go.sum`) adapters.
2. **Transitive Vulnerability Scanning:**
   - Query `IVulnerabilityAdvisoryProvider` ([Step 12.63B](STEP_12_63B_DETERMINISTIC_DEPENDENCY_SCANNER_AND_POLICY_ENGINE.md)) for **every** node in the resolved graph (not only direct declarations).
3. **Deterministic 3-Tier Remediation Strategy:**
   - **Tier 1 — Direct Parent Upgrade First:** If upgrading an owning direct dependency (within workspace SemVer/age policy) resolves the vulnerable transitive node, always plan the direct parent upgrade instead of adding a pin.
   - **Tier 2 — Transitive Pin / Override (Configurable `AllowTransitivePinning`, default `true` for `High`/`Critical` CVEs):** When no policy-compliant direct parent release resolves the CVE yet, emit a deterministic transitive security pin:
     - NuGet: `<PackageVersion>` / transitive pinning in `Directory.Packages.props` (ensuring `<CentralPackageTransitivePinningEnabled>true</CentralPackageTransitivePinningEnabled>` is validated or enabled deterministically when emitting a CPM pin; or explicit `<PackageReference>` when CPM is not used).
     - npm: `overrides` (npm) / `pnpm.overrides` (pnpm) / `resolutions` (yarn) in `package.json`.
     - Tag every pin in `DependencyUpgradeManifest` with a `TransitiveSecurityPin` marker and linked advisory ID so subsequent runs detect and flag pins that become redundant once upstream parents catch up.
   - **Tier 3 — Unfixable Advisory Reporting:** When no fixed version exists upstream, record the advisory in `ScheduledTaskRunLog` and unified Security Findings ([Step 12.7A](../archive/phase-12/STEP_12_7A_UNIFIED_SECURITY_DOMAIN_AND_DEVSKIM_SAST_BACKEND.md)) and return [Step 12.63A](STEP_12_63A_SCHEDULED_TASK_KIND_CRON_ENGINE_AND_CHECK_WORKFLOW.md)'s `FindingsRecorded` outcome (never a misleading `NoChanges`) without spawning an unfixable PR loop.

### 3.2 Workspace License Compliance Policy (`WorkspaceLicensePolicy` & `ILicensePolicyEvaluator`)
1. **Authoritative SPDX Resolution:**
   - Resolve SPDX license expressions (e.g., `MIT`, `Apache-2.0`, `BSD-3-Clause`, `GPL-3.0-only`, compound `MIT OR Apache-2.0`, `LGPL-2.1-only AND MIT`) from NuGet package metadata (`.nuspec` / registration catalog) and npm packuments across the full resolved dependency graph.
   - Handle compound SPDX expressions deterministically (`OR` passes when at least one branch satisfies policy; `AND` passes only when every branch satisfies policy).
2. **Configurable Per-Workspace Policy (Persisted in [`AppDbContext`](../../src/NightCodeForge.Infrastructure/Data/AppDbContext.cs)):**
   - **`EnforcementMode`:** `AuditOnly` | `BlockAutoMerge` *(default)* | `FailGate`.
   - **`AllowedSpdxExpressions`:** optional strict allowlist (empty = allow any non-denied license).
   - **`DeniedSpdxExpressions`:** pattern list (e.g., `GPL-*`, `AGPL-*`, `SSPL-*`, `BUSL-*`).
   - **`FlagUnknownOrMissingLicense`:** boolean (default `true`).
   - **`FlagCustomLicenseFiles`:** boolean (default `true` — flags non-SPDX embedded license files requiring human review).
   - **`PackageExceptions`:** explicit per-package allowlist requiring a non-empty human justification note and optional reviewer/expiration timestamp.
3. **Enforcement Integration Points (Pre-Review vs Post-Review Split):**
   - **`dependency-upgrade` (`12.63B/C`):** Evaluate candidate upgraded graphs before applying/approving; never silently accept an upgrade introducing a newly denied or unknown license (exclude candidate, downgrade `MergeMode.Automatic`, or fail gate per `EnforcementMode`).
   - **Standard PRs (`supply-chain-guard` vs `security-guardrail`):** Aligning with [Step 12.64B](STEP_12_64B_PACKAGE_INTEGRITY_SIGNATURES_AND_PROVENANCE.md) and [Step 12.7B](../archive/phase-12/STEP_12_7B_DIFFGUARD_POST_REVIEW_GUARDRAIL_BACKEND.md)'s non-looping post-review invariant, run `FailGate` license enforcement inside pre-review **`supply-chain-guard`** (`deterministic-post-impl`, emitting `SecurityFindingDisposition.AgentLoopback` so the coding agent can replace the denied dependency). Run `BlockAutoMerge` and post-review defense-in-depth inside post-review **`security-guardrail`** strictly non-looping (`SecurityFindingDisposition.HumanReviewRequired` + hard-downgrade `MergeMode.Automatic` -> `ManualReviewRequired`).

### 3.3 Deterministic SBOM Generation (`ISbomGenerator`)
1. **Supported Formats:**
   - **CycloneDX 1.5 JSON** *(default)* and **SPDX 2.3 JSON**, produced strictly from the resolved transitive graph without requiring LLM involvement.
2. **Required Content & Reproducibility:**
   - Component PURL, name, exact resolved version, scope (`direct` vs `transitive`), dependency relationship edges, cryptographic hashes (when available from lockfile), resolved SPDX license expression, and known vulnerability/advisory references (CycloneDX `vulnerabilities` / VEX metadata).
   - **Deterministic Output:** Sort components and relationship edges canonically by PURL and omit unstable timestamps/random UUIDs when computing normalized diff comparison hashes so committed SBOM files never produce noisy empty diffs.
3. **Delivery Modes:**
   - **On-Demand Export:** Download CycloneDX/SPDX JSON directly from `DependencyPolicySettingsTab.razor` ([Step 12.63D](STEP_12_63D_SCHEDULED_TASKS_UI_AND_DEPENDENCY_POLICY_SETTINGS.md)) or Review Room.
   - **Dedicated `ScheduledTriggerKind.SbomRefresh`:** Extend `ScheduledTriggerKind` ([Step 12.63A](STEP_12_63A_SCHEDULED_TASK_KIND_CRON_ENGINE_AND_CHECK_WORKFLOW.md)) with `SbomRefresh` (`"sbom-refresh"` in `docs/tasks/*.md` frontmatter, `RequiresExternalNetwork = false`, default `OverlapPolicy.SkipIfActiveRun`) paired with a lightweight deterministic SBOM refresh workflow. When normalized SBOM content matches the repository file (e.g., `.nightcodeforge/sbom.cdx.json`), return `NoChanges` with zero LLM/GPU usage; when changed, spawn a deterministic commit/PR updating the artifact.
   - **Optional In-PR Refresh during `dependency-upgrade`:** When a workspace configures a committed SBOM path, `dependency-upgrade` ([Step 12.63C](STEP_12_63C_DEPENDENCY_UPGRADE_WORKFLOW_AND_BREAKING_CHANGE_REVIEW.md)) MAY optionally regenerate and commit the refreshed SBOM inside the same upgrade PR whenever dependencies change.

### 3.4 UI Surface (`DependencyPolicySettingsTab.razor` & Review Room)
1. **Settings Panel Extensions ([Step 12.63D](STEP_12_63D_SCHEDULED_TASKS_UI_AND_DEPENDENCY_POLICY_SETTINGS.md)):**
   - Add a dedicated **Licenses & SBOM** sub-section/sub-component inside `DependencyPolicySettingsTab.razor` (`📦 Dependencies` tab) containing the Transitive Remediation toggle (`AllowTransitivePinning` + min severity), `WorkspaceLicensePolicy` editor (enforcement mode, allow/deny lists, justified exceptions table), **Transitive & License Health Summary** panel, committed SBOM path configuration (for `SbomRefresh` and optional in-PR refresh), and **Export SBOM (CycloneDX / SPDX)** buttons.
2. **Review Room & Upgrade Summary Card:**
   - Surface newly resolved transitive CVEs, any `TransitiveSecurityPin` markers added/retired, and license shift warnings (`MIT -> GPL-3.0-only`, `Unknown License`) through unified Security Findings ([`SecurityReviewPanel.razor`](../../src/NightCodeForge.Web/Components/Review/SecurityReviewPanel.razor)) and the Upgrade Summary Card, adhering to `AGENTS.md` presentation separation and pure-CSS 3-layer scoped styles.

---

## 4. Deliverables & Testing Checklist

- [ ] **Graph Extraction & Transitive Remediation (`NightCodeForge.Core` & `NightCodeForge.Infrastructure`):**
  - [ ] Implement `ITransitiveDependencyGraphExtractor` for NuGet (`packages.lock.json` / `project.assets.json`) and npm (`package-lock.json`, `pnpm-lock.yaml`, `yarn.lock`).
  - [ ] Wire 3-tier remediation (direct parent upgrade -> opt-in `TransitiveSecurityPin` incl. CPM `CentralPackageTransitivePinningEnabled` -> unfixable advisory report returning `FindingsRecorded`) into `DependencyUpgradePolicyEvaluator` (`12.63B`).
- [ ] **License Compliance (`NightCodeForge.Core` & `NightCodeForge.Infrastructure`):**
  - [ ] Define `WorkspaceLicensePolicy`, EF Core migration in [`AppDbContext`](../../src/NightCodeForge.Infrastructure/Data/AppDbContext.cs), and `ILicensePolicyEvaluator` (including compound SPDX `AND`/`OR` evaluation and justified exceptions).
  - [ ] Wire `FailGate` license enforcement into pre-review `supply-chain-guard` (`deterministic-post-impl`, `AgentLoopback`) and `BlockAutoMerge` / defense-in-depth into non-looping post-review `security-guardrail` (unified Security Findings).
- [ ] **SBOM Generation & UI (`NightCodeForge.Core`, `NightCodeForge.Infrastructure`, `NightCodeForge.Web`):**
  - [ ] Implement deterministic `ISbomGenerator` outputting CycloneDX 1.5 JSON and SPDX 2.3 JSON with canonical PURL ordering and normalized diff checks.
  - [ ] Add `ScheduledTriggerKind.SbomRefresh` (`"sbom-refresh"`), lightweight deterministic SBOM refresh workflow, and optional in-PR SBOM refresh in `dependency-upgrade`.
  - [ ] Add **Licenses & SBOM** sub-component inside `DependencyPolicySettingsTab.razor` and Review Room warnings/badges.
- [ ] **Automated Testing (`*.Tests`):**
  - [ ] Unit tests for transitive graph parsing (NuGet & npm lockfiles), direct-parent-first vs transitive-pin planning (incl. CPM `CentralPackageTransitivePinningEnabled`), redundant-pin detection, SPDX compound `AND`/`OR` evaluation & exception handling, and deterministic CycloneDX/SPDX snapshot equality.
  - [ ] Integration tests verifying unfixable advisories return `FindingsRecorded` without PR loops, `SbomRefresh` returns `NoChanges` when normalized output is unchanged, `FailGate` loops back in pre-review `supply-chain-guard`, and `BlockAutoMerge` downgrades non-loopingly in post-review `security-guardrail`.
  - [ ] Run `dotnet test --filter "Category!=Acceptance&Category!=E2E"` during development and the full suite (including E2E) on completion per [AGENTS.md](../../AGENTS.md).
