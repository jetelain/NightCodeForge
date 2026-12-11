# 🪟🍎 Step 12.53B: Windows QEMU & macOS Tart VM Drivers, Guest Isolation & Remote LAN Runner Daemon

> **Feature Implementation Step — Hardware-Isolated Windows (QEMU) & macOS (Tart) Drivers**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Companion Steps:* [Step 12.53A: Cross-Platform VM Sandbox Core, Incremental Sync & `remote_terminal` Tool](STEP_12_53A_REMOTE_VM_SANDBOX_CORE_DELTA_SYNC_AND_REMOTE_TERMINAL_TOOL.md) | [Step 12.53C: Cross-Platform VM Sandbox Settings UI, Deterministic Gates & Live Diagnostics](STEP_12_53C_REMOTE_VM_SANDBOX_SETTINGS_UI_DETERMINISTIC_GATES_AND_DIAGNOSTICS.md)  
> *Related Steps:* [Step 12.45A: Cross-Platform Layered Container Images & Toolchain Volumes](STEP_12_45A_CROSS_PLATFORM_LAYERED_CONTAINER_IMAGES_AND_TOOLCHAIN_VOLUMES.md) | [Step 12.21A: Envoy Egress Proxy Sidecar & Transparent `iptables` Redirection](STEP_12_21A_ENVOY_EGRESS_PROXY_SIDECAR_AND_IPTABLES_REDIRECTION.md) | [Step 11.54: KeySharp OS Keyring Storage for API Keys](../archive/phase-11/STEP_11_54_KEYSHARP_OS_KEYRING_STORAGE_FOR_API_KEYS.md)  
> *Source Policy:* [AGENTS.md](../../AGENTS.md) | [docs/ARCHITECTURE.md](../ARCHITECTURE.md)  
> *Project Target:* `src/NightCodeForge.Infrastructure`, `src/NightCodeForge.RemoteRunner`, `src/NightCodeForge.GuestAgent`, `tests/NightCodeForge.Infrastructure.Tests`  
> *Status:* Proposed (`v0.3+`) | *Target Framework:* .NET 10 (C# 13)

> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Executive Objective

[Step 12.53A](STEP_12_53A_REMOTE_VM_SANDBOX_CORE_DELTA_SYNC_AND_REMOTE_TERMINAL_TOOL.md) establishes the brokered `remote_terminal` tool, warm VM lifecycle manager, and one-way git-trackable delta sync. This step specifies the concrete virtualization backends and security boundary needed to run arbitrary agent build, test, and OS-probing commands safely on **Windows** and **macOS**—both on the developer's local workstation (including **Windows 11 Home** alongside WSL2) and on **remote LAN machines**:

- **Windows VM Driver via QEMU:** Uses Microsoft's official **Windows Hypervisor Platform (`-accel whpx`)** on Windows Home/Pro hosts (coexisting cleanly with WSL2 without Hyper-V Pro SKU requirements) or **`-accel kvm`** on Linux LAN hosts, with headless execution, `qcow2` CoW overlays, QMP saved-state checkpoints, out-of-band `virtio-serial` control, and Win32 Job Object process containment inside the guest.
- **macOS VM Driver via Tart:** Uses Apple `Virtualization.framework` via **Tart** (`tart clone`, `tart run --no-graphics`, `tart exec`) on local or LAN Apple Silicon Macs with APFS Copy-on-Write clones and out-of-band Virtio guest agent execution.
- **LAN/Host-Isolated Networking with Optional Egress Filtering:** By default, guest VMs can reach outbound package repositories (`InternetOnly`) while blocking host loopback (`localhost`) and private LAN subnets; optional domain-level egress filtering (aligned with [Step 12.21A](STEP_12_21A_ENVOY_EGRESS_PROXY_SIDECAR_AND_IPTABLES_REDIRECTION.md)) or `StrictAirGapped` mode can be enabled per target.
- **Standalone `ncf-runner` LAN Daemon:** Exposes the unified runner contract over authenticated LAN/Tailscale HTTPS/HTTP so NightCodeForge can drive remote Windows, macOS, or KVM-hosting-Linux boxes identically to local VMs.

---

## 2. Target Topology (Local Host & Remote LAN)

```mermaid
flowchart TD
    Core["NightCodeForge Orchestrator\n(WarmVmLifecycleManager + Delta Sync)"]

    subgraph LocalOrLanWin ["Windows Target (Local Windows Home/Pro OR Remote Linux/Windows LAN)"]
        QemuDrv["QemuWindowsDriver\n(QMP + CoW qcow2 + virtio-serial)"]
        QemuVm["QEMU Headless VM (-accel whpx / -accel kvm)\n- Outbound Internet (LAN/Host Blocked); Optional Egress Filter\n- Read-Only Shared Caches"]
        GuestAgent["ncf-guest-agent (Non-Admin User)\n+ Win32 Job Object Kill-on-Close"]
        QemuDrv <-->|"virtio-serial (Out-of-Band Control)"| GuestAgent
        QemuDrv --> QemuVm
    end

    subgraph LocalOrLanMac ["macOS Target (Local Apple Silicon OR Remote Mac mini LAN)"]
        TartDrv["TartMacOsDriver\n(APFS CoW Clone + --no-graphics)"]
        TartVm["Tart Ephemeral Warm VM\n- Outbound Internet (LAN/Host Blocked); Optional Egress Filter\n- Read-Only VirtioFS Caches"]
        TartExec["tart exec (Virtio Guest Agent)\n(Non-Admin User + PGID Isolation)"]
        TartDrv <-->|"Virtio Socket (Out-of-Band Control)"| TartExec
        TartDrv --> TartVm
    end

    Core -->|"Local IPC"| QemuDrv
    Core -->|"Local IPC"| TartDrv
    Core -->|"LAN HTTPS / Tailscale\n(KeySharp Scoped Token)"| Runner["ncf-runner Daemon\n(Remote Host Service)"]
    Runner --> QemuDrv
    Runner --> TartDrv
```

---

## 3. Required Behaviors & Constraints

### 3.1 Windows VM Driver (`QemuWindowsDriver`)
1. **Official Hypervisor Acceleration & WSL2 Coexistence:**
   - On Windows hosts (both **Windows 10/11 Home** and **Windows Pro/Enterprise**), QEMU MUST launch using `-accel whpx` (Windows Hypervisor Platform, `HypervisorPlatform` optional feature). This coexists natively with WSL2 and Docker Desktop Linux containers without requiring Windows Pro Hyper-V Manager (`vmms.exe`) or unsupported DISM SKU hacks.
   - On Linux hosts (e.g., a dedicated LAN Linux server hosting a Windows build/test VM), QEMU MUST automatically select `-accel kvm`.
   - When `WHPX` or `KVM` prerequisites are absent, fail fast with a domain error and actionable OS remediation instructions (e.g., `dism /online /enable-feature /featurename:HypervisorPlatform /all`).
2. **Headless Execution & Copy-on-Write Checkpoints:**
   - Run 100% headless (`-display none`, `-monitor` / QMP Unix or named-pipe socket) so no VM window steals desktop focus and background/Session-0 operation works reliably.
   - Never boot directly off the golden Windows disk image: create a writable **`qcow2` CoW backing overlay** layered on top of the immutable golden image (`golden.qcow2`).
   - Support **saved-state RAM checkpoints** via QMP (`savevm` / `loadvm` or `migrate` state) so lazy start resumes a warm Windows desktop/toolchain environment in seconds rather than paying a full cold OS boot.
   - Background checkpoint reset (triggered on idle policy or explicit operator request) cleanly resets the CoW overlay back to the golden saved state without affecting active host processes.
3. **Out-of-Band Control Channel (`virtio-serial`) & Guest Agent (`ncf-guest-agent`):**
   - Communicate with the in-guest `ncf-guest-agent` strictly over **`virtio-serial`** (never relying on guest networking, SSH, WinRM, or HTTP endpoints inside the VM). Guest outbound networking is governed independently by Section 3.3 (`InternetOnly` user-mode NAT by default for package restore; `-nic none` when configured for `StrictAirGapped`).
   - Over `virtio-serial`, support: readiness ping + toolchain probe, receiving tar delta archives + delete lists for a specific `wks-{ws}/task-{id}`, streaming `stdout`/`stderr` + exit code for a command, and deleting a task scratch directory.
   - Enforce strict framing, size bounds, and path traversal checks inside `ncf-guest-agent` before writing or deleting any file in the task scratch directory.
4. **Per-Task Non-Admin Execution & Win32 Job Object Containment:**
   - `ncf-guest-agent` MUST execute agent commands under a **pre-created standard (non-administrator) local Windows account** (avoiding slow per-task `NetUserAdd`/profile-hive initialization and orphaned registry profiles).
   - Every executed command MUST run inside a dedicated **Win32 Job Object** configured with `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`, memory limits, and active-process ceilings.
   - When a command times out, is cancelled, or a task closes, `ncf-guest-agent` MUST terminate the Job Object so lingering MSBuild, `dotnet`, `vstest`, Node, or child processes are killed immediately and NTFS file handles are released.
   - Default shell MUST be native Windows **PowerShell (`pwsh -NoProfile -NonInteractive`)** (configurable fallback to `powershell.exe` only if `pwsh` is absent) so scripts and tests exercise genuine Windows shell, path, and process behavior rather than MSYS/Git Bash emulation.
5. **Anti-Poisoning Read-Only Caches:**
   - Shared SDKs and package caches (NuGet, npm, Cargo) exposed from the host to the Windows VM MUST be mounted/shared **read-only**.
   - Guest toolchain configuration MUST direct any package extraction, fallback writes, or `.vstest` artifacts to an ephemeral in-VM scratch path inside the CoW disk—guaranteeing malicious or buggy build/test code inside the VM can NEVER tamper with binaries cached on the developer's host workstation.
6. **Reproducible Golden Image Provisioning:**
   - Provide documented provisioning templates/scripts (`autounattend.xml` + setup script) to construct a clean golden Windows image with VirtIO drivers, `pwsh`, Git, `.NET` SDK, `ncf-guest-agent`, the non-admin runner account, and an initial clean saved-state checkpoint.

### 3.2 macOS VM Driver (`TartMacOsDriver`)
1. **APFS Copy-on-Write Golden Image Workflow:**
   - Require a pre-baked macOS golden VM registered in local Tart storage (with Xcode Command Line Tools, `.NET` SDK, Homebrew/target runtimes, and a non-admin runner user).
   - On lazy start, ensure at most **1 warm working clone** (`ncf-warm-macos`) exists via `tart clone` (near-instant APFS CoW) and launch it headless via `tart run --no-graphics`.
   - Enforce the single-warm-VM invariant strictly so NightCodeForge remains compliant with Apple's macOS virtualization EULA limit (maximum 2 concurrent macOS VMs per Apple Silicon host).
2. **Out-of-Band Virtio Execution (`tart exec`):**
   - Stream incremental tar deltas and execute `zsh`/`bash` commands via `tart exec` over Tart's Virtio guest agent—remaining completely independent of VM networking (so control still works even in `StrictAirGapped` mode, while outbound package repository access follows Section 3.3's configured network policy).
   - Isolate each task under `/Users/ncf-runner/wks-{ws}/task-{id}`, wrap command execution in a dedicated process group (`PGID`) for clean tree termination on timeout/cancellation, and expose shared package caches strictly read-only via VirtioFS (`--dir=...:ro`).
