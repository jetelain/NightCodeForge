# 🔐 Step 12.64B: Package Integrity, Cryptographic Signatures, Provenance Verification & Build-Hook Guardrails

> **Feature Implementation Step — Cryptographic Artifact Verification & Agent-Introduced Supply-Chain Defense**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Companion Steps:* [Step 12.64A: CI Workflows, Container Base Images & Toolchain Pin Maintenance](STEP_12_64A_CI_CONTAINER_AND_TOOLCHAIN_PIN_MAINTENANCE.md) | [Step 12.64C: Transitive Vulnerability Scanning, License Compliance Policy & Deterministic SBOM Generation](STEP_12_64C_TRANSITIVE_VULNERABILITIES_LICENSE_POLICY_AND_SBOM.md) | [Step 12.65: Nightly Slow / E2E Test Suite & Deterministic Flaky-Test Watchdog](STEP_12_65_NIGHTLY_E2E_SUITE_AND_FLAKY_TEST_WATCHDOG.md)  
> *Prerequisite & Related Steps:* [Step 12.63B: Deterministic Dependency Scanner, Maturity/Vulnerability Policy Engine & Ecosystem Adapters](STEP_12_63B_DETERMINISTIC_DEPENDENCY_SCANNER_AND_POLICY_ENGINE.md) | [Step 12.63C: Conditional Pipeline Routing, Deterministic Upgrade Workflow & Mandatory Silent-Breaking-Change Review](STEP_12_63C_DEPENDENCY_UPGRADE_WORKFLOW_AND_BREAKING_CHANGE_REVIEW.md) | [Step 12.7A: Unified Security Findings Foundation](../archive/phase-12/STEP_12_7A_UNIFIED_SECURITY_DOMAIN_AND_DEVSKIM_SAST_BACKEND.md) | [Step 12.7B: DiffGuard Post-Review Guardrail Backend](../archive/phase-12/STEP_12_7B_DIFFGUARD_POST_REVIEW_GUARDRAIL_BACKEND.md) | [Step 12.7C: Unified Security Review UI](../archive/phase-12/STEP_12_7C_UNIFIED_SECURITY_REVIEW_AND_SETTINGS_UI.md) | [Step 12.21A: Envoy Egress Proxy Sidecar](STEP_12_21A_ENVOY_EGRESS_PROXY_SIDECAR_AND_IPTABLES_REDIRECTION.md) | [Step 12.55A: Sandbox Customization Domain & Keyring Secrets](STEP_12_55A_SANDBOX_CUSTOMIZATION_DOMAIN_KEYRING_AND_HANDOFF_BINDINGS.md)  
> *Source Policy:* [AGENTS.md](../../AGENTS.md)  
> *Project Target:* `src/NightCodeForge.Core`, `src/NightCodeForge.Infrastructure`, `src/NightCodeForge.Web`, `tests/NightCodeForge.Core.Tests`, `tests/NightCodeForge.Infrastructure.Tests`  
> *Status:* Planned (`v0.3`) | *Target Framework:* .NET 10 (C# 13)

> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Executive Objective & Problem Statement

Release-age cooldowns ([Step 12.63B](STEP_12_63B_DETERMINISTIC_DEPENDENCY_SCANNER_AND_POLICY_ENGINE.md)) reduce exposure to brand-new compromised releases, yet leave two major supply-chain gaps for AI-assisted software development:

1. **Unverified Artifact Integrity & Provenance:** Without checking lockfile content hashes, package signatures, Sigstore provenance attestations, OCI digests, or dependency-confusion mappings (`packageSourceMapping`), compromised registry mirrors or substituted artifacts can enter builds undetected.
2. **Agent-Introduced Supply-Chain Risk:** On regular feature/bug-fix PRs, a coding agent can hallucinate a package name vulnerable to **slopsquatting**, silently introduce a brand-new dependency for a trivial helper, or edit install/build hooks (`Directory.Build.targets`, `postinstall`, `nuget.config`, `.npmrc`, `.github/workflows/**`).

This step introduces **`WorkspaceSupplyChainPolicy`**, deterministic cryptographic verification (**`IPackageIntegrityVerifier`**), locked-restore enforcement, and AI-specific **New-Dependency / Slopsquatting & Build-Hook Tamper Guardrails** integrated into NightCodeForge's unified Security Findings pipeline ([Step 12.7A–C](../archive/phase-12/STEP_12_7C_UNIFIED_SECURITY_REVIEW_AND_SETTINGS_UI.md)).

---

## 2. Target Architecture

```mermaid
flowchart TB
    subgraph UpgradePath ["dependency-upgrade Workflow (Step 12.63C)"]
        Apply["DeterministicDependencyUpgradeStage\n(Manifests + Lockfiles)"] --> Verify["IPackageIntegrityVerifier\n(Locked Restore, NuGet Signatures,\nnpm Integrity/Sigstore, OCI Digest/Cosign,\nActions SHA Pin)"]
    end

    subgraph RegularPath ["Standard PR Workflows (Pre-Review vs Post-Review Split)"]
        Diff["PR Git Diff Inspection"] --> PreGate["Pre-Review: supply-chain-guard\n(deterministic-post-impl)\nToo-Young / Missing / Deprecated / Vulnerable New Deps"]
        Diff --> PostGate["Post-Review: security-guardrail\n(deterministic-post-review — Non-Looping)\nBuild-Hook Tamper + Mature New Deps"]
    end

    Verify -->|Hash mismatch / invalid signature| FailFast["Fail Stage Fatally\n(SupplyChainIntegrityException — No Loopback)"]
    Verify -->|Policy warning / missing provenance| Findings["Unified Security Findings (Step 12.7A/C)"]
    PreGate -->|Remediable violation| LoopBack["AgentLoopback -> implementation"]
    PreGate --> Findings
    PostGate --> Findings
    Findings --> Action{"Severity / Policy Decision"}
    Action -->|HumanReviewRequired| Downgrade["Hard-Downgrade MergeMode.Automatic\nto ManualReviewRequired"]
```

---

## 3. Required Behaviors & Constraints

### 3.1 Workspace Supply-Chain Integrity Policy (`WorkspaceSupplyChainPolicy`)
1. **Per-Workspace Configuration (Persisted via EF Core in [`AppDbContext`](../../src/NightCodeForge.Infrastructure/Data/AppDbContext.cs)):**
   - **`EnforceLockedRestore`** *(bool, default `false`; surfaced as recommended when lockfiles exist)*: enforces reproducible locked restores (`dotnet restore --locked-mode` when `packages.lock.json` is present; `npm ci` when `package-lock.json` is present) during Stage 2/4/6 verification and all standard workflows. **Stage 1 exemption:** `dependency-upgrade` Stage 1 (`deterministic-dep-upgrade`) intentionally regenerates lockfiles and is exempt from `--locked-mode` / `npm ci`.
   - **`NuGetSignaturePolicy`:** `WarnUnsigned` *(default)* | `RequireAnySignature` | `RequireAuthorSignature` | `TrustedFingerprintsOnly`, paired with optional trusted certificate SHA-256 fingerprint allowlist.
   - **`NpmProvenancePolicy`:** `Off` | `WarnMissingProvenance` *(default)* | `RequireRegistrySignature` | `RequireSigstoreProvenanceForSupported`.
   - **`ContainerDigestPolicy`:** `AllowMutableTags` | `WarnMutableTags` *(default)* | `RequireSha256Digest` | `RequireCosignAttestation`.
   - **`GitHubActionsPinPolicy`:** `AllowMutableTags` | `WarnMutableTags` *(default)* | `RequireCommitSha`.
   - **`GuardUnauthorizedNewDependencies`** *(bool, default `true`)*: enables the new-dependency / slopsquatting check on all non-`dependency-upgrade` workflows.
   - **`GuardBuildHooksAndRegistryConfig`** *(bool, default `true`)*: enables tamper detection on install/build hooks and feed configuration files.
   - **`RequirePackageSourceMapping`** *(bool, default `true` when private feeds are declared)*: checks `nuget.config` for `<packageSourceMapping>` and `.npmrc` for scoped registries to mitigate dependency-confusion attacks.

### 3.2 Cryptographic Signature, Hash & Provenance Verification (`IPackageIntegrityVerifier`)
1. **NuGet Verification:**
   - Validate `packages.lock.json` `contentHash` entries and run `dotnet nuget verify --all` inside the sandbox against restored packages for the upgraded/added package set.
   - Evaluate signature status (valid author/repository signature, signer certificate fingerprint, timestamp validity) against `NuGetSignaturePolicy`.
   - Inspect `nuget.config` whenever multiple or private package feeds exist; emit a dependency-confusion finding if `packageSourceMapping` is missing.
2. **npm Verification:**
   - Validate `package-lock.json` cryptographic `integrity` (`sha512-...`) entries against registry metadata.
   - Execute registry signature and Sigstore provenance attestation verification (`npm audit signatures` / registry attestation metadata) inside the sandbox per `NpmProvenancePolicy`.
3. **Containers & GitHub Actions Verification ([Step 12.64A](STEP_12_64A_CI_CONTAINER_AND_TOOLCHAIN_PIN_MAINTENANCE.md)):**
   - Verify every `@sha256:` digest in modified `Dockerfile`s matches the authoritative OCI registry manifest digest (and run `cosign verify` when `ContainerDigestPolicy == RequireCosignAttestation`, failing fast if `cosign` is unavailable or verification fails).
   - Verify every external `uses:` entry touched in `.github/workflows/**` uses a valid 40-character commit SHA resolving to an existing upstream commit when `GitHubActionsPinPolicy == RequireCommitSha`.
4. **Fail-Fast Integrity Enforcement (Zero Silent Bypass):**
   - Corrupted content hashes, tampered archives, failed cryptographic signatures, failed Sigstore/Cosign attestations, or invalid SHA pins MUST throw a dedicated domain exception (`SupplyChainIntegrityException`) and block progression to `Ready`—never silently downgraded to a warning or retried blindly by an AI agent.
   - Air-Gapped mode ([Step 12.20A](../archive/phase-12/STEP_12_20A_AIR_GAPPED_MODE_AND_WEB_SEARCH_DEACTIVATION.md)) MUST skip live online registry verification checks with an explicit warning finding while still validating local lockfile hashes and locally verifiable signatures.

### 3.3 AI-Agent Slopsquatting, New-Dependency & Build-Hook Tamper Guard (Pre-Review vs Post-Review Split)
To preserve [Step 12.7B](../archive/phase-12/STEP_12_7B_DIFFGUARD_POST_REVIEW_GUARDRAIL_BACKEND.md)'s invariant that post-review [`DeterministicSecurityGuardrailStage`](../../src/NightCodeForge.Core/Workflow/Stages/DeterministicSecurityGuardrailStage.cs) **never loops back to the coding LLM**, enforcement is split cleanly across two deterministic sub-stages:

1. **Pre-Review Remediable Gate (`supply-chain-guard` in `deterministic-post-impl`):**
   - On any **non-`dependency-upgrade`** workflow, deterministically diff dependency manifests (`*.csproj`, `*.fsproj`, `Directory.Packages.props`, `package.json`, etc.) between `base_branch` and the feature branch.
   - Whenever a **new package** is added (not allowlisted by `SecurityGuardrailOptions.WellKnownSafePackages` / `WellKnownSafeTestPackages` from [Step 12.7B](../archive/phase-12/STEP_12_7B_DIFFGUARD_POST_REVIEW_GUARDRAIL_BACKEND.md)) or a package **source/registry** changes:
     - When online, verify registry existence, check `MinimumReleaseAgeDays` ([Step 12.63B](STEP_12_63B_DETERMINISTIC_DEPENDENCY_SCANNER_AND_POLICY_ENGINE.md)), deprecation status, and OSV vulnerability advisories.
     - Fail the pre-review gate with `SecurityFindingDisposition.AgentLoopback` and loop back to `implementation` for **remediable policy errors**: missing/hallucinated package on registry, newly added package younger than `MinimumReleaseAgeDays`, deprecated package, or blocking vulnerability advisory.
2. **Post-Review Non-Looping Guardrail (`security-guardrail` / `DiffGuard` in `deterministic-post-review`):**
   - **Never loops back to the coding LLM.** Emits `SecurityFindingDisposition.HumanReviewRequired` findings and hard-downgrades `MergeMode.Automatic` to `MergeMode.ManualReviewRequired` for:
     - **Mature New Dependencies:** any newly added package not covered by `WellKnownSafePackages` / `WellKnownSafeTestPackages`, detailing package name, version, age, publisher/source, and advisories.
     - **Build-Hook & Supply-Chain File Tamper Guard:** modifications to supply-chain-sensitive paths/keys (`nuget.config`, `.npmrc`, MSBuild `*.targets` / `Directory.Build.targets` / `<Exec>` tasks, `package.json` lifecycle scripts `preinstall`/`install`/`postinstall`/`prepare`, `.github/workflows/**`, and `Dockerfile` / `*.Dockerfile`) unless explicitly authorized by the task's workflow/scope configuration.
3. **Cryptographic Integrity Failures (Fatal, No Loopback):**
   - Hash mismatches, invalid NuGet/npm signatures, failed Sigstore/Cosign attestations, and invalid Actions SHA pins throw `SupplyChainIntegrityException` immediately and fail the stage fatally (no agent loopback, matching §3.2.4).

### 3.4 Unified Security Findings, Settings Consolidation & Review Room Surface
1. **Reuse Step 12.7A–C Infrastructure & Consolidate Under `📦 Dependencies`:**
   - Emit all integrity, provenance, dependency-confusion, slopsquatting, and build-hook findings through the unified Security Findings pipeline (`12.7A`) so they render natively inside [`SecurityReviewPanel.razor`](../../src/NightCodeForge.Web/Components/Review/SecurityReviewPanel.razor) without introducing a parallel findings store.
   - Surface compact verification badges (*"NuGet Signature Verified"*, *"npm Sigstore Provenance"*, *"OCI Digest Pinned"*, *"New Dependency Introduced"*) inside the Upgrade Summary Card ([Step 12.63D](STEP_12_63D_SCHEDULED_TASKS_UI_AND_DEPENDENCY_POLICY_SETTINGS.md)).
   - Configure `WorkspaceSupplyChainPolicy` inside a dedicated **Supply-Chain Integrity** sub-section/sub-component of `DependencyPolicySettingsTab.razor` (`📦 Dependencies` tab), cross-linking `SecuritySettingsTab.razor`'s `WellKnownSafePackages` / `WellKnownSafeTestPackages` allowlist.

---

## 4. Deliverables & Testing Checklist

- [ ] **Domain & Policy (`NightCodeForge.Core` & `NightCodeForge.Infrastructure`):**
  - [ ] Define `WorkspaceSupplyChainPolicy`, `SupplyChainIntegrityException`, and EF Core migration in [`AppDbContext`](../../src/NightCodeForge.Infrastructure/Data/AppDbContext.cs).
- [ ] **Cryptographic Verifiers & Guardrails (`NightCodeForge.Core` & `NightCodeForge.Infrastructure`):**
  - [ ] Implement `IPackageIntegrityVerifier` covering NuGet (`dotnet nuget verify`, `packages.lock.json` hashes, `packageSourceMapping`), npm (`sha512` integrity, `npm audit signatures` / Sigstore provenance), OCI digest/optional Cosign verification, and GitHub Actions SHA verification.
  - [ ] Add `EnforceLockedRestore` support to Stage 2/4/6 verification and standard deterministic build/restore stages (exempting Stage 1 lockfile regeneration), add pre-review `supply-chain-guard` (`deterministic-post-impl`, `AgentLoopback` on remediable new-dependency errors), and integrate non-looping `HumanReviewRequired` build-hook tamper + mature new-dependency checks (respecting `WellKnownSafePackages`) into post-review `security-guardrail` / `DiffGuard`.
- [ ] **UI & Review Integration (`NightCodeForge.Web`):**
  - [ ] Emit unified Security Findings to [`SecurityReviewPanel.razor`](../../src/NightCodeForge.Web/Components/Review/SecurityReviewPanel.razor), surface verification badges in the Upgrade Summary Card, and expose `WorkspaceSupplyChainPolicy` controls in a dedicated **Supply-Chain Integrity** sub-component inside `DependencyPolicySettingsTab.razor` (cross-linking `SecuritySettingsTab.razor`'s `WellKnownSafePackages`).
- [ ] **Automated Testing (`*.Tests`):**
  - [ ] Unit/integration tests for hash mismatch & invalid signature fail-fast (`SupplyChainIntegrityException`), `packageSourceMapping` dependency-confusion warning, locked-restore flag enforcement (and Stage 1 exemption), pre-review `supply-chain-guard` `AgentLoopback` on too-young/missing/deprecated/vulnerable new packages, post-review `security-guardrail` non-looping `HumanReviewRequired` + `MergeMode.Automatic` downgrade for build-hook tampering (`postinstall`, `<Exec>`, `nuget.config`) and mature new dependencies, and Air-Gapped offline hash-only fallback.
  - [ ] Run `dotnet test --filter "Category!=Acceptance&Category!=E2E"` during development and the full suite (including E2E) on completion per [AGENTS.md](../../AGENTS.md).
