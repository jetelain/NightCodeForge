# 🔒 Step 11.85: Transcript Secret Redaction & `v0.1.0` Documentation Sync

> **Security Hardening & Documentation Accuracy Step (Transcript/Turn Redaction & `README.md` / `docs/` Alignment)**  
> *Parent Plan:* [Bug Fixes & Resiliency Roadmap](README.md)  
> *Source Audit:* [v0.1.0 Mainstream Readiness Audit](../V0_1_MAINSTREAM_READINESS_AUDIT.md)  
> *Audit IDs:* `H11`, `H13`  
> *Target Release:* `v0.1.0` (OOBE Readiness)  
> *Target Framework:* .NET 10 (C# 13) | *Status:* Completed  
> *Target Projects:* [`src/NightCodeForge.Core`](../../src/NightCodeForge.Core), [`src/NightCodeForge.Agents`](../../src/NightCodeForge.Agents), [`src/NightCodeForge.Infrastructure`](../../src/NightCodeForge.Infrastructure), [`README.md`](../../README.md), [`docs/PLAN.md`](../PLAN.md), [`docs/ARCHITECTURE.md`](../ARCHITECTURE.md), [`tests/NightCodeForge.Core.Tests`](../../tests/NightCodeForge.Core.Tests), [`tests/NightCodeForge.Agents.Tests`](../../tests/NightCodeForge.Agents.Tests), [`tests/NightCodeForge.Infrastructure.Tests`](../../tests/NightCodeForge.Infrastructure.Tests)  
> *Aligns With:* [AGENTS.md](../../AGENTS.md), [docs/PLAN.md](../PLAN.md)

> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Problem Statement & Motivation

1. **`H11` — Unredacted Secrets in Transcripts, `ConversationTurns` & Tool Outputs:** `GitCredentialRedactor` protects Git CLI and GitHub mirroring, but agent `bash` and `read` outputs, SignalR deltas, SQLite `ConversationTurns`, and `docs/transcripts/*.md` are persisted verbatim. Additionally, `HandoffSecurityGuards.AssertZeroSecrets` checks only archive filenames, allowing secrets printed by `env`, `.env`, or `dotnet user-secrets list` to persist inside exported Handoff bundles.
2. **`H13` — `README.md` & Architecture Documentation Drift:**
   - `README.md` lists shipped `v0.1` DevSkim/DiffGuard (`12.7`) as `Planned v0.2`, labels NightWatch as `Planned v0.2` (deferred to `v0.3+` in `PLAN.md`), links to nonexistent `docs/LOCAL_LLM_OPTIMIZATIONS.md`, omits the Native AOT Installer / OOBE Wizard quickstart, and omits shipped `v0.1` Web UI routes (`/handoff`, `/diagnostics/shell`, `/files`, `/memory`).
   - `docs/PLAN.md` and `docs/ARCHITECTURE.md` still reference removed `PiRpc` (`PI.md`), `PLAN.md` links to nonexistent `docs/REFERENCES.md`, and `docs/ARCHITECTURE.md` contains 43 hardcoded `file:///c:/Users/Julien/...` local machine URIs.

---

## 2. Required Behaviors & Constraints

### 2.1 Secret Redaction Across Tool Outputs, Turns, SignalR & Transcripts (`H11`)
- **Affected Files:** [`GitCredentialRedactor.cs`](../../src/NightCodeForge.Core/Security/GitCredentialRedactor.cs), [`IApiKeySecretStore.cs`](../../src/NightCodeForge.Core/Interfaces/IApiKeySecretStore.cs), [`KeySharpApiKeySecretStore.cs`](../../src/NightCodeForge.Infrastructure/Security/KeySharpApiKeySecretStore.cs), [`IGitHubTokenStore.cs`](../../src/NightCodeForge.Core/Interfaces/IGitHubTokenStore.cs), [`EfCoreTaskRepository.cs`](../../src/NightCodeForge.Infrastructure/Data/Repositories/EfCoreTaskRepository.cs), [`SignalRActivityBridgeService.cs`](../../src/NightCodeForge.Infrastructure/Hubs/SignalRActivityBridgeService.cs), [`InMemoryAgentActivityStreamer.cs`](../../src/NightCodeForge.Core/Streaming/InMemoryAgentActivityStreamer.cs), [`IdeationConversationCoordinator.cs`](../../src/NightCodeForge.Agents/Ideation/IdeationConversationCoordinator.cs), [`HarnessActivityRecorder.cs`](../../src/NightCodeForge.Agents/ExternalProcess/HarnessActivityRecorder.cs), [`SessionTranscriptService.cs`](../../src/NightCodeForge.Agents/Transcripts/SessionTranscriptService.cs), [`SandboxBashToolModule.cs`](../../src/NightCodeForge.Agents/Tools/SandboxBashToolModule.cs), [`HandoffSecurityGuards.cs`](../../src/NightCodeForge.Infrastructure/Handoff/HandoffSecurityGuards.cs), [`HandoffBundleEngine.cs`](../../src/NightCodeForge.Infrastructure/Handoff/HandoffBundleEngine.cs)
- **Requirements:**
  1. Introduce a dedicated `ISecretRedactor` service in `NightCodeForge.Core` (building on `GitCredentialRedactor`, plus active cached/resolved known secrets from `IApiKeySecretStore` and `IGitHubTokenStore` via an explicit snapshot/`SecretChanged` contract—since OS keyrings cannot be enumerated arbitrarily) that redacts high-confidence credential patterns (Bearer/Authorization headers, JWTs, OpenAI/OpenRouter/Anthropic/GitHub tokens such as `sk-*`, `sk-or-*`, `ghp_*`, `github_pat_*`, AWS access keys, connection-string passwords, and `.env`-style `*_KEY=` / `*_SECRET=` / `*_TOKEN=` / `*_PASSWORD=` values) with a deterministic `[REDACTED]` placeholder.
  2. **Centralized Chokepoints (Respecting 10-Param Harness Ceilings):** Both `CrucibleAgentHarness` and `AcpAgentHarness` are already at 10/10 constructor parameters per `AGENTS.md`. Apply `ISecretRedactor` at centralized persistence and streaming chokepoints covering **Crucible, Ideation, and ACP/external harnesses** without adding constructor parameters to harnesses:
     - SQLite `ConversationTurns` persistence (`EfCoreTaskRepository.AddConversationTurnAsync`, plus any serialized conversation state/summary containing tool output),
     - Activity streaming (`SignalRActivityBridgeService` / `InMemoryAgentActivityStreamer`, plus `IdeationConversationCoordinator`'s direct Blazor stream which bypasses SignalR, and `HarnessActivityRecorder` for ACP/external harnesses), and
     - Markdown transcripts in `SessionTranscriptService.SaveTranscriptAsync`.
  3. **Streaming Token-Delta & Tool Module Constraints:**
     - Because `MessageDelta` / `ThinkingDelta` events stream 1–4 character tokens, stateless regex per chunk misses secrets split across chunks; redact complete payloads (`ToolStarted`, `ToolCompleted`, `Error`, `TurnCompleted`, `ExecutionLog`, `Notice`) and pair with bounded sliding-window/buffered delta redaction or sanitized post-turn persistence so split tokens are handled cleanly.
     - Do **not** redact inside `WorkspaceFileToolModule.ReadAsync` (runtime workspace file reading must remain intact for normal code editing per §3); in `SandboxBashToolModule`, redact only persisted raw output spill files (`/tmp/bash-*.txt`) and warning log summaries on non-zero exits.
  4. **Handoff Bundle Scanning/Redaction (`HandoffSecurityGuards` / `HandoffBundleEngine`):** Because `HandoffSecurityGuards` is `static` and `AssertZeroSecrets` currently inspects only relative paths while `InspectBundleAsync` verifies manifest SHA-256 digests, scan/redact exported text artifacts (`docs/transcripts/*.md`, `dirty.patch`, `untracked/**`, `memory/*.md`, etc.) **before** manifest SHA-256 digest calculation (or fail export cleanly with actionable diagnostics), explicitly **exclude binary files (`*.db`, `*.bundle`)** from raw text regex scanning, and sanitize or verify exported `db/nightcodeforge.db` `ConversationTurns` prior to packaging.

### 2.2 Synchronize `README.md`, `docs/PLAN.md` & `docs/ARCHITECTURE.md` with `v0.1.0` (`H13`)
- **Affected Files:** [`README.md`](../../README.md), [`docs/PLAN.md`](../PLAN.md), [`docs/ARCHITECTURE.md`](../ARCHITECTURE.md)
- **Requirements:**
  1. Update [`README.md`](../../README.md):
     - Move DevSkim & DiffGuard (`12.7`) from `Planned v0.2` to shipped `v0.1.0` capabilities.
     - Align NightWatch status with `docs/PLAN.md` (`v0.3+` backlog).
     - Add a clear Native AOT Installer / OOBE Wizard quickstart alongside CLI/script setup.
     - Document the shipped `v0.1.0` routes (`/handoff`, `/diagnostics/shell`, `/files`, `/memory`).
     - Remove or fix the broken link to nonexistent `docs/LOCAL_LLM_OPTIMIZATIONS.md`.
  2. Update [`docs/PLAN.md`](../PLAN.md) and [`docs/ARCHITECTURE.md`](../ARCHITECTURE.md):
     - Remove stale `PiRpc` / `Pi` runtime references (noting `PI.md` only as historical/archived if retained).
     - Remove nonexistent `docs/LOCAL_LLM_OPTIMIZATIONS.md` and `docs/REFERENCES.md` entries from the layout table in `docs/PLAN.md`.
     - Replace all 43 hardcoded `file:///c:/Users/Julien/...` URIs in `docs/ARCHITECTURE.md` with portable repository-relative links, updating the 3 URIs whose targets moved/were removed (`IExecutionEnvironmentProvider.cs`, `Infrastructure/Services/TaskCancellationManager.cs`, `DatabaseWorkflowPipelineProvider.cs`) to their actual current repository paths rather than leaving broken links.

---

## 3. Non-Goals / Out of Scope

- Preventing an agent inside a sandbox from reading workspace files containing secrets at runtime (runtime workspace isolation is governed by container mounts and `ExecutionMode`; this step governs persistence, streaming, and Handoff hygiene).

---

## 4. Verification & Acceptance Criteria

1. **Unit & Integration Tests (`NightCodeForge.Core.Tests`, `NightCodeForge.Agents.Tests`, `NightCodeForge.Infrastructure.Tests`):**
   - [x] `H11`: Verify `ISecretRedactor` masks API keys (including active keys from `IApiKeySecretStore` / `IGitHubTokenStore`), Bearer tokens, GitHub PATs, `.env` secrets, and connection-string passwords while leaving normal C# code untouched; verify `EfCoreTaskRepository`, `SignalRActivityBridgeService`, `IdeationConversationCoordinator` Blazor stream, `HarnessActivityRecorder`, `SessionTranscriptService`, and Handoff export (`HandoffBundleEngine` / `HandoffSecurityGuards`, excluding binary `*.db`/`*.bundle` text scans and keeping manifest SHA-256 digests valid) redact/catch leaked secret strings across Crucible, Ideation, and ACP.
   - [x] `H13`: Verify zero `file:///c:/Users/` URIs remain in `docs/ARCHITECTURE.md`, and verify all markdown links in `README.md`, `docs/PLAN.md`, and `docs/ARCHITECTURE.md` resolve to existing files.
2. **Regression Gate:**
   - [x] Run `dotnet test --filter "Category!=Acceptance&Category!=E2E"` and confirm all tests pass.