3. **Clean Background Reset:**
   - When reset is triggered (idle timeout or explicit operator command), run `tart stop` and `tart delete` on the working clone, then re-clone from the golden image asynchronously in the background so the next session starts from a clean state.

### 3.3 Network Isolation & Optional Egress Filtering
1. **`InternetOnly` (Default — Package Repositories Reachable, Host/LAN Blocked):**
   - By default, VMs are granted outbound internet access (e.g., QEMU user-mode networking / SLIRP or host-isolated Tart NAT) so package managers (`dotnet restore` / NuGet, `npm`, `pip`/`uv`, `cargo`, Homebrew, GitHub packages) work out of the box without maintaining brittle per-ecosystem domain lists.
   - **Mandatory Host & LAN Isolation:** Regardless of outbound internet access, guest VMs MUST be prevented from reaching host loopback services (`localhost` — NightCodeForge Web UI, OllamaRouter `:11434`), RFC1918 private LAN subnets (GPU server, NAS, local routers), and link-local / cloud metadata addresses (`169.254.0.0/16`).
2. **`Filtered` (Optional — Domain Whitelist Aligned with Step 12.21A):**
   - Operators may optionally enable domain-level egress filtering on a target, reusing the `EgressProfile` model from [Step 12.21A](STEP_12_21A_ENVOY_EGRESS_PROXY_SIDECAR_AND_IPTABLES_REDIRECTION.md) (`PackageRegistriesOnly`, `EnterpriseIntranetOnly`, `Custom` domain allowlist).
   - When enabled, guest outbound HTTP/HTTPS traffic is routed through a host-side egress proxy/filter (still unconditionally rejecting IP literals, loopback, RFC1918, and link-local destinations unless explicitly permitted by `EnterpriseIntranetOnly`).
