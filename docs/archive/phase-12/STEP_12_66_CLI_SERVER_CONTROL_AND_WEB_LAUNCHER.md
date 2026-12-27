# 🖥️ Step 12.66: `ncf` CLI Server Control, Web Launcher & Maintenance Shortcuts

> **Feature Implementation Step — Host Lifecycle Control, Context-Aware Web Deep-Linking & CLI Ergonomics**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Related Steps:* [Step 12.52B: Handoff Web UI, `ncf handoff` CLI, Taildrop & Atomic Launcher Restart-Swap](../archive/phase-12/STEP_12_52B_HANDOFF_UI_CLI_AND_RESTART_SWAP.md) | [Step 12.18B: Native AOT Installer, OOBE Wizard & Maintenance Hub](../archive/phase-12/STEP_12_18B_INSTALLER_OOBE_WIZARD_AND_MAINTENANCE_HUB.md) | [Step 11.96: Agent Edit CRLF, .NET Quality Gates & `ncf` CLI Hardening](../fixes/STEP_11_96_AGENT_EDIT_CRLF_DOTNET_QUALITY_GATES_COVERAGE.md)  
> *Source Policy:* [AGENTS.md](../../AGENTS.md)  
> *Target Projects:* [`src/NightCodeForge.Core`](../../src/NightCodeForge.Core), [`src/NightCodeForge.Web`](../../src/NightCodeForge.Web), [`src/NightCodeForge.Cli`](../../src/NightCodeForge.Cli), [`tests/NightCodeForge.Cli.Tests`](../../tests/NightCodeForge.Cli.Tests), [`tests/NightCodeForge.Web.Tests`](../../tests/NightCodeForge.Web.Tests)  
> *Status:* Completed (`v0.1.0` CLI Polish) | *Target Framework:* .NET 10 (C# 13)
>
> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Executive Objective & Problem Statement

NightCodeForge already has mature host supervision (`NightCodeForge.Launcher` / `ncf-web`), graceful loopback shutdown (`POST /api/handoff/shutdown`), health probing (`GET /api/handoff/health`), lifecycle marker persistence (`logs/instance-lifecycle.json`), and Desktop Installer actions (`NightCodeForge.Installer`). However, developers working in a terminal still have to open the Installer Maintenance Hub or locate install directories manually to start, stop, inspect, tail logs for, or open the Web UI for their local NightCodeForge instance.

This step adds first-class **`ncf server`** lifecycle commands, a context-aware **`ncf web`** launcher (with `ui` / `open` aliases), **`ncf installer`** / **`ncf upgrade`** shortcuts, shared CLI instance/URL resolution, and focused per-command `--help` text—without introducing project references from `NightCodeForge.Cli` to `NightCodeForge.Installer` or `NightCodeForge.Web`.

---

## 2. Required Behaviors & Constraints

### 2.1 Shared Lifecycle Listening URLs (`NightCodeForge.Core` + `NightCodeForge.Web`)
1. Extend `InstanceLifecycleState` (`src/NightCodeForge.Core/Lifecycle/InstanceLifecycleModels.cs`) with an optional `IReadOnlyList<string>? ListeningUrls { get; init; }` property so older `instance-lifecycle.json` files lacking the field deserialize cleanly.
2. Update `HostLifecycleMonitor` (`src/NightCodeForge.Web/Lifecycle/HostLifecycleMonitor.cs`) so `OnApplicationStarted(IServer server)`:
   - Captures the normalized bound listening URLs using the existing `NormalizeDisplayAddress` helper (distinct, case-insensitive, non-empty).
   - Persists the updated `InstanceLifecycleState` containing `ListeningUrls` to `logs/instance-lifecycle.json` under `_stateLock` when `!_terminalStateRecorded` (logging any write failure via `LogWriteFailureIfAny`).
   - Preserves the captured `ListeningUrls` across subsequent `Stopping`, `StoppedCleanly`, `Crashed`, and `ExitedWithoutGracefulShutdown` writes via `CreateState(...)`.

### 2.2 Generalized CLI Instance & URL Resolver (`NightCodeForge.Cli`)
Promote/generalize `HandoffCliInstanceResolver` into a shared `CliInstanceResolver` reused by `handoff`, `server`, `web`, `installer`, and `upgrade` (keeping existing `HandoffCommandTests` and `CliProgramParsingTests` green without breaking behavior).

1. **Install-root lookup precedence:**
   1. Explicit `--install-dir <path>` (fail fast with `DirectoryNotFoundException` if missing).
   2. `NIGHTCODEFORGE_HOME` environment variable (fail fast with `DirectoryNotFoundException` if pointing to a missing directory).
   3. Current working directory if it contains an installation marker (`NightCodeForge.Web.dll`, `NightCodeForge.Web.exe`, `NightCodeForge.Web`, `bin/ncf-web`, `bin/ncf-web.exe`, `bin/nightcodeforge-web`, `bin/nightcodeforge-web.exe`, or `config/config.json`).
   4. On Windows: `HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\NightCodeForge` string value `InstallLocation` (guarded with `OperatingSystem.IsWindows()` and `[SupportedOSPlatform("windows")]`, and injectable via a delegate for unit testing so tests never read the live Windows Registry).
   5. Standard OS install candidates:
      - Windows: `%LOCALAPPDATA%\NightCodeForge`, `%LOCALAPPDATA%\Programs\NightCodeForge`
      - macOS: `~/.nightcodeforge`, `~/Applications/NightCodeForge`
      - Linux: `~/.nightcodeforge`, `~/.local/share/nightcodeforge`
2. **Web Base URL resolution precedence:**
   1. Live `InstanceLifecycleState.ListeningUrls` (first valid HTTP/HTTPS URL, wildcard-normalized) when a live instance is running.
   2. `ASPNETCORE_URLS` environment variable (first valid HTTP/HTTPS semicolon-delimited entry, wildcard-normalized).
   3. `Urls` from loaded configuration (`config/config.json` > `appsettings.Production.json` > `appsettings.json`), wildcard-normalized.
   4. Fallback constant `http://localhost:5270`.
3. **Wildcard host normalization:**
   - Rewrite bind-all wildcard hosts (`0.0.0.0`, `*`, `+`, `[::]`, `[0:0:0:0:0:0:0:0]`) to `localhost`.
   - Accept only absolute `http` or `https` URIs with non-empty host; trim trailing `/`.
4. **Loopback check helper:**
   - Provide an explicit loopback URI check (`localhost`, `127.0.0.1`, `::1`, case-insensitive for hostname) used to restrict graceful shutdown HTTP POST requests to loopback only.

### 2.3 `ncf server <subcommand> [options]`
All `ncf server` subcommands accept `--install-dir <path>` and `--help` / `-h`.

#### `ncf server status [--install-dir <path>] [--json]`
- Inspects `logs/instance-lifecycle.json` via `InstanceLifecycleStateStore.InspectPreviousRun(Environment.ProcessId)`.
- Probes `GET <baseUrl>/api/handoff/health` (timeout ~2s), expecting a JSON payload with `ready == true` and non-empty `ownershipState` and `bootId`.
- Checks whether launcher watchdog processes (`ncf-web` / `nightcodeforge-web`) are running.
- Classifies server status into:
  - **`Running (Healthy)`**: health endpoint returned `ready: true` with non-empty `bootId` and `ownershipState`. Exit code **`0`**.
  - **`Running (Starting/Unhealthy)`**: live Web PID or launcher watchdog running, or the endpoint responds without a valid NightCodeForge health payload. Exit code **`1`**.
  - **`Stopped`**: no live instance and health endpoint unreachable; displays previous-run classification (`StoppedCleanly`, `Crashed`, `UncleanTerminationDetected`, etc.) when present. Exit code **`1`**.
- Human-readable output includes status, URL, PID, uptime, version, session ID, ownership state, launcher status, install root, and diagnostic/previous-run info when relevant.
- `--json` outputs clean, deterministic camelCase JSON with fields: `status`, `healthy`, `installRoot`, `url`, `pid`, `sessionId`, `version`, `uptimeSeconds`, `ownershipState`, `bootId`, `launcherRunning`, `previousRunKind`, `diagnostic`.

#### `ncf server start [--install-dir <path>] [--timeout <sec>] [--no-wait] [--foreground]`
- **Idempotent**: if already running and healthy and `--foreground` is not set, prints the active URL and exits **`0`**.
- If `--foreground` is set while a live instance is already running, prints a clear error and exits **`1`**.
- **Executable probe order inside `<installRoot>`:**
  1. `bin/ncf-web.exe` (Windows) / `bin/ncf-web` (Unix)
  2. `bin/nightcodeforge-web.exe` (Windows) / `bin/nightcodeforge-web` (Unix)
  3. `nightcodeforge-web.exe` (Windows) / `nightcodeforge-web` (Unix)
  4. `NightCodeForge.Web.exe` (Windows) / `NightCodeForge.Web` (Unix)
  5. Fallback: `dotnet <installRoot>/NightCodeForge.Web.dll` if `NightCodeForge.Web.dll` exists.
- If no executable is found, print an actionable error and exit **`1`**.
- **Detached mode (default):** spawns process with `WorkingDirectory = installRoot`, `UseShellExecute = false`, `CreateNoWindow = true`, and **no redirected stdio streams** so detached children cannot block or deadlock on closed pipes.
- Unless `--no-wait`, polls `GET <baseUrl>/api/handoff/health` (250ms poll interval, default timeout `30` seconds, re-resolving listening URLs from `instance-lifecycle.json` if written during startup). Fails fast with exit code **`1`** if the spawned process exits early and no live server is detected, hinting to run `ncf server logs`.
- **`--foreground`:** runs the resolved executable attached to the current console, forwarding cancellation cleanly and returning the child process exit code.

#### `ncf server stop [--install-dir <path>] [--timeout <sec>] [--force]`
- **Idempotent**: if no live lifecycle PID, no matching launcher/web process, and health endpoint is unreachable, prints a message and exits **`0`**.
- Unless `--force`, when the resolved `baseUrl` is an explicit loopback HTTP/HTTPS URI, sends `POST <baseUrl>/api/handoff/shutdown` (expecting HTTP `202 Accepted`) and polls process/health exit up to `--timeout` (default `10` seconds). Never sends shutdown HTTP requests to non-loopback hosts.
- **Fallback / `--force`:**
  1. Stops launcher watchdogs first (`ncf-web`, `nightcodeforge-web`) so they do not respawn the Web host.
  2. Stops the Web host process (preferring the exact recorded PID from `instance-lifecycle.json` first, plus any remaining `NightCodeForge.Web` processes matching `installRoot` or fallback when process path cannot be queried).
  3. On Unix sends `SIGTERM` with bounded grace before `Kill(entireProcessTree: true)`; on Windows uses `Kill(entireProcessTree: true)`.
  4. Returns `0` once stopped, or `1` with diagnostics if processes remain alive.

#### `ncf server restart [--install-dir <path>] [--timeout <sec>] [--no-wait] [--force]`
- Composes `stop` (forwarding `--force` and `--timeout`) followed by `start` (forwarding `--timeout` and `--no-wait`). Fails fast without starting if `stop` fails.

#### `ncf server logs [--install-dir <path>] [--tail <N>] [--follow|-f] [--launcher]`
- Resolves `<installRoot>/logs` (honoring `Logging:LogsDirectory` from config).
- `--launcher` targets `launcher.log` (also checking `launcher.conf` `logs_dir=` in `installRoot` and `installRoot/bin` if present).
- Default targets the newest `nightcodeforge-*.log` file in `<logsDir>`.
- Opens log files with `FileShare.ReadWrite | FileShare.Delete` so Serilog rolling writes and rotations are never blocked.
- Default `--tail 50` (`--tail 0` prints the entire file).
- `--follow` / `-f` polls for appended bytes/lines until `Ctrl+C` (`CancellationToken`), seamlessly handling file truncation and Serilog daily file rotation (switching to a newly created `nightcodeforge-*.log` file).

### 2.4 `ncf web [page] [options]` (aliases: `ncf ui`, `ncf open`)
- **Options:** `--install-dir <path>`, `--no-start`, `--no-open` (alias `--print-url`), `--root`, `--timeout <sec>`, `--help` / `-h`.
- **Supported `[page]` shorthands (case-insensitive):**
  - *(empty)* or `home` → `/`
  - `ideation` → `/ideation`
  - `triage` → `/triage`
  - `backlog` → `/backlog`
  - `tasks` → `/tasks`
  - `new` or `new-task` → `/tasks/new`
  - `inspector` → `/inspector`
  - `review` → `/review`
  - `inbox` → `/inbox`
  - `files` → `/files`
  - `memory` → `/memory`
  - `monitoring` → `/monitoring`
  - `transcripts` → `/transcripts`
  - `git-sync` → `/git-sync`
  - `dev-queue` → `/dev-queue`
  - `settings` → `/settings`
  - `diagnostics` or `shell` → `/diagnostics/shell`
  - `handoff` → `/handoff` *(global-only; never workspace-prefixed)*
  - Any unknown page name fails with exit code **`2`** and lists the supported page names.
- **Current-repository workspace auto-detection** (unless `--root` or global-only page `handoff`):
  - Walks upward from the current working directory to find the nearest Git repository root (`.git` directory or file).
  - If the SQLite database file exists on disk, opens it strictly read-only (`Mode=ReadOnly;Pooling=False` — never creating a database file or running migrations) and reads workspace rows (`Id`, `Uid`, `RepositoryPath`), also consulting `config/machine-bindings.json` local path bindings.
  - Matches normalized paths (case-insensitive on Windows, ordinal on Unix, trimmed trailing directory separators). When matched, prefixes the route with `/w/{workspaceId}` (e.g., `/w/3` for home, `/w/3/review` for `review`).
  - Fails open cleanly (opens the unprefixed route) when CWD is outside a Git repo, the database is missing/unmigrated, or no workspace matches.
- **Auto-start:**
  - Probes `GET <baseUrl>/api/handoff/health`.
  - If not healthy: starts the server and waits for readiness using the shared server start flow (honoring `--timeout`), unless `--no-start` is passed (in which case prints a clear error and exits **`1`**).
- **Cross-platform browser launch:**
  - Prints the resolved final URL to stdout (always, including with `--no-open` / `--print-url`).
  - Validates the final URI is absolute `http` or `https` before invoking any launcher.
  - Unless `--no-open` / `--print-url`:
    - Windows: `ProcessStartInfo { FileName = url, UseShellExecute = true }`.
    - macOS: `open <url>`.
    - Linux (non-WSL): `xdg-open <url>`.
    - Linux under WSL2 (detected via `WSL_DISTRO_NAME`/`WSL_INTEROP` env vars or `/proc/version` containing `microsoft`): prefer `wslview <url>` if on `PATH`, else `xdg-open <url>` if on `PATH` and `DISPLAY` or `WAYLAND_DISPLAY` is set, else `explorer.exe <url>` (single argument — **never** `cmd.exe /c start`, preventing shell metacharacter injection).

### 2.5 `ncf installer [args...]` & `ncf upgrade [options]`
- Locates the installer executable under `<installRoot>`:
  - Windows: `installer/NightCodeForge.Installer.exe`, then `NightCodeForge.Installer.exe`.
  - Unix: `installer/nightcodeforge-installer`, then `nightcodeforge-installer`.
- **`ncf installer [--install-dir <path>] [-- <installerArgs...>]` (also accepts direct installer flags):**
  - When invoked with no CLI-only verb (`upgrade`, `--upgrade`, `uninstall`, `--uninstall`, `--help`, `-h`), launches the GUI detached (`WorkingDirectory = installRoot`).
  - When CLI-mode flags (`upgrade`, `--upgrade`, `uninstall`, `--uninstall`, `--help`, `-h`) are present, runs attached forwarding output and returning the installer's exit code.
  - Passes `--install-dir <resolvedInstallRoot>` if not already provided in the forwarded args.
- **`ncf upgrade [--install-dir <path>] [--include-ollamarouter] [--prerelease] [--air-gapped] [--bundle <path>] [--quiet]`:**
  - Invokes the located installer attached with `upgrade`, `--install-dir <resolvedInstallRoot>`, and any provided flags, streaming output directly and returning the installer's exit code.

### 2.6 Per-Command `--help` & Documentation
- Keep `ncf --help` as a concise root command overview including `server`, `web` (`ui`, `open`), `installer`, and `upgrade`.
- Support focused per-command help for `ncf <cmd> --help` / `-h` across `init`, `audit`, `skills`, `transcript`, `handoff`, `server`, `web`, `installer`, and `upgrade`.
- Update [`README.md`](../../README.md) CLI quickstart section to document `ncf server` and `ncf web`.

### 2.7 Architecture, Code Hygiene & Security Constraints (`AGENTS.md`)
- Do **not** add a project reference from `NightCodeForge.Cli` to `NightCodeForge.Installer` or `NightCodeForge.Web`.
- Keep all service constructors free of optional parameters and at or below 10 parameters.
- Zero bare `catch { }` blocks without logging or a `// Justification:` comment.
- Use constants and enums instead of magic strings/numbers.
- Maintain zero warnings under `TreatWarningsAsErrors = true` (including `CA1416` platform guards for Windows Registry calls).
- Enforce loopback-only shutdown HTTP requests, `http`/`https`-only browser launch URIs, safe WSL2 invocation (no `cmd.exe`), non-redirected detached server spawns, `FileShare.ReadWrite | FileShare.Delete` log tailing, and strictly read-only SQLite access.

---

## 3. Deliverables & Testing Checklist

- [x] **Lifecycle Metadata (`NightCodeForge.Core` + `NightCodeForge.Web`):**
  - [x] Add `ListeningUrls` to `InstanceLifecycleState` and persist/preserve it in `HostLifecycleMonitor`.
- [x] **Shared CLI Instance Resolver (`NightCodeForge.Cli`):**
  - [x] Generalize `HandoffCliInstanceResolver` into a shared `CliInstanceResolver` with `bin/` markers, Windows Uninstall registry fallback (guarded + injectable), `ASPNETCORE_URLS` / live `ListeningUrls` / config URL precedence, wildcard normalization, and loopback URI check.
  - [x] Update `HandoffCommand` to reuse the shared resolver with zero regression.
- [x] **Server Control (`NightCodeForge.Cli`):**
  - [x] Implement `server status` (`--json`), `server start` (`--timeout`, `--no-wait`, `--foreground`), `server stop` (`--timeout`, `--force`), `server restart` (`--timeout`, `--no-wait`, `--force`), and `server logs` (`--tail`, `--follow`/`-f`, `--launcher`).
- [x] **Web Launcher & Maintenance Shortcuts (`NightCodeForge.Cli`):**
  - [x] Implement `web` (aliases `ui`, `open`) with page shorthand mapping, read-only SQLite + machine-bindings workspace auto-detection, auto-start, and cross-platform + WSL2-safe browser launch.
  - [x] Implement `installer` and `upgrade` commands.
  - [x] Add per-command `--help` across all `ncf` commands and update `Program.cs` + `README.md`.
- [x] **Automated Tests:**
  - [x] `NightCodeForge.Web.Tests`: `HostLifecycleMonitor` `ListeningUrls` capture, persistence, preservation on shutdown, and backward-compatible JSON deserialization.
  - [x] `NightCodeForge.Cli.Tests`: CLI parsing & per-command `--help`, instance resolution (explicit/env/cwd/registry delegate/OS defaults), URL normalization & loopback checks, `server` subcommands with fakes/mocks (including log tailing/rotation/truncation), `web` page mapping, read-only SQLite workspace matching, auto-start & browser launch command selection (Windows/macOS/Linux/WSL2), `installer`/`upgrade` command invocation, and `handoff` regression tests.
  - [x] Run full test suite (`dotnet test`, including E2E acceptance tests) with 0 warnings and all tests passing.
