# 🐳 Step 12.64A: CI Workflows, Container Base Images & Toolchain Pin Maintenance

> **Feature Implementation Step — Extending Deterministic Upgrades to Docker, GitHub Actions & SDK Toolchains**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Companion Steps:* [Step 12.64B: Package Integrity, Cryptographic Signatures, Provenance Verification & Build-Hook Guardrails](STEP_12_64B_PACKAGE_INTEGRITY_SIGNATURES_AND_PROVENANCE.md) | [Step 12.64C: Transitive Vulnerability Scanning, License Compliance Policy & Deterministic SBOM Generation](STEP_12_64C_TRANSITIVE_VULNERABILITIES_LICENSE_POLICY_AND_SBOM.md) | [Step 12.65: Nightly Slow / E2E Test Suite & Deterministic Flaky-Test Watchdog](STEP_12_65_NIGHTLY_E2E_SUITE_AND_FLAKY_TEST_WATCHDOG.md)  
> *Prerequisite & Related Steps:* [Step 12.63A: Scheduled TaskKind, Cron Trigger Engine, Markdown Sync & Generic Check-and-Update Workflow](STEP_12_63A_SCHEDULED_TASK_KIND_CRON_ENGINE_AND_CHECK_WORKFLOW.md) | [Step 12.63B: Deterministic Dependency Scanner, Maturity/Vulnerability Policy Engine & Ecosystem Adapters](STEP_12_63B_DETERMINISTIC_DEPENDENCY_SCANNER_AND_POLICY_ENGINE.md) | [Step 12.63C: Conditional Pipeline Routing, Deterministic Upgrade Workflow & Mandatory Silent-Breaking-Change Review](STEP_12_63C_DEPENDENCY_UPGRADE_WORKFLOW_AND_BREAKING_CHANGE_REVIEW.md) | [Step 12.63D: Scheduled Tasks UI, Dependency Upgrade Policy Settings & Upgrade Review Diagnostics](STEP_12_63D_SCHEDULED_TASKS_UI_AND_DEPENDENCY_POLICY_SETTINGS.md) | [Step 12.45A: Cross-Platform Layered Container Images & Named Toolchain Volumes](STEP_12_45A_CROSS_PLATFORM_LAYERED_CONTAINER_IMAGES_AND_TOOLCHAIN_VOLUMES.md)  
> *Source Policy:* [AGENTS.md](../../AGENTS.md)  
> *Project Target:* `src/NightCodeForge.Core`, `src/NightCodeForge.Infrastructure`, `src/NightCodeForge.Web`, `tests/NightCodeForge.Core.Tests`, `tests/NightCodeForge.Infrastructure.Tests`  
> *Status:* Planned (`v0.3`) | *Target Framework:* .NET 10 (C# 13)

> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Executive Objective & Problem Statement

Application package managers (`NuGet`, `npm`) represent only part of a repository's supply chain and runtime surface. Real-world repositories also rely on pinned infrastructure and build definitions that silently drift, run mutable tags, or miss security patches:

1. **Container Base Images (`Dockerfile`):** Unpinned or stale base images (`FROM mcr.microsoft.com/dotnet/aspnet:10.0`, `node:22-alpine`) accumulate OS CVEs or drift unexpectedly on rebuilds when tags mutate upstream.
2. **GitHub Actions Workflows (`.github/workflows/*.yml`):** Mutable tags (`@v4`, `@main`) expose CI pipelines and release credentials to upstream tag-hijacking attacks, while outdated actions run deprecated Node runtimes.
3. **SDK & CLI Toolchains (`global.json`, `.config/dotnet-tools.json`, `.nvmrc`, `rust-toolchain.toml`, `go.mod`):** Build reproducibility erodes when repository toolchain pins fall behind security patches or diverge from container toolchains ([Step 12.45A](STEP_12_45A_CROSS_PLATFORM_LAYERED_CONTAINER_IMAGES_AND_TOOLCHAIN_VOLUMES.md)).

This step plugs three new **`IDependencyEcosystemAdapter`** implementations—**`DockerContainerAdapter`**, **`GitHubActionsAdapter`**, and **`ToolchainPinAdapter`**—directly into [Step 12.63B](STEP_12_63B_DETERMINISTIC_DEPENDENCY_SCANNER_AND_POLICY_ENGINE.md)'s deterministic policy engine and [Step 12.63C](STEP_12_63C_DEPENDENCY_UPGRADE_WORKFLOW_AND_BREAKING_CHANGE_REVIEW.md)'s hybrid upgrade + mandatory silent-breaking-change review pipeline.

---

## 2. Target Architecture

```mermaid
flowchart TB
    subgraph Adapters ["New IDependencyEcosystemAdapter Implementations"]
        Docker["DockerContainerAdapter\n(Ecosystem: docker | Dockerfile FROM + @sha256)"]
        Actions["GitHubActionsAdapter\n(Ecosystem: github-actions | uses: + 40-char SHA)"]
        Toolchain["ToolchainPinAdapter\n(Ecosystem: toolchain | global.json, dotnet-tools,\n.nvmrc, rust-toolchain, go.mod)"]
    end

    Docker --> Eval["Step 12.63B DependencyUpgradePolicyEvaluator\n(AlwaysLatest | VulnerabilitiesOnly, MinReleaseAgeDays,\nOrdered PackageRules, Grouping)"]
    Actions --> Eval
    Toolchain --> Eval
    Eval --> Workflow["Step 12.63C dependency-upgrade Workflow\n(Deterministic Apply -> Build/Test -> Conditional Fix\n-> Mandatory Silent-Breaking-Change Review)"]
```

---

## 3. Required Behaviors & Constraints

### 3.1 Container Base Image Adapter (`DockerContainerAdapter` — Ecosystem `"docker"`)
1. **Manifest Discovery:**
   - Deterministically scan `Dockerfile`, `*.Dockerfile`, and `.nightcodeforge/Dockerfile` for `FROM` instructions.
   - Ignore internal multi-stage build aliases (`AS <alias>` referenced by later stages) and `scratch`.
   - Preserve stage aliases, `--platform=...` arguments, and surrounding comments/formatting on update.
2. **OCI Registry Metadata & Release-Age Cooldown:**
   - Query OCI Registry v2 / Docker Hub / GHCR / MCR manifest APIs for available tags, image config `created` timestamps, and immutable `@sha256:<digest>` manifest digests.
   - Enforce `MinimumReleaseAgeDays` using the image's authoritative `created` timestamp. Follow [Step 12.63B](STEP_12_63B_DETERMINISTIC_DEPENDENCY_SCANNER_AND_POLICY_ENGINE.md)'s conservative fail-safe: when `MinimumReleaseAgeDays > 0` and timestamp metadata is unavailable, exclude the candidate with `MissingPublishTimestamp`.
   - **Host-Side Egress Governance:** Because metadata checks run from the NightCodeForge host process, respect `SecurityOptions.AirGappedMode` and validate OCI registry hosts in-process against `ContainerEgressOptions` allowed-domain rules ([Step 12.63B](STEP_12_63B_DETERMINISTIC_DEPENDENCY_SCANNER_AND_POLICY_ENGINE.md)) when egress whitelisting is enabled.
   - **`VulnerabilitiesOnly` Semantics:** Step `12.64A` does not embed an OS-level container CVE scanner; under `PolicyMode.VulnerabilitiesOnly`, container base images yield zero known advisories and are skipped with an explicit audit decision (`SkippedNotVulnerable` + diagnostic note) unless overridden via per-schedule `AlwaysLatest` or `PackageRules`.
   - Resolve private registry authentication exclusively through `ISandboxSecretStore` ([Step 12.55A](STEP_12_55A_SANDBOX_CUSTOMIZATION_DOMAIN_KEYRING_AND_HANDOFF_BINDINGS.md)) with zero secret leakage into logs or `PipelineDataBag`.
3. **Tag-Variant Preservation & Digest Pinning:**
   - Strictly preserve OS/flavor tag suffixes (e.g., `-alpine`, `-bookworm-slim`, `-noble`, `-chiseled`, `-distroless`); NEVER silently switch a base image from one OS flavor or variant to another.
   - Apply `MaxSemVerBump` within the matching tag family.
   - Support `PinImageDigests` (default `true`): rewrite `FROM <image>:<tag>@sha256:<digest>` with both the updated tag and verified registry digest. When an existing `FROM` uses a mutable tag without a digest and `PinImageDigests` is `true`, treat adding the digest pin as an eligible deterministic update.
   - **Step 12.64B Pinning Coordination:** When [Step 12.64B](STEP_12_64B_PACKAGE_INTEGRITY_SIGNATURES_AND_PROVENANCE.md)'s `ContainerDigestPolicy` is `RequireSha256Digest` or `RequireCosignAttestation`, digest pinning is enforced automatically during upgrades regardless of `PinImageDigests` so generated PRs do not immediately fail `12.64B` verification.

### 3.2 GitHub Actions Adapter (`GitHubActionsAdapter` — Ecosystem `"github-actions"`)
1. **Manifest Discovery:**
   - Scan `.github/workflows/*.yml`, `.github/workflows/*.yaml`, and composite actions (`.github/actions/**/action.yml` / `action.yaml`) for `uses:` references.
   - Ignore local relative action references (`./...`) and self-contained reusable workflows pointing to local paths.
2. **Upstream Resolution & Immutable SHA Pinning:**
   - Query GitHub tag/release metadata for available versions, release publish timestamps (for `MinimumReleaseAgeDays`), and GitHub/OSV security advisories, respecting `SecurityOptions.AirGappedMode` and host-side `ContainerEgressOptions` allowed-domain rules ([Step 12.63B](STEP_12_63B_DETERMINISTIC_DEPENDENCY_SCANNER_AND_POLICY_ENGINE.md)).
   - Support `PinActionCommitSha` (default `true`): resolve every target release tag (including annotated tags dereferenced to their commit object) to its canonical **40-character commit SHA** and write `uses: owner/repo@<40-char-sha> # vX.Y.Z`, preserving YAML indentation, comments, and surrounding whitespace.
   - **Step 12.64B Pinning Coordination:** When [Step 12.64B](STEP_12_64B_PACKAGE_INTEGRITY_SIGNATURES_AND_PROVENANCE.md)'s `GitHubActionsPinPolicy` is `RequireCommitSha`, SHA pinning is enforced automatically during upgrades regardless of `PinActionCommitSha` so generated PRs do not immediately fail `12.64B` verification.
   - Flag mutable references (`@v4`, `@main`, `@master`) during dry-run previews and audit reporting.

### 3.3 Toolchain & CLI Pin Adapter (`ToolchainPinAdapter` — Ecosystem `"toolchain"`)
1. **Supported Toolchain Manifests:**
   - **.NET:**
     - `global.json`: `sdk.version` (respecting active feature-band/major policy unless `Major` bump is enabled; authoritative publish dates via .NET releases metadata).
     - `.config/dotnet-tools.json`: local tool package versions resolved via NuGet v3 metadata and advisories (same cooldown/deprecation filters as `NuGetDependencyAdapter`).
   - **Node.js:**
     - `.nvmrc`, `.node-version`, and `package.json` `packageManager` field (e.g., `pnpm@9.x.x`, `yarn@4.x.x`), respecting active LTS/major line boundaries unless `Major` is allowed.
   - **Rust & Go:**
     - `rust-toolchain.toml` (`channel` when pinned to an explicit version rather than floating `stable`/`nightly`).
     - `go.mod` `toolchain` directive (explicit `go1.x.y` pins). **Scope boundary:** `ToolchainPinAdapter` modifies **only** the `toolchain go1.x.y` directive in `go.mod`, leaving Go `require` module dependencies untouched for a future Go ecosystem adapter.
2. **Policy Consistency:**
   - Apply the exact same `MinimumReleaseAgeDays`, `MaxSemVerBump`, `AlwaysLatest` vs `VulnerabilitiesOnly`, and ordered glob `PackageRules` from [Step 12.63B](STEP_12_63B_DETERMINISTIC_DEPENDENCY_SCANNER_AND_POLICY_ENGINE.md). Under `PolicyMode.VulnerabilitiesOnly`, use upstream security-release metadata (`.NET` releases security/`cve-list` flags, Node.js security release flags, and NuGet/OSV advisories for `.config/dotnet-tools.json`), respecting `SecurityOptions.AirGappedMode` and host-side `ContainerEgressOptions` allowed-domain rules.

### 3.4 Pipeline, Review & Settings Integration
1. **Zero Core Engine Changes:** Register `DockerContainerAdapter`, `GitHubActionsAdapter`, and `ToolchainPinAdapter` in DI so `DependencyUpgradeTrigger`, `DependencyUpgradePolicyEvaluator`, and `DeterministicDependencyUpgradeStage` discover and execute them automatically alongside `NuGet` and `npm`.
2. **Enhanced `dependency-review` Checklist (`12.63C`):**
   - Extend the Stage 5 silent-breaking-change audit prompt context when manifest changes include `docker`, `github-actions`, or `toolchain`:
     - **Docker:** removed OS packages, non-root UID/GID shifts, changed default entrypoints, OpenSSL/CA/glibc behavioral changes.
     - **GitHub Actions:** deprecated runner labels, Node runtime version upgrades, removed/renamed action inputs or outputs, changed default permissions.
     - **Toolchains:** MSBuild/compiler warning-as-error or analyzer changes, breaking CLI flag changes in local .NET/Node tools.
3. **Settings UI Ecosystem Toggles (`12.63D`):**
   - Expose enable/disable toggles and pinning options (`PinImageDigests`, `PinActionCommitSha`, noting automatic enforcement when [Step 12.64B](STEP_12_64B_PACKAGE_INTEGRITY_SIGNATURES_AND_PROVENANCE.md) strict verification policies are enabled) for `Docker`, `GitHub Actions`, and `Toolchains` inside `DependencyPolicySettingsTab.razor`, included in live **"Scan Now (Dry-Run)"** previews.

---

## 4. Deliverables & Testing Checklist

- [ ] **Adapters (`NightCodeForge.Infrastructure`):**
  - [ ] Implement `DockerContainerAdapter` (multi-stage/scratch exclusion, OCI tag & `created` timestamp resolution, variant preservation, `@sha256:` pinning, `ISandboxSecretStore` auth).
  - [ ] Implement `GitHubActionsAdapter` (workflow & composite action discovery, annotated-tag dereferencing to 40-char commit SHA, inline `# vX.Y.Z` comment preservation, advisory lookup).
  - [ ] Implement `ToolchainPinAdapter` (`global.json`, `.config/dotnet-tools.json`, `.nvmrc`/`.node-version`/`packageManager`, `rust-toolchain.toml`, `go.mod` `toolchain`).
- [ ] **Review & Settings Integration (`NightCodeForge.Core` & `NightCodeForge.Web`):**
  - [ ] Extend `dependency-review` prompt context for CI/container/toolchain silent breaking checks and add ecosystem toggles + pinning options in `DependencyPolicySettingsTab.razor`.
- [ ] **Automated Testing (`*.Tests`):**
  - [ ] Unit/integration tests with mocked OCI/GitHub/.NET-release fixtures covering variant preservation (`-alpine` never switches to `-bookworm`), annotated tag SHA dereferencing, `MissingPublishTimestamp` exclusion, YAML/Dockerfile/JSON formatting preservation, and `MinimumReleaseAgeDays` enforcement.
  - [ ] Run `dotnet test --filter "Category!=Acceptance&Category!=E2E"` during development and the full suite (including E2E) on completion per [AGENTS.md](../../AGENTS.md).