3. **`StrictAirGapped` (Optional — Zero Networking):**
   - Operators may configure a target for zero network connectivity (`-nic none` on QEMU; disconnected networking on Tart) when builds rely exclusively on pre-seeded `:ro` host caches and zero outbound traffic is permitted.
4. **Zero Host Secret Exposure:**
   - Scrub all NightCodeForge host secrets (LLM API keys, GitHub PATs, runner auth tokens, SSH keys, Keychain/Credential Manager stores) from guest VM disks and command environments.

### 3.4 Standalone `ncf-runner` Remote LAN Daemon
1. **Cross-Platform Remote Execution Host:**
   - Provide a lean standalone daemon (`NightCodeForge.RemoteRunner` / `ncf-runner`) runnable as a headless background service on remote Windows, macOS, or Linux (KVM) machines on the developer's LAN or Tailscale network.
2. **Authenticated Transport & Hard Host Guardrails:**
   - Bind only to explicitly configured interfaces (loopback, LAN, or Tailscale) over HTTPS (or HTTP only when explicitly permitted on private/Tailscale transport), requiring bearer-token or mTLS authentication validated in constant time (never exposing unauthenticated endpoints).
   - Expose endpoints corresponding directly to [Step 12.53A](STEP_12_53A_REMOTE_VM_SANDBOX_CORE_DELTA_SYNC_AND_REMOTE_TERMINAL_TOOL.md)'s runner contract: target status/health probe, ensure warm, upload/apply incremental tar delta + delete list, stream command execution, task directory cleanup, and background checkpoint reset.
   - Enforce outer-host hard timeouts, maximum delta upload sizes, VM vCPU/RAM ceilings, and scratch disk quotas so runaway guest workloads cannot exhaust the remote host.
   - Maintain NightCodeForge's strict 100% private/on-premise data invariant (zero third-party cloud dependencies).

