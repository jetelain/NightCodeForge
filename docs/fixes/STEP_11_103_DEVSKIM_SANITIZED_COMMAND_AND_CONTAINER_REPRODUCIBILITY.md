# 🛡️ Step 11.103: DevSkim Sanitized Command & In-Container Reproducibility

> **Bug Fix & Security Hygiene Step (Host-Path Redaction in Synthetic SAST Turns & In-Container `devskim` Parity)**  
> *Parent Plan:* [Bug Fixes & Resiliency Roadmap](README.md)  
> *Target Release:* `v0.2` (Wave 8 — Multi-Repository Onboarding, Submodules & Sandbox Verification)  
> *Target Framework:* .NET 10 (C# 13) | *Status:* Planned (`v0.2`)  
> *Related Steps:* [Step 11.101: Environment Doctor Scope Awareness for System Nightwatch & Read-Only Workspace Clones](STEP_11_101_DOCTOR_SCOPE_AWARENESS_FOR_NIGHTWATCH_AND_CLONE.md)  
> *Target Projects:* [`src/NightCodeForge.Infrastructure`](../../src/NightCodeForge.Infrastructure), [`tests/NightCodeForge.Infrastructure.Tests`](../../tests/NightCodeForge.Infrastructure.Tests)  
> *Aligns With:* [AGENTS.md](../../AGENTS.md), [docs/PLAN.md](../PLAN.md)

> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Problem Statement & Motivation

During live `v0.2` validation on `ComicGenCLI` (e.g., Task `#325`), the synthetic priming turn for the deterministic DevSkim SAST stage emitted the raw host/WSL execution command:

```text
devskim analyze -I /home/gruearbre/.nightcodeforge/wks/2/task-325 -O /mnt/c/Users/Julien/AppData/Local/Temp/ncf-devskim/devskim-325-565b8c93de444fa489f4936378cc8c64.sarif -f sarif -g **/.git/**,**/bin/**,**/obj/**,**/node_modules/**,**/TestResults/**,**/target/**,**/.nightcodeforge/**
```

This creates two coupled issues:

1. **Host Path Leakage & Non-Reproducible Command:** [`DevSkimSastRunner.cs`](../../src/NightCodeForge.Infrastructure/Execution/DevSkimSastRunner.cs) constructs `displayCommand` directly from `devSkimArgs`, leaking host/WSL usernames and paths (`/home/gruearbre/...`, `/mnt/c/Users/Julien/...`) plus random ephemeral SARIF temp filenames into `StageCommand(StageId)`, synthetic conversation turns, and persisted transcripts.
2. **Missing In-Container `devskim` CLI (Option 2A):** `devskim` (`Microsoft.CST.DevSkim.CLI`) is currently installed on host/WSL2 via [`CompanionToolInstaller.cs`](../../src/NightCodeForge.Infrastructure/Execution/CompanionToolInstaller.cs) but is not baked into `ncf-stack-*` containers by [`ContainerStackImageBuilder.cs`](../../src/NightCodeForge.Infrastructure/Execution/ContainerStackImageBuilder.cs). As a result, agents cannot re-run the DevSkim command inside `bash` to self-verify SAST fixes before finishing a stage.

---

## 2. Required Behaviors & Constraints

### 2.1 Sanitized, Reproducible `ExecutedCommand` & Redacted Outputs (`DevSkimSastRunner`)
- **Affected Files:**
  [`DevSkimSastRunner.cs`](../../src/NightCodeForge.Infrastructure/Execution/DevSkimSastRunner.cs)
- **Requirements:**
  1. **Separate Host Execution Args from Agent-Facing Display Command:** Keep host execution running authoritatively against the real host/WSL worktree and host temp SARIF file (so agents cannot tamper with the deterministic gate). Build `ExecutedCommand` (`displayCommand`) separately using:
     - Workspace-relative `-I .` (never the host/WSL absolute worktree path);
     - A container-safe output option (either omitting the internal host temp `-O` argument or substituting a reproducible path such as `-O /tmp/devskim.sarif`); and
     - The exact `-f sarif`, `-g <ignoreGlobs>`, and any `--ignore-rule-ids <ignoreRules>` flags actually used by the scan.
  2. **Scrub Host & Temp Paths From Outputs & Errors:** Scrub/relativize `cliSourcePath`, `hostWorkingDirectory`, `hostTempDir` / `hostSarifPath`, and WSL-translated `cliSarifPath` (and its WSL temp directory) from `DevSkimScanResult.RawOutput` and thrown `SecurityScanExecutionException` messages so host usernames and host temp directories never leak into synthetic turns or transcripts.

### 2.2 Bake `Microsoft.CST.DevSkim.CLI` Into Sandbox Stack Containers (`ContainerStackImageBuilder`)
- **Affected Files:**
  [`ContainerStackImageBuilder.cs`](../../src/NightCodeForge.Infrastructure/Execution/ContainerStackImageBuilder.cs)
- **Requirements:**
  1. **`.NET` Stack Images:** Include `SecurityConstants.DevSkimPackageId` (`Microsoft.CST.DevSkim.CLI`) in `DotnetCompanionPackages` so it installs into `/opt/ncf-dotnet-tools` under the existing `HOME={BuildHomePath} NUGET_PACKAGES={BuildNuGetPackagesPath}` isolation and `rm -rf {BuildHomePath}` cleanup.
  2. **Non-`.NET` Stack Images (`spec.Stacks.Count > 0`):** Also install `SecurityConstants.DevSkimPackageId` inside `ncf-mdfetch-stage` (alongside `Pmad.MarkdownFetch`) and emit `ENV DOTNET_ROLL_FORWARD=LatestMajor` on non-`.NET` stack images (matching `.NET` stacks). During Stage 1/3, verify `devskim` runs cleanly on `Microsoft.NETCore.App` alone (without `Microsoft.AspNetCore.App`) under `DOTNET_ROLL_FORWARD=LatestMajor` — non-`.NET` stack images only copy `host` and `shared/Microsoft.NETCore.App`.
  3. **Offline & Air-Gapped Parity:** Preserve full `--add-source /tmp/ncf-offline-nupkgs --no-cache` offline NuGet support on both `.NET` and non-`.NET` installation branches. In `ncf-mdfetch-stage` (offline branch), defer `rm -rf /tmp/ncf-offline-nupkgs` until *after* both `Pmad.MarkdownFetch` and `devskim` install (matching the `.NET` branch's separate cleanup `RUN`). Ensure `OfflineToolPackagesDirectory` stages the `Microsoft.CST.DevSkim.CLI` `.nupkg` for air-gapped builds.
  4. **In-Container Usability:** Ensure `devskim` resolves on `PATH` (`/opt/ncf-dotnet-tools`) inside derived stack containers and running the sanitized `ExecutedCommand` inside `bash` does not write untracked files into `/workspace/task-<id>`.

### 2.3 `AGENTS.md` Constraints
- Reuse `SecurityConstants.DevSkimPackageId` and `SecurityConstants.DevSkimToolCommand` constants (zero magic strings).
- No optional constructor parameters, `<= 10` constructor parameters, and no bare `catch { }` blocks.

---

## 3. Non-Goals / Out of Scope

- Moving the authoritative deterministic SAST gate execution from host/WSL2 into the untrusted agent container.
- Installing the `.NET` runtime or `devskim` into base-only `ncf-agent-base:v7` (`SystemNightwatch` has no stacks; remains minimal per [Step 11.101](STEP_11_101_DOCTOR_SCOPE_AWARENESS_FOR_NIGHTWATCH_AND_CLONE.md)).

---

## 4. Verification Expectations

- Unit tests in [`tests/NightCodeForge.Infrastructure.Tests`](../../tests/NightCodeForge.Infrastructure.Tests) covering:
  - `DevSkimSastRunner` produces a sanitized `ExecutedCommand` containing `-I .`, zero host/WSL worktree paths, zero Windows temp/WSL temp/GUID SARIF paths, preserving `-f sarif`, `-g`, and `--ignore-rule-ids` flags, and scrubbing `cliSourcePath`, `hostWorkingDirectory`, `hostTempDir`/`hostSarifPath`, and `cliSarifPath` from `RawOutput` and exception messages.
  - [`ContainerStackImageBuilderTests.cs`](../../tests/NightCodeForge.Infrastructure.Tests/Execution/ContainerStackImageBuilderTests.cs) verifying `Microsoft.CST.DevSkim.CLI` is installed in both `.NET` and non-`.NET` stack Dockerfiles (online & offline branches, deferred `/tmp/ncf-offline-nupkgs` cleanup, `BuildHomePath` / `BuildNuGetPackagesPath` isolation, and `ENV DOTNET_ROLL_FORWARD=LatestMajor`).
- `dotnet test --filter "Category!=Acceptance&Category!=E2E"` passes with zero failures.
