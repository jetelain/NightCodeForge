# 🖥️ Step 12.53A: Cross-Platform VM Sandbox Core, Incremental Sync & `remote_terminal` Tool

> **Feature Implementation Step — Host-Brokered Cross-Platform VM Sandbox & One-Way Sync**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Companion Steps:* [Step 12.53B: Windows QEMU & macOS Tart VM Drivers, Guest Isolation & Remote LAN Runner Daemon](STEP_12_53B_WINDOWS_QEMU_AND_MACOS_TART_VM_DRIVERS_AND_RUNNER_DAEMON.md) | [Step 12.53C: Cross-Platform VM Sandbox Settings UI, Deterministic Gates & Live Diagnostics](STEP_12_53C_REMOTE_VM_SANDBOX_SETTINGS_UI_DETERMINISTIC_GATES_AND_DIAGNOSTICS.md)  
> *Related Steps:* [Step 12.45A: Cross-Platform Layered Container Images & Toolchain Volumes](STEP_12_45A_CROSS_PLATFORM_LAYERED_CONTAINER_IMAGES_AND_TOOLCHAIN_VOLUMES.md) | [Step 12.36A: Declarative Sandbox Mount Table & Container Lifecycle Redesign](../archive/phase-12/STEP_12_36A_DECLARATIVE_SANDBOX_MOUNT_TABLE_AND_CONTAINER_LIFECYCLE_REDESIGN.md) | [Step 12.36B: CanonicalTools Modular Decomposition & Interruption Pipeline](../archive/phase-12/STEP_12_36B_CANONICAL_TOOLS_MODULAR_DECOMPOSITION_AND_INTERRUPTION_PIPELINE.md) | [Step 12.6: Smart CLI & Bash Output Filtering](../archive/phase-12/STEP_12_6_SMART_CLI_AND_BASH_OUTPUT_FILTERING.md) | [Step 11.54: KeySharp OS Keyring Storage for API Keys](../archive/phase-11/STEP_11_54_KEYSHARP_OS_KEYRING_STORAGE_FOR_API_KEYS.md)  
> *Source Policy:* [AGENTS.md](../../AGENTS.md) | [docs/ARCHITECTURE.md](../ARCHITECTURE.md)  
> *Project Target:* `src/NightCodeForge.Core`, `src/NightCodeForge.Infrastructure`, `src/NightCodeForge.Agents`, `tests/NightCodeForge.Core.Tests`, `tests/NightCodeForge.Infrastructure.Tests`, `tests/NightCodeForge.Agents.Tests`  
> *Status:* Proposed (`v0.3+`) | *Target Framework:* .NET 10 (C# 13)

> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Executive Objective & Problem Statement

NightCodeForge's Linux `ContainerSandbox` gives autonomous coding agents fast, isolated execution on Linux, but cannot compile, run tests, or probe platform-specific behaviors on **Windows** (NTFS file locking, ACLs, PowerShell/`cmd` process trees, Registry/DPAPI, Windows path semantics) or **macOS** (APFS case-insensitivity, FSEvents, Keychain, Xcode/Mach-O/ARM64).

Giving an agent shell, build, or test access directly on bare host Windows or macOS exposes host user files, `localhost` services (NightCodeForge Web UI, OllamaRouter `:11434`), credentials, and LAN machines—because building and running tests executes arbitrary code. Conversely, cold-booting a dedicated full OS virtual machine per task or workspace introduces unacceptable startup latency and resource waste.

### Architectural Decision: Single Warm VM + Per-Task Isolation + One-Way Delta Sync

NightCodeForge resolves this trade-off by decoupling **VM lifecycle** from **task execution lifecycle** behind a host-brokered `remote_terminal` tool:
- **Single long-lived warm VM per configured platform target:** Each target (e.g., `win-x64`, `macos-arm64`) maintains at most one warm VM (backed by QEMU on Windows/Linux or Tart on macOS; see [Step 12.53B](STEP_12_53B_WINDOWS_QEMU_AND_MACOS_TART_VM_DRIVERS_AND_RUNNER_DAEMON.md)) that **starts lazily on first invocation** and stays warm across calls and tasks until an idle timeout or background checkpoint reset.
- **Per-task non-admin isolation inside the VM:** Every task runs inside a dedicated scratch directory (`wks-{workspaceId}/task-{taskId}`) under a non-admin guest account with strict process-tree containment and automatic cleanup on task completion or failure.
- **Strictly one-way incremental sync of git-trackable files:** Before each `remote_terminal` command runs, only changed or newly added git-trackable files (plus explicit deletes) are streamed from `/workspace` to the VM—preserving git-ignored build caches (`bin/`, `obj/`, `target/`, `DerivedData`) inside the VM for fast incremental builds while keeping the Linux workspace as the sole source of truth.
- **Locality-agnostic runner contract:** Local drivers and remote LAN `ncf-runner` clients implement the exact same runner contract so Windows or macOS targets work identically whether hosted locally or on another machine on the LAN.

---

## 2. Target Architecture

```mermaid
flowchart LR
    subgraph LinuxSandbox ["Linux Agent Container (Autonomous Dev)"]
        Agent["Agent edits & runs Linux tests in /workspace"]
    end

    subgraph Orchestrator ["NightCodeForge Host Orchestrator (Trusted Broker)"]
        Tool["RemoteTerminalToolModule\n(remote_terminal tool)"]
        Sync["Incremental Sync Engine\n(git ls-files manifest + tar delta)"]
        Manager["Warm VM Lifecycle Manager\n(Lazy start, idle suspend, task cleanup)"]
        Transport["Unified Runner Client\n(Local Driver OR LAN HTTPS + KeySharp Token)"]
    end

    subgraph TargetHost ["Windows or macOS Host (Local or Remote LAN)"]
        Daemon["Local Driver or ncf-runner Daemon"]
        subgraph WarmVM ["Single Warm Isolated VM (LAN/Host Blocked; Optional Egress Filter)"]
            TaskDir["Non-Admin Task Scratch\nwks-{ws}/task-{id}\n(Incremental bin/obj preserved)"]
        end
    end

    Agent -->|"1. Calls remote_terminal(target, cmd)"| Tool
    Tool -->|"2. Ensure VM warm (lazy start on 1st call)"| Manager
    Tool -->|"3. Compute git-trackable delta"| Sync
    Sync -->|"4. Stream delta archive"| Transport
    Tool -->|"5. Forward command + timeout"| Transport
    Transport --> Daemon
    Daemon -->|"6. Out-of-band guest exec\n(virtio-serial / tart exec)"| TaskDir
    TaskDir -->|"7. Filtered stdout/stderr + exit code"| Tool
```

---

## 3. Required Behaviors & Constraints

### 3.1 Global Target Registry & Workspace Configuration
1. **Global Platform Target Profiles:**
   - NightCodeForge maintains a registry of cross-platform execution targets (e.g., `win-x64`, `macos-arm64`) configured with:
     - Unique target identifier (lowercase slug used as the tool's `target` parameter) and human-readable label.
     - Target OS/architecture metadata and driver kind (`QemuWindows`, `TartMacOs`).
     - Locality mode: **Local** (driven directly on the NightCodeForge host) or **Remote LAN** (`ncf-runner` base URL over HTTPS/HTTP on private/Tailscale networks).
     - Default shell description (`pwsh` on Windows, `zsh`/`bash` on macOS).
     - Resource and lifecycle bounds: vCPU/RAM allocation, idle suspend/stop timeout, maximum per-command timeout ceiling, network isolation mode (`InternetOnly` default blocking host/LAN while allowing package repositories, optional `Filtered` aligned with [Step 12.21A](STEP_12_21A_ENVOY_EGRESS_PROXY_SIDECAR_AND_IPTABLES_REDIRECTION.md), or `StrictAirGapped`), and background checkpoint-reset policy.
2. **Credential & Secret Hygiene (`Pmad.KeySharp`):**
   - Authentication tokens for remote LAN `ncf-runner` targets MUST be stored exclusively in the host OS keyring via `Pmad.KeySharp` (aligning with [Step 11.54](../archive/phase-11/STEP_11_54_KEYSHARP_OS_KEYRING_STORAGE_FOR_API_KEYS.md)).
   - Tokens MUST NEVER be stored in plaintext inside `config.json`, workspace `.nightcodeforge/config.json`, SQLite, transcripts, or exported bundles.
3. **Per-Workspace Opt-In Binding:**
   - Workspaces explicitly opt in to one or more configured global targets (via workspace settings and/or `.nightcodeforge/config.json`).
   - Workspace target configuration supports an optional `InitializeSanitizedGit` flag for repositories whose tests invoke `git` CLI commands.

### 3.2 Separation of VM Lifecycle vs. Per-Task Isolation
1. **Lazy Start on First Call:**
   - Configured VMs MUST remain stopped/suspended at NightCodeForge startup and when tasks are queued or promoted.
   - A VM boots or resumes from saved state **only** upon the first `remote_terminal` tool call (or cross-platform verification gate; see [Step 12.53C](STEP_12_53C_REMOTE_VM_SANDBOX_SETTINGS_UI_DETERMINISTIC_GATES_AND_DIAGNOSTICS.md)) targeting that profile.
   - Concurrent initialization requests for the same target MUST be serialized under a per-target lock so a VM is never started twice concurrently.
2. **Warm Reuse Across Calls and Tasks:**
   - Once started, the VM remains warm for consecutive `remote_terminal` calls within the task and across subsequent tasks targeting the same platform, keeping per-call overhead low (~50–200ms dispatch when files are unchanged).
   - After a configurable idle period with no active commands, the lifecycle manager cleanly suspends or stops the VM (and optionally triggers an asynchronous background reset to its golden checkpoint).
3. **Per-Task Execution Boundary Inside the VM:**
   - Each `(workspaceId, taskId)` receives an isolated scratch directory (`wks-{workspaceId}/task-{taskId}`) inside the VM, completely separate from other tasks and workspaces.
   - Commands execute under a non-admin guest user with strict process-tree containment (e.g., Win32 Job Object on Windows, process group on macOS) so cancelling or timing out a command kills all spawned child processes and releases file locks deterministically.
   - Terminating a task (`Closed`, `Rejected`, cancelled) MUST trigger cleanup of that task's directory and any residual processes inside the VM without tearing down the warm VM itself.
4. **Unified Locality-Agnostic Runner Contract:**
   - Define a single core abstraction covering target readiness/lazy start, incremental delta application, command execution (with exit code, stdout/stderr, and duration), per-task directory cleanup, background VM checkpoint reset, and health/toolchain probing.
   - Local drivers and remote LAN HTTP clients implement the same contract; callers MUST NOT branch on whether a target is local or remote.

### 3.3 Strictly One-Way Incremental Git-Trackable Filesystem Sync
1. **Single Source of Truth Invariant:**
   - Synchronization is **strictly one-way** from the Linux task workspace (`/workspace`) to the remote VM task directory.
   - Files created or modified inside the Windows/macOS VM MUST NEVER be synced back to `/workspace`. This prevents CRLF/LF newline churn, case-insensitive filename collisions, lost POSIX execute bits, and split-brain workspace edits.
2. **Git-Trackable File Enumeration:**
   - Sync enumerates files using git's trackable file set (`git ls-files -co --exclude-standard -z` executed against the task worktree), capturing committed files, uncommitted tracked modifications, and untracked non-ignored files.
   - `.git/`, `.gitmodules`/worktree admin files, host secrets, and git-ignored directories (`bin/`, `obj/`, `node_modules/`, `target/`, `.vs/`, `DerivedData/`) MUST be excluded automatically.
   - Path validation MUST reject path traversal (`..`), absolute paths, or symlink escapes outside the workspace root before packaging.
3. **Manifest-Based Delta Transfer:**
   - The orchestrator maintains a per-`(taskId, target)` sync manifest recording each synced relative path alongside its size and last-modified timestamp / content digest.
   - **Initial sync:** Packages all git-trackable files (preserving executable mode bits where relevant) into a compressed archive and extracts it into the VM task directory.
   - **Incremental sync:** Compares the current `git ls-files` tree against the last acknowledged manifest and transmits **only** added/modified file payloads plus an explicit list of deleted git-trackable paths. When no git-trackable files changed since the previous call, **0 bytes** are transferred.
   - The manifest MUST update only after the runner confirms successful extraction/deletion inside the VM; on partial or failed sync, the next call falls back cleanly or retries without leaving stale manifest state.
4. **Preservation of Incremental Build Outputs:**
   - Applying a delta or delete list inside the VM MUST touch only git-trackable paths and MUST preserve git-ignored build/cache folders (`bin/`, `obj/`, `target/`, `node_modules/`, `DerivedData/`) inside `wks-{workspaceId}/task-{taskId}` across calls within the same task.
5. **Optional Sanitized `.git` Initialization:**
   - The host/container `.git` directory MUST NEVER be copied to the VM (avoiding leaked remotes, credentials, hooks, and host `/clone` paths).
   - When a workspace enables `InitializeSanitizedGit`, the runner performs a one-time `git init` and initial local commit inside the VM task directory after the first sync (with zero configured remotes and dummy local committer metadata), enabling tests that invoke `git` commands without exposing host Git state.

### 3.4 `remote_terminal` Agent Tool Module (`CanonicalTools`)
1. **Modular Registration:**
   - Implement a dedicated `RemoteTerminalToolModule` (`IAgentToolModule`) registered alongside [`SandboxBashToolModule`](../../src/NightCodeForge.Agents/Tools/SandboxBashToolModule.cs) inside [`CanonicalTools`](../../src/NightCodeForge.Agents/Tools/CanonicalTools.cs).
2. **Tool Contract & Dynamic Guidance:**
   - Expose `remote_terminal` accepting:
     - `target` (required string matching one of the workspace's enabled target IDs, e.g., `"win-x64"` or `"macos-arm64"`).
     - `command` (required shell command string executed in the target's native shell).
     - `working_directory` (optional relative path inside the synced task directory; rejected if escaping the task root).
     - `timeout_seconds` (optional per-call timeout override, clamped to the target's configured maximum timeout ceiling).
   - Register `remote_terminal` **only** when the active workspace has at least one enabled target; omit it completely otherwise so agents do not attempt calls on unconfigured workspaces.
   - Dynamically include in the tool's schema/description: each valid `target` ID, its OS/arch and shell (`pwsh` vs. `zsh`/`bash`), and clear guidance that `/workspace` syncs one-way before each call and persistent source edits must be made via `edit`/`write` in Linux.
3. **Hard Security Tier Enforcement:**
   - When `SandboxSecurityTier.RestrictedReadOnly` (untriaged external intake) or read-only mode is active, `remote_terminal` MUST be omitted from the toolset and any direct invocation MUST fail closed—untrusted intake MUST NEVER boot or execute inside cross-platform VMs.
4. **Output Filtering, Binary Guard & Telemetry Audit:**
   - Process raw `stdout`/`stderr` through `ICliOutputFilterRegistry`, binary-content guards, and head/tail truncation (matching [`SandboxBashToolModule`](../../src/NightCodeForge.Agents/Tools/SandboxBashToolModule.cs)) before returning tool output to the LLM.
   - Emit structured audit entries capturing target ID, command summary, sync duration and transferred delta bytes/file count, execution duration, exit code, and whether the VM cold-woke on that call.

### 3.5 Crash Recovery, Teardown & Reaper Integration
1. **Task Lifecycle Cleanup:**
   - Wire `CleanupTaskContainerAsync` (invoked on `TaskOverallStatus.Closed` and `TaskOverallStatus.Rejected`) to clean up the task's scratch folder and sync manifest across all workspace-enabled VM targets.
2. **Orphan Sweep & Host Shutdown (`TaskContainerReaper` & `StartupRecoveryService`):**
   - Extend [`TaskContainerReaper`](../../src/NightCodeForge.Core/Services/TaskContainerReaper.cs) to enumerate lingering per-task directories inside warm/reachable targets and purge directories belonging to `Closed`, `Rejected`, `Cancelled`, or deleted tasks.
   - On host boot in [`StartupRecoveryService`](../../src/NightCodeForge.Core/Services/StartupRecoveryService.cs) and on graceful host shutdown, ensure local VMs are reconciled cleanly without corrupting backing disks or leaving orphaned hypervisor processes.

---

## 4. Deliverables & Testing Checklist

- [ ] **Core & Infrastructure (`NightCodeForge.Core`, `NightCodeForge.Infrastructure`):**
  - [ ] Global target profile domain model, workspace target binding config, and `Pmad.KeySharp` keyring storage for remote LAN runner tokens.
  - [ ] Locality-agnostic runner abstraction + `WarmVmLifecycleManager` (lazy start on first call, per-target concurrency lock, idle auto-suspend, background checkpoint reset hook, task teardown).
  - [ ] One-way git-trackable manifest & delta sync service (`git ls-files -co --exclude-standard -z`, archive delta packing, delete tracking, path traversal guard, sanitized optional `.git` init flag).
  - [ ] Integration with `CleanupTaskContainerAsync`, `TaskContainerReaper`, and `StartupRecoveryService`.
- [ ] **Agent Tooling (`NightCodeForge.Agents`):**
  - [ ] `RemoteTerminalToolModule` wired into `CanonicalTools` with dynamic target enumeration, relative `working_directory` validation, timeout clamping, `RestrictedReadOnly` hard block, `ICliOutputFilterRegistry` filtering, binary guard, and audit telemetry.
- [ ] **Automated Testing (`*.Tests`):**
  - [ ] Unit tests for git-trackable delta calculation: initial full sync, zero-byte no-op on unchanged tree, modified/untracked additions, delete propagation, `.git/` exclusion, traversal rejection, and preservation of ignored build folders (`bin/`, `obj/`).
  - [ ] Unit tests for `WarmVmLifecycleManager`: lazy start only on first call, single-flight concurrency under parallel callers, idle timeout suspend/stop, and per-task cleanup without stopping the warm VM.
  - [ ] Unit tests for `RemoteTerminalToolModule`: omitted when unconfigured or `RestrictedReadOnly`, dynamic target prompt/validation, one-way sync before exec, timeout clamping, output filtering, and audit logging.
  - [ ] Verification that remote runner tokens are never persisted outside `Pmad.KeySharp`.
  - [ ] Run fast unit/integration tests (`dotnet test --filter "Category!=Acceptance&Category!=E2E"`) during development and full test suite on completion per [AGENTS.md](../../AGENTS.md).