---

## 4. Deliverables & Testing Checklist

- [ ] **Windows QEMU Driver & Guest Agent (`NightCodeForge.Infrastructure`, `NightCodeForge.GuestAgent`):**
  - [ ] `QemuWindowsDriver` supporting `-accel whpx` (Windows Home/Pro) and `-accel kvm` (Linux), headless flags, `qcow2` CoW overlays, QMP saved-state save/restore, and `virtio-serial` transport.
  - [ ] `ncf-guest-agent` executing inside the guest under a non-admin local user with Win32 Job Object process-tree containment, framed delta extraction, delete list application, and task scratch cleanup.
  - [ ] Golden image provisioning template/documentation (`autounattend.xml` + setup script).
- [ ] **macOS Tart Driver (`NightCodeForge.Infrastructure`):**
  - [ ] `TartMacOsDriver` supporting `tart clone`, headless `tart run --no-graphics`, `tart exec` stdin tar streaming + `zsh`/`bash` execution, process-group kill on timeout, `:ro` cache mounts, and single-warm-VM EULA enforcement.
- [ ] **Remote LAN Runner Daemon (`NightCodeForge.RemoteRunner`):**
  - [ ] Standalone authenticated `ncf-runner` host service + client adapter implementing the `12.53A` runner contract, hard timeouts, and optional `12.21A`-aligned egress filtering.
- [ ] **Automated Testing (`*.Tests`):**
  - [ ] Unit tests for QEMU argument generation (`-accel whpx` vs `-accel kvm`, `-display none`, `InternetOnly` LAN/host-blocked networking vs `StrictAirGapped` `-nic none`, `:ro` cache mounts) and QMP command framing.
  - [ ] Unit tests for Tart CLI command construction, single-clone enforcement, and background reset sequencing.
  - [ ] Guest agent unit/integration tests verifying path traversal rejection, delete list scoping (preserving ignored `bin/`/`obj/`), and child process-tree termination via Job Object / PGID on timeout.
  - [ ] Security tests for `ncf-runner` authentication rejection (missing/invalid tokens), `InternetOnly` blocking loopback/RFC1918/link-local targets while allowing public registries, and optional `Filtered` `EgressProfile` enforcement.
  - [ ] Run fast tests (`dotnet test --filter "Category!=Acceptance&Category!=E2E"`) during development and the full test suite on completion per [AGENTS.md](../../AGENTS.md).
