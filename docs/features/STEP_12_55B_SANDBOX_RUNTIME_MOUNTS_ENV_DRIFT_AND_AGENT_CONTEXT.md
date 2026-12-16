# 🐳 Step 12.55B: Sandbox Runtime Mounts, Secret-Safe Env Injection, Drift Detection & Agent Prompt Context

> **Feature Implementation Step — Sandbox Runtime Execution, Isolation & Agent Discoverability**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Companion Steps:* [Step 12.55A: Sandbox Customization Domain, Keyring Secret Store, Two-Tier Catalog & Handoff Bindings](STEP_12_55A_SANDBOX_CUSTOMIZATION_DOMAIN_KEYRING_AND_HANDOFF_BINDINGS.md) | [Step 12.55C: Sandbox Customization Settings UI, Diagnostics & Handoff UX](STEP_12_55C_SANDBOX_CUSTOMIZATION_SETTINGS_UI_DIAGNOSTICS_AND_HANDOFF_UX.md)  
> *Related Steps:* [Step 11.85: Transcript Secret Redaction & v0.1.0 Docs Sync](../archive/phase-11/STEP_11_85_TRANSCRIPT_SECRET_REDACTION_AND_V01_DOCS_SYNC.md) | [Step 12.22A: Diagnostic Shell Service & Container SIGINT Recovery](../archive/phase-12/STEP_12_22A_DIAGNOSTIC_SHELL_SERVICE_AND_CONTAINER_SIGINT_RECOVERY.md) | [Step 12.36A: Declarative Sandbox Mount Table & Container Lifecycle Redesign](../archive/phase-12/STEP_12_36A_DECLARATIVE_SANDBOX_MOUNT_TABLE_AND_CONTAINER_LIFECYCLE_REDESIGN.md) | [Step 12.39: Two-Tier Agent Memory Management & UI Notifications](../archive/phase-12/STEP_12_39_TWO_TIER_AGENT_MEMORY_MANAGEMENT_AND_UI_NOTIFICATIONS.md) | [Step 12.45A: Cross-Platform Layered Container Images & Named Toolchain Volumes](STEP_12_45A_CROSS_PLATFORM_LAYERED_CONTAINER_IMAGES_AND_TOOLCHAIN_VOLUMES.md)  
> *Source Policy:* [AGENTS.md](../../AGENTS.md)  
> *Project Target:* `src/NightCodeForge.Core`, `src/NightCodeForge.Infrastructure`, `src/NightCodeForge.Agents`, `tests/NightCodeForge.Core.Tests`, `tests/NightCodeForge.Infrastructure.Tests`, `tests/NightCodeForge.Agents.Tests`  
> *Status:* Planned (`v0.2`) | *Target Framework:* .NET 10 (C# 13)

> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Executive Objective & Problem Statement

Once customization metadata and keyring secrets exist (Step 12.55A), they must take effect reliably and safely across every execution tier (`ContainerSandbox`, `WslDirect`, `BareHost`) and be discoverable to agents without leaking secrets or creating container drift:

1. **Unified Read-Only `/workspace/refs/<alias>` Mounting:** Bind-mounting `/workspace/refs/<alias>:ro` inside a Docker container whose `/workspace` parent is already bind-mounted from `~/.nightcodeforge/wks/{id}` requires host-side stub pre-creation and target existence checks so Docker never creates root-owned stub folders or empty directories for missing targets. Meanwhile, host C# `read` tools and non-container bash commands must route `/workspace/refs/<alias>` identically and reject writes.
2. **Secret-Safe Env Injection & Drift Detection:** Passing secrets as `-e KEY=VALUE` in `docker run` CLI arguments exposes them in process argument lists, diagnostic logs, and `docker inspect` drift error messages. Containers must receive secrets safely, detect env additions/edits/deletions via a non-secret hash label, and never leak secret values into logs, transcripts, or prompts.
3. **Agent Discoverability Without New Tools:** Agents must know which `/workspace/refs/<alias>` sources and environment variable names exist in their sandbox so they inspect sibling code with `read`/`rg`/`csnav` and use injected licenses instead of calling `ask` or assuming a missing key.
4. **Constructor Ceiling Compliance (`AGENTS.md`):** [`ContainerEnvironmentFactory`](../../src/NightCodeForge.Infrastructure/Execution/ContainerEnvironmentFactory.cs) (9/10 parameters), [`AgentWorkspaceContextService`](../../src/NightCodeForge.Agents/Context/AgentWorkspaceContextService.cs) (8/10 parameters), and [`CrucibleAgentHarness`](../../src/NightCodeForge.Agents/Crucible/CrucibleAgentHarness.cs) / [`AcpAgentHarness`](../../src/NightCodeForge.Agents/Acp/AcpAgentHarness.cs) (both at 10/10 parameters) must remain strictly within the `<= 10` constructor parameter limit.

---

## 2. Current Baseline & Target Architecture

```mermaid
flowchart LR
    Resolver["ISandboxCustomizationResolver\n(Step 12.55A)"] --> Factory["ContainerEnvironmentFactory\n(10/10 params)"]
    Resolver --> CtxSvc["AgentWorkspaceContextService\n(9/10 params)"]

    Factory --> Scope["SandboxScopeDescriptor\n+ SandboxMountTable\n(/workspace/refs/<alias>:ro)\n+ CustomEnv + SHA-256"]

    Scope --> Docker["ContainerMountAndDriftBuilder\n-v ...:/workspace/refs/<alias>:ro\nSecret-safe -e / env-file\n--label ncf.custom-env.sha256"]
    Scope --> PathRes["SandboxPathResolver\nread & non-container bash\nStrict :ro enforcement"]
    Scope --> NonContainer["WslExecutionEnvironment (WSLENV)\n& BareHostExecutionEnvironment"]
    Scope --> Doctor["EnvironmentDoctorProbe\nRefs :ro + Env presence checks"]

    CtxSvc --> PromptCtx["AgentPromptContext\n<sandbox_context> (names + aliases only)\nNo harness ctor growth"]
```

---

## 3. Required Behaviors & Constraints

### 3.1 Declarative Scope Wiring & `/workspace/refs/<alias>` Mountpoint Hygiene
1. **Scope & Options Modeling:**
   - Extend [`SandboxScopeDescriptor`](../../src/NightCodeForge.Core/Interfaces/SandboxMountTable.cs) and `ContainerExecutorOptions` ([`NightCodeForgeContainerExecutor`](../../src/NightCodeForge.Infrastructure/Execution/NightCodeForgeContainerExecutor.cs)) to carry resolved custom environment entries (distinguishing `IsSecret`) and the deterministic `CustomEnvironmentHash` alongside `SandboxMountTable` entries.
   - Represent every resolved reference mount as a [`VirtualMountEntry`](../../src/NightCodeForge.Core/Interfaces/SandboxMountTable.cs) under `/workspace/refs/<alias>` with `IsReadOnly = true` and `AllowWriteInReadOnlyScope = false`.
   - Inject `ISandboxCustomizationResolver` as a single cohesive collaborator into [`ContainerEnvironmentFactory`](../../src/NightCodeForge.Infrastructure/Execution/ContainerEnvironmentFactory.cs) (reaching 10/10 constructor parameters; MUST NOT exceed 10 per [AGENTS.md](../../AGENTS.md)).
2. **Host Stub Pre-Creation & Backing Target Validation:**
   - Because `/workspace` is bind-mounted from `~/.nightcodeforge/wks/{workspaceId}`, pre-create the host stub directory `~/.nightcodeforge/wks/{workspaceId}/refs/<alias>` before starting Docker (following the `EnsureHostMemoryDirectory` symlink/reparse-point safety pattern in [`ContainerEnvironmentFactory`](../../src/NightCodeForge.Infrastructure/Execution/ContainerEnvironmentFactory.cs)) so Docker never creates root-owned stub folders on the host filesystem. Clean up stale unused directories under `wks/{workspaceId}/refs/` when mounts are removed.
   - Validate that every resolved reference backing directory (the target sibling workspace's canonical working clone at `clone/` or the configured host directory—never a host working tree or task worktree for sibling workspaces) exists on the host/WSL filesystem before starting the container; fail fast with a clear, actionable domain exception if a backing target is missing rather than letting Docker silently create an empty root-owned directory.
3. **Read-Only Path Resolution & Guardrails (`SandboxPathResolver`):**
   - Update [`SandboxPathResolver`](../../src/NightCodeForge.Core/Interfaces/SandboxPathResolver.cs) so longest-prefix matching on `SandboxMountTable` resolves `/workspace/refs/<alias>/...` for host C# `read` operations and rewrites `/workspace/refs/<alias>` paths in `TranslateBashCommand` for `WslDirect` and `BareHost`.
   - Enforce strict read-only semantics: reject `ResolveHostPath(..., forWrite: true)` (`write`/`edit` tools) and mutating bash commands targeting `/workspace/refs/...` (matching the existing `/workspace/attachments` protection), and block `..` traversal or symlink escapes outside the mounted reference directory.
4. **Triage & Nightwatch Hard Isolation:**
   - [`TriageService`](../../src/NightCodeForge.Agents/Triage/TriageService.cs) (`-triage-ro`) and `SandboxScopeKind.SystemNightwatch` scopes MUST never receive `/workspace/refs/*` mounts or custom environment variables—regardless of global `AllWorkspaces` or workspace-level settings.

### 3.2 Secret-Safe Container Env Injection, Fail-Fast & Drift Detection
1. **Fail-Fast on Missing Keyring Secrets:**
   - If an active scope requires an `IsSecret == true` variable whose value is missing from `ISandboxSecretStore`, fail fast before launching or reusing the container/shell with an actionable error naming the workspace and missing variable key—never inject an empty string silently.
2. **Secret-Safe `docker run` Injection:**
   - In [`ContainerMountAndDriftBuilder`](../../src/NightCodeForge.Infrastructure/Execution/ContainerMountAndDriftBuilder.cs):
     - Non-secret custom env vars may be passed as `-e NAME=VALUE`.
     - Secret custom env vars MUST NOT appear as plaintext `NAME=VALUE` in `BuildDockerRunArgs` / `ProcessStartSpec.ArgumentList`, diagnostic command strings, or logs. Deliver secret values either via `-e NAME` (forwarding the value exclusively through `ProcessStartSpec.EnvironmentVariables`, plus `WSLENV` when `UseWsl == true`) or via a temporary `0600` `--env-file` deleted immediately in a `finally` block after `docker run` completes.
3. **Drift Detection Without Secret Exposure:**
   - Stamp every created container carrying custom env vars with a non-secret label `--label ncf.custom-env.sha256=<CustomEnvironmentHash>` (or omit/empty when none are active).
   - Extend `DetectContainerDriftCoreAsync` in [`ContainerMountAndDriftBuilder`](../../src/NightCodeForge.Infrastructure/Execution/ContainerMountAndDriftBuilder.cs) to inspect that label and report drift whenever the expected `CustomEnvironmentHash` differs from the container's label—triggering clean container recreation on any env var or secret addition, update, or removal without printing raw secret values in drift messages.
   - Extend `EvaluateMountDrift` to detect missing `/workspace/refs/<alias>` mounts, changed host/WSL source paths, any non-read-only (`rw`) reference mount, and stale `/workspace/refs/*` mounts still present on an existing container after removal.
4. **Runtime Output Redaction Alignment:**
   - Ensure active sandbox secret snapshots from `ISandboxSecretStore` are registered with `ISecretRedactor` ([`STEP_11_85`](../archive/phase-11/STEP_11_85_TRANSCRIPT_SECRET_REDACTION_AND_V01_DOCS_SYNC.md)) so accidental disclosure via `env`, `printenv`, or build error output is scrubbed to `[REDACTED]` in transcripts, `ConversationTurns`, SignalR deltas, and Handoff bundles.

### 3.3 Execution Mode Parity (`WslDirect`, `BareHost`) & Environment Cache Invalidation
1. **Non-Container Env Injection:**
   - [`BareHostExecutionEnvironment`](../../src/NightCodeForge.Infrastructure/Execution/BareHostExecutionEnvironment.cs) and [`WslExecutionEnvironment`](../../src/NightCodeForge.Infrastructure/Execution/WslExecutionEnvironment.cs) MUST merge active scope custom env vars into executed command environments (while keeping per-call `environmentVariables` precedence and never mutating the NightCodeForge host process environment).
   - When invoking `wsl.exe` on Windows, `WslExecutionEnvironment` MUST append custom variable names to `WSLENV` (preserving existing `WSLENV` entries and never embedding secret values in the `bash -lc` command string) so Linux processes inside WSL2 receive them.
2. **Scoped Cache Invalidation:**
   - Add invalidation methods on [`IExecutionEnvironmentProvider`](../../src/NightCodeForge.Core/Interfaces/IExecutionEnvironment.cs) / [`ExecutionEnvironmentProvider`](../../src/NightCodeForge.Infrastructure/Execution/ExecutionEnvironmentProvider.cs) to evict cached environments for a specific `WorkspaceId` (or all workspaces when a Global entry changes), so subsequent runs pick up updated customizations and trigger drift-based container recreation without restarting NightCodeForge.

### 3.4 Agent Prompt Discoverability (`<sandbox_context>`) & Doctor Diagnostics
1. **Lean `<sandbox_context>` Prompt Injection:**
   - Extend `AgentPromptContext` and [`AgentWorkspaceContextService`](../../src/NightCodeForge.Agents/Context/AgentWorkspaceContextService.cs) (injecting `ISandboxCustomizationResolver`, bringing it to 9/10 constructor parameters) to render a bounded, deterministic `<sandbox_context>` section when the active workspace/tier has custom `/workspace/refs/<alias>` mounts or custom env vars (omitted completely with 0 prompt tokens when none exist).
   - Surface `<sandbox_context>` through `AgentPromptContext` into [`CrucibleAgentHarness`](../../src/NightCodeForge.Agents/Crucible/CrucibleAgentHarness.cs) and [`IdeationSystemPromptBuilder`](../../src/NightCodeForge.Agents/Ideation/IdeationSystemPromptBuilder.cs) without adding constructor parameters to either harness (both remain at 10/10).
   - **Content rules:**
     - **Reference mounts:** List `/workspace/refs/<alias>` (`read-only`) + concise description / sibling workspace name, noting agents can inspect files using existing `read`, `rg`, `bash`, and `csnav` tools.
     - **Environment variables:** List variable **names**, whether each is a secret or plain var, and optional description—**NEVER** render secret values into the prompt.
2. **Environment Doctor Integration:**
   - Extend [`EnvironmentDoctorProbe`](../../src/NightCodeForge.Agents/Diagnostics/EnvironmentDoctorProbe.cs) to verify each expected `/workspace/refs/<alias>` mount exists and is strictly non-writable (`RO`), and verify each expected custom env var is defined in the runtime shell (`[ -n "${VAR+x}" ]`) without echoing its value.

---

## 4. Deliverables & Testing Checklist

- [ ] **Core Contracts & Path Guardrails (`NightCodeForge.Core`):**
  - [ ] Extend [`SandboxScopeDescriptor`](../../src/NightCodeForge.Core/Interfaces/SandboxMountTable.cs) and [`IExecutionEnvironmentProvider`](../../src/NightCodeForge.Core/Interfaces/IExecutionEnvironment.cs) with custom env/hash metadata and scoped cache invalidation.
  - [ ] Verify and harden [`SandboxPathResolver`](../../src/NightCodeForge.Core/Interfaces/SandboxPathResolver.cs) read/bash resolution and strict write/mutation/traversal rejection for `/workspace/refs/<alias>`.
- [ ] **Container, WSL & Host Runtime (`NightCodeForge.Infrastructure`):**
  - [ ] Wire `ISandboxCustomizationResolver` into [`ContainerEnvironmentFactory`](../../src/NightCodeForge.Infrastructure/Execution/ContainerEnvironmentFactory.cs) (10/10 param ceiling), pre-create and prune `wks/{id}/refs/<alias>` stubs, and fail fast on missing targets or missing keyring secrets.
  - [ ] Update [`ContainerMountAndDriftBuilder`](../../src/NightCodeForge.Infrastructure/Execution/ContainerMountAndDriftBuilder.cs) for secret-safe env passing, `--label ncf.custom-env.sha256` drift checks, and stale `/workspace/refs/*` mount drift detection.
  - [ ] Update [`WslExecutionEnvironment`](../../src/NightCodeForge.Infrastructure/Execution/WslExecutionEnvironment.cs) (`WSLENV`), [`BareHostExecutionEnvironment`](../../src/NightCodeForge.Infrastructure/Execution/BareHostExecutionEnvironment.cs), and [`ExecutionEnvironmentProvider`](../../src/NightCodeForge.Infrastructure/Execution/ExecutionEnvironmentProvider.cs) cache invalidation.
- [ ] **Agent Context & Doctor (`NightCodeForge.Agents`):**
  - [ ] Update [`AgentWorkspaceContextService`](../../src/NightCodeForge.Agents/Context/AgentWorkspaceContextService.cs), `AgentPromptContext`, [`CrucibleAgentHarness`](../../src/NightCodeForge.Agents/Crucible/CrucibleAgentHarness.cs), and [`IdeationSystemPromptBuilder`](../../src/NightCodeForge.Agents/Ideation/IdeationSystemPromptBuilder.cs) to inject `<sandbox_context>` with zero secret values and zero harness constructor growth.
  - [ ] Enforce empty customization set in [`TriageService`](../../src/NightCodeForge.Agents/Triage/TriageService.cs) and extend [`EnvironmentDoctorProbe`](../../src/NightCodeForge.Agents/Diagnostics/EnvironmentDoctorProbe.cs).
- [ ] **Automated Testing (`NightCodeForge.Core.Tests`, `NightCodeForge.Infrastructure.Tests`, `NightCodeForge.Agents.Tests`, `NightCodeForge.Web.Tests`):**
  - [ ] Unit tests for `SandboxPathResolver` (`/workspace/refs/<alias>` read & `WslDirect`/`BareHost` bash translation allowed; `write`/`edit`, mutating bash, and `..` traversal blocked).
  - [ ] Unit/integration tests for `ContainerMountAndDriftBuilder` (strict `:ro` mounts, stale `/workspace/refs/*` drift, `ncf.custom-env.sha256` drift, and verification that secret values never appear in Docker `ArgumentList` or drift strings) and `WslExecutionEnvironment` (`WSLENV` propagation).
  - [ ] Agent tests verifying `<sandbox_context>` rendering (omitted when empty, never includes secret values), Triage/Nightwatch isolation, `EnvironmentDoctorProbe` parsing, and [`ConstructorParameterCeilingTests`](../../tests/NightCodeForge.Web.Tests/Architecture/ConstructorParameterCeilingTests.cs).
  - [ ] Run `dotnet test --filter "Category!=Acceptance&Category!=E2E"` during development and the full suite (including E2E) on completion per [AGENTS.md](../../AGENTS.md).
