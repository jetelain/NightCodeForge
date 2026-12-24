# 📦 Step 12.63B: Deterministic Dependency Scanner, Maturity/Vulnerability Policy Engine & Ecosystem Adapters

> **Feature Implementation Step — Deterministic Upgrade Planning, Release-Age Cooldown & Vulnerability Policy**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Companion Steps:* [Step 12.63A: Scheduled TaskKind, Cron Trigger Engine, Markdown Sync & Generic Check-and-Update Workflow](STEP_12_63A_SCHEDULED_TASK_KIND_CRON_ENGINE_AND_CHECK_WORKFLOW.md) | [Step 12.63C: Conditional Pipeline Routing, Deterministic Upgrade Workflow & Mandatory Silent-Breaking-Change Review](STEP_12_63C_DEPENDENCY_UPGRADE_WORKFLOW_AND_BREAKING_CHANGE_REVIEW.md) | [Step 12.63D: Scheduled Tasks UI, Dependency Upgrade Policy Settings & Upgrade Review Diagnostics](STEP_12_63D_SCHEDULED_TASKS_UI_AND_DEPENDENCY_POLICY_SETTINGS.md)  
> *Related Steps:* [Step 12.20B: `mdfetch` Documentation Whitelist & SSRF Governance](STEP_12_20B_MDFETCH_DOCUMENTATION_WHITELIST_AND_SSRF_GOVERNANCE.md) | [Step 12.21A: Envoy Egress Proxy Sidecar & Transparent `iptables` Container Redirection](STEP_12_21A_ENVOY_EGRESS_PROXY_SIDECAR_AND_IPTABLES_REDIRECTION.md) | [Step 12.55A: Sandbox Customization Domain, Keyring Secret Store, Two-Tier Catalog & Handoff Bindings](STEP_12_55A_SANDBOX_CUSTOMIZATION_DOMAIN_KEYRING_AND_HANDOFF_BINDINGS.md)  
> *Source Policy:* [AGENTS.md](../../AGENTS.md)  
> *Project Target:* `src/NightCodeForge.Core`, `src/NightCodeForge.Infrastructure`, `tests/NightCodeForge.Core.Tests`, `tests/NightCodeForge.Infrastructure.Tests`  
> *Status:* Planned (`v0.3`) | *Target Framework:* .NET 10 (C# 13)

> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Executive Objective & Problem Statement

Asking an LLM to discover outdated packages and guess version numbers is unreliable, expensive, and vulnerable to hallucinated versions, unvetted brand-new releases (supply-chain attacks), or missed security advisories. Dependency detection and upgrade planning MUST be **100% deterministic**:

1. **Supply-Chain Maturity Protection:** Teams commonly require a release-age cooldown (e.g., *"only upgrade to versions published at least N days ago"*) so compromised or immediately yanked releases do not enter the repository.
2. **Flexible Workspace Policies:** Some repositories want to stay continuously current (*"always the latest"* within SemVer bounds), while stability-critical repositories want updates *"only if a known vulnerability exists"*—potentially bypassing the age cooldown for high/critical CVEs.
3. **Multi-Ecosystem Extensibility:** Repositories in NightCodeForge span multiple stacks ([`CodeStack`](../../src/NightCodeForge.Core/Domain/CodeStack.cs)). The scanner must define a single ecosystem-agnostic adapter contract with **NuGet (.NET)** and **npm (Node.js)** as first-class adapters, and clean alignment for **Python (PyPI)**, **Rust (Cargo)**, and **Go**.

This step introduces the workspace/per-schedule **Dependency Upgrade Policy**, authoritative registry + vulnerability advisory providers, the extensible **`IDependencyEcosystemAdapter`** contract (`NuGet` + `npm` first-class), deterministic grouping, and the **`DependencyUpgradeTrigger`** plugging into [Step 12.63A](STEP_12_63A_SCHEDULED_TASK_KIND_CRON_ENGINE_AND_CHECK_WORKFLOW.md).

---

## 2. Target Architecture

```mermaid
flowchart TB
    Trigger["DependencyUpgradeTrigger\n(IScheduledTaskTrigger — Step 12.63A)"] --> Checkout["Clean Base-Branch Checkout\n(Zero GPU, Zero Feature Branch)"]
    Checkout --> Detect["IDependencyEcosystemAdapter Discovery\n(NuGet | npm | future PyPI / Cargo / Go)"]
    Detect --> Meta["Registry Metadata & Publish Dates\n(NuGet v3 / npm Packument)"]
    Detect --> Vuln["IVulnerabilityAdvisoryProvider\n(NuGet Vuln Index + OSV.dev Batch API)"]
    Meta --> Eval["DependencyUpgradePolicyEvaluator\n(PolicyMode, SemVer Cap, MinReleaseAgeDays,\nCVE Bypass, Ordered PackageRules)"]
    Vuln --> Eval
    Eval --> Group["Grouping Engine\n(SingleGroupedPr | ByEcosystem |\nByPackageRule | PerPackage)"]
    Group -->|0 eligible packages| NoChange["Return NoChanges\n(Scanned / Held-Back / Ignored Breakdown)"]
    Group -->|1+ upgrade groups| Spawn["Return SpawnTasks\n(Workflow = dependency-upgrade,\nDependencyUpgradePlan in DataBag)"]
```

---

## 3. Required Behaviors & Constraints

### 3.1 Workspace Dependency Upgrade Policy & Precedence
1. **Configuration Precedence (Highest to Lowest):**
   1. Per-schedule override fields in `TriggerConfigJson` ([Step 12.63A](STEP_12_63A_SCHEDULED_TASK_KIND_CRON_ENGINE_AND_CHECK_WORKFLOW.md)).
   2. Workspace-level policy persisted in SQLite (linked to [`Workspace`](../../src/NightCodeForge.Core/Domain/Workspace.cs)).
   3. Optional repository defaults under `.nightcodeforge/config.json` ([`WorkspaceProjectConfig`](../../src/NightCodeForge.Core/Domain/CodeStack.cs)).
   4. Safe system defaults.
2. **Policy Parameters & Invariants:**
   - **`PolicyMode`:**
     - `AlwaysLatest`: considers all outdated direct dependencies up to `MaxSemVerBump`.
     - `VulnerabilitiesOnly`: considers **only** packages affected by active vulnerability advisories at or above `MinVulnerabilitySeverity` (default `Medium`, reusing canonical [`SecurityFindingSeverity`](../../src/NightCodeForge.Core/Security/SecurityFindingModels.cs): `Low`, `Medium`, `High`, `Critical`; `"Moderate"` from NuGet/GHSA/OSV feeds maps to `SecurityFindingSeverity.Medium` via `SecuritySeverityParser`).
   - **`MaxSemVerBump`:** `Major`, `Minor`, or `Patch` ceiling applied to `AlwaysLatest` candidates (default `Minor` or workspace-configured; explicit `PackageRules` may override).
   - **`VulnerabilityTargetStrategy`:** `MinimalFix` *(default — lowest non-vulnerable version meeting policy)* or `LatestStable`.
   - **`MinimumReleaseAgeDays`:** integer in `0..365` (default `7`). Candidate MUST satisfy `PublishedAtUtc <= UtcNow - TimeSpan.FromDays(MinimumReleaseAgeDays)`.
     - **Conservative Fail-Safe:** When `MinimumReleaseAgeDays > 0` and the registry omits a publish timestamp for a version, the candidate MUST be excluded with decision `MissingPublishTimestamp` rather than silently assumed old enough.
   - **`BypassAgeRuleForVulnerabilities`:** boolean (default `false`) paired with `BypassAgeMinSeverity` (default `High`) so urgent security fixes can bypass the cooldown window explicitly when authorized by policy.
   - **`IncludePrerelease`:** boolean (default `false`). When a dependency is already pinned to a prerelease version, prerelease updates for that dependency remain eligible even when `IncludePrerelease` is `false`.
   - **`EnabledEcosystems`:** explicit allow/disable toggle per ecosystem (defaults to auto-detected ecosystems present in the repository).
   - **`GroupingStrategy`:**
     - `SingleGroupedPr` *(default)*: all eligible upgrades for the run grouped into one child task/PR.
     - `ByEcosystem`: one child task/PR per ecosystem.
     - `ByPackageRule`: grouped by matching rule's `GroupName` (unmatched packages fall into a default group).
     - `PerPackage`: one child task/PR per package.
   - **`MaxPackagesPerRun`:** positive integer safety cap (default `25`). When more packages qualify, select deterministically (vulnerabilities sorted by severity first, then oldest/lowest-risk SemVer bumps) and report deferred packages in the plan summary.
   - **`AllowAutoMergeMajor`:** boolean (default `false`), consumed by [Step 12.63C](STEP_12_63C_DEPENDENCY_UPGRADE_WORKFLOW_AND_BREAKING_CHANGE_REVIEW.md) when the inherited `MergeMode == MergeMode.Automatic`.
   - **Ordered `PackageRules`:** first-match-wins list supporting glob pattern matching via [`GlobPatternMatcher`](../../src/NightCodeForge.Core/Security/GlobPatternMatcher.cs) and optional ecosystem filter, with actions/overrides: `Allow`, `Ignore`, `PinMajor`, `PinMinor`, custom `MinimumReleaseAgeDays`, and optional `GroupName`.
3. **Deterministic Per-Package Audit Decision:**
   - Every inspected package MUST receive an explicit audit decision so dry-run previews and run logs explain exactly why each package was included or skipped: `Selected`, `AlreadyLatest`, `SkippedTooYoung`, `MissingPublishTimestamp`, `SkippedNotVulnerable`, `SkippedDeprecated`, `SkippedByRule`, `SkippedSemVerCap`, or `DeferredByMaxCap`.

### 3.2 Authoritative Registry Metadata & Vulnerability Advisory Resolution
1. **`IVulnerabilityAdvisoryProvider`:**
   - Combines ecosystem-native vulnerability feeds (e.g., NuGet v3 vulnerability index) with OSV.dev batch queries (`https://api.osv.dev/v1/querybatch`) to resolve active advisories for arbitrary `(Ecosystem, PackageId, Version)` batches—used by Step 12.63B for discovered direct dependencies and reused across full resolved transitive lockfile graphs by `ITransitiveDependencyGraphExtractor` in [Step 12.64C](STEP_12_64C_TRANSITIVE_VULNERABILITIES_LICENSE_POLICY_AND_SBOM.md).
   - Normalizes each advisory into: Advisory ID (CVE/GHSA/OSV), Severity (`SecurityFindingSeverity`: `Low`, `Medium`, `High`, `Critical`, mapping feed `"Moderate"` to `Medium` via `SecuritySeverityParser`), Summary, Affected/Fixed version ranges, and Advisory URL.
2. **Security, Network & Secret Governance:**
   - Respect Air-Gapped mode ([Step 12.20A](../archive/phase-12/STEP_12_20A_AIR_GAPPED_MODE_AND_WEB_SEARCH_DEACTIVATION.md)) and Envoy Egress domain policies ([Step 12.21A](STEP_12_21A_ENVOY_EGRESS_PROXY_SIDECAR_AND_IPTABLES_REDIRECTION.md)). Because the deterministic scanner runs outbound HTTP calls from the NightCodeForge **host process** (not inside a container sidecar), its HTTP clients MUST validate target hosts in-process against `ContainerEgressOptions` allowed-domain rules whenever egress whitelisting is enabled (required endpoints include `api.nuget.org`, `registry.npmjs.org`, `api.osv.dev`, and any configured private registry hosts).
   - Resolve private registry credentials (e.g., private NuGet feeds, scoped npm tokens) exclusively through `ISandboxSecretStore` ([Step 12.55A](STEP_12_55A_SANDBOX_CUSTOMIZATION_DOMAIN_KEYRING_AND_HANDOFF_BINDINGS.md)). Credentials MUST never be logged, written into task markdown, or serialized into [`PipelineDataBag`](../../src/NightCodeForge.Core/Workflow/PipelineDataBag.cs).
3. **Fail-Fast Registry Errors:**
   - Unexpected HTTP failures, authentication rejections, rate-limit exhaustions, or malformed registry/advisory responses MUST throw a dedicated domain exception (`DependencyRegistryException`) rather than silently treating the ecosystem as up-to-date.

### 3.3 Extensible `IDependencyEcosystemAdapter` Contract & First-Class Adapters
1. **Unified Adapter Contract:**
   - **Manifest Detection:** Deterministically checks whether the repository contains supported manifest files for the ecosystem.
   - **Dependency Discovery:** Parses declared direct dependencies (package ID, current version/range, manifest file path, dependency kind such as runtime/dev/test, and optional local feed metadata) without executing untrusted repo scripts.
   - **Version Metadata Resolution:** Fetches available versions with `PublishedAtUtc`, deprecation/unlisted flags, and release-notes / project / source-repository URLs.
   - **Deterministic Upgrade Application:** Applies an approved `DependencyUpgradePlan` to manifest files (preserving formatting/comments/range style) and regenerates lockfiles inside [`IExecutionEnvironment`](../../src/NightCodeForge.Core/Interfaces/IExecutionEnvironment.cs), reporting before/after version diffs including notable transitive package changes.
2. **First-Class Adapter — NuGet / .NET (`NuGetDependencyAdapter`):**
   - Supports Central Package Management (`Directory.Packages.props` with `<PackageVersion>`) and per-project/shared `<PackageReference>` entries in `.csproj`, `.fsproj`, and `Directory.Build.props`.
   - Respects repository `nuget.config` feeds and package source mappings.
   - Filters out unlisted and deprecated package versions (unless resolving an existing pinned version) and captures release notes / project URLs from NuGet registration metadata.
   - Preserves XML formatting and attributes when updating versions; regenerates `packages.lock.json` via `dotnet restore --force-evaluate` when lockfiles are present in the repository.
3. **First-Class Adapter — npm / Node.js (`NpmDependencyAdapter`):**
   - Supports `package.json` (`dependencies`, `devDependencies`, `optionalDependencies`) including workspace monorepo manifests.
   - Queries npm registry packuments for authoritative `time` publish timestamps and `deprecated` warnings, plus OSV advisories.
   - Preserves existing version range semantics (`^`, `~`, exact pin) while updating the target version string.
   - Detects the repository's package manager from lockfiles (`package-lock.json` -> npm, `pnpm-lock.yaml` -> pnpm, `yarn.lock` -> yarn) and regenerates the matching lockfile inside the sandbox environment.
4. **Aligned Extension Contract for Additional Ecosystems:**
   - Register adapters via DI so future ecosystems plug in without modifying the policy evaluator, trigger, or workflow engine:
     - **Python / PyPI:** `pyproject.toml`, `requirements.txt`, `uv.lock` / `poetry.lock` via PyPI JSON API.
     - **Rust / Cargo:** `Cargo.toml`, `Cargo.lock` via crates.io API.
     - **Go:** `go.mod`, `go.sum` via Go module proxy.

### 3.4 `DependencyUpgradeTrigger` Integration
1. **Trigger Registration:** Implements `IScheduledTaskTrigger` ([Step 12.63A](STEP_12_63A_SCHEDULED_TASK_KIND_CRON_ENGINE_AND_CHECK_WORKFLOW.md)) for `ScheduledTriggerKind.DependencyUpgrade`, declaring external network requirement (so Air-Gapped mode cleanly records `SkippedAirGapped`).
2. **Zero-GPU Discovery & Outcome Reporting:**
   - Runs discovery, metadata lookup, advisory lookup, and policy evaluation against a clean `base_branch` checkout with zero LLM/GPU usage.
   - When 0 packages are eligible, returns `NoChanges` with a structured summary (e.g., scanned count, already-latest count, held-back cooldown count, ignored-by-rule count) stored in `ScheduledTaskRunLog`.
   - When 1+ upgrade groups are produced, returns `SpawnTasks` with:
     - Target workflow: `dependency-upgrade` ([Step 12.63C](STEP_12_63C_DEPENDENCY_UPGRADE_WORKFLOW_AND_BREAKING_CHANGE_REVIEW.md)).
     - Structured Markdown task description containing an upgrade table (`Package`, `Ecosystem`, `From -> To`, `Bump`, `Published Age`, `Reason / CVEs`, `Release Notes URL`) plus a collapsed summary of held-back/deferred packages.
     - Serialized `DependencyUpgradePlan` seeded into [`PipelineDataBag`](../../src/NightCodeForge.Core/Workflow/PipelineDataBag.cs) so Stage 1 applies the exact approved versions deterministically without re-resolving floating targets.

---

## 4. Deliverables & Testing Checklist

- [ ] **Policy Domain & Persistence (`NightCodeForge.Core` & `NightCodeForge.Infrastructure`):**
  - [ ] Define workspace dependency policy model, `PackageRule`, `DependencyUpgradePlan`, per-package audit decision enums, and EF Core migration in [`AppDbContext`](../../src/NightCodeForge.Infrastructure/Data/AppDbContext.cs).
  - [ ] Implement `DependencyUpgradePolicyEvaluator` (precedence resolution, `AlwaysLatest` vs `VulnerabilitiesOnly`, `MinimumReleaseAgeDays` with `MissingPublishTimestamp` fail-safe, CVE age bypass, ordered glob `PackageRules`, grouping, and `MaxPackagesPerRun` cap).
- [ ] **Registry Metadata, Advisories & Adapters (`NightCodeForge.Core` & `NightCodeForge.Infrastructure`):**
  - [ ] Implement `DependencyRegistryException` and `IVulnerabilityAdvisoryProvider` (NuGet v3 vulnerability index + OSV.dev batch API) respecting Air-Gapped, Egress, and `ISandboxSecretStore` rules.
  - [ ] Define `IDependencyEcosystemAdapter` and implement `NuGetDependencyAdapter` (CPM + `.csproj`/`.fsproj`, `nuget.config`, lockfile restore) and `NpmDependencyAdapter` (`package.json`, workspaces, npm/pnpm/yarn lockfile refresh).
- [ ] **Scheduler Trigger (`NightCodeForge.Core`):**
  - [ ] Implement `DependencyUpgradeTrigger` plugging into `IScheduledTaskTrigger` with `NoChanges` diagnostics breakdown and `DependencyUpgradePlan` seeding into `PipelineDataBag`.
- [ ] **Automated Testing (`*.Tests`):**
  - [ ] Unit tests for `DependencyUpgradePolicyEvaluator` (age cooldown exact boundary, missing timestamp exclusion, CVE bypass severity threshold, `MinimalFix` vs `LatestStable`, `AlwaysLatest` SemVer caps, rule precedence, all 4 grouping modes, `MaxPackagesPerRun` deterministic ordering).
  - [ ] Unit/integration tests with mocked HTTP registry/OSV fixtures for `NuGetDependencyAdapter` (CPM + per-project + deprecation + unlisted filtering) and `NpmDependencyAdapter` (range preservation + workspaces + `time` metadata) plus `DependencyRegistryException` fail-fast handling.
  - [ ] Integration tests verifying `DependencyUpgradeTrigger` emits `NoChanges` when only too-young or ignored packages exist, and emits properly structured `SpawnTasks` with seeded `DependencyUpgradePlan` when eligible updates exist.
  - [ ] Run `dotnet test --filter "Category!=Acceptance&Category!=E2E"` during development and the full suite (including E2E) on completion per [AGENTS.md](../../AGENTS.md).
