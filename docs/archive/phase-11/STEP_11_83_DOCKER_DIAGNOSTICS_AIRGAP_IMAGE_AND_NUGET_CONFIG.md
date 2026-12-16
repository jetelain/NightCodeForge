# 🐳 Step 11.83: Docker Diagnostics, Air-Gapped Image Freshness & Private NuGet Feeds

> **Bug Fix & Container Sandbox Reliability Step (WSL Integration Preflight, Offline Image Preservation & `NuGet.Config` Mount)**  
> *Parent Plan:* [Bug Fixes & Resiliency Roadmap](README.md)  
> *Source Audit:* [v0.1.0 Mainstream Readiness Audit](../V0_1_MAINSTREAM_READINESS_AUDIT.md)  
> *Audit IDs:* `H7`, `H8`  
> *Target Release:* `v0.1.0` (OOBE Readiness)  
> *Target Framework:* .NET 10 (C# 13) | *Status:* Completed  
> *Target Projects:* [`src/NightCodeForge.Infrastructure`](../../src/NightCodeForge.Infrastructure), [`tests/NightCodeForge.Infrastructure.Tests`](../../tests/NightCodeForge.Infrastructure.Tests)  
> *Aligns With:* [AGENTS.md](../../AGENTS.md), [docs/PLAN.md](../PLAN.md)

> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Problem Statement & Motivation

`ContainerSandbox` execution fails with opaque errors or broken package restores on common Windows / WSL2 and enterprise setups:
1. **`H7` — Opaque Docker WSL Integration & Offline `ncf-agent-base:v6` Build Failures:**
   - `ContainerMountAndDriftBuilder.BuildLocalAgentBaseImage` logs image build failures only at `LogWarning` and returns silently, causing `EnsureContainerRunning` to run `docker run ... ncf-agent-base:v6` and fail with a misleading `Unable to find image 'ncf-agent-base:v6' locally / pull access denied` error when Docker is reachable but the offline/proxy `apt-get` build failed.
   - When Docker Desktop WSL integration is disabled for the target distro, no preflight diagnostic distinguishes missing WSL integration from a stopped Docker daemon.
   - `IsImageFresh` expires `ncf-agent-base:v6` after 30 days and forces an online `apt-get` rebuild without checking `AirGappedMode` or preserving an existing valid local image when offline.
2. **`H8` — Unmounted `NuGet.Config` & Cold WSL NuGet Cache:**
   - `ContainerSandbox` sets `HOME=/ncf-home` and mounts WSL `~/.nuget/packages` to `/cache/nuget`, but never mounts user/machine `NuGet.Config` (`~/.nuget/NuGet/NuGet.Config` or Windows `%APPDATA%\NuGet\NuGet.Config`), breaking private NuGet feeds (`NU1101`) unless checked into the repo.
   - Windows developers have warm package caches in `%USERPROFILE%\.nuget\packages`, while WSL's `/home/<user>/.nuget/packages` starts empty, breaking offline/`AirGappedMode` container builds.

---

## 2. Required Behaviors & Constraints

### 2.1 Actionable Docker Preflight, Error Propagation & Air-Gapped Image Preservation (`H7`)
- **Affected Files:** [`ContainerMountAndDriftBuilder.cs`](../../src/NightCodeForge.Infrastructure/Execution/ContainerMountAndDriftBuilder.cs), [`ContainerEnvironmentFactory.cs`](../../src/NightCodeForge.Infrastructure/Execution/ContainerEnvironmentFactory.cs), [`NightCodeForgeContainerExecutor.cs`](../../src/NightCodeForge.Infrastructure/Execution/NightCodeForgeContainerExecutor.cs)
- **Requirements:**
  1. **Propagate `AirGappedMode` via Options:** Pass `SecurityOptions.AirGappedMode` onto `ContainerExecutorOptions` from `ContainerEnvironmentFactory` (note `ContainerEnvironmentFactory` is at 9/10 constructor parameters per `AGENTS.md`—do not add new DI dependencies to it or to `NightCodeForgeContainerExecutor`).
  2. **Docker & WSL Integration Preflight:** In `EnsureContainerRunning` before `EnsureImageReady` (or lazily when Docker inspection fails, preserving existing `NotImplementedException` test-mock fallback behavior), distinguish and report clearly across three WSL failure modes:
     - `docker` CLI missing or Docker Desktop WSL integration disabled stub for `<distro>` (advise enabling WSL Integration for `<distro>` in Docker Desktop settings or running native Docker Engine in WSL).
     - Docker daemon unreachable / stopped.
     - `permission denied` on `/var/run/docker.sock` (native Docker Engine missing `docker` group membership).
  3. **Propagate `BuildLocalAgentBaseImage` Failures & Refactor `IsImageFresh`:**
     - Narrow/remove the broad `catch (Exception)` inside `EnsureImageReady` so image build failures are never swallowed and `EnsureContainerRunning` never falls through to `docker run` (which produces misleading `pull access denied` errors). Fail fast with the captured `docker build` exit code and stderr diagnostics when no local image exists.
     - Replace the boolean `IsImageFresh` check with an explicit multi-state inspection result distinguishing *image absent*, *image exists and fresh*, *image exists and expired (>30d)*, and *Docker unreachable*.
  4. **Respect `AirGappedMode` & Preserve Existing Images on 30-Day Expiry:**
     - When `AirGappedMode` is `true` and a local `ncf-agent-base:v6` image already exists (including fallback `altImage` check), skip the 30-day online `apt-get` rebuild completely.
     - Even outside explicit `AirGappedMode`, if an existing `ncf-agent-base:v6` image is present locally and an attempted refresh build fails due to network/offline failure, log a clear warning and fall back to the existing local image rather than failing the workspace run (failing only if no local image exists at all).

### 2.2 Mount Sanitized `NuGet.Config` & Address Cold WSL NuGet Cache (`H8`)
- **Affected Files:** [`ContainerMountAndDriftBuilder.cs`](../../src/NightCodeForge.Infrastructure/Execution/ContainerMountAndDriftBuilder.cs), [`ContainerEnvironmentFactory.cs`](../../src/NightCodeForge.Infrastructure/Execution/ContainerEnvironmentFactory.cs), [`NightCodeForgeContainerExecutor.cs`](../../src/NightCodeForge.Infrastructure/Execution/NightCodeForgeContainerExecutor.cs)
- **Requirements:**
  1. **Read-Only Sanitized `NuGet.Config` Mount:**
     - Prefer native WSL `~/.nuget/NuGet/NuGet.Config` (mounted `:ro`) when present.
     - When falling back to Windows `%APPDATA%\NuGet\NuGet.Config`, **do not bind-mount the Windows file verbatim** (Windows `C:\...` `<packageSources>`/`<fallbackPackageFolders>` and DPAPI-encrypted `<packageSourceCredentials>` immediately break Linux `dotnet restore` with `NU1301`/`MSB4018`/DPAPI errors). Instead, generate a **sanitized Linux-compatible copy** (retaining HTTP(S) `<packageSources>`, `<packageSourceMapping>`, `<disabledPackageSources>`, and `ClearTextPassword` credentials; stripping Windows-rooted local/fallback paths; and logging a warning on DPAPI-encrypted `<Password>` entries) and bind-mount that sanitized copy `:ro`.
     - **Container Mount-Target Constraints:** Pre-create `/ncf-home/.nuget/NuGet` with non-root ownership in `DefaultAgentBaseDockerfile` (avoiding Docker auto-creating `root:root` parent dirs); target `{containerHome}/.nuget/NuGet/NuGet.Config` so custom images using `HOME=/tmp` also resolve it; and **exclude** `NuGet.Config` from `IsRestrictedReadOnly` (`--tmpfs /ncf-home`, `--network none`) and `SystemNightwatch` scopes to avoid tmpfs collisions and unnecessary feed credential exposure.
  2. **Offline / Cold WSL NuGet Cache Mitigation:** Conditionally bind-mount Windows `%USERPROFILE%\.nuget\packages` `:ro` and set `NUGET_FALLBACK_PACKAGES` **only when that host directory actually exists** (never passing a non-existent fallback path to `dotnet build`, which fails with `MSB4018`, and never passing the `:ro` Windows path to `mkdir`/`chmod`), avoiding silent `NU1101` failures when WSL `~/.nuget/packages` starts empty.
  3. **Symmetric Drift Detection:** Explicitly cover both `NuGet.Config` (presence/absence/source path) and the conditional fallback package cache mount + `NUGET_FALLBACK_PACKAGES` env var in `EvaluateMountDrift` / `DetectContainerDriftCoreAsync`.

---

## 3. Non-Goals / Out of Scope

- Cross-platform layered language container images (`12.45A/B`, deferred to `v0.2`).
- Benchmark-isolated cache scrubbing (`Step 11.68`, deferred to `v0.2`).

---

## 4. Verification & Acceptance Criteria

1. **Unit & Integration Tests (`NightCodeForge.Infrastructure.Tests`):**
   - [x] `H7`: Verify `EnsureImageReady` honors `ContainerExecutorOptions.AirGappedMode` (skipping online rebuild when a local image exists), preserves stale local images on offline rebuild failures, surfaces `BuildLocalAgentBaseImage` stderr instead of falling through to `docker run` `pull access denied`, and diagnoses missing `docker`/WSL integration, stopped daemon, and `docker.sock` permission denied (without breaking `NotImplementedException` mock tests).
   - [x] `H8`: Verify `NuGet.Config` mounting uses native WSL config `:ro` or a sanitized Linux copy of Windows `%APPDATA%\NuGet\NuGet.Config` (stripping `C:\...` sources/fallback folders and warning on DPAPI passwords), targets `{containerHome}/.nuget/NuGet/NuGet.Config`, excludes `IsRestrictedReadOnly`, guards `NUGET_FALLBACK_PACKAGES` on host cache existence, and enforces symmetric drift checking for both mounts and env vars.
2. **Regression Gate:**
   - [x] Run `dotnet test --filter "Category!=Acceptance&Category!=E2E"` and confirm all tests pass.
