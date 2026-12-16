# 🔐 Step 12.55A: Sandbox Customization Domain, Keyring Secret Store, Two-Tier Catalog & Handoff Bindings

> **Feature Implementation Step — Sandbox Environment Variables, Keyring Secrets & Read-Only Reference Mounts (Foundation)**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Companion Steps:* [Step 12.55B: Sandbox Runtime Mounts, Secret-Safe Env Injection, Drift Detection & Agent Prompt Context](STEP_12_55B_SANDBOX_RUNTIME_MOUNTS_ENV_DRIFT_AND_AGENT_CONTEXT.md) | [Step 12.55C: Sandbox Customization Settings UI, Diagnostics & Handoff UX](STEP_12_55C_SANDBOX_CUSTOMIZATION_SETTINGS_UI_DIAGNOSTICS_AND_HANDOFF_UX.md)  
> *Related Steps:* [Step 11.54: KeySharp OS Keyring Storage for API Keys](../archive/phase-11/STEP_11_54_KEYSHARP_OS_KEYRING_STORAGE_FOR_API_KEYS.md) | [Step 11.85: Transcript Secret Redaction & v0.1.0 Docs Sync](../archive/phase-11/STEP_11_85_TRANSCRIPT_SECRET_REDACTION_AND_V01_DOCS_SYNC.md) | [Step 12.36A: Declarative Sandbox Mount Table & Container Lifecycle Redesign](../archive/phase-12/STEP_12_36A_DECLARATIVE_SANDBOX_MOUNT_TABLE_AND_CONTAINER_LIFECYCLE_REDESIGN.md) | [Step 12.39: Two-Tier Agent Memory Management & UI Notifications](../archive/phase-12/STEP_12_39_TWO_TIER_AGENT_MEMORY_MANAGEMENT_AND_UI_NOTIFICATIONS.md) | [Step 12.52A: Handoff Core, Machine Bindings & Bundle Engine](../archive/phase-12/STEP_12_52A_HANDOFF_CORE_MACHINE_BINDINGS_AND_BUNDLE_ENGINE.md)  
> *Source Policy:* [AGENTS.md](../../AGENTS.md)  
> *Project Target:* `src/NightCodeForge.Core`, `src/NightCodeForge.Infrastructure`, `tests/NightCodeForge.Core.Tests`, `tests/NightCodeForge.Infrastructure.Tests`  
> *Status:* Planned (`v0.2`) | *Target Framework:* .NET 10 (C# 13)

> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Executive Objective & Problem Statement

Agents operating inside NightCodeForge sandboxes frequently need two kinds of workspace- or machine-specific context that do not belong in Git:

1. **Agent-Accessible Environment Variables & Secrets:** Build and test pipelines often require environment variables such as license keys (e.g., `SixLaborsLicenseKey`), custom SDK flags, or local dev tokens that agents and deterministic stages are explicitly allowed to use—without storing plaintext secrets in SQLite, `config.json`, or exported `.ncf-handoff` bundles.
2. **Read-Only Access to Sibling Projects & External Host Sources:** When developing a project that depends on another repository or local NuGet library (e.g., using `Pmad.LocalAPI` inside `OllamaRouter`), agents benefit from inspecting the external source tree directly using existing canonical tools (`read`, `rg`, `bash`, `csnav`) without adding new tools or copying files into the workspace repository.

This step establishes the domain model, validation rules, `Pmad.KeySharp` secret storage, EF Core persistence, security-tier-aware resolution (`ISandboxCustomizationResolver`), and `machine-bindings.json` Handoff portability—built around a **two-tier Global + Workspace catalog from day one**, **strictly read-only (`/workspace/refs/<alias>:ro`)** reference mounts, and **working-clone-only** backing for sibling workspaces.

---

## 2. Current Baseline & Target Architecture

```mermaid
flowchart TB
    subgraph Catalog ["Two-Tier Persistence & Secret Stores"]
        direction TB
        DB["SQLite (AppDbContext)\nGlobal & Workspace Env Metadata\nGlobal & Workspace Ref Mounts + Bindings"]
        Keyring["OS Keyring (Pmad.KeySharp)\nISandboxSecretStore\nglobal:{Name} / ws:{Uid}:{Name}"]
        Bindings["config/machine-bindings.json\nSandboxReferencePaths (HostDirectory)\nWorkspaceMachineBinding (Target Repo)"]
    end

    Resolver["ISandboxCustomizationResolver\n(Precedence: Workspace > Global\n+ Security-Tier Filter + SHA-256 Fingerprint)"]

    DB --> Resolver
    Keyring --> Resolver
    Bindings --> Resolver

    Resolver -->|Standard| TierStd["Ref Mounts (/workspace/refs/<alias>:ro)\n+ Non-Secret Env + Secret Env"]
    Resolver -->|RestrictedReadOnly Ideation| TierRo["Ref Mounts (/workspace/refs/<alias>:ro)\n+ Non-Secret Env\n+ Opt-in Ideation Secrets"]
    Resolver -->|Triage / Nightwatch| TierDeny["Empty Set\n(0 Custom Mounts, 0 Custom Env Vars)"]
```

---

## 3. Required Behaviors & Constraints

### 3.1 Two-Tier Environment Variable & Secret Domain Model
1. **Global & Workspace Scoping:**
   - Support both **Global** definitions (`WorkspaceId == null`, reusable across workspaces) and **Workspace-scoped** definitions (`WorkspaceId != null`) with a stable `Guid Uid`, `Name`, `PlainValue`, `IsSecret`, `ExposurePolicy`, `AllowInReadOnlyIdeation`, optional short `Description`, and audit timestamps (`CreatedAt`, `UpdatedAt`).
   - **Secret storage invariant:** Whenever `IsSecret == true`, `PlainValue` MUST remain `null` in domain/database persistence; raw secret material is stored exclusively in `ISandboxSecretStore` (OS keyring).
   - **Global `ExposurePolicy`:**
     - `OptIn` (default for secrets; least privilege): workspaces only receive the variable when explicitly bound.
     - `AllWorkspaces` (convenient for shared non-secrets or universal dev licenses): automatically inherited by workspaces unless explicitly opted out or overridden.
   - **Ideation (`RestrictedReadOnly`) visibility flag:** `AllowInReadOnlyIdeation` defaults to `false` for secrets and `true` for non-secrets, controlling whether the variable is injected into Ideation (`-ro`) sandboxes.
2. **Workspace-to-Global Binding & Precedence:**
   - Introduce a workspace binding entity referencing a global env var definition by ID/UID so a workspace can explicitly **attach** an `OptIn` global, explicitly **opt out** of an `AllWorkspaces` global, or define a workspace-level override with the same `Name`.
   - **Resolution precedence:** **Workspace > Global**. A workspace-local variable with the same `Name` (case-sensitive POSIX comparison, while rejecting case-insensitive collisions within the same scope or effective set) supersedes the global definition for that workspace.
3. **Validation & Reserved Variable Denylist:**
   - Enforce POSIX environment variable syntax `^[A-Za-z_][A-Za-z0-9_]*$`, reject control characters or line breaks (`\r`, `\n`, `\0`) in names and values, and enforce uniqueness of `Name` within the Global catalog and within each Workspace.
   - Define a canonical **Reserved Environment Variable Denylist** in `NightCodeForge.Core` blocking system, NCF-managed, and dangerous loader/credential variables from being overridden by sandbox customizations:
     - `PATH`, `HOME`, `DOTNET_ROOT`, `DOTNET_ROLL_FORWARD`, `NUGET_PACKAGES`, `CARGO_HOME`, `RUSTUP_HOME`, `npm_config_cache`, `npm_config_store_dir`, `npm_config_offline`, `NPM_CONFIG_OFFLINE`, `UV_CACHE_DIR`, `MAVEN_OPTS`, `PLAYWRIGHT_BROWSERS_PATH`, `VSTEST_ARTIFACTS_BASE_DIRECTORY`, `LANG`, `LC_ALL`, `LANGUAGE`, `LD_PRELOAD`, `LD_LIBRARY_PATH`, `DOCKER_HOST`, `OPENAI_API_KEY`, `OLLAMA_API_KEY`, `GITHUB_TOKEN`, `GH_TOKEN`.
   - Invalid names, control characters, or reserved names MUST fail fast with a dedicated domain exception rather than being silently ignored or truncated.

### 3.2 OS Keyring Storage (`ISandboxSecretStore` & `KeySharpSandboxSecretStore`)
1. **Keyring Backend & Coordinates:**
   - Introduce `ISandboxSecretStore` in `NightCodeForge.Core` and implement `KeySharpSandboxSecretStore` in `NightCodeForge.Infrastructure` on top of `Pmad.KeySharp` (`IKeyringBackend`, mirroring [`KeySharpApiKeySecretStore`](../../src/NightCodeForge.Infrastructure/Security/KeySharpApiKeySecretStore.cs)).
   - Use a dedicated keyring service coordinate (e.g., `sandbox-env`) under the NightCodeForge package identifier, with deterministic account keys:
     - Global secret: `global:{Name}`
     - Workspace secret: `ws:{WorkspaceUid:N}:{Name}`
   - Never log raw secret values, never embed them in exception messages, and fail fast with [`SecretStoreException`](../../src/NightCodeForge.Core/Exceptions/SecretStoreException.cs) when the OS keyring is unavailable during write/delete mutations.
2. **Redaction & Snapshot Integration:**
   - Expose a `SecretChanged` event and an active-secret snapshot contract listing known active sandbox secret values currently cached/resolved in-process (matching the [`STEP_11_85`](../archive/phase-11/STEP_11_85_TRANSCRIPT_SECRET_REDACTION_AND_V01_DOCS_SYNC.md) pattern) so `ISecretRedactor` can scrub leaked sandbox secret values from transcripts, `ConversationTurns`, SignalR streams, and `.ncf-handoff` exports.
3. **Showcase Isolation:**
   - Register a dedicated in-memory/no-op `ShowcaseSandboxSecretStore` inside [`ShowcaseServiceCollectionExtensions`](../../src/NightCodeForge.Infrastructure/Showcase/ShowcaseServiceCollectionExtensions.cs) so frozen showcase mode never reads from or mutates the host OS keyring.

### 3.3 Two-Tier Read-Only Reference Mounts Domain Model
1. **Confirmed Architectural Invariants:**
   - **Virtual mount path:** Always `/workspace/refs/<alias>` (anchored under `/workspace`, matching [`SandboxMountTable.WorkspaceVirtualRoot`](../../src/NightCodeForge.Core/Interfaces/SandboxMountTable.cs)).
   - **Strictly read-only:** Every reference mount MUST compile to `IsReadOnly = true` and `AllowWriteInReadOnlyScope = false`. Writable (`:rw`) external mounts MUST NOT exist anywhere in the schema or domain model.
   - **Sibling workspace backing path:** `WorkspaceClone` references MUST always resolve strictly to the target workspace's canonical working clone (`IWorkspacePathResolver.GetAgentWorkingClonePath(targetWorkspace.Id, targetWorkspace.WslDistribution)`), NEVER to the target's host `RepositoryPath` and NEVER to any task worktree (`task-*`).
2. **Global & Workspace Reference Entities:**
   - Support **Global** reusable reference mounts (`WorkspaceId == null`) and **Workspace-local** reference mounts (`WorkspaceId != null`) with stable `Guid Uid`, `Alias`, `SourceKind` (`WorkspaceClone` or `HostDirectory`), `TargetWorkspaceUid` (required when `SourceKind == WorkspaceClone`, must be `null` when `HostDirectory`), `HostDirectoryPath` (required when `SourceKind == HostDirectory`, must be `null` when `WorkspaceClone`), optional short `Description`, and timestamps.
   - Support a workspace-to-global reference binding entity allowing a workspace to attach a global reference mount with an optional per-workspace `AliasOverride` and optional `DescriptionOverride`.
3. **Alias & Self-Reference Validation:**
   - Validate every effective alias against a strict POSIX slug regex `^[a-z0-9][a-z0-9._-]{0,63}$`, explicitly rejecting `.`, `..`, path separators (`/`, `\`), whitespace, control characters, and reserved workspace subpaths (`clone`, `attachments`, `memory`, `skills`, `tmp`, `refs`, or `task-*`).
   - Enforce case-insensitive uniqueness of effective `Alias` within the Global catalog and within each Workspace's effective mount set (including global bindings and overrides).
   - Strictly reject self-referential `WorkspaceClone` mounts (`TargetWorkspaceUid == ownerWorkspace.Uid`) at both domain validation and persistence boundaries.

### 3.4 EF Core Persistence, Effective Resolver & Security-Tier Filtering
1. **Database Schema & Lifecycle:**
   - Persist global/workspace env var definitions, env var bindings, reference mount definitions, and reference mount bindings in [`AppDbContext`](../../src/NightCodeForge.Infrastructure/Data/AppDbContext.cs) with an EF Core migration and navigation/cascade rules on [`Workspace`](../../src/NightCodeForge.Core/Domain/Workspace.cs) deletion.
   - When a workspace targeted by a `WorkspaceClone` reference is deleted (or its `TargetWorkspaceUid` no longer exists), clean up dependent reference links/bindings deterministically or fail fast with an actionable domain error during resolution—never silently mount an empty or wrong directory.
2. **Cohesive `ISandboxCustomizationResolver`:**
   - Encapsulate two-tier merging, keyring secret lookup, `WorkspaceClone` path resolution, `machine-bindings.json` host-path override lookup, security-tier filtering, and deterministic SHA-256 environment fingerprinting inside a single cohesive `ISandboxCustomizationResolver` service (avoiding constructor bloat on downstream consumers such as `ContainerEnvironmentFactory`).
   - **Missing keyring secrets:** If an effective `IsSecret == true` variable is configured for an active scope but has no value in `ISandboxSecretStore`, surface it explicitly as a missing-secret diagnostic state (never substituting `""`).
   - **Deterministic fingerprint:** Compute a SHA-256 hex digest over canonically sorted effective `(Name, Value)` pairs (including both non-secret and secret values) so runtime drift detection can detect any env change without storing or logging secret values.
3. **Strict Security-Tier Filtering Matrix:**
   - **`SandboxSecurityTier.Standard`:** Effective `/workspace/refs/<alias>:ro` mounts + non-secret env vars + secret env vars.
   - **`SandboxSecurityTier.RestrictedReadOnly` (Ideation `-ro`):** Effective `/workspace/refs/<alias>:ro` mounts + non-secret env vars + secret env vars **only** when `AllowInReadOnlyIdeation == true`.
   - **Stage 0 Triage (`-triage-ro`, [`TriageService`](../../src/NightCodeForge.Agents/Triage/TriageService.cs)) & `SandboxScopeKind.SystemNightwatch`:** Hard empty customization set (zero custom mounts, zero custom env vars) to preserve strict isolation against untrusted GitHub issue payloads and system-wide diagnostics.

### 3.5 Handoff & Machine Bindings Portability
1. **Machine-Local Host Path Overrides:**
   - Extend [`MachineBindingsDocument`](../../src/NightCodeForge.Core/Handoff/MachineBindingsModels.cs) (persisted at `config/machine-bindings.json` via [`FileMachineBindingsStore`](../../src/NightCodeForge.Infrastructure/Handoff/FileMachineBindingsStore.cs)) with an optional `SandboxReferencePaths` map (`Dictionary<Guid, string>`) keyed by `SandboxReferenceMount.Uid`.
   - When resolving a `HostDirectory` reference mount, a non-empty override in `MachineBindingsDocument.SandboxReferencePaths` takes precedence over the SQLite-stored `HostDirectoryPath` (allowing different absolute paths across Windows/WSL2/Linux/macOS machines after Handoff).
   - `WorkspaceClone` mounts require no separate Handoff mapping entry because `TargetWorkspaceUid` automatically resolves through the target workspace's existing `WorkspaceMachineBinding`.
2. **Zero-Secret Handoff Compliance:**
   - Because secret values live solely in the OS keyring (`ISandboxSecretStore`), exported `.ncf-handoff` bundles ([`HandoffBundleEngine`](../../src/NightCodeForge.Infrastructure/Handoff/HandoffBundleEngine.cs) / [`HandoffSecurityGuards`](../../src/NightCodeForge.Infrastructure/Handoff/HandoffSecurityGuards.cs)) remain zero-secret by construction while preserving env var metadata (`Name`, `IsSecret`, `Description`, bindings) inside the snapshotted SQLite database.
   - Expose resolver/preflight helpers so [`HandoffPreflightService`](../../src/NightCodeForge.Infrastructure/Handoff/HandoffPreflightService.cs) / [`HandoffBindingResolver`](../../src/NightCodeForge.Infrastructure/Handoff/HandoffBindingResolver.cs) can report (a) sandbox secret keys missing in the target machine's keyring and (b) `HostDirectory` reference mounts whose paths do not exist on the target machine and need binding.

---

## 4. Deliverables & Testing Checklist

- [ ] **Domain Models & Validation (`NightCodeForge.Core`):**
  - [ ] Add two-tier env var/secret and reference mount entities, enums (`ExposurePolicy`, `SandboxReferenceSourceKind`), reserved env var denylist, POSIX name/alias validators, and `ISandboxSecretStore` / `ISandboxCustomizationResolver` contracts.
  - [ ] Extend [`MachineBindingsDocument`](../../src/NightCodeForge.Core/Handoff/MachineBindingsModels.cs) and [`IMachineBindingsStore`](../../src/NightCodeForge.Core/Handoff/MachineBindingsModels.cs) with `SandboxReferencePaths` (`Guid -> string`).
- [ ] **Keyring, Persistence, Resolver & Handoff (`NightCodeForge.Infrastructure`):**
  - [ ] Implement `KeySharpSandboxSecretStore` (with `IKeyringBackend`, `SecretChanged`, snapshot support, and `SecretStoreException` fail-fast) and `ShowcaseSandboxSecretStore` in [`ShowcaseServiceCollectionExtensions`](../../src/NightCodeForge.Infrastructure/Showcase/ShowcaseServiceCollectionExtensions.cs).
  - [ ] Add EF Core entities, configurations, migration in [`AppDbContext`](../../src/NightCodeForge.Infrastructure/Data/AppDbContext.cs), repositories, and `SandboxCustomizationResolver` implementing two-tier precedence, working-clone-only target resolution, `:ro` enforcement, security-tier filtering, and SHA-256 fingerprinting.
  - [ ] Wire `SandboxReferencePaths` persistence in [`FileMachineBindingsStore`](../../src/NightCodeForge.Infrastructure/Handoff/FileMachineBindingsStore.cs) and missing-secret / missing-host-ref readiness reporting in Handoff preflight/binding services.
- [ ] **Automated Testing (`NightCodeForge.Core.Tests`, `NightCodeForge.Infrastructure.Tests`):**
  - [ ] Unit tests for env var regex, control-char rejection, reserved denylist, Workspace > Global precedence, opt-in/opt-out behavior, `PlainValue == null` invariant for secrets, POSIX alias validation, reserved `/workspace/*` subpath rejection, and sibling self-reference rejection.
  - [ ] Keyring unit tests with a fake `IKeyringBackend` verifying `global:` / `ws:` coordinate isolation, unavailable-keyring fail-fast, `SecretChanged` notifications, and zero secret material in logs/exceptions.
  - [ ] EF Core migration + resolver integration tests verifying security-tier matrix (`Standard` vs `RestrictedReadOnly` Ideation vs `Triage` vs `SystemNightwatch`), `WorkspaceClone` working-clone resolution, `machine-bindings.json` `HostDirectory` override precedence, SHA-256 fingerprint determinism, and zero-secret Handoff bundle verification.
  - [ ] Run `dotnet test --filter "Category!=Acceptance&Category!=E2E"` and verify all tests pass per [AGENTS.md](../../AGENTS.md).
