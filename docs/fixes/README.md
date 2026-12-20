# 🛡️ Bug Fixes, Resiliency & Hardening Roadmap

> **Active Bug Fixes & Resiliency Specifications**  
> *Parent Index:* [docs/PLAN.md](../PLAN.md) | *Completed Fixes Archive:* [docs/archive/11_EXTEND_FEATURES.md](../archive/11_EXTEND_FEATURES.md) (`docs/archive/phase-11/`)  
> *Target Framework:* .NET 10 (C# 13)

---

## 1. Overview

This directory contains the active technical specifications for remaining **bug fixes, system hardening, code factorization, and resilience improvements** (historically tracked under Phase 11).

Once a step is implemented and all unit, integration, and end-to-end tests pass, its specification document is moved to [`docs/archive/phase-11/`](../archive/phase-11/) and recorded in [`docs/archive/11_EXTEND_FEATURES.md`](../archive/11_EXTEND_FEATURES.md).

---

## 2. Remaining Steps

### 🛡️ `v0.1.0` — Pre-Release Hardening (Windows + WSL2, .NET & LLM Providers)

| Step | Specification | Focus & Key Deliverables | Status |
| :--- | :--- | :--- | :--- |
| **11.94** | [🐳 Step 11.94: WSL2-Only Windows Containers, Custom Image Writable $HOME, .NET SDK Alignment & Docker Diagnostics](STEP_11_94_WSL2_ONLY_CONTAINERS_CUSTOM_HOME_DOTNET_SDK_AND_DIAGNOSTICS.md) | Enforce WSL2 + Docker in WSL2 unconditionally on Windows (clean-break removal of `UseWslForContainers` / `AutoDetectWsl`, Handoff `ExecutionMode` `BareHost` preservation, Nightwatch WSL scope & `clone/` guard), ensure writable `$HOME` and writable `/tmp` tmpfs for custom images across `Standard` / `RestrictedReadOnly`, align container `DOTNET_ROOT` with `PATH` (and `/root/.dotnet`), diagnose `ExitCode = -1` Docker failures locale-independently, detect base image ID drift, and isolate persistent shell env / `safe.directory`. | ✅ Completed (`v0.1.0` — Priority 1 / Critical) |
| **11.95** | [🧠 Step 11.95: OllamaRouter `num_ctx` Preservation, Standalone Ollama Caps & OpenAI-Compatible Endpoint/Allowlist/Reasoning Hardening](STEP_11_95_OLLAMAROUTER_NUM_CTX_STANDALONE_CAPS_AND_OPENAI_PROVIDER_HARDENING.md) | Stop auto-stamping `AgentProfile.ContextWindowTokens` across Crucible providers with UI reset-to-Auto (`null`), cap Standalone Ollama architectural `*.context_length` across gateway & catalog + align preload `num_ctx` + lazy Ollama warmup, persist canonical `Endpoint` / cache runtime `ResolvedBaseUrl` for bare OpenAI-compatible URLs, enforce `AllowedModels` precedence over `_allowlistCache`, fix `gpt-5-chat-latest`/Anthropic active-thinking temperature & `gpt-oss` `think: false` compatibility, share OpenRouter probe caching, and clamp `Retry-After` / `<think>` stripping. | ✅ Completed (`v0.1.0` — Priority 2 / High) |
| **11.96** | [🛠️ Step 11.96: Agent `edit` CRLF Integrity, .NET Quality Gates (`testCommand` / MTP / Coverage) & `ncf` CLI Hardening](STEP_11_96_AGENT_EDIT_CRLF_DOTNET_QUALITY_GATES_COVERAGE_AND_CLI_HARDENING.md) | Normalize CRLF in `edit` for `replace_all: false` + fix outdent/blank-line corruption in fuzzy edits, preserve `.NET` custom `testCommand` & distinguish .NET 10 MTP from VSTest RunSettings `--` in `test-with-coverage` / `ncf audit`, align `DeterministicSastStage` config root & wire `DeterministicStageConfig.Command`, deduplicate multi-project Cobertura coverage + exclude `/bin/` workspace-relatively, honor custom `formatCommand` on `ncf init`, support single nested `.csproj` discovery, and harden `EditorConfigService` / Windows-safe `CliProcessHelper`. | ✅ Completed (`v0.1.0` — Priority 3 / High) |
| **11.97** | [🪟 Step 11.97: Windows + WSL2 Installer OOBE, Real Distro Probing, Shell Framing & Git Locale/Mirror Resilience](STEP_11_97_INSTALLER_WSL2_OOBE_DISTRO_PROBE_SHELL_FRAMING_AND_GIT_LOCALE.md) | Bootstrap `$HOME/.dotnet` in `CompanionNuGetProvisioner`, clear stale `_state.LatestProbe` on Step 1 distro change, restart `NightCodeForge.Web` after Step 4 provider switches, enforce native WSL2 Docker Engine & Git `>= 2.38.0` checks, run real `wsl --list --verbose` probes in `WslMetadataService`, use `id -un` with sanitized fallback, frame `WslExecutionEnvironment`/`BareHost` commands safely, quote spaces context-aware in `TranslateBashCommand`, enforce UTF-8-safe English locale (`LC_ALL=C.UTF-8` / `LC_MESSAGES=C` + `LANGUAGE=en`) in `GitCliRunner`, and harden mirror pull/init & cold-WSL checks. | ✅ Completed (`v0.1.0` — Priority 4 / High) |
| **11.98** | [🔄 Step 11.98: Hangfire Sleep/Restart Recovery, Non-Destructive Queue Cleanup, Runtime Orphan Reconciliation & Dashboard Queue Accuracy](../archive/phase-11/STEP_11_98_HANGFIRE_SLEEP_RECOVERY_ORPHAN_TASK_RECONCILIATION_AND_QUEUE_INTEGRITY.md) | Prevent `DevQueueService` from deleting dead-server `Processing` jobs of runnable unblocked tasks without recovery, preserve resumable `Interrupted` conversation state on in-process Hangfire worker restarts in `TaskOrchestrator`, add shared periodic runtime orphan-task reconciliation (covering `HasExecutionRun == true`), and stop `HomeDashboardBuilder` from showing DAG-blocked unqueued tasks as `Queued`. | ✅ Completed (`v0.1.0` — Priority 5 / High) |

### 🐳 `v0.2` — Container Infrastructure & Security (Aligned Fixes)

| Step | Specification | Focus & Key Deliverables | Status |
| :--- | :--- | :--- | :--- |
| **11.68** | [🔒 Step 11.68: Clean Offline Benchmark Pre-Warm, Isolated Caches & Host Tool/Mount Hardening](STEP_11_68_OFFLINE_BENCHMARK_PREWARM_AND_CACHE_ISOLATION.md) | Phase A (`main` prerequisite): mount host `~/.dotnet` `:ro` with `DOTNET_CLI_HOME=/tmp/ncf-dotnet-home`, allowlist host `.dotnet/tools` (`csnav`, `codecondenser`, `mdfetch`) to stop `ilspycmd` exposure, and add per-scope isolated package cache root overrides. Phase B (`feat/bench`): run deterministic online dependency pre-warm before launching offline (`--network none`) benchmark agents across all categories, backed by isolated `:ro` benchmark caches and target-repo package scrubbing. | Planned (`v0.2` — align with `12.45A/B`) |

### 🔭 `v0.4+` / Opportunistic Fixes

| Step | Specification | Focus & Key Deliverables | Status |
| :--- | :--- | :--- | :--- |
| **11.43C** | [⚡ Step 11.43C: `Pmad.AI` Opt-In SLM Delegating Chat Clients (`ToolCallHealing`, `ToolLoopCircuitBreaker`, `ThinkingTraceCompaction` & `ToolResultCompaction`)](STEP_11_43C_PMAD_AI_SLM_DELEGATING_CHAT_CLIENTS_OPT_IN.md) | Expose four opt-in (`default: false`) flags on `LocalOptimizationFlags` (`ToolCallHealing`, `ToolLoopCircuitBreaker`, `ThinkingTraceCompaction`, `ToolResultCompaction`) tailored for small local LLMs ($\le 8\text{B}$–$14\text{B}$), wiring `ToolCallHealingChatClient`, `ToolLoopCircuitBreakerChatClient`, `ThinkingTraceCompactionChatClient`, and `ToolResultCompactionChatClient` into the `IChatClient` pipeline (`MutateInPlace = false`) alongside Settings UI toggles and transcript frontmatter metadata. | Deferred (`v0.4+`) |
| **11.49B** | [🧹 Step 11.49B: Retire `CancellationAwareStream` Workaround Upon `OllamaSharp` PR #400 Upgrade](STEP_11_49B_RETIRE_OLLAMASHARP_STREAM_CANCELLATION_WORKAROUND.md) | Once upstream [awaescher/OllamaSharp#400](https://github.com/awaescher/OllamaSharp/pull/400) (passing `CancellationToken` to `StreamReader.ReadLineAsync` on `.NET 7+`) is released on NuGet, upgrade `OllamaSharp`, delete `CancellationAwareStream` / `CancellationAwareHttpContent`, remove ambient `CancellationToken` propagation from `StreamingCancellationScope`, and verify `StreamingIdleWatchdogIntegrationTests` pass natively. | Opportunistic (`v0.4+`, blocked upstream) |

---

## 3. Definition of Done (DoD) Checklist for Remaining Fixes

- [x] **Step 11.94 (WSL2-Only Windows Containers, Custom Image Writable `$HOME`, .NET SDK Alignment & Docker Diagnostics — `v0.1.0` Priority 1):**
  - [x] Perform clean-break removal of `UseWslForContainers` / `AutoDetectWsl` across workspace wizard, settings, handoff (`ExecutionMode` on `HandoffWorkspaceManifest` for `BareHost` parity), domain/options/DB, CLI, and benchmark tooling; auto-target WSL2 on Windows in `EnvironmentDiagnosticShellService.BuildNightwatchScope`; guard `TryResolveInWorkspaceCloneSubPath` against null `CanonicalClonePath`; and retain `docker-desktop` helper-distro filtering.
  - [x] Ensure non-managed/custom images have a container-user-writable `$HOME` (`/tmp/ncf-home-<uid>`) and writable `/tmp` tmpfs in both `Standard` and `RestrictedReadOnly` without Docker creating `root:root` parent directories for `NuGet.Config` (plus drift detection).
  - [x] Align `ResolveDotnetRootPath` with `PATH` discovery precedence, include `$HOME/.dotnet` in `HostSdkDiscoveryService.ProbeScript`, support `/root/.dotnet`, and check `DOTNET_ROOT` drift for `Standard`-mode managed containers.
  - [x] Diagnose `SystemProcessRunner` `ExitCode = -1` launch failures locale-independently as `DockerUnavailableException`, detect image ID drift (`{{.Image}}` vs `{{.Id}}`), scope per-command env vars in `PersistentContainerShellSession` without dropping base session exports, and make `git config --global safe.directory '*'` idempotent.
  - [x] Verify unit/integration tests and `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.

- [x] **Step 11.95 (OllamaRouter `num_ctx` Preservation, Standalone Ollama Caps & OpenAI-Compatible Hardening — `v0.1.0` Priority 2):**
  - [x] Stop auto-stamping discovered `RecommendedContextWindow` into `AgentProfile.ContextWindowTokens` (and `DifficultyOverrides`) across Crucible providers, and expose baseline/per-tier edit & reset-to-Auto (`null`) controls with dirty tracking.
  - [x] Cap Standalone Ollama raw architectural `*.context_length` with `LlmProviderOptions.ContextWindowTokens` in both `OllamaGatewayService` and `OllamaModelCatalogService`, align preload `num_ctx` with Turn 1, and add lazy catalog warmup to `OllamaChatClientFactoryBase` within the `<= 10` constructor limit.
  - [x] Probe bare OpenAI-compatible endpoints before keyring/config persistence to save canonical `Endpoint`, cache runtime `ResolvedBaseUrl`, and enforce `AllowedModels` precedence over `_allowlistCache` with invalidation on `AllowedModels` changes.
  - [x] Fix `gpt-5-chat-latest` / `o1-mini` / active-thinking Anthropic temperature handling, add tri-state `SupportsReasoning` opt-out, omit `think` for `gpt-oss` (`ThinkingEffort.None`) in mapper & resolver, add shared readiness caching and eliminate `AgentProfilesTab` double-fetch, preserve literal `<think>` text when structured reasoning is active in normalization & telemetry clients, and clamp `Retry-After` to a bounded per-attempt ceiling.
  - [x] Verify unit/integration tests and `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.

- [x] **Step 11.96 (Agent `edit` CRLF Integrity, .NET Quality Gates & `ncf` CLI Hardening — `v0.1.0` Priority 3):**
  - [x] Apply `\n` ↔ `\r\n` normalization for `replaceAll: false` in `WorkspaceFileToolModule` (without `\r\r\n` artifacts) and fix outdent alignment, tab/space parity, and blank-line parity in `ApplyIndentationTolerantEdit`.
  - [x] Preserve `.NET` custom chained/env-prefixed/scripted `testCommand` in `CodeStackPresets.ResolveConfig`, distinguish .NET 10 MTP from VSTest RunSettings `--` cleanly in `DotNetCliCommandHelper` and `AuditCommand`, align `DeterministicSastStage` with `ResolveConfigRoot`, and wire `DeterministicStageConfig.Command` overrides across build/test/coverage stages.
  - [x] Deduplicate shared assemblies by package/class/line in `CoverletCoverageParser.AggregateCoverageAsync` (preserving summary-only fallback) and exclude `/bin/` workspace-relatively in `CoverletCoverageParser` and `TestDiagnosticsParser`.
  - [x] Honor custom `formatCommand` on `ncf init` re-runs, discover unambiguous single nested `.csproj`/`.fsproj` targets, replace bare `catch { }` with structured logging and add ancestor-chain cache invalidation in `EditorConfigService`, and extract POSIX `KEY=VAL` prefixes cleanly across Windows and Unix in `CliProcessHelper`.
  - [x] Verify unit/integration tests and `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.

- [x] **Step 11.97 (Windows + WSL2 Installer OOBE, Real Distro Probing, Shell Framing & Git Locale/Mirror Resilience — `v0.1.0` Priority 4):**
  - [x] Bootstrap `$HOME/.dotnet` safely in `CompanionNuGetProvisioner`, clear `_state.LatestProbe` on Step 1 distro changes (guarding in-flight rescans), restart `NightCodeForge.Web` after Step 4 provider changes across Launch/Finish/Back flows, fail fast on conflicting Docker Desktop WSL shims, and validate Git `>= 2.38.0` in Installer/Doctor.
  - [x] Always run `wsl --list --verbose` in `WslMetadataService.ProbeEnvironment()` (surfacing missing-distro warnings and rejecting uninstalled explicit distros in `WorkspaceProvisioningService`) and use `id -un` + sanitized username fallback.
  - [x] Frame `WslExecutionEnvironment` and Linux `BareHostExecutionEnvironment` commands with newline separation against `#` comments, heredocs, and failed `cd`, quote spaces context-aware in `SandboxPathResolver.TranslateBashCommand` (`BareHost` vs `WslDirect`), fix `WslPathConverter` / `WorkspacePathResolver` edge cases, and register `IOptionsChangeTokenSource<TOptions>` in `BindConfigurationSectionAsDefault`.
  - [x] Set UTF-8-safe English locale (`LC_ALL=C.UTF-8` / `LC_MESSAGES=C` + `LANGUAGE=en`) in `GitCliRunner`, protect `PullFromHostAsync` / `InitializeMirrorAsync` against branch clobbering, swallowed cancellations, and `\\wsl.localhost` mirror wipes, add `wsl.exe test -d` fallback for cold WSL distros across mirror/worktree checks, and preserve branch casing in `ResolveDefaultBaseBranch`.
  - [x] Verify unit/integration tests and `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.

- [x] **Step 11.98 (Hangfire Sleep/Restart Recovery, Non-Destructive Queue Cleanup, Runtime Orphan Reconciliation & Dashboard Queue Accuracy — `v0.1.0` Priority 5):**
  - [x] Stop `DevQueueService` from deleting dead-server `Processing` jobs that match `LastHangfireJobId` of a runnable unblocked task without recovering/re-enqueueing it (respecting pause, unclosed prerequisites, lock-safe deduplication, and the 10-parameter constructor ceiling), while continuing to purge genuinely stale/missing/superseded/non-runnable jobs.
  - [x] Update `TaskOrchestrator` so unexpected non-user, non-pause, non-shutdown worker cancellations (such as in-process Hangfire server restarts) mark active conversations `Interrupted`, persist `InterruptedStageId` / `InterruptedAgentProfileId`, and remain cleanly resumable without altering explicit user cancel or global pause behavior.
  - [x] Extract shared active-task recovery/rehydration logic from `StartupRecoveryService` and add a periodic runtime orphan-task reconciler that skips in `Standby`/paused modes, detects unblocked runnable tasks with missing/inactive Hangfire jobs regardless of `HasExecutionRun`, rehydrates `Interrupted` turns, clears stale jobs on blocked tasks, and re-enqueues safely under task lock.
  - [x] Update `HomeDashboardBuilder.BuildRunningAndNextTasks` fallback logic to exclude DAG-blocked `Open` tasks when Hangfire has no jobs for them and distinguish unqueued fallback tasks from Hangfire-enqueued jobs.
  - [x] Add/update unit and integration tests (`DevQueueServiceTests`, `TaskOrchestratorCancellationTests`, `StartupRecoveryTests`/runtime reconciliation tests, `HomeDashboardTests`) and verify `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.

- [ ] **Step 11.68 (Clean Offline Benchmark Pre-Warm, Isolated Caches & Host Tool/Mount Hardening — `v0.2` alongside `12.45A/B`):**
  - [ ] Phase A (`main`, merged into `feat/bench`): mount host user `.dotnet` root `:ro` with container-local `DOTNET_CLI_HOME=/tmp/ncf-dotnet-home`, allowlist host `.dotnet/tools` (`csnav`, `codecondenser`, `mdfetch`) to stop `ilspycmd` exposure, and support per-scope isolated package cache root overrides and `:ro` cache mounts with symmetric drift detection and unit tests.
  - [ ] Phase B (`feat/bench` — `NightCodeForge.Benchmark.Cli`): implement deterministic online dependency pre-warm across Python (`/workspace/.venv`), Node (`node_modules`), C# (`dotnet restore`), and Rust (`cargo fetch`) failing fast as `Error`, run agent containers offline (`--network none`) across all categories with offline env guards, wire isolated `~/.nightcodeforge/benchmarks/cache/*` directories (`:ro` during agent execution) and target-repo cache scrubbing, and verify with unit, `Category=Acceptance`, and full `dotnet test` suites.

- [ ] **Step 11.43C (`Pmad.AI` Opt-In SLM Delegating Chat Clients — `v0.4+`):**
  - [ ] Add `ToolCallHealing`, `ToolLoopCircuitBreaker`, `ThinkingTraceCompaction`, and `ToolResultCompaction` (`default: false`, opt-in) to `LocalOptimizationFlags` and `LocalOptimizationFlags.Clone()`.
  - [ ] Wire `ThinkingTraceCompactionChatClient`, `ToolResultCompactionChatClient`, `ToolCallHealingChatClient`, and `ToolLoopCircuitBreakerChatClient` into the `IChatClient` pipeline in `CrucibleAgentHarness` and `IdeationService` (preserving uncompacted `chatHistory` via `MutateInPlace = false`).
  - [ ] Update `SessionTranscriptService`, `TranscriptBrowserService`, `TranscriptMetadataCard.razor`, `GlobalOptimizationSettingsTab.razor`, and `AgentProfilesTab.razor` to serialize, parse, display, and toggle the four opt-in SLM flags.
  - [ ] Add unit tests in `NightCodeForge.Agents.Tests` and `NightCodeForge.Core.Tests` verifying default opt-out behavior, opt-in activation, non-destructive history preservation, and transcript frontmatter round-tripping.
  - [ ] Verify all non-E2E tests pass via `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.

- [ ] **Step 11.49B (Retire `CancellationAwareStream` Workaround Upon `OllamaSharp` PR #400 Upgrade — `v0.4+` / Opportunistic):**
  - [ ] Upgrade `OllamaSharp` to the NuGet release containing [awaescher/OllamaSharp#400](https://github.com/awaescher/OllamaSharp/pull/400).
  - [ ] Delete `src/NightCodeForge.Core/Resilience/CancellationAwareStream.cs` and remove `CancellationAwareHttpContent` wrapping from `TransientHttpErrorRetryHandler.SendAsync`.
  - [ ] Remove ambient `CancellationToken` propagation from `StreamingCancellationScope`, keeping only attempt/header lifecycle tracking for `PreHeaderPrefill` vs. `FirstTokenPrefill` diagnostics.
  - [ ] Remove `docs/fixes/OLLAMASHARP_STREAMING_CANCELLATION_PR_SPEC.md`.
  - [ ] Verify all `StreamingIdleWatchdogIntegrationTests` and non-E2E tests pass via `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.

---

## 4. Completed Fixes Archive

All 88 completed Phase 11 onboarding, hardening, and bug-fix steps (`11.2` through `11.98`, excluding the remaining steps listed above) are archived in:
- **Summary & DoD Record:** [`docs/archive/11_EXTEND_FEATURES.md`](../archive/11_EXTEND_FEATURES.md)
- **Step Specifications:** [`docs/archive/phase-11/`](../archive/phase-11/)
