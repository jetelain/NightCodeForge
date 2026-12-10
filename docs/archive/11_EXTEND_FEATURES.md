# 🧩 Phase 11: Real-Project Onboarding, Hardening & Bug Fixes

> **Architectural Specification & Implementation Roadmap**  
> *Parent Plan:* [docs/PLAN.md](../PLAN.md) | *Dependencies:* Phase 4 (Harnesses & Sandboxing), Phase 5 (Web UI), Phase 8 (Database-Driven Workflows), Phase 9 (Codebase Remediation & Robustness), Phase 10 (MVP Final Polish)  
> *Status:* Completed | *Target Framework:* .NET 10 (C# 13)

---

## 1. Executive Summary & Strategic Prioritization

The core architecture of **NightCodeForge** delivers an autonomous software engineering pipeline: multi-workspace isolation, local Git mirror synchronization, single-worker GPU Hangfire queuing, multi-stage agentic workflows, deterministic verification quality gates, a modern Blazor web dashboard, database-driven dynamic workflow orchestration, and strict adherence to architectural robustness policies.

To transition active, real-world development projects (**OllamaRouter** and **ComicGenCLI**) into NightCodeForge immediately, **Phase 11** was re-focused on **backlog onboarding, direct task management, project preparedness, system hardening, and critical bug fixes**:

1. **Backlog Management & Direct Task Authoring:**
   - **Step 11.2:** Dedicated Task Creation Page (`/tasks/new`), First-Class Priority Management (P1–P5), and MergeMode Lifecycle.
   - **Step 11.7:** Task State History & Temporal Snapshot Audit Trail (interactive timeline and DiffPlex visual text diffs in Web UI).
   - **Step 11.12:** Packaged Agent Skills for Backlog Management & Migration — versioned, model-agnostic skills (`ncf-backlog`, `ncf-backlog-migrator`, `ncf-project-readiness`) authored as a packaging source of truth and distributed by the `ncf` CLI, plus ready-to-use prompt templates.
   - **Step 11.13:** `ncf` CLI — a NuGet `dotnet tool` performing all deterministic preparation in one command: `.gitignore`/`.editorconfig` management, stack detection, initial format pass, external harness skills installation (`.agents/skills/`), and `.nightcodeforge/config.json` bootstrap, with a read-only `ncf audit` readiness scorecard.
   - **Step 11.15:** Priority-Aware Task Queue Scheduling & Execution Ordering (aligning DAG cascade unblocking, Hangfire insertion order, and DevQueue promotion with 1 Highest -> 5 Lowest).

2. **Pipeline State Hygiene, Portal Scoping & Telemetry:**
   - **Step 11.17:** Portal Task Scoping, Origin Provenance & Pipeline State Hygiene — enforcing `TaskOrigin.UntrustedIntake` for `/triage` proposed backlog cards, restricting `/inspector` and `/review` dropdowns to tasks with $\ge 1$ stage run, and eliminating false "Running" stepper indicators on idle tasks.
   - **Step 11.18:** Live Operations Telemetry: Real-Time LLM Calls, Shell Activity & OllamaRouter Deep Monitoring — re-architecting `/monitoring` from redundant pipeline inspector into a real-time Developer Operations Console showing current and last $N$ LLM calls, deterministic bash/CLI operations, and deep OllamaRouter cluster/VRAM metrics.
   - **Step 11.20:** Live Operations Telemetry Refinement, Command Transparency & Context Sizing — 500ms dynamic ticking timer preventing frozen elapsed duration on large tool generation, clean static badge styling, container command transparency logging real commands instead of persistent wrappers, and accurate full prompt context sizing.

3. **Container Sandboxing, Git Worktree Concurrency & Bug Fixes:**
   - **Step 11.21:** Dynamic Tool Timeouts, Container ICU & User Permissions, and Review Rejection Test Mandate — dynamic bash timeout formula $\max(300\text{s}, \text{build} + \text{test})$, full `libicu-dev` & locales in container base image fixing `NETSDK1188`, preserving host user name and group (`-u $(id -u):$(id -g)`) to eliminate workspace file permission conflicts, and mandatory automated regression test authoring contract on Review rejection.
   - **Step 11.22:** Container Git Worktree Relative Paths & Cross-Environment Portability — bidirectional relative Git worktree pointer normalization (`<worktree>/.git` and `<clone>/.git/worktrees/.../gitdir`) with Windows WSL UNC path resolution and `worktree.useRelativePaths = true`, resolving Exit Code 128 "fatal: not a git repository" errors in container sandboxes.
   - **Step 11.23:** Backlog Task Rejection Lifecycle, Kanban State Hygiene & Shell UI Polish — first-class maintainer rejection action for backlog tasks (domain orchestration, audit attribution, queue eviction, disk markdown sync), white text contrast for priority filter chips, decoupling stage ID from unstarted tasks to prevent false In-Flight display, sidebar collapse visibility fix, and SVG favicon replacement.
   - **Step 11.24:** Fine-Grained Workspace Concurrency & Non-Blocking Git Merge Operations — decoupling long-running agent LLM loops from the workspace reader lock, keeping atomic mutual exclusion on the shared canonical Git clone (< 500ms), and enabling instantaneous Squash & Merge in the Review Room while background tasks execute.
   - **Step 11.25:** Autonomous Git Conflict Management, Baseline Synchronization & Re-Review Lifecycle — zero-conflict synchronization of task feature branches from main at Stage 2 Pre-Implementation Baseline, non-destructive merge preview and conflict detection at Stage 6 / Review Room entry, atomic rollback on Squash & Merge failure, and autonomous conflict resolution by the Implementation Agent with re-review audit trail.
   - **Step 11.26:** Container Reuse Validation & Task Lifecycle Sandbox Cleanup — comprehensive volume mount and image drift detection during container reuse in `EnsureContainerRunning` (eliminating permission denied errors from stale mounts), task terminal state container teardown (`Closed`, `Rejected`), and startup/background orphan container reconciliation sweeps.
   - **Step 11.27:** Stage-Priority Inference Queue Scheduling & Conflict Resolution Lifecycle Hardening — stage-priority queue hierarchy treating each task "as a whole" (`code-review-fix` -> `implementation` -> `task-review`), mandatory compilation/build verification in `ConflictResolutionVerifier` before creating merge commits, mandatory re-traversal of all downstream gates (`deterministic-post-impl`, `code-review-fix`, `deterministic-post-review`, Gate 2), prompt mandate block prepended at top of prompt, and Review Room state hygiene restricting review actions and banners strictly to `Ready` tasks.
   - **Step 11.28:** Pipeline Restart Git Options: Soft Resume vs Hard Reset & Base Branch Rebase — first-class operator choice in Task Execution Inspector between Soft Restart (preserving existing worktree/branch commits) and Clean Hard Reset (discarding WIP commits, rebasing/hard-resetting feature branch onto latest base branch, recycling sandbox container, and starting Stage 1 on a clean baseline).
   - **Step 11.29:** Global Operations Pause & GPU VRAM Eviction (Gamer / Dedicated Workload Mode) — first-class global pause toggle (`TopNavBar.razor`, operations telemetry) that suspends all background queues, checkpoints in-flight tasks gracefully without failure, and instantly evicts resident LLM models from GPU VRAM via `IOllamaRouterGatewayService.ReclaimVramAsync` so the host GPU is 100% free for gaming or dedicated workloads.
   - **Step 11.31:** Prompt Deduplication, Dynamic Compaction Budgeting & Inference Ergonomics — eliminate duplicate task descriptions in initial user bootstrap messages to slim the immutable anchor, dynamically scale compaction budgets with mathematically sound safety margins and turn debounce to prevent infinite back-to-back compaction loops (eliminating 80+ churn cycles and saving millions of tokens per task), dump active context window tokens and compaction parameters in transcripts for full auditability, support multi-match `edit` replacements, and raise transcript logging limits.
   - **Step 11.32:** Synthetic Conversation Priming & Human Clarification Answer Hygiene — scope isolation and single-consumption lifecycle for human clarification answers (`LastHumanAnswer`) preventing rogue `ask` tool turns from polluting downstream stages, defensive orphan tool result prevention in `CrucibleAgentHarness`, and implementation of Synthetic Conversation Priming (pre-seeding `ChatHistory` with verified or failing `bash` tool call/result pairs from prior deterministic quality gates to eliminate redundant exploratory build/test agent turns).
   - **Step 11.33:** Unified LLM Provider Architecture (Standalone Ollama vs OllamaRouter), Auto Context Window Discovery, & Dynamic Fleet Telemetry — zero OllamaRouter imposition for single-GPU developers (standalone Ollama support with target pinning suppression), simplified global configuration (provider selection, default model + thinking effort, optional Coder vs Architect role differentiation), automated context window discovery from Ollama Modelfiles / GGUF metadata or OllamaRouter capability engines, and clean REST fleet topology telemetry.
   - **Step 11.34:** Live Git Diff Worktree Ingestion, Untracked File Tracking & Inspector Accuracy — ensure `GenerateLiveDiffAsync` reliably locates active task worktrees across cross-platform environments, index newly created files via intent-to-add (`git add -N`) to surface untracked files in the inspector, and provide clear diff provenance signaling (`LiveWorktree`, `BranchHeadFallback`, `SquashCommit`) in the Task Execution Inspector and Task Detail pages.
   - **Step 11.35:** OpenAI-Compatible LLM Provider Integration & Explicit Model Allowlist (to be done after 11.33) — first-class integration with standard OpenAI Chat Completions API endpoints (vLLM, LM Studio, OpenRouter, DeepSeek, OpenAI), mandatory model allowlist configuration with explicit per-model context window sizes and max output token budgets, fail-fast unlisted model validation (`ModelNotAllowedException`), deterministic Crucible compaction sizing, Bearer token authentication, and strict suppression of OllamaRouter target/session headers.
   - **Step 11.36:** Unified In-Place Conversation Resumption on Global Pause/Resume & Crash Recovery — resume `StageExecutionStatus.Interrupted` conversations in-place alongside `WaitingForHuman`, preserve paused conversation state across host restarts in `StartupRecoveryService`, transition crashed `Running` conversations to `Interrupted` (instead of closing as `Failed` and spawning fragmented new conversations), sanitize trailing unanswered tool turns in SQLite on mid-tool interruption, and prevent turn loss on chained pause/crash cycles.
   - **Step 11.38A:** Pre-Refactoring Characterization Tests & Constructor Parameter Ceiling Guard — characterization tests for `AcpAgentHarness` & `PiRpcAgentHarness` outer `RunStageAsync` process lifecycle, JSON configuration parsing, cancellation/error handling, and ACP host RPC operations; shared `CrucibleAgentHarness` & `IdeationService` skills catalog injection, dynamic context window discovery, and read-only tool scoping tests; and a reflection-based `ConstructorParameterCeilingTests` guard enforcing `<= 10` constructor parameters across all solution assemblies with a shrinking legacy allowlist.
   - **Step 11.40:** Bash Timeout Escalation Ladder, In-Container Process Reaper, Stale Container Recycling & WSL2 Self-Healing — 3-stage self-healing escalation on `bash` timeout: (1) in-container process sweep (`SIGTERM` $\to$ 5s wait $\to$ `SIGKILL`) preserving `PID 1`/`tail` and whitelisted daemons (`csnav`) + stale `index.lock` cleanup, (2) 5s container liveness probe with container kill/recreate and 5s probe retry, (3) Windows-specific `wsl --shutdown` escalation with Docker daemon readiness check and 30s probe retry, plus `--init` zombie reaping, `--pids-limit 4096` guard, and idle container eviction for `Ready`/`WaitingForHuman`/`Failed` tasks.

4. **Deterministic Playwright Browser E2E Testing Suite (Zero LLM Calls):**
   - **Step 11.39A:** Reusable LLM-Free Playwright E2E Host Fixture & Core Backlog Baseline Tests — reusable `PlaywrightWebHostFixture` (`[Collection("PlaywrightUiE2E")]`, `[Trait("Category", "E2E")]`) booting `NightCodeForge.Web` on an isolated loopback port + temp SQLite DB with `SeedDatabaseAsync` / `QueryDatabaseAsync` and zero LLM calls, plus baseline Chromium E2E tests for Workspace Wizard & Switching, Home Dashboard & Pause/Resume toggle, Manual Task Creation (`/tasks/new`), Backlog Kanban/DAG, and `TaskDetail` page.
   - **Step 11.39B:** Baseline Playwright E2E Tests for HITL Question Inbox, Review Room, Inspector & Settings — LLM-free Playwright browser E2E suite covering Human Question Inbox batch answering (`/inbox`), Review Room Git branch diff rendering & task rejection (`/review/{taskId}`), Task Execution Inspector & Transcripts browser (`/inspector`, `/transcripts`), and Settings persistence (`/settings`).

5. **Resiliency, Code Factorization & Pmad.AI Migration:**
   - **Step 11.37A:** Dedicated LLM 5-minute outage retry policy with UI notifications, connection refused classification, and hardened SocketsHttpHandler.
   - **Step 11.38B:** Shared `ExternalProcessAgentHarnessBase` eliminating duplication across AcpAgentHarness and PiRpcAgentHarness, and ACP host RPC extraction.
   - **Step 11.38C:** Shared agent session & toolset factorization (`CanonicalToolScope`, `ICanonicalToolsetFactory`, `IAgentWorkspaceContextService`, `IHarnessAgentFactory`, `ICrucibleConversationCoordinator`).
   - **Step 11.38D:** `TaskOrchestrator` & `StartupRecoveryService` decomposition, eliminating legacy allowlist to strictly enforce `<= 10` constructor parameters.
   - **Step 11.41:** Task Review specification enforcement with in-session conversational continuation rather than fatal aborts.
   - **Step 11.42:** Crucible harness false-completion prevention via interrupted generation detection, stream continuation loops, and stage empty-diff gate.
   - **Step 11.43A:** `Pmad.AI` 0.0.2 upgrade and hardened `ReadOnlyCommandValidator` migration.
   - **Step 11.43B:** `Pmad.AI` 0.0.3 `LenientToolDispatcher` & `LenientToolDispatchChatClient` delegating middleware migration.
   - **Step 11.44:** `web_search` result capping with `/tmp` offloading and single-timeout retry policy.
   - **Step 11.45:** Measured-token compaction trigger with `Pmad.AI` next-turn token estimation and deterministic template error guard.
   - **Step 11.46:** Live Question Inbox & Review Room Badge Synchronization (real-time badge synchronization, layout hydration, and skipped question cleanup on rejection/cancellation).
   - **Step 11.47:** Compaction checkpoint persistence (`StageTurnRole.Optimization`), `< 64k` post-compaction/summarizer/cold-resume ceiling, 10m/30m timeout retry policy for Cloud overflow, header-correlated HTTP retry telemetry, tail-aware prompt previews, and stage token accounting.
   - **Step 11.48:** Large-Context Timeout KV-Cache Compaction Recovery (Pre-Abandonment Compaction) — intercepting 30-minute LLM timeouts on $\ge 100\text{k}$ token contexts caused by KV-cache eviction, emergency compaction down to $\le 96\text{k}$ tokens with deterministic summarizer fallback, session affinity release, and seamless resumption.
   - **Step 11.49:** Two-Phase Streaming Idle Watchdog, Output Token Cap (`num_predict` / `max_tokens` = `16,384`), mid-stream retry turn sanitization, and differentiated timeout diagnostics.
   - **Step 11.49C:** Streaming Tool-Call Delta Telemetry (`OpenAI`) & 10-Minute `StreamIdleTimeoutMinutes` for Ollama Native Buffering — live token increments for incremental tool arguments and default watchdog relaxation protecting against Ollama server-side JSON buffering.
   - **Step 11.50:** TaskDiskSyncCoordinator & Markdown Sync Performance Hardening — $O(N^2) \to O(N)$ upfront directory indexing, in-memory duplicate/stale file resolution, hash-based write skipping, bounded concurrency for WSL UNC directory reading, and concurrent startup workspace synchronization.
   - **Step 11.51:** Remove Implicit Sequential Dependencies in `propose_tasks` — eliminating automatic `i - 1` / `previousTaskId` intra-batch dependency chaining across `BacklogManagementToolModule`, `BacklogMutationToolService`, and `IdeationService.ParseProposals` while preserving explicit `depends_on_ids` / `dependsOnTitles`.
   - **Step 11.52:** Synchronize Ideation Proposal View When Agent Updates Proposed Tasks — clearing stale `DependsOnTitles`, reconciling `SelectedDependencyIds` and `SelectedAttachmentIds` authoritatively from persisted `ForgeTask` in `IdeationProposalViewModel.FromProposal` & `SyncFromTask`, and preventing end-of-turn resurrection of cancelled proposals.
   - **Step 11.53:** Schedule `Open` Task When Blocking Dependencies Are Removed — adding `ITaskJobQueue.IsJobActive` and `ITaskOrchestrator.TryScheduleOpenTaskIfReadyAsync` invoked from `TaskMutationService.UpdateDependenciesAsync` and `BacklogMutationToolService.EditTaskAsync` while staying within the $\le 10$ constructor parameter ceiling.
   - **Step 11.54:** Store OpenAI-Compatible & Ollama Cloud Search API Keys in OS Keyring via `Pmad.KeySharp` — removing plaintext `ApiKey` persistence from `OpenAiCompatibleOptions` (`config/config.json`) and `WebSearchSettings` (SQLite `SystemSettings`), storing endpoint-normalized OpenAI-compatible keys and the Ollama Cloud Search key in the native OS keyring with thread-safe caching, client-cache invalidation, environment-variable fallback, and write-only Settings UI controls.
   - **Step 11.55:** Benchmark Verification Environment Parity, `.NET` SDK Resilience & Vitest Matching — configuring `core.longpaths true` on Windows checkouts, ensuring Python/Node/Rust verification dependency & `PATH` parity, adding `DotNetGlobalJsonResilienceScope` without polluting `git diff`, discovering subdirectory `.sln`/test `.csproj` targets, and normalizing Vitest ` > ` identifiers in `TestResultParsers`.
   - **Step 11.56:** Benchmark Timeout Telemetry Preservation, Summary Aggregation & Language-Scoped Skills — preserving accumulated token metrics on benchmark timeouts, excluding zero-token error runs from `AverageTokensPerSecond`, scoping C# skills to C# repositories, and reconciling `DispatcherRepairs` telemetry.
   - **Step 11.57:** Crucible `ask` Tool Lenient Parsing, Error Diagnostics & Transcript Turn Timestamps — upgrading `Pmad.AI` to `0.0.6` for `parameters`/`arguments` envelope unwrapping, accepting `{label, description}` options, surfacing actionable tool binding diagnostics, and preserving real per-turn timestamps.
   - **Step 11.58:** Benchmark Multi-Stack Verification Parity, Solution Discovery & Verification Log Persistence — deprioritizing `docs` in `.NET` solution discovery, replacing `ExitCode`-only Mocha verification with structured reporting, enforcing Python runtime/dependency parity, and persisting `VerificationLog` diagnostics.
   - **Step 11.59:** Benchmark ProjectConfig Propagation, Clean `global.json` Scoping & Code Review Verdict Alignment — propagating language-accurate `WorkspaceProjectConfig` commands, hiding `DotNetGlobalJsonResilienceScope` edits from `git status`/`git diff`, and aligning `CodeReview` Tier 1/Tier 2 verdict rules.
   - **Step 11.60:** Base Image Timezone Data (`tzdata`/`tzdata-legacy`), Host-Mounted Rust Cache & Python CodeReview Image Parity — bumping to `ncf-agent-base:v6` with `tzdata`/`tzdata-legacy` and `/cache/cargo`, wiring persistent writable `CARGO_HOME=/cache/cargo` alongside host Rust SDKs, and hardening legacy Python `CodeReview` custom images.
   - **Step 11.61:** Benchmark Solution Discovery, Dataset Sync, Node Provisioning & Review Grading Accuracy — ranking `.NET` solutions by test-project count, adding `--manifest` overlay & dataset sync, adding `--ignore-scripts` Node postinstall fallback, propagating `request_changes` `reason`, and calibrating `TaskReview` difficulty grading.
   - **Step 11.62:** Custom Image Library ABI Isolation, Distro Rustup Discovery, Mocha Reporter Isolation, Review Corpus Preservation & Agent Command Hygiene — excluding host multiarch shared-lib mounts on custom images, discovering distro `rustup` toolchains, isolating Mocha/Jest reporters, preserving pre-`ask` assistant analysis, and stripping verifier-only flags from agent commands.
   - **Step 11.63:** Modern-Era Dataset Curation, Python Dependency Pinning, Verification Workspace Hygiene, MaxTurns Diagnostics & TaskReview Anchor Grounding — adding `pip_constraints` + `REQUESTS_CA_BUNDLE`, cleaning gitignored build artifacts in `ResetToBaseAsync`, separator-normalized `TaskReview` stem corroboration, `MaxTurns` diagnostics, and modern dataset curation.
   - **Step 11.64:** Container Shell Command Framing, Sandbox Runtime Parity, MSBuild Crash Resilience & Agent Hygiene — isolating `ExecuteFramedCommandAsync` from unbalanced backticks/quotes, exporting `DOTNET_ROLL_FORWARD=LatestMajor` and writable npm/pnpm cache fallbacks, `MSB4166` retry/classification, agent `--no-incremental` cleanup, `StageDirectiveRenderer` dual branches, and production-first `RoslynSymbolIndexProvider` ranking.
   - **Step 11.65:** Benchmark Dataset Parity, Bug-Triggering MinorFix Validation, Scoring Fairness & Telemetry Accuracy — rebasing `ncf-tr-py-001` onto Python 3.11, adding bug-triggering `test_patch` coverage to `MinorFix` reviews, fixing `Implementation` & `TaskReview` scoring fairness, calibrating `expected_difficulty`, tracking pure-LLM `InferenceDurationMs`, and clarifying provenance tool versions.
   - **Step 11.66:** Tool Binding Diagnostics, Question Parser, Symmetric Container Drift & Lifecycle Hardening — fixing `DiagnosticBindingAIFunction` union recursion/attributes/numeric sniffing, hardening `QuestionItemParser` & `LenientAskAIFunction`, making `ContainerMountAndDriftBuilder` drift detection symmetric, hardening WSL cache permission scoping, flushing turns on `CompleteWithRequestChangesAsync`, draining `InMemoryCrucibleConversationCoordinator.BeginAsync`, and balancing `RoslynSymbolIndexProvider` ranking.
   - **Step 11.67:** Benchmark Anti-Cheat CDN/Audit Telemetry, Python Child Image & TaskReview Parity — extending `BlockedAntiCheatHosts` with package-browsing CDNs/source mirrors without blocking primary registries, adding post-run bash anti-cheat audit telemetry, synchronizing `TaskReview` `<task>` `id`/`title` with on-disk frontmatter, aligning `TaskReview` network parity with strict out-of-scope modification zero-scoring, introducing `ncf-bench-python-3.11:v1`, and making `/tmp/ncf-bench-venv` unconditional for Python verification.
   - **Step 11.69:** Benchmark Anti-Cheat Auditor Precision, Reporting & Provenance Completeness, TaskReview Guidance Parity & Dataset Hygiene — target-aware anti-cheat auditing (eliminating local `ilspycmd` and third-party dependency crate false positives while flagging direct registry fetches), `TaskReview` `sandboxGuidance` parity and reverted bash mutation telemetry, non-null `OptimizationFlags` provenance, candidate inference config snapshots, `ByCategory` breakdowns, phase durations, `ncf-cr-rust-001` reframing, and `pytest-dev__pytest-10081` smoke replacement.
   - **Step 11.70:** Detect Empty Assistant Turns & `FinishReason.Length` + Drop `MaxOutputTokens` Generation — tracking `FinishReason` across streaming and non-streaming Crucible passes, detecting empty assistant passes distinctly from prior history to trigger continuation-nudge/circuit-breaker recovery, preventing `UsageContent`-only empty turn persistence, and removing `MaxOutputTokens` / `max_tokens` / `num_predict` generation codebase-wide while preserving compaction `ReserveTokens` headroom.
   - **Step 11.71:** Benchmark Dataset Hygiene, Anti-Cheat Precision & Verification Logging/Error Reporting — eliminating anti-cheat false positives on local inline script URL literals and third-party NuGet/Cargo cache reads, collapsing verbatim 2x duplicated `problem_statement`s and adding validator hygiene diagnostics, replacing underspecified/image-coupled `v1-full` C# entries, backfilling `pass_to_pass` tests, reframing `ncf-cr-js-002`, emitting Vitest console+JUnit reporters, prioritizing compiler/runtime errors in `BenchmarkVerifier` zero-result summaries, and isolating `restsharp__restsharp-1962`.
   - **Step 11.72:** Benchmark Verifier Scoring, Dataset Specifications & TaskReview PWD Parity — eliminating `TaskReview` initial-spec anchor leakage (`NeedsClarification` question-only & `Ready` diff-scoped), ignoring line-1 UTF-8 BOM (`\uFEFF`) in `IsWhitespaceOnlyPatch`, zeroing anchor credit on wrong `Approve` verdicts, excluding symbol/file-stem duplicate keywords, surfacing JUnit failure details in `VerificationLog`, fixing `ncf-cr-csharp-010`, `ncf-tr-csharp-006`, `ncf-tr-rust-001`, `pallets__flask-5014`, and `tokio-rs__axum-691`, and mounting benchmark containers across all categories at `/workspace/task-<nnn>` via existing runtime interfaces.
   - **Step 11.73:** Implementation Benchmark Dataset Curation & Problem Statement Hygiene — replacing unsolvable/contradictory `v1-full` `Implementation` instances (`serilog__serilog-1955`, `spectreconsole__spectre-console-1503`, `axios__axios-6539`, `devlooped__moq-1076`), curating retained entries (`serilog__serilog-1903`, `spectreconsole__spectre-console-1308`, `polly-1316`, `pytest-dev__pytest-10356`, `vuejs__core-11899`, `spectreconsole__spectre-console-1338`/`1513`), extending `ExternalBenchmarkDatasetImporterBase` / `BenchmarkDatasetValidator` / `BenchmarkVerificationResult` for code-block-safe HTML `<img>` & boilerplate `<!-- -->` stripping and prefix-duplicate collapsing, and failing `BaseCommit + test_patch` validation when `ParsedOutcomeCount > 0` with failing `pass_to_pass` tests.
   - **Step 11.75:** Recalibrate Task Difficulty Rubric for PR-Sized Tasks & Break Escalation Feedback Loop — recalibrating `StandardWorkflowDefinitions`'s `TaskReview` difficulty rubric so multi-file PRs, routine DTO/config/UI plumbing, and test-suite migrations default to `standard` (with symmetric reassessment/downgrades), adding aligned tier guidance to `IdeationSystemPromptBuilder` and `BacklogManagementToolModule`, and forbidding `AgentMemoryGuidelines.Pipeline` from logging per-task difficulty escalations as precedents.
   - **Step 11.76:** Benchmark TaskReview Dataset & Verifier Alignment with PR-Calibrated Difficulty Rubric — keeping `BenchmarkStagePolicyResolver` 1:1 aligned with `StandardWorkflowDefinitions` (no prompt fork), auditing `v1-task-review.jsonl` against Step 11.75's rubric, adding multi-file `standard` anti-false-escalation (`ncf-tr-ts-003`) and genuine `difficult`-tier (`ncf-tr-csharp-009`) `Ready` coverage across `v1-task-review.jsonl`, `v1-full`, and `v1-smoke` manifests, and adding symmetric downgrade/preservation tests in `BenchmarkVerifierAndJudgeTests` and `CuratedDatasetsValidationTests`.
    - **Step 11.74A:** Crucible Harness Loop Guards & Prefill/Cached-Token Telemetry — adding a session-wide total interruption-nudge cap, turn-budget exhaustion distinction, and stage-scoped turn 1–2 narration guard in `CrucibleAgentHarness` (exempting `CodeReviewAndFix`), extending `AgentRunMetrics` with optional `PrefillDurationMs`, and propagating `CachedInputTokens` and prefill duration through `ThinkingAndActivityTracingChatClient` and `InMemoryCrucibleConversationCoordinator`.
    - **Step 11.74:** Benchmark Verifier `NeedsClarification` Matching, `pytest-10356` Addendum, Anti-Cheat Precision & Runner Resilience — allowing `TaskReview` `NeedsClarification` verification to pass on strong independent keyword coverage without internal file paths inside `ask()` questions, clarifying `list[Mark]` return type on `pytest-dev__pytest-10356`, hardening `BenchmarkAntiCheatAuditor` precision & clean Pass@1 / `--disqualify-on-anticheat`, classifying zero-token exits as retryable `Error`, persisting prefill/cached/review audit fields in `results.json`/`summary.md`, and hardening `ncf-cr-py-001` & `ncf-tr-csharp-004`.
    - **Step 11.77:** Scoped Synthetic Priming Lifecycle & Conflict-Resolution Hygiene — suppressing `PendingSyntheticPriming` emission on passing terminal deterministic stages (`PostReviewVerification`), clearing stale priming on conflict dispatch, conflict-marker materialization, and human `RequestChanges`, and enforcing target-stage binding (`TargetStageId`) plus active-conflict consumption guards across `SyntheticPrimingExecution`, `TaskOrchestrator`, and `DefaultBootstrapPromptBuilder`.

> [!NOTE]
> **Active Roadmaps:** Remaining bug-fix and resiliency steps are tracked in **[docs/fixes/README.md](../fixes/README.md)**, and remaining new feature steps are tracked in **[docs/features/README.md](../features/README.md)**.  
> Step numbering in `phase-11/` preserves its historical numbers to match Git commit history.

---

## 2. Completed Implementation Steps (Archive)

| Step | Specification | Focus & Key Deliverables | Status |
| :--- | :--- | :--- | :--- |
| **11.2** | [📄 Step 11.2: Dedicated Task Creation Page, Priority Management & MergeMode](phase-11/STEP_11_2_TASK_CREATION_PAGE_AND_MERGE_MODE.md) | Dedicated task authoring page (`/tasks/new`) and modal, first-class editable Priority management (P1 Critical to P5 Trivial badges, drawer & inline card editing, sorting/filtering in Backlog), DAG prerequisite selection at creation, and interactive `MergeMode` editing (`Automatic`, `ManualReviewRequired`). | Completed |
| **11.7** | [🕰️ Step 11.7: Task State History & Temporal Snapshot Audit Trail](phase-11/STEP_11_7_TASK_STATE_HISTORY_AND_AUDIT_TRAIL.md) | Temporal audit history for `ForgeTask` entities: backend `TaskHistories` table with immutable snapshots, attribution (`ChangedBy`, `ChangeReason`), and interactive `TaskHistoryTimeline.razor` UI with DiffPlex text diff comparison. | Completed |
| **11.12** | [📦 Step 11.12: Packaged Agent Skills for Backlog Migration, Ideation & Flexible Dependencies](phase-11/STEP_11_12_BACKLOG_MIGRATION_AND_IDEATION_SKILLS.md) | Versioned agent skills (`ncf-backlog`, `ncf-backlog-migrator`, `ncf-project-readiness`), prompt templates, canonical `docs/TASK_MARKDOWN_SPECIFICATION.md`, and flexible `depends_on` in `TaskFrontmatter`/`TaskMarkdownSyncService` with topological sorting and in-place normalization. | Completed |
| **11.13** | [🚀 Step 11.13: `ncf` CLI — Deterministic Project Preparation & Onboarding](phase-11/STEP_11_13_PROJECT_PREPAREDNESS_AND_ONBOARDING.md) | NuGet `dotnet tool` (`ncf init` / `ncf audit`): one-command deterministic preparation of existing repositories — `.gitignore`/`.editorconfig` merge, stack detection via shared `CodeStackPresets`, initial format pass, skills installation into `.agents/skills/`, `.nightcodeforge/config.json` bootstrap, and green/yellow/red readiness audit. | Completed |
| **11.15** | [⏱️ Step 11.15: Priority-Aware Task Queue Scheduling & Execution Ordering](phase-11/STEP_11_15_PRIORITY_AWARE_TASK_QUEUE_SCHEDULING.md) | Priority queue enforcement for single GPU inference worker: DAG unblocking cascade ordered by `Priority ASC (1 -> 5)`, P1 hotfix routing to `llm-urgent`, and DevQueue priority sorting and manual head promotion. | Completed |
| **11.17** | [🎯 Step 11.17: Portal Task Scoping, Origin Provenance & Pipeline State Hygiene](phase-11/STEP_11_17_PORTAL_TASK_SCOPING_AND_EXECUTION_STATE_HYGIENE.md) | Enforce `TaskOrigin.UntrustedIntake` filtering in `/triage`, restrict `/inspector` task dropdown and `/review` pending reviews to tasks with $\ge 1$ stage run, and eliminate false "Running" state for idle tasks in `PipelineStepper`. | Completed |
| **11.18** | [⚡ Step 11.18: Live Operations Telemetry: Real-Time LLM Calls, Shell Activity & OllamaRouter Deep Monitoring](phase-11/STEP_11_18_LIVE_OPERATIONS_TELEMETRY_LLM_SHELL_OLLAMAROUTER.md) | Re-architect `/monitoring` into a live Developer Operations Console: in-flight and last $N$ LLM calls (speed, tokens, target backend), live shell/CLI commands with stdout/stderr, and deep OllamaRouter cluster/VRAM metrics. | Completed |
| **11.20** | [⚡ Step 11.20: Live Operations Telemetry Refinement, Command Transparency & Context Sizing](phase-11/STEP_11_20_LIVE_TELEMETRY_REFINEMENT_AND_COMMAND_TRANSPARENCY.md) | Dynamic 500ms ticker preventing frozen elapsed time during large tool generation, clean static badges, real command logging in container executor, and full prompt context sizing across telemetry. | Completed |
| **11.21** | [🛡️ Step 11.21: Dynamic Tool Timeouts, Container ICU & User Permissions, and Review Rejection Test Mandate](phase-11/STEP_11_21_CONTAINER_ICU_DYNAMIC_TIMEOUTS_AND_REVIEW_TEST_MANDATE.md) | Dynamic bash tool timeout $\max(300\text{s}, \text{build} + \text{test})$, install `libicu-dev` & locales in base container image (resolving `NETSDK1188`), preserve host user/group permissions (`-u $(id -u):$(id -g)`), and mandate automated test creation for each bug upon review rejection. | Completed |
| **11.22** | [🌳 Step 11.22: Container Git Worktree Relative Paths & Cross-Environment Portability](phase-11/STEP_11_22_CONTAINER_GIT_WORKTREE_RELATIVE_PATHS_AND_PORTABILITY.md) | Enforce bidirectional relative Git worktree pointers (`<worktree>/.git` and `<clone>/.git/worktrees/.../gitdir`), resolve Windows WSL UNC paths via `ResolveHostAccessiblePath`, set `worktree.useRelativePaths = true`, and add startup legacy worktree repair. | Completed |
| **11.23** | [🎯 Step 11.23: Backlog Task Rejection Lifecycle, Kanban State Hygiene & Shell UI Polish](phase-11/STEP_11_23_BACKLOG_REJECTION_KANBAN_HYGIENE_AND_SHELL_ERGONOMICS.md) | First-class maintainer rejection action for backlog tasks (domain orchestration, audit attribution, queue eviction, disk markdown sync), white text contrast for priority filter chips, decoupling stage ID from unstarted tasks to prevent false In-Flight display, sidebar collapse visibility fix, and SVG favicon replacement. | Completed |
| **11.24** | [🔒 Step 11.24: Fine-Grained Workspace Concurrency & Non-Blocking Git Merge Operations](phase-11/STEP_11_24_FINE_GRAINED_WORKSPACE_LOCKING_AND_NON_BLOCKING_MERGE.md) | Decouple long-running agent LLM loops from the workspace reader lock, keep atomic mutual exclusion on the shared canonical Git clone (< 500ms), and enable instantaneous Review Room Squash & Merge without waiting for background dev-queue tasks. | Completed |
| **11.25** | [🔀 Step 11.25: Autonomous Git Conflict Management, Baseline Synchronization & Re-Review Lifecycle](phase-11/STEP_11_25_GIT_CONFLICT_MANAGEMENT_AND_RE_REVIEW_LIFECYCLE.md) | Synchronize task branch from main prior to Stage 2 Pre-Implementation Baseline (conflict-free), non-destructive mergeability preview (`git merge-tree`) before entering Ready, atomic canonical rollback on squash conflict with `MergeConflictException`, and autonomous conflict resolution by Implementation Agent with re-review alert banner in Review Room. | Completed |
| **11.26** | [🐳 Step 11.26: Container Reuse Validation & Task Lifecycle Sandbox Cleanup](phase-11/STEP_11_26_CONTAINER_REUSE_VALIDATION_AND_TASK_LIFECYCLE_CLEANUP.md) | Complete volume mount and image drift detection during container reuse in `EnsureContainerRunning` (eliminating root permission errors from stale mounts), task terminal state container teardown (`Closed`, `Rejected`), and startup/background orphan container reconciliation sweeps. | Completed |
| **11.27** | [🎯 Step 11.27: Stage-Priority Inference Queue Scheduling & Conflict Resolution Lifecycle Hardening](phase-11/STEP_11_27_STAGE_PRIORITY_SCHEDULING_AND_CONFLICT_RESOLUTION_HARDENING.md) | Stage-priority queue scheduling hierarchy (`code-review-fix` -> `implementation` -> `task-review`) treating tasks "as a whole", mandatory compilation/build verification in `ConflictResolutionVerifier` before creating merge commits, mandatory re-traversal of all downstream gates (`deterministic-post-impl`, `code-review-fix`, `deterministic-post-review`, Gate 2), prompt mandate block prepended at top of prompt, and Review Room state hygiene restricting review actions and banners strictly to `Ready` tasks. | Completed |
| **11.28** | [🔄 Step 11.28: Pipeline Restart Git Options: Soft Resume vs Hard Reset & Base Branch Rebase](phase-11/STEP_11_28_PIPELINE_RESTART_GIT_RESET_AND_REBASE_OPTIONS.md) | First-class operator choice when restarting pipelines: Soft Restart (preserve commits/worktree) vs Clean Hard Reset (discard changes, hard reset/rebase to latest base branch, teardown task container, and restart Stage 1 fresh). | Completed |
| **11.29** | [⏸️ Step 11.29: Global Operations Pause & GPU VRAM Eviction (Gamer / Dedicated Workload Mode)](phase-11/STEP_11_29_GLOBAL_OPERATIONS_PAUSE_AND_GPU_VRAM_RECLAMATION.md) | One-click global operations pause: gracefully suspend in-flight tasks, defer Hangfire inference queues, and immediately evict resident models from GPU VRAM (`keep_alive: 0`) to free the GPU for gaming or 3D applications. | Completed |
| **11.30** | [⚡ Step 11.30: Pipeline Stage Chaining & Atomic Cohort Job Execution](phase-11/STEP_11_30_PIPELINE_STAGE_CHAINING_AND_COHORT_JOB_CONTINUATION.md) | In-process stage chaining grouping Stages 2, 3, 4 into an atomic Implementation Cohort job and Stages 5, 6, Auto-Merge into an atomic Review & Delivery Cohort job, eliminating inter-stage GPU hijacking and branch drift during deterministic gates. | Completed |
| **11.31** | [⚡ Step 11.31: Prompt Deduplication, Dynamic Compaction Budgeting & Inference Ergonomics](phase-11/STEP_11_31_PROMPT_DEDUPLICATION_DYNAMIC_COMPACTION_AND_TOOL_ERGONOMICS.md) | Single-source task descriptions in System Prompt Layer 3, mathematically balanced dynamic compaction budgets and turn debounce (stopping 80+ compaction passes per task), transcript compaction diagnostics dumping, multi-match `edit` tool replacements, and transcript sizing resilience. | Completed |
| **11.32** | [⚡ Step 11.32: Synthetic Conversation Priming & Human Clarification Answer Hygiene](phase-11/STEP_11_32_SYNTHETIC_CONVERSATION_PRIMING_AND_HUMAN_ANSWER_HYGIENE.md) | Scope isolation and single-consumption lifecycle for human clarification answers (`LastHumanAnswer`), defensive orphan tool result prevention in `CrucibleAgentHarness`, and implementation of Synthetic Conversation Priming (pre-seeding `ChatHistory` with verified or failing `bash` tool call/result pairs from prior deterministic quality gates to eliminate redundant exploratory build/test agent turns). | Completed |
| **11.33** | [⚡ Step 11.33: Unified LLM Provider, Dynamic Context & Fleet Integration](phase-11/STEP_11_33_UNIFIED_LLM_PROVIDER_DYNAMIC_CONTEXT_AND_FLEET_INTEGRATION.md) | Unified provider switch (Standalone Ollama vs OllamaRouter), simplified default model configuration with optional Coder/Architect role specialization, automated context window discovery based on largest fleet capability, and dynamic fleet telemetry. Consumes OllamaRouter Tasks #16, #17, #18. | Completed |
| **11.34** | [🔀 Step 11.34: Live Git Diff Worktree Ingestion, Untracked File Tracking & Inspector Accuracy](phase-11/STEP_11_34_LIVE_GIT_DIFF_WORKTREE_RESOLUTION_AND_UNTRACKED_CHANGES.md) | Robust worktree path resolution for live diffs, intent-to-add (`git add -N`) ingestion for newly authored untracked files, and explicit diff provenance indicators (`LiveWorktree`, `BranchHeadFallback`, `SquashCommit`) across Task Execution Inspector and Task Detail. | Completed |
| **11.35** | [🌐 Step 11.35: OpenAI-Compatible LLM Provider Integration & Explicit Model Allowlist](phase-11/STEP_11_35_OPENAI_COMPATIBLE_LLM_PROVIDER.md) | Standard OpenAI Chat Completions API provider (`/v1/chat/completions`) for local (vLLM, LM Studio) and cloud (OpenRouter, DeepSeek, OpenAI) endpoints, mandatory allowed model list with per-model context sizes, fail-fast unlisted model enforcement, deterministic compaction sizing, and clean Bearer authentication. *(to be done after Step 11.33)* | Completed |
| **11.36** | [🔁 Step 11.36: Unified In-Place Conversation Resumption on Global Pause/Resume & Crash Recovery](phase-11/STEP_11_36_CONVERSATION_CONTINUITY_ON_PAUSE_AND_CRASH_RECOVERY.md) | Unified in-place resumption of `Interrupted` and `WaitingForHuman` conversations in `CrucibleAgentHarness`, preservation of paused conversations across host restarts in `StartupRecoveryService`, in-place crash recovery without conversation fragmentation or chained-interruption turn loss, SQLite trailing tool-turn sanitization, and UI pause badge support. | Completed |
| **11.37A** | [🛡️ Step 11.37A: HTTP Transport Hardening, `ConnectionRefused` Classification & 5-Minute Outage Retry Policy](phase-11/STEP_11_37A_HTTP_TRANSPORT_HARDENING_AND_OUTAGE_RETRY_POLICY.md) | Dedicated LLM 5-minute outage survival budget (`LlmRetryPolicyOptions`: `MaxRetryDuration = 5m`, `MaxDelay = 30s`, `MaxRetries = 20`) with live UI activity notice hooks and `Retry-After` compliance in `TransientHttpErrorRetryHandler`, fast UI liveness probes separation (`ILlmGatewayService`, `ILlmModelCatalogService`), `TransientErrorDetector` classification of `SocketError.ConnectionRefused` and DNS/network transition errors, disabling `System.ClientModel` duplicate retries, and `SocketsHttpHandler` hardening (`ConnectTimeout = 10s`, OS TCP Keep-Alive via `ConnectCallback`, 15-minute `HttpClient.Timeout`). | Completed |
| **11.37B** | [🛡️ Step 11.37B: Turn-Level ResilientChatClient, 15-Minute Stream Stall Watchdog & Multi-Turn Tool Recovery](phase-11/STEP_11_37B_TURN_LEVEL_RESILIENT_CHAT_CLIENT_AND_TOOL_RECOVERY.md) | Dropped / Superseded by Step 11.37A (consolidating outage resilience directly into the HTTP transport layer). | Dropped |
| **11.38A** | [🧪 Step 11.38A: Pre-Refactoring Characterization Tests & Constructor Parameter Ceiling Guard](phase-11/STEP_11_38A_PRE_REFACTORING_CHARACTERIZATION_TESTS_AND_CONSTRUCTOR_GUARD.md) | Characterization test suite covering `AcpAgentHarness` & `PiRpcAgentHarness` outer `RunStageAsync` process lifecycle, JSON configuration parsing, cancellation/error handling, and ACP host RPC edge cases; shared `CrucibleAgentHarness` & `IdeationService` skills/context-window/read-only behavior tests; and a reflection-based `ConstructorParameterCeilingTests` guard enforcing `<= 10` constructor parameters across all assemblies. | Completed |
| **11.38B** | [🧱 Step 11.38B: Shared Base Class for `AcpAgentHarness` & `PiRpcAgentHarness` (`ExternalProcessAgentHarnessBase`)](phase-11/STEP_11_38B_EXTERNAL_PROCESS_AGENT_HARNESS_BASE_AND_ACP_SLIMMING.md) | Extract `ExternalProcessAgentHarnessBase` to eliminate ~180 lines of duplicated process spawning, `HarnessConfigurationJson` parsing, Windows/WSL path resolution, prompt enrichment, activity broadcasting, and transcript persistence between `AcpAgentHarness` and `PiRpcAgentHarness`; extract ACP `fs/*` and `terminal/*` callbacks into `IAcpHostRpcHandler`, reducing `AcpAgentHarness` from 11 to `<= 8` constructor parameters. | Completed |
| **11.38C** | [🧩 Step 11.38C: Shared Agent Session & Toolset Factorization for `CrucibleAgentHarness`, `IdeationService` & `CanonicalTools`](phase-11/STEP_11_38C_CRUCIBLE_AND_IDEATION_SHARED_SESSION_AND_TOOLSET_FACTORIZATION.md) | Introduce `CanonicalToolScope` and `ICanonicalToolsetFactory` (eliminating 6 pass-through dependencies from callers), `IAgentWorkspaceContextService` (shared across Crucible, Ideation, and Triage), `IHarnessAgentFactory` (shared model/compaction/options wiring), and `ICrucibleConversationCoordinator` (conversation resumption, priming, `TurnWriter`, and transcripts), reducing `CrucibleAgentHarness` (`23 -> <= 8`), `IdeationService` (`19 -> <= 8`), and `CanonicalTools` (`13 -> <= 8`) constructor parameters. | Completed |
| **11.38D** | [🏗️ Step 11.38D: `TaskOrchestrator` & `StartupRecoveryService` Decomposition and Zero-Exception `<= 10` Constructor Parameter Enforcement](phase-11/STEP_11_38D_TASK_ORCHESTRATOR_AND_STARTUP_RECOVERY_DECOMPOSITION.md) | Decompose `TaskOrchestrator` (`19 -> <= 9` params) by extracting `ITaskWorkspacePreparer`, `ITaskMergeAndCascadeCoordinator`, and `ITaskLifecycleMutationCoordinator`; decompose `StartupRecoveryService` (`11 -> <= 8` params) by extracting `IWorkspaceGitRecoveryService`; extract `IContainerEnvironmentFactory` from `ExecutionEnvironmentProvider` (`10 -> <= 5` params); and remove the legacy allowlist from `ConstructorParameterCeilingTests` so zero classes in the solution exceed 10 constructor parameters. | Completed |
| **11.39A** | [🎭 Step 11.39A: Reusable LLM-Free Playwright E2E Host Fixture & Core Backlog Baseline Tests](phase-11/STEP_11_39A_PLAYWRIGHT_E2E_HOST_FIXTURE_AND_BACKLOG_BASELINE_TESTS.md) | Reusable `PlaywrightWebHostFixture` (`[Collection("PlaywrightUiE2E")]`, `[Trait("Category", "E2E")]`) booting `NightCodeForge.Web` on an isolated loopback port + temp SQLite DB with `SeedDatabaseAsync` / `QueryDatabaseAsync` and **zero LLM calls**, plus baseline Chromium E2E tests for Workspace Wizard & Switching, Home Dashboard & Pause/Resume toggle, Manual Task Creation (`/tasks/new`), Backlog Kanban/DAG, and `TaskDetail` page. | Completed |
| **11.39B** | [🎭 Step 11.39B: Baseline Playwright E2E Tests for HITL Question Inbox, Review Room, Inspector & Settings](phase-11/STEP_11_39B_PLAYWRIGHT_E2E_HITL_INBOX_REVIEW_AND_INSPECTOR_TESTS.md) | LLM-free Playwright browser E2E suite covering Human Question Inbox batch answering (`/inbox`), Review Room Git branch diff rendering & task rejection (`/review/{taskId}`), Task Execution Inspector & Transcripts browser (`/inspector`, `/transcripts`), and Settings persistence (`/settings`). | Completed |
| **11.40** | [🛡️ Step 11.40: Bash Timeout Escalation Ladder, In-Container Process Reaper, Stale Container Recycling & WSL2 Self-Healing](phase-11/STEP_11_40_BASH_TIMEOUT_CONTAINER_PROCESS_REAPER_AND_WSL_RECOVERY.md) | 3-stage self-healing escalation on `bash` timeout: (1) in-container process sweep (`SIGTERM` $\to$ 5s wait $\to$ `SIGKILL`) preserving `PID 1`/`tail` and whitelisted daemons (`csnav`) + stale `index.lock` cleanup, (2) 5s container liveness probe with container kill/recreate and 5s probe retry, (3) Windows-specific `wsl --shutdown` escalation with Docker daemon readiness check and 30s probe retry, plus `--init` zombie reaping, `--pids-limit 4096` guard, and idle container eviction for `Ready`/`WaitingForHuman`/`Failed` tasks. | Completed |
| **11.41** | [🛡️ Step 11.41: Task Review Specification Enforcement, Conversational Remediation & Unhandled Exception Shielding](phase-11/STEP_11_41_TASK_REVIEW_SPECIFICATION_ENFORCEMENT_AND_CONVERSATIONAL_REMEDIATION.md) | Prevent premature pipeline aborts when `task-review` concludes without editing `docs/tasks/*.md`: replace fatal `WorkflowExecutionException` with in-session conversational continuation (injecting a high-priority user turn reminding the agent to update the specification or call `ask`), resume the conversation preserving 160+ turns of deep investigation context, shield against unhandled crashes, and harden stage directives against plain-text questioning. | Completed |
| **11.42** | [🛡️ Step 11.42: Crucible Harness False-Completion Prevention, In-Session Conversational Continuation & Stage Artifact Gates](phase-11/STEP_11_42_CRUCIBLE_HARNESS_FALSE_COMPLETION_PREVENTION_AND_CONVERSATIONAL_CONTINUATION.md) | Prevent premature stage completion when agents emit truncated mid-thought output or finish `implementation` without modifying code: add an in-harness multi-turn continuation loop in `CrucibleAgentHarness` with `InterruptedGenerationDetector` (`error=EOF` / unclosed fences & tags) and a 3-strike truncation circuit breaker, and enforce a harness-agnostic `Implementation` non-scratch diff gate in `TaskOrchestrator` (`implementation:empty-diff`) sharing Step 11.41's conversational remediation mechanism. | Completed |
| **11.43A** | [🛡️ Step 11.43A: `Pmad.AI` 0.0.2 Upgrade & `ReadOnlyCommandValidator` Guardrail Migration](phase-11/STEP_11_43A_PMAD_AI_READONLY_COMMAND_VALIDATOR_MIGRATION.md) | Add `Pmad.AI` `0.0.2` and replace the in-repo `ReadOnlyCommandValidator` (~382 lines) with `Pmad.AI.Guardrails.ReadOnlyCommandValidator` (~1,280 lines), configured with NightCodeForge's `AllowedBinaries` and a custom `csnav` `CommandValidationRule` (allowing read-only subcommands and `server status|start|reload` while blocking `skills` and `server stop`), closing shell escape hatches (`find -exec`/`-delete`, `rg --pre`, `sed -i`, `git -c` / branch / tag / remote mutations, process substitution, and variable expansion). | Completed |
| **11.43B** | [🧩 Step 11.43B: `Pmad.AI` `LenientToolDispatcher` & Delegating Chat Client (`LenientToolDispatchChatClient`) Migration](phase-11/STEP_11_43B_PMAD_AI_LENIENT_TOOL_DISPATCHER_AND_DELEGATING_CHAT_CLIENT_MIGRATION.md) | Replace ~1,450 lines of in-repo duplicated tool dispatching and XML tool-call chat client code (`LenientToolDispatcher`, `LenientToolDispatcher.Backlog`, `ToolDefinition`, `LenientToolCallChatClient`) with `Pmad.AI.Tools.LenientToolDispatchChatClient` and schema-driven `Pmad.AI.Tools.LenientToolDispatcher` (`ToolDispatcherConfiguration`), making `CanonicalAIFunctionFactory`'s unwrapped `AIFunction`s the single source of truth with transparent HITL/loopback exception propagation. | Completed |
| **11.44** | [🛡️ Step 11.44: `web_search` Result Size Capping with `/tmp` Offload, Timeout Classification & 30-Minute Single-Timeout-Retry Policy](phase-11/STEP_11_44_WEB_SEARCH_RESULT_CAPPING_TMP_OFFLOAD_AND_TIMEOUT_RETRY_RESILIENCE.md) | Cap `web_search` inline output (`3,000` chars/item, `12,000` chars total) while offloading full untruncated search results to `/tmp/web-search-*.md` (with 1-indexed line ranges for `read`/`bash`), extend `LlmRetryPolicyOptions.MaxRetryDuration` to 30 minutes (`1800s`) with a single retry on timeout (`MaxTimeoutRetries = 1`), and fix `HttpClient.Timeout` (`TaskCanceledException` $\to$ `TimeoutException`) classification and error formatting so timeouts are retried once and reported as `Failed` rather than `"Stage cancelled"`. | Completed |
| **11.45** | [🛡️ Step 11.45: Measured-Token Compaction Trigger, `Pmad.AI` Next-Turn Token Estimation & Non-Retryable Template Error Guard](phase-11/STEP_11_45_MEASURED_TOKEN_COMPACTION_TRIGGER_AND_PMAD_AI_ESTIMATOR.md) | Track actual server-measured `InputTokenCount` (`prompt_eval_count`) and `OutputTokenCount` (`eval_count`) from each completed LLM call, estimate next-request additional tokens using `Pmad.AI.Tokens.HeuristicTokenEstimator` (`Qwen`, `Gemma`, `Default`), trigger `PiStyleCrucibleCompactionStrategy` before the next request reaches `TriggerThresholdTokens` (replacing MAF's `UTF8ByteCount / 4` gate), and fail fast on deterministic `HTTP 500` chat template errors (`"no user query found in messages"`). | Completed |
| **11.47** | [🛡️ Step 11.47: Compaction Checkpoint Persistence, `< 64k` Cold-Resume & Compaction Ceiling, 10m/30m Timeout Retry & Global Correlation Telemetry](phase-11/STEP_11_47_COMPACTION_CHECKPOINT_PERSISTENCE_RESUME_FIDELITY_AND_IN_FLIGHT_TELEMETRY.md) | Persist compaction checkpoints (`[CONTEXT COMPACTION CHECKPOINT]` + cut boundary) to `ConversationTurns` (`StageTurnRole.Optimization`) and honor them in `ConversationHistorySerializer.Serialize` and `CrucibleConversationCoordinator.ResolveSerializedState`; enforce a `< 64k` token ceiling on post-compaction output, summarizer input, and cold-cache session resumption (while preserving `> 200k` warm-cache context windows); adjust single-call timeout to 10m (`MaxTimeoutRetries = 3` over 30m) for `OllamaRouter` Cloud overflow; add header-correlated (`X-NCF-*`, no `AsyncLocal`) global HTTP retry telemetry; make `TelemetryChatClient.ExtractPromptPreview` tail-aware; inject a non-null `ILogger` into `PiStyleCrucibleCompactionStrategy`; and fix streaming stage token accounting. | Completed |
| **11.48** | [🛡️ Step 11.48: Large-Context Timeout KV-Cache Compaction Recovery (Pre-Abandonment Compaction)](phase-11/STEP_11_48_LARGE_CONTEXT_TIMEOUT_KV_CACHE_COMPACTION_RECOVERY.md) | Intercept 30-minute LLM timeouts and timeout retry exhaustion on large contexts ($> 100\text{k}$ tokens) caused by KV cache loss in local inference engines. Trigger pre-abandonment context compaction before failing, compacting the active context down to $\le 96\text{k}$ tokens with deterministic summarizer fallback, releasing stale OllamaRouter session affinity, resetting outage counters, and resuming execution. If compaction fails or post-compaction calls time out, fail fast without looping. | Completed |
| **11.49** | [🛡️ Step 11.49: Two-Phase Streaming Idle Watchdog, Output Token Cap (`MaxOutputTokens` / `num_predict`) & Mid-Stream Timeout Diagnostics](phase-11/STEP_11_49_STREAMING_IDLE_WATCHDOG_OUTPUT_TOKEN_CAP_AND_TIMEOUT_DIAGNOSTICS.md) | Replace single-phase timeout gaps during active LLM streaming with a two-phase `TimeProvider`-aware watchdog (`FirstTokenTimeout = 10m` for prefill + `StreamIdleTimeout = 10m` sliding inactivity window between chunks, with immediate enumerator disposal to unblock `OllamaSharp.ReadLineAsync()`), wire `ChatOptions.MaxOutputTokens` (`num_predict`, default `16,384`) across capability resolvers and `HarnessAgentFactory`, sanitize in-flight turns before mid-stream retries in `CrucibleAgentHarness`, and emit differentiated prefill vs. mid-stream stall/abort diagnostics. | Completed |
| **11.49C** | [🛡️ Step 11.49C: Streaming Tool-Call Delta Telemetry (`OpenAI`) & 10-Minute `StreamIdleTimeoutMinutes` for Ollama Native Buffering](phase-11/STEP_11_49C_STREAMING_TOOL_CALL_DELTAS_AND_OLLAMA_BUFFERING_WATCHDOG.md) | Extract incremental tool-call deltas from `OpenAI.Chat.StreamingChatCompletionUpdate.ToolCallUpdates` in `TelemetryChatClient` (since `OpenAIChatClient` buffers `FunctionCallContent` until stream completion) without double-counting on the final synthesized update, and raise `DefaultStreamIdleTimeoutMinutes` from `5` to `10` minutes to protect against Ollama's native `/api/chat` server-side tool-call JSON buffering. | Completed |
| **11.50** | [⚡ Step 11.50: TaskDiskSyncCoordinator & Markdown Sync Performance Hardening ($O(N^2) \to O(N)$ In-Memory Indexing, Hash Diffing & WSL UNC Parallelism)](phase-11/STEP_11_50_TASK_DISK_SYNC_COORDINATOR_PERFORMANCE_AND_WSL_BATCHING.md) | Eliminate quadratic $O(N^2)$ directory re-scanning and remote network latency spikes over WSL UNC paths (`\\wsl.localhost\Ubuntu\...`) during startup and workspace reconciliation. Pre-index directories in a single $O(N)$ pass, resolve filenames and purge duplicate/stale files via in-memory dictionary lookups, bypass redundant disk/WSL writes when content hashes match, parallelize WSL directory reading with bounded concurrency, and run startup workspace sync concurrently via `Task.WhenAll`. | Completed |
| **11.51** | [🔗 Step 11.51: Remove Implicit Sequential Dependencies in `propose_tasks`](phase-11/STEP_11_51_REMOVE_IMPLICIT_PROPOSE_TASKS_DEPENDENCIES.md) | Remove automatic `i - 1` / `previousTaskId` sequential dependency chaining across tasks created in the same `propose_tasks` call (`BacklogManagementToolModule` and `BacklogMutationToolService`) and legacy `IdeationService.ParseProposals`, keeping explicit `depends_on_ids` / `dependsOnTitles` and updating Ideation prompt guidance. | Completed |
| **11.52** | [🔄 Step 11.52: Synchronize Ideation Proposal View When Agent Updates Proposed Tasks](phase-11/STEP_11_52_IDEATION_PROPOSAL_VIEW_SYNC_ON_AGENT_UPDATES.md) | Clear stale `DependsOnTitles` and reconcile `SelectedDependencyIds` / `SelectedAttachmentIds` authoritatively from the persisted `ForgeTask` in `IdeationProposalViewModel.FromProposal` & `SyncFromTask`, and prevent end-of-turn `Ideation.razor` reconciliation from resurrecting cancelled proposals. | Completed |
| **11.53** | [⚡ Step 11.53: Schedule `Open` Task When Blocking Dependencies Are Removed](phase-11/STEP_11_53_SCHEDULE_OPEN_TASK_ON_DEPENDENCY_REMOVAL.md) | Add `ITaskJobQueue.IsJobActive` and `ITaskOrchestrator.TryScheduleOpenTaskIfReadyAsync` (verifying `Open` status, `!IsWaitingForHuman`, `!HasExecutionRun`, closed prerequisites across repository & store, and no active Hangfire job while keeping `BacklogMutationToolService` `<= 10` constructor parameters), invoked from `TaskMutationService.UpdateDependenciesAsync` and `BacklogMutationToolService.EditTaskAsync`. | Completed |
| **11.54** | [🔐 Step 11.54: Store OpenAI-Compatible & Ollama Cloud Search API Keys in OS Keyring via `Pmad.KeySharp`](phase-11/STEP_11_54_KEYSHARP_OS_KEYRING_STORAGE_FOR_API_KEYS.md) | Remove plaintext `ApiKey` persistence from `OpenAiCompatibleOptions` (`config/config.json`) and `WebSearchSettings` (SQLite `SystemSettings`), store endpoint-normalized OpenAI-compatible keys and the Ollama Cloud Search key in the native OS keyring via `Pmad.KeySharp` (`IApiKeySecretStore`) with thread-safe caching, client-cache invalidation, environment-variable fallback, and write-only Settings UI controls (`OllamaRouterGatewayCard.razor`, `WebSearchSettingsTab.razor`). | Completed |
| **11.55** | [🛡️ Step 11.55: Benchmark Verification Environment Parity, .NET SDK Resilience & Vitest Matching](phase-11/STEP_11_55_BENCHMARK_VERIFICATION_ENVIRONMENT_AND_DOTNET_SDK_RESILIENCE.md) | Fix benchmark false negatives by configuring `core.longpaths true` on Windows checkouts, ensuring Python/Node/Rust verification dependency & `PATH` parity, handling `.NET` `global.json` SDK roll-forward without polluting patches (`DotNetGlobalJsonResilienceScope`), discovering subdirectory `.sln`/test projects (`DiscoverDotNetTargets`), and normalizing Vitest ` > ` identifiers in `TestResultParsers`. | Completed |
| **11.56** | [📊 Step 11.56: Benchmark Timeout Telemetry Preservation, Summary Aggregation & Language-Scoped Skills](phase-11/STEP_11_56_BENCHMARK_TIMEOUT_TELEMETRY_AND_LANGUAGE_SCOPED_SKILLS.md) | Preserve accumulated token metrics on benchmark timeouts, exclude unstarted zero-token error runs from `AverageTokensPerSecond`, scope C#-only stack skills (`csharp-nav`, `codecondenser`) to C# repositories, and reconcile `DispatcherRepairs` telemetry with breakdown sub-counters. | Completed |
| **11.57** | [🔧 Step 11.57: Crucible `ask` Tool Lenient Parsing, Error Diagnostics & Transcript Turn Timestamps](phase-11/STEP_11_57_CRUCIBLE_ASK_TOOL_RESILIENCE_AND_TRANSCRIPT_TIMESTAMPS.md) | Upgrade `Pmad.AI` to `0.0.6` for `parameters`/`arguments` envelope unwrapping in `LenientToolDispatcher`, accept `{label, description}` objects in `QuestionItem.Options`, surface actionable tool binding diagnostics instead of `"Error: Function failed."`, and preserve real per-turn elapsed timestamps in Crucible transcripts. | Completed |
| **11.58** | [🛡️ Step 11.58: Benchmark Multi-Stack Verification Parity, Solution Discovery & Verification Log Persistence](phase-11/STEP_11_58_BENCHMARK_VERIFICATION_PARITY_AND_LOG_PERSISTENCE.md) | Deprioritize `docs` in subdirectory `.sln` discovery and prefer test-bearing solutions, replace `ExitCode`-only Mocha verification with bind-mount-safe structured test reporting, enforce Python runtime/dependency parity for legacy SWE-bench repos, and persist `VerificationLog` diagnostics to disk and `results.json`. | Completed |
| **11.59** | [🔧 Step 11.59: Benchmark ProjectConfig Propagation, Clean global.json Scoping & Code Review Verdict Alignment](phase-11/STEP_11_59_BENCHMARK_PROJECT_CONFIG_GLOBAL_JSON_AND_CODE_REVIEW_ALIGNMENT.md) | Propagate language-accurate `WorkspaceProjectConfig` commands into benchmark sessions (avoiding `dotnet` fallbacks and missing `docs/tasks/` guidance), hide `DotNetGlobalJsonResilienceScope` edits from `git status`/`git diff`, and align `CodeReview` Tier 1/Tier 2 verdict and whitespace classification rules. | Completed |
| **11.60** | [🐳 Step 11.60: Base Image Timezone Data (`tzdata`/`tzdata-legacy`), Host-Mounted Rust Cache & Python CodeReview Image Parity](phase-11/STEP_11_60_BASE_IMAGE_TZDATA_AND_HOST_MOUNTED_RUST.md) | Bump the managed base image to `ncf-agent-base:v6` with `tzdata`, `tzdata-legacy`, and `/cache/cargo`, mount a pre-created writable `CARGO_HOME=/cache/cargo` cache alongside read-only host Rust SDKs with mountable-toolchain pre-flight checks, and wire/harden legacy Python `CodeReview` custom images. | Completed |
| **11.61** | [🛡️ Step 11.61: Benchmark Solution Discovery, Dataset Sync, Node Provisioning & Review Grading Accuracy](phase-11/STEP_11_61_BENCHMARK_SOLUTION_DISCOVERY_NODE_PROVISIONING_AND_REVIEW_GRADING.md) | Fix `.NET` subdirectory solution ranking (`Spectre.Console.sln` vs `Spectre.Console.Analyzer.sln`), apply manifest + crafted-dataset overlays (`--manifest`) to prevent stale local JSONL runs, add `--ignore-scripts` and partial `node_modules` recovery for Node postinstalls, propagate `request_changes` `reason` and relax `EvaluateExpectedFindings` / `Approve` test ratios, and add a `TaskReview` difficulty rubric with calibrated grading. | Completed |
| **11.62** | [🛡️ Step 11.62: Custom Image Library ABI Isolation, Distro Rustup Discovery, Mocha Reporter Isolation, Review Corpus Preservation & Agent Command Hygiene](phase-11/STEP_11_62_BENCHMARK_CUSTOM_IMAGE_ABI_RUSTUP_MOCHA_AND_REVIEW_GRADING.md) | Exclude host OS multiarch shared-library mounts (and detect mount drift) on non-managed custom images (`OPENSSL_3.3.0` fix on Python), discover and `PATH`-wire distro-packaged `rustup` toolchains (`$RUSTUP_HOME/toolchains/.../bin`), prevent isolated Node reporter peer-dep shadowing (`mocha@12` ESM) with workspace `NODE_PATH` and stale-prefix cleanup, preserve visible pre-`ask` assistant analysis (and `Question.OptionsJson`) on `WaitingForHuman` alongside identifier-bounded file-stem corroboration, and strip verifier-only reporter flags / enforce lockfile-aware monorepo package builds in agent `<execution_guidelines>`. | Completed |
| **11.63** | [🛡️ Step 11.63: Modern-Era Dataset Curation, Python Dependency Pinning, Verification Workspace Hygiene, MaxTurns Diagnostics & TaskReview Anchor Grounding](phase-11/STEP_11_63_BENCHMARK_DATASET_CURATION_DEPENDENCY_PINNING_AND_HYGIENE.md) | Add manifest-level `pip_constraints` + `REQUESTS_CA_BUNDLE` export, purge gitignored `target/`/`bin`/`obj` in `ResetToBaseAsync` (`-e node_modules -e .venv`), support separator-normalized `TaskReview` file-stem corroboration (`delay_queue` ↔ `DelayQueue`) and `ask` path-citation guidance, surface explicit `MaxTurns` exhaustion diagnostics, harden Python/Node container wrappers & cyclic reparse-point cleanup, and curate + live-validate modern-era `v1-smoke`, `v1-full`, and `v1-code-review.jsonl` datasets. | Completed |
| **11.64** | [🛡️ Step 11.64: Container Shell Command Framing, Sandbox Runtime Parity, MSBuild Crash Resilience & Agent Hygiene](phase-11/STEP_11_64_CONTAINER_SHELL_FRAMING_ENV_PARITY_MSBUILD_RESILIENCE_AND_AGENT_HYGIENE.md) | Isolate `PersistentContainerShellSession` command framing from unbalanced backticks/quotes (`csnav` ``ReadOnlyDictionary`2`` hang) while keeping child `stdin` at `/dev/null`, export `DOTNET_ROLL_FORWARD=LatestMajor` and writable `/tmp/ncf-pnpm-store` & `/tmp/ncf-npm-cache` fallbacks in agent containers, retry/classify `MSB4166` crashes as `Error` (preserving `VerificationLog`), remove `--no-incremental` from agent `<execution_guidelines>` (keeping it on deterministic stages) + align `--no-build` and `dist/` hygiene, split `StandardWorkflowDefinitions` `CodeReview` directives into database-driven tool-active vs. XML-fallback branches via `StageDirectiveRenderer`, and rank `RoslynSymbolIndexProvider` production symbols first. | Completed |
| **11.65** | [📊 Step 11.65: Benchmark Dataset Parity, Bug-Triggering MinorFix Validation, Scoring Fairness & Telemetry Accuracy](phase-11/STEP_11_65_BENCHMARK_DATASET_PARITY_SCORING_FAIRNESS_AND_TELEMETRY_ACCURACY.md) | Rebase `ncf-tr-py-001` onto a Python 3.11-compatible commit and pin `python:3.11-bookworm` on Python `TaskReview` instances, add disjoint bug-triggering `test_patch` coverage to `MinorFix` reviews and verify pre-fix failure in `BenchmarkDatasetValidator`, gate `Implementation` `DeterministicScore` on `fail_to_pass` and symmetrize `TaskReview` verdict scoring, calibrate `TaskReview` `expected_difficulty` rubric/labels, add C# `pass_to_pass` regression tests, track pure-LLM `InferenceDurationMs` in `ThinkingAndActivityTracingChatClient` for `TokensPerSecond`, and distinguish container/WSL vs host tool versions in provenance. | Completed |
| **11.66** | [🛡️ Step 11.66: Tool Binding Diagnostics, Question Parser, Symmetric Container Drift & Lifecycle Hardening](phase-11/STEP_11_66_TOOL_BINDING_PARSER_DRIFT_AND_CONTAINER_HARDENING.md) | Fix `DiagnosticBindingAIFunction` union recursion/`[AIParameterName]`/negative-prefix sniffing, harden `QuestionItemParser` root `"question"` prose/null handling and `LenientAskAIFunction` `IEnumerable<QuestionItem>` rewriting, make `ContainerMountAndDriftBuilder` drift detection symmetric (`NetworkMode`, `ReadonlyRootfs`, `BlockedHosts`, `MountHostDotnetTools`, `ProtectCloneWorkingTree`), harden `EnsureHostPackageCacheDirectoriesOnceAsync` WSL symlink guards & permission scoping, align `DOTNET_ROLL_FORWARD` & tilde expansion parity, flush turns on `CompleteWithRequestChangesAsync`, drain `InMemoryCrucibleConversationCoordinator.BeginAsync`, align `ExecutionEnvironmentProvider` lock/eviction scopes, and balance `RoslynSymbolIndexProvider` ranking with named constants. | Completed |
| **11.67** | [🛡️ Step 11.67: Benchmark Anti-Cheat CDN/Audit Telemetry, Python Child Image & TaskReview Parity](phase-11/STEP_11_67_BENCHMARK_ANTICHEAT_PYTHON_IMAGE_AND_TASKREVIEW_PARITY.md) | Extend `BlockedAntiCheatHosts` with package-browsing CDNs/source mirrors without blocking primary registries, add post-run bash anti-cheat audit telemetry across `results.json`/`summary.md`, synchronize `TaskReview` `<task>` `id`/`title` with on-disk frontmatter, align `TaskReview` network parity (`disableNetwork: false`) with strict out-of-scope modification zero-scoring, introduce an on-demand `ncf-bench-python-3.11:v1` child image (`ripgrep`, `git`, `jq`, `procps`, etc.), and make `/tmp/ncf-bench-venv` unconditional for all Python verification runs (`feat/bench`-only scope). | Completed |
| **11.69** | [🎯 Step 11.69: Benchmark Anti-Cheat Auditor Precision, Reporting & Provenance Completeness, TaskReview Guidance Parity & Dataset Hygiene](phase-11/STEP_11_69_BENCHMARK_AUDITOR_PRECISION_REPORTING_AND_DATASET_HYGIENE.md) | Target-aware anti-cheat auditing (eliminating local `ilspycmd` and third-party dependency crate false positives while flagging direct registry fetches), `TaskReview` `sandboxGuidance` parity and reverted bash mutation telemetry (preserving default workflow directives and build/test capabilities), non-null `OptimizationFlags` provenance, candidate inference config snapshots, `ByCategory` breakdowns, phase durations, `ncf-cr-rust-001` reframing, and `pytest-dev__pytest-10081` smoke replacement (`feat/bench`-only scope). | Completed |
| **11.70** | [🛡️ Step 11.70: Detect Empty Assistant Turns & `FinishReason.Length` + Drop `MaxOutputTokens` Generation](phase-11/STEP_11_70_EMPTY_ASSISTANT_TURN_TRUNCATION_AND_DROP_MAX_OUTPUT_TOKENS.md) | Detect `ChatFinishReason.Length` and empty assistant passes across streaming/non-streaming Crucible paths (preventing silent `Completed` exits and `UsageContent`-only history pollution), and remove `MaxOutputTokens` / `max_tokens` / `num_predict` generation codebase-wide while preserving context compaction `ReserveTokens` headroom. | Completed |
| **11.71** | [🎯 Step 11.71: Benchmark Dataset Hygiene, Anti-Cheat Precision & Verification Logging/Error Reporting](phase-11/STEP_11_71_BENCHMARK_DATASET_HYGIENE_AND_ANTICHEAT_PRECISION.md) | Eliminate anti-cheat false positives on local inline URL test scripts, unversioned/wildcarded third-party NuGet/Cargo cache reads, dependency-scoped `find` queries, and third-party `.nupkg` inspection; collapse verbatim-duplicated imported `problem_statement`s and add validator hygiene diagnostics; replace underspecified/image-coupled `v1-full` C# entries, backfill zero-`pass_to_pass` tests, reframe `ncf-cr-js-002` as an unambiguous Tier-1 `MinorFix`; emit Vitest console+JUnit reporters, prioritize compiler/runtime errors over trailing warnings in `BenchmarkVerifier` zero-result summaries, and isolate `restsharp__restsharp-1962` to `DownloadFileTests` (`feat/bench`-only scope). | Completed |
| **11.72** | [🎯 Step 11.72: Benchmark Verifier Scoring, Dataset Specifications & TaskReview PWD Parity](phase-11/STEP_11_72_BENCHMARK_VERIFIER_SCORING_DATASETS_AND_TASKREVIEW_PWD.md) | Eliminate `TaskReview` initial-spec anchor leakage (`NeedsClarification` question-only & `Ready` diff-scoped), ignore line-1 UTF-8 BOM (`\uFEFF`) in `IsWhitespaceOnlyPatch`, zero anchor credit on wrong `Approve` verdicts, exclude symbol/file-stem duplicate keywords, surface JUnit failure details in `VerificationLog`, fix `ncf-cr-csharp-010`, `ncf-tr-csharp-006`, `ncf-tr-rust-001`, `pallets__flask-5014`, and `tokio-rs__axum-691`, and mount benchmark agent containers across all categories at `/workspace/task-<nnn>` via existing `SandboxScopeDescriptor` / `ForgeTask.Id` runtime interfaces (`feat/bench`-only scope). | Completed |
| **11.73** | [🎯 Step 11.73: Implementation Benchmark Dataset Curation & Problem Statement Hygiene](phase-11/STEP_11_73_BENCHMARK_IMPLEMENTATION_DATASET_CURATION.md) | Replace unsolvable/contradictory `v1-full` `Implementation` instances (`serilog__serilog-1955`, `spectreconsole__spectre-console-1503`, `axios__axios-6539`, `devlooped__moq-1076`), curate ambiguous/misclassified entries (`serilog__serilog-1903`, `spectreconsole__spectre-console-1308`, `polly-1316`, `pytest-dev__pytest-10356`, `vuejs__core-11899`, `spectreconsole__spectre-console-1338`/`1513`), and extend `ExternalBenchmarkDatasetImporterBase` / `BenchmarkDatasetValidator` / `BenchmarkVerificationResult` for code-block-safe HTML `<img>` & boilerplate `<!-- -->` stripping, prefix-duplicate collapsing, and `pass_to_pass` `BaseCommit + test_patch` validation (`feat/bench`-only scope). | Completed |
| **11.75** | [🎯 Step 11.75: Recalibrate Task Difficulty Rubric for PR-Sized Tasks & Break Escalation Feedback Loop](phase-11/STEP_11_75_DIFFICULTY_RUBRIC_RECALIBRATION_FOR_PR_TASKS.md) | Recalibrate `StandardWorkflowDefinitions`'s `TaskReview` difficulty rubric so multi-file PRs, routine DTO/config/UI plumbing, and test-suite migrations default to `standard` (with symmetric reassessment/downgrades), add aligned tier guidance to `IdeationSystemPromptBuilder` and `BacklogManagementToolModule`, and stop `AgentMemoryGuidelines.Pipeline` from logging per-task difficulty escalations as precedents (`main`). | Completed |
| **11.76** | [🧪 Step 11.76: Benchmark TaskReview Dataset & Verifier Alignment with PR-Calibrated Difficulty Rubric](phase-11/STEP_11_76_BENCHMARK_TASKREVIEW_DIFFICULTY_RUBRIC_ALIGNMENT.md) | Keep `BenchmarkStagePolicyResolver` 1:1 aligned with `StandardWorkflowDefinitions` (no prompt fork), audit `v1-task-review.jsonl` against Step 11.75's rubric, add multi-file `standard` anti-false-escalation (`ncf-tr-ts-003`) and genuine `difficult`-tier (`ncf-tr-csharp-009`) `Ready` coverage across `v1-task-review.jsonl`, `v1-full`, and `v1-smoke` manifests, and add symmetric downgrade/preservation tests in `BenchmarkVerifierAndJudgeTests` and `CuratedDatasetsValidationTests` (`feat/bench`-only scope). | Completed |

---

## 3. High-Level Architecture Overview

### 3.1 Step 11.2: Dedicated Task Creation & Priority Management
```mermaid
flowchart LR
    CreatePage["CreateTask.razor (/tasks/new)"] --> FormSubmit["Direct Task Authoring<br/>- Priority (P1-P5)<br/>- DAG Dependency Picker<br/>- MergeMode Selector"]
    FormSubmit --> DB[("ForgeTask Entity")]
    DB --> PriorityView["Backlog Priority Sorting & Badges"]
    DB --> ModeSelect["Editable MergeMode in Drawer & Review"]
```

### 3.2 Step 11.7: Task State History & Snapshots
```mermaid
flowchart LR
    Mutation["Task Mutation<br/>(UI Drawer, Ideation edit_task, Stage Advance)"] --> Capture["Capture Snapshot & Attribution"]
    Capture --> Latest["Tasks Table (Current State)"]
    Capture --> History["TaskHistories Table (Immutable Revisions)"]
    History --> Timeline["TaskHistoryTimeline.razor (DiffPlex Diffs)"]
```

### 3.3 Step 11.12: Packaged Skills (distributed by the `ncf` CLI)
```mermaid
flowchart TD
    subgraph Authoring ["Skill Authoring (source of truth: skills/)"]
        MigrateSkill["ncf-backlog-migrator<br/>- PR Sizing Enforcement<br/>- Sub-tasks & Acceptance Criteria<br/>- Dependency Identification"]
        BacklogSkill["ncf-backlog<br/>- Ideation, Planning & Follow-up Tasks"]
        ReadinessSkill["ncf-project-readiness<br/>- Scorecard remediation loop"]
    end

    subgraph Cli ["ncf CLI (Step 11.13, NuGet dotnet tool)"]
        Packaging["Skills embedded as resources<br/>versioned with the CLI"]
    end

    subgraph TargetRepo ["Target Repository"]
        Agents[".agents/skills/ncf-*<br/>(installed by `ncf init`)"]
    end

    MigrateSkill --> Packaging
    BacklogSkill --> Packaging
    ReadinessSkill --> Packaging
    Packaging --> Agents
```

### 3.4 Step 11.13: `ncf` CLI — Deterministic Preparation & Audit
```mermaid
flowchart LR
    TargetRepo["Target Project<br/>(OllamaRouter / ComicGenCLI)"] --> Init["ncf init (deterministic)<br/>1. Merge .gitignore / .editorconfig<br/>2. Stack detection (CodeStackPresets)<br/>3. Initial format pass<br/>4. Install skills → .agents/skills/<br/>5. Bootstrap .nightcodeforge/config.json"]
    TargetRepo --> Audit["ncf audit (read-only)<br/>1. Git hygiene<br/>2. Deterministic CLI build<br/>3. Fast test pass (no E2E)<br/>4. Isolation heuristics<br/>5. Config / skill sync"]
    Audit --> Scorecard["Readiness Scorecard (🟢 / 🟡 / 🔴)<br/>.nightcodeforge/audit-report.md"]
```

### 3.5 Step 11.17: Portal Task Scoping & Origin Provenance
```mermaid
flowchart LR
    Triage["Untrusted Intake Triage"] -->|Stamp Origin = UntrustedIntake| DB[("ForgeTask")]
    DB -->|Origin == UntrustedIntake| TriageUI["/triage Proposed Tasks"]
    DB -->|HasExecutionRun == true| InspectorUI["/inspector Task Dropdown"]
    DB -->|HasExecutionRun & Status in (Ready, Implemented, Reviewed, Closed)| ReviewUI["/review Pending Reviews"]
```

### 3.6 Step 11.18 & 11.20: Live Operations Telemetry & OllamaRouter Integration
```mermaid
flowchart LR
    LLM["Inference Calls (IChatClient Decorator)"] --> Telemetry["OperationsTelemetryService<br/>(Ring Buffer N=50)"]
    Shell["Process Execution (IProcessRunner Decorator)"] --> Telemetry
    Router["OllamaRouter (/api/ps & /monitor)"] --> Telemetry
    Telemetry --> Hub["OrchestratorHub (SignalR)"]
    Hub --> MonitorUI["/monitoring Live Operations Console"]
```

### 3.7 Step 11.22: Container Git Worktree Relative Paths & Cross-Environment Portability
```mermaid
flowchart LR
    subgraph HostAndWsl ["Host / WSL / Container Unified Filesystem"]
        WorktreeGit[".git in task-{id}<br/><code>gitdir: ../clone/.git/worktrees/task-{id}</code>"]
        WorktreesMeta["clone/.git/worktrees/task-{id}/gitdir<br/><code>../../../task-{id}/.git</code>"]
    end
    WorktreeGit <-->|Bidirectional Relative Traversal| WorktreesMeta
    HostAndWsl --> ResolvesHost["Resolves seamlessly on Host (Windows UNC & Linux)"]
    HostAndWsl --> ResolvesContainer["Resolves seamlessly inside Container (/workspace)"]
```

### 3.8 Step 11.25: Autonomous Git Conflict Management & Re-Review Lifecycle
```mermaid
flowchart TD
    subgraph S1 ["Gate 1: Pre-Impl Baseline"]
        SyncBase["SyncFromBaseBranchAsync (git merge baseBranch into wt/task-id)"]
        BaseRun["Stage 2 Baseline Build & Test (100% current main)"]
        SyncBase --> BaseRun
    end

    subgraph S2 ["Gate 2 & 3: Conflict Detection & Recovery"]
        VerifyDone["Stages 3 - 6 Complete"] --> CheckMerge["CheckMergeableAsync (git merge-tree preview)"]
        CheckMerge -->|Clean| Ready["Status = Ready (Review Room)"]
        CheckMerge -->|Conflict| RouteConflict["Route to Conflict Resolution Turn"]
        Ready --> SquashMerge{"Squash & Merge Execution"}
        SquashMerge -->|Success| Closed["Status = Closed (Merged & Pushed)"]
        SquashMerge -->|Conflict| Abort["Atomic Rollback (git reset --hard on canonical clone)"]
        Abort --> RouteConflict
    end

    subgraph S3 ["Autonomous Resolution Loop"]
        RouteConflict --> Markers["In wt/task-id: git merge baseBranch (inserts <<<<<<< markers)"]
        AgentResolve["Implementation Agent Turn: Resolve markers, run build & test"]
        AgentResolve --> GatePass["Stage 4 & 6 Quality Gates Pass"]
        GatePass --> ReReview["Status = Ready (Re-Review Banner in Review Room)"]
    end
```

### 3.9 Step 11.26: Container Reuse Validation & Task Lifecycle Sandbox Cleanup
```mermaid
flowchart TD
    subgraph ExecutionValidation ["Container Reuse Validation (EnsureContainerRunning)"]
        Inspect["docker inspect mounts & image"]
        Match{"Mounts (/cache/*, /workspace) & Image Match Spec?"}
        Inspect --> Match
        Match -- "Drift Detected" --> Recreate["Kill Stale (docker rm -f) & Spawn Clean"]
        Match -- "Healthy" --> FastReuse["Attach Shell (Zero Overhead Reuse)"]
    end

    subgraph TeardownCleanup ["Task Lifecycle Cleanup & Reconciliation"]
        TaskDone["Task Reaches Terminal State (Closed / Rejected)"]
        WorktreeDone["RemoveWorktreeAsync (Git cleanup)"]
        ContainerDone["CleanupTaskContainerAsync (docker rm -f ncf-sandbox-wks-task)"]
        StartupSweep["Startup & Background Sweep (Reap Abandoned Task Containers)"]

        TaskDone --> WorktreeDone
        WorktreeDone --> ContainerDone
        StartupSweep --> ContainerDone
    end
```

### 3.10 Step 11.27: Stage-Priority Inference Queue Scheduling & Conflict Resolution Hardening
```mermaid
flowchart TD
    subgraph StagePriorityQueue ["Single GPU Inference Queue (WorkerCount = 1)"]
        Worker["NCF-LLM-Inference-Worker<br/>Strict Sequential Queue Checking: [Q1 -> Q2 -> Q3 -> Q4 -> Q5]"]
        Q1["1. llm-urgent (P1 Critical, Manual Promotion, Human 'ask' Replies)"]
        Q2["2. llm-code-review (Code Review & Fix, Post-Review Verification)"]
        Q3["3. llm-implementation (Implementation, Pre/Post Gates, Conflict Turns)"]
        Q4["4. llm-task-review (Task Review Intake & Architecture Spec)"]
        Q5["5. llm-inference (Legacy / Fallback Queue)"]
        Q1 --> Worker
        Q2 --> Worker
        Q3 --> Worker
        Q4 --> Worker
        Q5 --> Worker
    end

    subgraph ConflictHardening ["Hardened Conflict Resolution & Gate Re-Traversal"]
        Conflict["Merge Conflict at Gate 2 / Gate 3"] --> Directive["Prepend Mandate Block at Top of Prompt"]
        Directive --> AgentTurn["Agent Turn: Reconcile Code & Signatures"]
        AgentTurn --> Verifier["ConflictResolutionVerifier:<br/>1. Marker Scan<br/>2. Stage Conflicted Files<br/>3. Unmerged Index Check<br/>4. Mandatory workspace.BuildCommand Execution"]
        Verifier -->|Build Pass| MergeCommit["Create Git Merge Commit"]
        Verifier -->|Build Fail| Loopback["DO NOT COMMIT. Feedback to Agent (Attempts++)"]
        MergeCommit --> Gates["Mandatory Re-Traversal of All Downstream Gates:<br/>deterministic-post-impl -> code-review-fix -> deterministic-post-review -> Gate 2"]
        Gates --> Ready["Status = Ready (Review Room Banner & Actions Enabled)"]
    end
```

---

## 4. Phase 11 Definition of Done (DoD) Checklist

### Real-Project Onboarding & Backlog Management
- [x] **Step 11.2 (Dedicated Task Creation Page, Priority & MergeMode):**
  - [x] Implement `CreateTask.razor` page at `/tasks/new` supporting direct creation without ideation chat.
  - [x] Implement multi-select prerequisite dependency selector querying existing workspace tasks.
  - [x] Make priority fully editable on existing tasks (interactive [TaskDetailDrawer.razor](file:///c:/Users/Julien/source/repos/jetelain/NightCodeForge/src/NightCodeForge.Web/Components/Backlog/TaskDetailDrawer.razor) selector, fast inline Kanban/card popover, and queue synchronization).
  - [x] Add sorting and filtering by priority in [Backlog.razor](file:///c:/Users/Julien/source/repos/jetelain/NightCodeForge/src/NightCodeForge.Web/Components/Pages/Backlog.razor) (`OrderBy(t => t.Priority).ThenBy(t => t.CreatedAt)` putting P1 first).
  - [x] Enable interactive MergeMode editing (Automatic, ManualReviewRequired) in [TaskDetailDrawer.razor](file:///c:/Users/Julien/source/repos/jetelain/NightCodeForge/src/NightCodeForge.Web/Components/Backlog/TaskDetailDrawer.razor) and [ApproveMergeModal.razor](file:///c:/Users/Julien/source/repos/jetelain/NightCodeForge/src/NightCodeForge.Web/Components/Review/ApproveMergeModal.razor).

- [x] **Step 11.7 (Task State History & Audit Trail):**
  - [x] Configure EF Core table `TaskHistories` with unique `(TaskId, Version)` index and entity `ForgeTaskHistory`.
  - [x] Implement repository baseline history capture and version incrementation in `EfCoreTaskRepository`.
  - [x] Ensure all mutation channels (`TaskDetailDrawer`, `IdeationService`, `TaskOrchestrator`, `TaskMarkdownSyncService`) provide explicit `ChangedBy` and `ChangeReason`.
  - [x] Build `TaskHistoryTimeline.razor` revision viewer with DiffPlex text diff comparison and embed in `TaskDetailDrawer.razor` and `TaskInspector.razor`.

- [x] **Step 11.12 (Packaged Agent Skills):**
  - [x] Author `skills/ncf-backlog-migrator/SKILL.md` (+ `assets/TASK_TEMPLATE.md`) with PR-sizing and decomposition rules.
  - [x] Author `skills/ncf-backlog/SKILL.md` for ideation, planning, and non-blocking follow-up task creation.
  - [x] Author `skills/ncf-project-readiness/SKILL.md` (remediation companion to `ncf audit`).
  - [x] Unit tests validating skill frontmatter contract and `SkillsService` loadability for every packaged skill.
  - [x] Provide standalone prompt templates in `docs/prompts/` (`BACKLOG_MIGRATION_PROMPT.md`, `TASK_DECOMPOSITION_PROMPT.md`, `PROJECT_PREPAREDNESS_PROMPT.md`).

- [x] **Step 11.13 (`ncf` CLI — Deterministic Preparation & Onboarding):**
  - [x] Create `src/NightCodeForge.Cli/` packaged as NuGet `dotnet tool` (`ncf`), referencing `NightCodeForge.Core` and embedding `skills/**` as resources.
  - [x] Implement `ncf init`: `.gitignore`/`.editorconfig` merge (managed blocks, idempotent), stack detection via shared `CodeStackPresets`, initial format pass, skills installation into `.agents/skills/`, `.nightcodeforge/config.json` bootstrap with `ncfVersion`.
  - [x] Implement `ncf audit`: read-only 5-pillar readiness scorecard (git hygiene, deterministic build, fast tests, isolation heuristics, config/skill sync) with `.nightcodeforge/audit-report.md` and exit codes 0/1/2.
  - [x] Tests: merge idempotency, stack detection fixtures (dotnet/node/python/rust/go), config JSON conformance to `WorkspaceProjectConfig`, end-to-end `init` + `audit` on sample git repos.

- [x] **Step 11.15 (Priority-Aware Task Queue Scheduling & Ordering):**
  - [x] Update `TaskOrchestrator` cascade unblocking to query and sort unblocked tasks by `Priority ASC (1 -> 5), CreatedAt ASC`.
  - [x] Route Priority 1 (Critical) unblocked tasks directly to `llm-urgent`.
  - [x] Set default priority to `3` (Normal) across `ForgeTask`, `TaskCreationModal`, `MaintainerPromotionModal`, and `CanonicalTools`.
  - [x] Add queue priority sorting and manual head promotion in `DevQueueService` and `DevQueueTable.razor`.

### Pipeline State Hygiene & Telemetry Console
- [x] **Step 11.17 (Portal Task Scoping, Origin Provenance & Pipeline State Hygiene):**
  - [x] Add `TaskOrigin` enum (`Manual`, `Ideation`, `UntrustedIntake`, `Import`, `GitHubIssue`) and property `ForgeTask.Origin` with EF Core migration.
  - [x] Update `TriageService` to stamp `TaskOrigin.UntrustedIntake` on all triage task proposals.
  - [x] Update `TaskMarkdownSyncService` to serialize and parse `origin` in YAML frontmatter.
  - [x] Update `Triage.razor` to filter "Proposed Backlog Tasks" strictly by `Status == Suggested && Origin == UntrustedIntake`.
  - [x] Add `HasExecutionRun` (bool) and `MaxExecutedStageOrder` (int) to `ForgeTask` entity and EF Core index `(WorkspaceId, HasExecutionRun)`.
  - [x] Stamp `task.HasExecutionRun = true` in `TaskOrchestrator` upon execution start.
  - [x] Implement `GetExecutedTasksByWorkspaceIdAsync` on `ITaskRepository` querying `t.HasExecutionRun == true`.
  - [x] Update `TaskInspector.razor` dropdown to display tasks with `HasExecutionRun == true`.
  - [x] Update `TaskReviewService.GetPendingReviewsAsync` to only return tasks with `HasExecutionRun == true` in reviewable statuses (`Ready`, `Implemented`, `Reviewed`, `Closed`).
  - [x] Fix `PipelineStepper.razor` to default null `CurrentStageStatus` to `Pending` instead of `Running`.

- [x] **Step 11.18 (Live Operations Telemetry: Real-Time LLM Calls, Shell Activity & OllamaRouter Deep Monitoring):**
  - [x] Implement `IOperationsTelemetryService` with thread-safe ring buffer (`MaxLlmCalls = 50`, `MaxShellCommands = 50`).
  - [x] Implement `TelemetryChatClient` (`DelegatingChatClient`) wrapping `IChatClient` to transparently intercept all LLM inference calls without requiring task metadata.
  - [x] Implement `TelemetryProcessRunner` decorator wrapping `IProcessRunner` to universally capture all process execution without requiring task metadata.
  - [x] Extend `IOllamaRouterGatewayService` with cluster latency checks and resident model VRAM percentage calculations.
  - [x] Redesign `/monitoring` with `ActiveOperationsHero` (live LLM inference + live shell command), `OllamaRouterClusterHealthCard`, `LlmCallsHistoryTable`, and `ShellOperationsFeed`.

- [x] **Step 11.20 (Live Operations Telemetry Refinement, Command Transparency & Context Sizing):**
  - [x] Add 500ms dynamic ticking timer in `ActiveOperationsHero.razor` computing live elapsed duration from `StartTime` when status is `Running`.
  - [x] Remove `animation: pulse` from `● Inferring` and `● Executing` badges in `ActiveOperationsHero.razor`.
  - [x] Instrument `NightCodeForgeContainerExecutor.ExecuteAsync` to record each real executing command (`dotnet build`, `dotnet test`, etc.) to `IOperationsTelemetryService`.
  - [x] Suppress outer persistent interactive shell session wrapper from hero active shell card.
  - [x] Implement full input messages token estimation in `TelemetryChatClient.cs` and capture `response.Usage.InputTokenCount`.
  - [x] Display `Context: {N} tokens` in `ActiveOperationsHero`, `LlmCallsHistoryTable`, and `InferenceInspectionModal`.

### Sandboxing, Concurrency & Bug Fixes
- [x] **Step 11.21 (Dynamic Tool Timeouts, Container ICU & User Permissions, and Review Rejection Test Mandate):**
  - [x] Update `CanonicalTools.bash` timeout calculation to $\max(300\text{s}, \text{buildTimeout} + \text{testTimeout})$.
  - [x] Update `DefaultAgentBaseDockerfile` to install `libicu-dev`, `locales`, and configure `en_US.UTF-8` and `fr_FR.UTF-8` locales.
  - [x] Set `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=0`, `LANG=en_US.UTF-8`, `LC_ALL=en_US.UTF-8` in `NightCodeForgeContainerExecutor.ExecuteAsync`.
  - [x] Implement host user/group discovery capturing `$(id -u):$(id -g)` once and caching in `ContainerExecutorOptions.UserUidGid`.
  - [x] Update `BuildDockerRunArgs` and `BuildProcessStartSpec` in `NightCodeForgeContainerExecutor.cs` to pass `--user <uid>:<gid>`.
  - [x] Configure container environment `$HOME` and relocate shared package caches (`/cache/nuget` with `NUGET_PACKAGES=/cache/nuget`) ensuring zero-redownload parity for non-root UIDs.
  - [x] Update `StandardWorkflowDefinitions.cs` review stage directive requiring automated unit/integration tests for each bug upon rejection.
  - [x] Update `CrucibleAgentHarness.cs` review and implementation loopback directives to enforce the bug regression test mandate.

- [x] **Step 11.22 (Container Git Worktree Relative Paths & Cross-Environment Portability):**
  - [x] Enforce bidirectional relative worktree pointers in `GitWorkspaceManager` (`../{cloneDir}/.git/worktrees/task-{id}` forward and `../../../task-{id}/.git` reverse).
  - [x] Ensure all worktree `.git` file I/O operations resolve Windows WSL UNC paths via `ResolveHostAccessiblePath(path)`.
  - [x] Add `EnsureWorktreeRelativePathsAsync(Workspace workspace, int taskId)` to `IGitWorkspaceManager` and `GitWorkspaceManager`.
  - [x] Configure `worktree.useRelativePaths = true` on the canonical repository.
  - [x] Enforce relative normalization unconditionally in `EnsureWorktreeAsync`, even when `isWorktreeRegistered == true`.
  - [x] Integrate worktree relative path verification into `ExecutionEnvironmentProvider` and container pre-flight.
  - [x] Update `StartupRecoveryService` to migrate legacy absolute worktree pointers on startup.
  - [x] Author unit tests in `GitWorkspaceManagerTests` verifying relative forward/reverse pointers, UNC path resolution, idempotency, and clean Git CLI execution.

- [x] **Step 11.23 (Backlog Task Rejection Lifecycle, Kanban State Hygiene & Shell UI Polish):**
  - [x] Add `RejectTaskAsync` to `ITaskOrchestrator` and `ITaskMutationService` enabling rejection of non-terminal backlog tasks with immutable audit history, DevQueue/Hangfire job cancellation, and markdown synchronization.
  - [x] Add `🗑️ Reject Task` action buttons in `TaskDetailDrawer.razor`, `TaskDetail.razor`, and `KanbanCard.razor`.
  - [x] Fix Priority filter chip text color in `app.css` to render high-contrast white text (`#ffffff` / `var(--text-primary)`) on dark surfaces.
  - [x] Extract `BacklogStatusClassifier` in `NightCodeForge.Web.Services` ensuring unstarted `Open` tasks (`!t.HasExecutionRun`) remain in Column 2 ("Open (Backlog)") and never in "In-Flight".
  - [x] Remove preemptive `CurrentStageId` initialization to `"task-review"` for unstarted tasks in `TaskMarkdownSyncService.cs` and `TriageService.cs`.
  - [x] Fix sidebar collapse styling in `app.css` and `NavMenu.razor` hiding `.brand-text`, centering icons, and keeping `.sidebar-toggle-btn` visible and clickable.
  - [x] Replace brand header emoji with vector `favicon.svg` and style `.brand-favicon` cleanly at $32\times 32\text{px}$.
  - [x] Author unit tests in `BacklogStatusClassifierTests` and `TaskOrchestratorRejectionTests`.

- [x] **Step 11.24 (Fine-Grained Workspace Concurrency & Non-Blocking Git Merge Operations):**
  - [x] Decouple task execution semaphore (`taskSem`) from workspace active reader count in `WorkspaceLockProvider`.
  - [x] Ensure `AcquireTaskLockAsync` maintains task-level execution exclusivity without blocking canonical `AcquireLockAsync`.
  - [x] Keep atomic workspace lock on canonical Git operations (`CheckoutTaskBranchAsync`, `SquashAndMergeAsync`, mirror push/pull) lasting $< 500\text{ms}$.
  - [x] Enable immediate Review Room Squash & Merge while background tasks actively infer on the GPU.

- [x] **Step 11.25 (Autonomous Git Conflict Management, Baseline Synchronization & Re-Review Lifecycle):**
  - [x] Implement `SyncFromBaseBranchAsync` on `IGitWorkspaceManager` and `GitWorkspaceManager` performing worktree merge of `baseBranch` with conflict detection.
  - [x] Implement `CheckMergeableAsync` on `IGitWorkspaceManager` and `GitWorkspaceManager` performing non-destructive `git merge-tree` preview.
  - [x] Update `SquashAndMergeAsync` with atomic rollback (`git reset --hard HEAD` on the canonical clone; no `git clean`) throwing `MergeConflictException`, plus bounded host push-race retry (`MirrorPushRejectedException`).
  - [x] Gate 2 re-runs deterministic build/test verification when the base merge brought new changes; conflict resolution has a bounded retry budget with human escalation and a deterministic `ConflictResolutionVerifier` (orchestrator-owned merge commit).
  - [x] Gate 1: Synchronize task feature branch from latest base branch at start of Stage 2 (`PreImplementationBaseline`).
  - [x] Gate 2: Verify mergeability prior to setting `Ready` state; route to conflict resolution if conflicts exist.
  - [x] Gate 3: Catch `MergeConflictException` in `CompleteTaskAndCascadeInternalAsync` and trigger automated conflict resolution.
  - [x] Implement `InitiateConflictResolutionAsync` in `TaskOrchestrator` routing task back to Implementation Agent with conflict metadata.
  - [x] Update `StandardWorkflowDefinitions` and `TaskOrchestrator` to inject conflict resolution directives and file lists into implementation prompt when conflicts exist.
  - [x] Display "Conflict Resolved by Agent" warning banner in `Review.razor` when `HasResolvedConflict` is true.
  - [x] Handle `MergeConflictException` cleanly in `ApproveMergeModal.razor` with informative feedback.

- [x] **Step 11.26 (Container Reuse Validation & Task Lifecycle Sandbox Cleanup):**
  - [x] Enhance `EnsureContainerRunning` in `NightCodeForgeContainerExecutor` to inspect all mount destinations and RW modes against `BuildVolumeMounts(options)`, recreating containers on mount or image drift.
  - [x] Add `CleanupTaskContainerAsync` and `CleanupWorkspaceContainersAsync` to `IExecutionEnvironmentProvider` and `ExecutionEnvironmentProvider`.
  - [x] Hook container teardown into `TaskOrchestrator` on task squash-merge (`Closed`), task rejection (`Rejected`), and task deletion.
  - [x] Implement orphan container reconciliation sweep in `StartupRecoveryService` and `GitSyncService` to reap running containers belonging to closed/missing tasks.
  - [x] Author unit and integration tests verifying mount drift detection, container recreation, and lifecycle cleanup.

- [x] **Step 11.27 (Stage-Priority Inference Queue Scheduling & Conflict Resolution Lifecycle Hardening):**
  - [x] Add `HangfireQueues.LlmCodeReview`, `HangfireQueues.LlmImplementation`, `HangfireQueues.LlmTaskReview` and configure `NCF-LLM-Inference-Worker` polling sequence (`LlmUrgent` -> `LlmCodeReview` -> `LlmImplementation` -> `LlmTaskReview` -> `LlmInference`).
  - [x] Update `ITaskJobQueue` with `EnqueueStage(taskId, stageId, priority)` and update all dispatchers across `TaskOrchestrator`, `CreateTask.razor`, and `DevQueueService`.
  - [x] Update `DevQueueService` snapshot and re-ordering logic to prioritize by stage tier first, then task priority (P1 -> P5), then FIFO.
  - [x] Inject `IExecutionEnvironmentProvider` into `ConflictResolutionVerifier` and execute `workspace.BuildCommand` deterministically; fail fast without creating merge commit on compiler errors.
  - [x] Prepend conflict resolution mandate block at the very top of the prompt in `DefaultBootstrapPromptBuilder.cs` with explicit instructions on constructor/interface reconciliation and compiler diagnostic injection.
  - [x] Enforce mandatory full pipeline re-traversal (`PostImplementationGates` -> `CodeReviewAndFix` -> `PostReviewVerification` -> Gate 2) after conflict resolution.
  - [x] Restrict `TaskReviewService.GetPendingReviewsAsync` strictly to `Status == TaskOverallStatus.Ready` (eliminating `Implemented` and `Reviewed` tasks).
  - [x] Restrict Review Room actions (`Approve & Merge`, `Request Changes`) and `Autonomous Conflict Resolution Completed` banner strictly to `Ready` status.
  - [x] Author unit tests in `HangfireQueuePriorityTests`, `ConflictResolutionVerifierTests`, `DefaultBootstrapPromptBuilderTests`, and `TaskReviewServiceTests`.

- [x] **Step 11.35 (OpenAI-Compatible LLM Provider Integration & Explicit Model Allowlist):**
  - [x] Add `LlmProviderType.OpenAiCompatible` to `NightCodeForge.Core.Domain.LlmProviderType`.
  - [x] Implement `OpenAiAllowedModel` and `OpenAiCompatibleOptions` with mandatory model allowlist and explicit `ContextWindowTokens` configuration.
  - [x] Implement `ModelNotAllowedException` domain exception throwing hard errors on unlisted model usage.
  - [x] Update `ModelCapabilityResolver` to resolve context sizes directly from `AllowedModels` without network discovery.
  - [x] Implement OpenAI-compatible `IChatClient` factory with Bearer token authentication, standard function calling, and suppression of Ollama-specific headers.
  - [x] Update `Settings.razor` with `OpenAI Compatible` toggle, API key field, allowed models table editor with context preset chips (32k, 64k, 128k, 200k), and allowed-model dropdown filtering.
  - [x] Add "Test Connection & Verify Models" probe comparing `/v1/models` against configured allowlist.
  - [x] Author unit tests in `NightCodeForge.Agents.Tests` and component tests in `NightCodeForge.Web.Tests`.

- [x] **Step 11.36 (Unified In-Place Conversation Resumption on Global Pause/Resume & Crash Recovery):**
  - [x] Add `GetResumableConversationAsync` and trailing unanswered tool turn sanitization to `ITaskRepository` and `EfCoreTaskRepository`.
  - [x] Update `EfCoreTaskRepository.ResumeConversationAsync` to clear `CompletedAt` and `Summary` when resuming a conversation.
  - [x] Update `CrucibleAgentHarness.RunStageAsync` to resume `StageExecutionStatus.Interrupted` conversations in-place, rehydrate `chatHistory` from `ConversationHistorySerializer.Serialize(conversation.Turns)` when `SerializedStateJson` is empty, populate `writtenToolCallIds`, and skip synthetic priming on resumed conversations.
  - [x] Update `CrucibleAgentHarness.SuspendOnPauseAsync` to sanitize trailing unanswered non-`ask` tool turns in SQLite on pause.
  - [x] Update `StartupRecoveryService.ReconcileWorkspacesAsync` to include `StageExecutionStatus.Interrupted` in active conversation lookup, transition crashed `Running` conversations to `StageExecutionStatus.Interrupted` (instead of `Failed`), and avoid duplicate recovery notices.
  - [x] Update `TaskOrchestrator` (`ProcessTaskAsync`, `RestartTaskPipelineAsync`, `CancelJobAsync`) to preserve recovery state across pause/resume and supersede/cancel `Interrupted` conversations on manual restart or cancellation.
  - [x] Update `StageRunSelector.razor` and `PipelineStepper.razor` to render pause/interrupted badges for `StageExecutionStatus.Interrupted`.
  - [x] Update and add tests in `CrucibleAgentHarnessPauseTests`, `TaskOrchestratorPauseTests`, `ResilientCrashRecoveryTests`, and Web tests.

- [x] **Step 11.38A (Pre-Refactoring Characterization Tests & Constructor Parameter Ceiling Guard):**
  - [x] Add outer `RunStageAsync` process lifecycle, config parsing, path resolution, cancellation, error handling, and host RPC characterization tests for `AcpAgentHarness` and `PiRpcAgentHarness`.
  - [x] Add characterization tests for shared `CrucibleAgentHarness` and `IdeationService` skills catalog injection, dynamic context window discovery, and read-only tool scoping.
  - [x] Add `ConstructorParameterCeilingTests` enforcing `<= 10` constructor parameters across all solution assemblies with an explicit, shrinking allowlist for the 6 legacy classes.

- [x] **Step 11.39A (Reusable LLM-Free Playwright E2E Host Fixture & Core Backlog Baseline Tests):**
  - [x] Implement `PlaywrightWebHostFixture` (`[Collection("PlaywrightUiE2E")]`) booting `NightCodeForge.Web` on an isolated port + temp SQLite DB with `SeedDatabaseAsync` / `QueryDatabaseAsync` and zero LLM calls.
  - [x] Tag deterministic browser E2E tests with `[Trait("Category", "E2E")]` (without `"Acceptance"`) so `dotnet test --filter "Category=E2E&Category!=Acceptance"` runs fast LLM-free Playwright tests.
  - [x] Implement `CoreBacklogAndNavigationE2ETests` covering Workspace Wizard & Switching, Home Dashboard & Pause/Resume toggle, Manual Task Creation (`/tasks/new`), Backlog Kanban/DAG, and `TaskDetail` page.

- [x] **Step 11.39B (Baseline Playwright E2E Tests for HITL Question Inbox, Review Room, Inspector & Settings):**
  - [x] Implement `HitlAndObservabilityE2ETests` covering Human Question Inbox batch answering (`/inbox`), Review Room Git branch diff rendering & task rejection (`/review/{taskId}`), Task Execution Inspector & Transcripts browser (`/inspector`, `/transcripts`), and Settings persistence (`/settings`).

- [x] **Step 11.40 (Bash Timeout Escalation Ladder, In-Container Process Reaper, Stale Container Recycling & WSL2 Self-Healing):**
  - [x] Add `ProcessKillWhitelist` (defaulting to `["csnav"]`) and `PidsLimit` (defaulting to `4096`) to `ContainerExecutorOptions`, and include `--init` and `--pids-limit` in `BuildDockerRunArgs`.
  - [x] Implement Step 1 in-container process reaper (`SIGTERM` $\to$ 5s wait $\to$ `SIGKILL`) on `bash` timeout, preserving `PID 1`/`tail` and whitelisted processes and purging stale `index.lock` files.
  - [x] Implement Step 2 container liveness probe (5s timeout), container force-recreation (`docker rm -f` + `EnsureContainerRunning`), and probe retry (5s timeout).
  - [x] Implement Step 3 Windows-specific WSL2 shutdown escalation (`wsl --shutdown`), Docker daemon readiness check, and 30s probe retry.
  - [x] Expand `TaskContainerReaper` and lifecycle hooks to tear down containers for `Failed`, `Ready`, and `WaitingForHuman` tasks and evict idle workspace containers.
  - [x] Author unit tests in `NightCodeForge.Infrastructure.Tests` and `NightCodeForge.Core.Tests`.

- [x] **Step 11.37A (HTTP Transport Hardening, `ConnectionRefused` Classification & 5-Minute Outage Retry Policy):**
  - [x] Introduce `LlmRetryPolicyOptions` with 5-minute outage defaults (`MaxRetries = 20`, `BaseDelay = 1s`, `MaxDelay = 30s`, `MaxRetryDuration = 300s`) and add `MaxRetryDuration` support to `RetryPolicyOptions`.
  - [x] Add `RetryNotificationContext` and notification callback support to `TransientHttpErrorRetryHandler` and wire live `AgentActivityKind.Notice` broadcasting in the LLM chat client factories.
  - [x] Enforce HTTP `Retry-After` header parsing (delta seconds and date) on 429 and 503 responses in `TransientHttpErrorRetryHandler`.
  - [x] Remove `.AddTransientHttpErrorRetry()` from fast UI liveness and catalog probes (`ILlmGatewayService`, `ILlmModelCatalogService`) in `InferenceServiceCollectionExtensions`.
  - [x] Update `TransientErrorDetector` to classify `SocketError.ConnectionRefused`, `TryAgain`, `HostNotFound`, `NoData`, `OperationAborted`, and `Interrupted` as transient.
  - [x] Disable built-in `System.ClientModel` retries (`maxRetries: 0`) in `OpenAiCompatibleChatClientFactory`.
  - [x] Harden `SocketsHttpHandler` in `OllamaHttpConstants` / chat client factories with `ConnectTimeout = 10s`, OS-level TCP Keep-Alive via `ConnectCallback`, and `PooledConnectionIdleTimeout = 1m`.
  - [x] Retain targeted 15-minute `HttpClient.Timeout` (`RequestTimeoutMinutes`) across Ollama and OpenAI-compatible factories.
  - [x] Add and update unit tests in `NightCodeForge.Core.Tests` and `NightCodeForge.Agents.Tests` using `FakeTimeProvider` or fast retry options; verify all tests pass via `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.

- [x] **Step 11.38B (Shared Base Class for `AcpAgentHarness` & `PiRpcAgentHarness`):**
  - [x] Implement `ExternalProcessAgentHarnessBase` and refactor `AcpAgentHarness` and `PiRpcAgentHarness` to inherit from it.
  - [x] Extract ACP `fs/*` and `terminal/*` host RPC methods into `IAcpHostRpcHandler` (`AcpHostRpcHandler`).
  - [x] Reduce `AcpAgentHarness` constructor to `<= 8` parameters and remove it from `LegacyConstructorDebtAllowlist`.

- [x] **Step 11.38C (Shared Agent Session & Toolset Factorization for `CrucibleAgentHarness`, `IdeationService` & `CanonicalTools`):**
  - [x] Introduce `CanonicalToolScope` and `ICanonicalToolsetFactory`, reducing `CanonicalTools` constructor to `<= 8` parameters.
  - [x] Extract `IAgentWorkspaceContextService`, `IHarnessAgentFactory`, and `ICrucibleConversationCoordinator`.
  - [x] Refactor `CrucibleAgentHarness` (`23 -> <= 8` params) and `IdeationService` (`19 -> <= 8` params) to use the shared services and remove `CrucibleAgentHarness`, `IdeationService`, and `CanonicalTools` from `LegacyConstructorDebtAllowlist`.

- [x] **Step 11.38D (`TaskOrchestrator` & `StartupRecoveryService` Decomposition and Zero-Exception `<= 10` Constructor Parameter Enforcement):**
  - [x] Extract `ITaskWorkspacePreparer`, `ITaskMergeAndCascadeCoordinator`, and `ITaskLifecycleMutationCoordinator` from `TaskOrchestrator`, reducing its constructor from `19` to `<= 9` parameters.
  - [x] Extract `IWorkspaceGitRecoveryService` from `StartupRecoveryService` (`11 -> <= 8` params) and `IContainerEnvironmentFactory` from `ExecutionEnvironmentProvider` (`10 -> <= 5` params).
  - [x] Delete `LegacyConstructorDebtAllowlist` from `ConstructorParameterCeilingTests` so that zero classes in the solution exceed 10 constructor parameters.

- [x] **Step 11.41 (Task Review Specification Enforcement, Conversational Remediation & Unhandled Exception Shielding):**
  - [x] Remove naked `throw new WorkflowExecutionException` at `TaskOrchestrator.cs:1535`.
  - [x] Expose `int MaxRetries => WorkflowDefaults.DefaultMaxStageRetries;` on `IWorkflowStage` and track remediation attempts via `pipelineContext.IncrementRetry($"{stage.StageId}:missing-doc")`.
  - [x] Locate the latest stage conversation via `GetConversationsAsync`, inject a `StageTurnRole.User` remediation turn prompting the agent to edit `docs/tasks/*.md` or call `ask`, reopen the conversation as `StageExecutionStatus.Interrupted`, and populate `PipelineDataBagKeys.RecoveredSerializedMemory` (with fallback when no conversation record exists).
  - [x] Re-enter stage execution in-process (`isResumedRun = true`, `continue`), resuming the conversation with all preceding turns preserved and clearing `task.InterruptedStageId` upon consumption.
  - [x] When `remediationAttempt > effectiveMaxRetries`, mark the latest stage conversation as `StageExecutionStatus.Failed`, clear premature `ApprovedPlan` / `StageSummary` entries, and route deterministically through `HandleStageFatalFailureAsync`.
  - [x] Harden `CrucibleAgentHarness.BuildTaskReviewDirective()` and `StandardWorkflowDefinitions.cs` against conversational plain-text questions.
  - [x] Author unit tests in `NightCodeForge.Core.Tests` and update the 3 existing `WorkflowExecutionException` tests in `WorkflowSpecIntegrationTests.cs` (`NightCodeForge.Agents.Tests`).

- [x] **Step 11.42 (Crucible Harness False-Completion Prevention, In-Session Conversational Continuation & Stage Artifact Gates):**
  - [x] Implement `InterruptedGenerationDetector` in `NightCodeForge.Agents` to reliably identify truncated trailing markdown fences, backticks, bullet items, and unclosed tool tags.
  - [x] Implement the in-harness truncated-stream continuation loop in `CrucibleAgentHarness` (governed by `MaxConsecutiveTruncationNudges = 3`, reset on tool calls), calling `FlushTurnToHistory()`, updating `historySnapshot`, and recreating the MAF `AgentSession` before each continuation pass.
  - [x] Add `.scratch/**` and `docs/transcripts/**` exclusions to `GitDiffConstants.ExclusionPathspecs` and implement the harness-agnostic `Implementation` non-scratch diff gate in `TaskOrchestrator` (`implementation:empty-diff`), sharing the conversational remediation helper with Step 11.41's `TaskReview` gate.
  - [x] Update `TestOrchestratorBuilder.CreateDefaultGitWorkspaceManager()` to return a non-empty default diff stat matching `FakeGitWorkspaceManager`.
  - [x] Update rules and implementation directives in `PromptPrefixStabilizer` and `CrucibleAgentHarness.BuildImplementationDirective()` instructing models not to stop after intermediate planning monologues.
  - [x] Author unit tests in `NightCodeForge.Agents.Tests` (for mid-thought stream continuation and circuit breaking) and `NightCodeForge.Core.Tests` (for orchestrator-level `Implementation` empty-diff conversational remediation and retry exhaustion).
  - [x] Verify all tests pass via `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.

- [x] **Step 11.43A (`Pmad.AI` 0.0.2 Upgrade & `ReadOnlyCommandValidator` Guardrail Migration):**
  - [x] Add `Pmad.AI` (`0.0.2`) package reference in `src/NightCodeForge.Agents/NightCodeForge.Agents.csproj`.
  - [x] Replace the custom in-repo `ReadOnlyCommandValidator` implementation with `Pmad.AI.Guardrails.ReadOnlyCommandValidator` configured with NightCodeForge's `AllowedBinaries` and `csnav` `CommandValidationRule` (allowing read-only `csnav` subcommands and `server status|start|reload`, while blocking `skills` and `server stop`).
  - [x] Wire `CanonicalTools.BashAsync` to validate read-only commands via the configured `Pmad.AI` validator and return `[READ-ONLY VIOLATION]: {reason}` when disallowed.
  - [x] Update and expand `ReadOnlyCommandValidatorTests` in `tests/NightCodeForge.Agents.Tests` to cover `Pmad.AI` 0.0.2 hardened rules (`git` flags/branch/tag/remote mutations, `find -exec`/`-delete`, `rg --pre`, `sed -i`, `csnav skills`/`server stop`, variable expansion, and process substitution).
  - [x] Verify all non-E2E tests pass via `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.

- [x] **Step 11.43B (`Pmad.AI` `LenientToolDispatcher` & Delegating Chat Client Migration):**
  - [x] Prerequisite `Pmad.AI` `0.0.3` changes completed: transparent `LenientAIFunction` exception propagation and full schema-driven in-flight JSON normalization in `LenientToolDispatcher.NormalizeCall` (`#42` integer coercion, scalar array element coercion, top-level JSON array mapping, null-key alias fallback, and nested schema normalization).
  - [x] Upgrade `Pmad.AI` package reference in `src/NightCodeForge.Agents/NightCodeForge.Agents.csproj` from `0.0.2` to `0.0.3`.
  - [x] Create NightCodeForge's declarative `ToolDispatcherConfiguration` builder covering all canonical tools, backlog mutation tools, parameter aliases, nested collection aliases, computed parameters, propagated parameters, and dropped-tool shell translations (`list_dir`, `grep_search`, `get_file_outline`, `find_files`).
  - [x] Refactor `CanonicalAIFunctionFactory` and `CanonicalToolsetFactory` to return standard unwrapped `AIFunction` instances (removing NightCodeForge's private `LenientAIFunction` and duplicate tool handler lambdas) and register them with `Pmad.AI.Tools.LenientToolDispatcher` for schema inspection; return model-visible `"Error: ..."` strings from `CanonicalTools` for recoverable domain errors (`EditAsync` and `TaskCannotBeModifiedException`).
  - [x] Delete legacy in-repo `Dispatcher/LenientToolDispatcher.Backlog.cs`, `Dispatcher/ToolDefinition.cs`, and `Inference/LenientToolCallChatClient.cs`, and replace `Dispatcher/LenientToolDispatcher.cs` with `Pmad.AI.Tools.LenientToolDispatcher`.
  - [x] Wire `LenientToolDispatchChatClient` into the `IChatClient` pipeline in `HarnessAgentFactory` immediately above `baseClient` and below `ThinkingAndActivityTracingChatClient` (serving both `CrucibleAgentHarness` and `IdeationService`).
  - [x] Update and expand `LenientToolDispatcherTests`, `BacklogToolWiringTests`, `CanonicalAIFunctionFactoryTests`, `CanonicalToolsetFactoryTests`, `HarnessAgentFactoryTests`, `IdeationServiceTests`, and `LenientToolDispatchChatClient` pipeline tests in `tests/NightCodeForge.Agents.Tests`.
  - [x] Verify all non-E2E tests pass via `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.

- [x] **Step 11.44 (`web_search` Result Size Capping with `/tmp` Offload, Timeout Classification & 30-Minute Single-Timeout-Retry Policy):**
  - [x] Add `MaxWebSearchResultInlineChars` (`3_000`) and `MaxWebSearchTotalInlineChars` (`12_000`) constants and update `CanonicalTools.WebSearchAsync` to cap inline results and offload full untruncated search results to `/tmp/web-search-*.md` with 1-indexed line ranges readable via `read` and `bash`.
  - [x] Update `LlmRetryPolicyOptions` defaults to `MaxRetryDuration = 30 minutes` (`1800s`) and `MaxTimeoutRetries = 1`, and add `MaxTimeoutRetries` and `PerAttemptTimeout` to `RetryPolicyOptions`.
  - [x] Update `TransientHttpErrorRetryHandler`, `OllamaChatClientFactory`, and `OpenAiCompatibleChatClientFactory` so per-attempt timeouts (15m default) are enforced per attempt and retried at most once (`MaxTimeoutRetries = 1`) within the 30-minute retry window.
  - [x] Update `TransientErrorDetector` (`IsHttpTimeout`, `IsTransient`, `HasNonRetryableMarkerOrCancellation`) to distinguish `HttpClient.Timeout` (`TaskCanceledException` $\to$ `TimeoutException`) from caller cancellation.
  - [x] Update `HttpErrorDetailHelper.FormatLlmInvocationError`, `TelemetryChatClient`, `CrucibleAgentHarness`, `IdeationService`, and `TaskOrchestrator` so LLM request timeouts are reported as `Failed` with a clear timeout diagnostic rather than `Cancelled` (`"Stage cancelled"`).
  - [x] Add unit tests in `NightCodeForge.Core.Tests` and `NightCodeForge.Agents.Tests` covering `web_search` capping and `/tmp` offload, single-retry-on-timeout behavior, 30-minute retry window, and timeout error reporting; verify all non-E2E tests pass via `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.

- [x] **Step 11.45 (Measured-Token Compaction Trigger, `Pmad.AI` Next-Turn Token Estimation & Non-Retryable Template Error Guard):**
  - [x] Capture server-measured `InputTokenCount` (`prompt_eval_count`), `OutputTokenCount` (`eval_count`), and sent message count on each completed LLM call in `ThinkingAndActivityTracingChatClient` and feed them into `PiStyleCrucibleCompactionStrategy`.
  - [x] Integrate `Pmad.AI.Tokens.HeuristicTokenEstimator` (`Qwen`, `Gemma`, `Default`) for estimating message/group token counts (including text, reasoning traces, tool calls, and tool results) in `PiStyleCrucibleCompactionStrategy` and `TelemetryChatClient`.
  - [x] Update `PiStyleCrucibleCompactionStrategy` (`ShouldCompact` and `CompactCoreAsync`) to project the next request's prompt token count from `LastMeasuredInputTokens + LastMeasuredOutputTokens + EstimatedNewMessageTokens` (with full-history `HeuristicTokenEstimator` fallback and post-compaction baseline reset) and trigger compaction before the next message reaches the limit.
  - [x] Use model-calibrated `HeuristicTokenEstimator` group token counts for anchor budget, keep-recent window slicing, and debounce calculations in `PiStyleCrucibleCompactionStrategy`, and bypass debounce when projected tokens reach the emergency/context ceiling.
  - [x] Distinguish `"GatewayDiscovery"` from `"AgentProfile"` in `HarnessAgentFactory` / `ModelCapabilityResolver` when resolving context window tokens.
  - [x] Guard `TransientHttpErrorRetryHandler` against retrying deterministic `HTTP 500` chat prompt/template errors (`"no user query found in messages"`, `"chat prompt error"`).
  - [x] Add unit tests in `NightCodeForge.Agents.Tests` and `NightCodeForge.Core.Tests` covering measured-token + `Pmad.AI` delta compaction triggering, streaming/non-streaming usage capture, baseline reset after compaction, and fast-fail on deterministic template errors; verify all non-E2E tests pass via `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.

- [x] **Step 11.46 (Live Question Inbox & Review Room Badge Synchronization):**
  - [x] Add `PendingReviewCount` to `WorkerStatusSnapshot` and `UpdatePendingReviews(int count)` to `WorkerStateService`, and render `.nav-badge` on the **Review Room** sidebar entry in `NavMenu.razor` when `PendingReviewCount > 0`.
  - [x] Hydrate `PendingQuestionCount` and `PendingReviewCount` on `MainLayout.razor` initialization and tab foregrounding, and synchronize both counts in real time whenever questions are raised (`ask`), answered, or skipped, and whenever tasks enter or leave `Ready` (Gate 2 completion, Approve & Merge, Request Changes, Reject, Cancel, Restart, or manual mutation).
  - [x] Mark pending questions as `QuestionStatus.Skipped` on task rejection (`RejectTaskAsync`) and cancellation (`ProcessTaskAsync`), preserve global `PendingQuestionCount` when workspace filtering is toggled in `Inbox.razor`, and auto-reload `Inbox.razor` and `Review.razor` when counts change.
  - [x] Add unit and bUnit component tests in `NightCodeForge.Core.Tests` and `NightCodeForge.Web.Tests`.

- [x] **Step 11.47 (Compaction Checkpoint Persistence, `< 64k` Cold-Resume & Compaction Ceiling, 10m/30m Timeout Retry & Global Correlation Telemetry):**
  - [x] Persist compaction checkpoints as `StageTurnRole.Optimization` turns in `ConversationTurns` and update `ConversationHistorySerializer.Serialize` and `CrucibleConversationCoordinator.ResolveSerializedState` so pause/resume, human clarification (`ask`), remediation, and crash recovery preserve compacted history without resurrecting pre-compaction turns.
  - [x] Enforce a `< 64k` token (`65,536`) ceiling on post-compaction context size, bound the compaction summarizer `<conversation>` prompt to `< 64k` tokens, and trigger compaction on session resumption whenever the restored history is `>= 64k` tokens (while keeping normal warm-cache `ContextWindowTokens > 200k` untouched).
  - [x] Change `LlmProviderOptions.RequestTimeoutMinutes` default from `15` to `10` minutes and `LlmRetryPolicyOptions.DefaultLlmMaxTimeoutRetries` from `1` to `3` (within the 30-minute `MaxRetryDuration`) to enable `OllamaRouter` repeated-failure Cloud overflow.
  - [x] Add global HTTP retry telemetry on `IOperationsTelemetryService` correlated via `LlmCorrelationHeaders` (`X-NCF-Session-Id`, `X-NCF-Task-Id`, `X-NCF-Stage-Id`) in `LlmChatClientFactoryBase.BroadcastRetryNoticeAsync` (without `AsyncLocal`) and surface retry attempt/reason in `ActiveOperationsHero.razor` and `InferenceInspectionModal.razor`.
  - [x] Update `TelemetryChatClient.ExtractPromptPreview` to show the latest active turn at the tail of `messages` instead of stale `[CONTEXT COMPACTION CHECKPOINT]` messages, prefix compaction summarization calls with `"[Context Compaction Summarizer]"`, inject `ILogger` into `PiStyleCrucibleCompactionStrategy`, broadcast compaction activity notices, and accumulate cumulative `PromptTokens`/`CompletionTokens` across streaming tool loops in `CrucibleAgentHarness`.
  - [x] Add unit and integration tests in `NightCodeForge.Core.Tests`, `NightCodeForge.Agents.Tests`, and `NightCodeForge.Web.Tests`, and verify all non-E2E tests pass via `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.

- [x] **Step 11.48 (Large-Context Timeout KV-Cache Compaction Recovery — Pre-Abandonment Compaction):**
  - [x] Add `EnableTimeoutRecoveryCompaction` (default: `true`) and `LargeContextTimeoutRecoveryThresholdTokens` (default: `100_000`) to `CrucibleCompactionOptions`.
  - [x] Expose an emergency compaction entry point in `PiStyleCrucibleCompactionStrategy` with automatic fallback to `GenerateDeterministicSummary` if the summarizer client times out or fails.
  - [x] Implement pre-abandonment timeout recovery in `CrucibleAgentHarness` for both streaming and non-streaming loops before `FailAsync`, validating HTTP timeout, context size $\ge 100\text{k}$ tokens, and single-attempt guard per turn.
  - [x] On successful compaction, update `chatHistory`, persist the compaction checkpoint turn in `ConversationTurns`, reset outage timestamps and timeout retry counters, broadcast notice telemetry, and resume the agent loop.
  - [x] On compaction failure or subsequent timeout, fail fast with `FailAsync` without infinite loops.
  - [x] Author unit tests in `NightCodeForge.Agents.Tests` covering threshold gating, successful recovery and resumption, deterministic fallback, compaction failure escalation, and post-compaction timeout fail-fast behavior.
  - [x] Verify all non-E2E tests pass via `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.

- [x] **Step 11.49 (Two-Phase Streaming Idle Watchdog, Output Token Cap & Mid-Stream Timeout Diagnostics):**
  - [x] Add `StreamIdleTimeoutSeconds` (default `300` / 5 minutes) and update `DefaultMaxOutputTokens` to `16384` on `LlmProviderOptions`; add `StreamIdleTimeout` (`5 minutes` default) to `LlmRetryPolicyOptions`.
  - [x] Wire `ChatOptions.MaxOutputTokens` (`num_predict` / `max_tokens`) across `OllamaCapabilityResolver`, `OpenAiCapabilityResolver`, `HarnessAgentFactory` (with optional `AgentProfile.MaxOutputTokens` override), and `PiStyleCrucibleCompactionStrategy`.
  - [x] Implement the `TimeProvider`-driven two-phase streaming watchdog (10-minute `FirstTokenTimeout` for the first chunk, 5-minute sliding `StreamIdleTimeout` for subsequent chunks) with immediate enumerator disposal on timeout so `OllamaSharp`'s token-less `ReadLineAsync()` is deterministically unblocked.
  - [x] Enrich streaming timeout and premature stream-abort exceptions with `TimeoutPhase`, elapsed duration, generated token count, and tok/s rate, and surface differentiated diagnostics in `TelemetryChatClient` and `HttpErrorDetailHelper`.
  - [x] Invoke `SanitizeInFlightTurns(chatHistory)` inside `CrucibleAgentHarness`'s streaming retry catch block before re-running the stream.
  - [x] Add fake-`HttpClient` (`HttpMessageHandler`) streaming integration tests with lower timeout ceilings covering all 4 streaming scenarios (slow first token within budget + long active stream beyond `FirstTokenTimeout`, first-token timeout, mid-stream pause within budget, and mid-stream pause exceeding `StreamIdleTimeout` unblocking `OllamaSharp.ReadLineAsync()`) plus outbound `"num_predict"` payload verification.
  - [x] Add unit tests in `NightCodeForge.Agents.Tests` and `NightCodeForge.Core.Tests` covering default 10m/5m ceilings with `FakeTimeProvider`, `MaxOutputTokens` resolution precedence, mid-stream retry sanitization, and differentiated timeout messages.
  - [x] Verify all non-E2E tests pass via `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.

- [x] **Step 11.49C (Streaming Tool-Call Delta Telemetry (`OpenAI`) & 10-Minute `StreamIdleTimeoutMinutes` for Ollama Native Buffering):**
  - [x] Update `LlmProviderOptions.DefaultStreamIdleTimeoutMinutes` and `LlmRetryPolicyOptions.DefaultStreamIdleTimeoutMinutes` from `5` to `10` minutes.
  - [x] Extract live tool-call argument deltas from `OpenAI.Chat.StreamingChatCompletionUpdate.ToolCallUpdates` in `TelemetryChatClient.GetStreamingResponseAsync` and update `HasNonEmptyStreamContent`.
  - [x] Prevent token double-counting when `OpenAIChatClient` emits the final synthesized `FunctionCallContent` at stream completion while replacing raw JSON fragments in `CompletionPreview` with the formatted tool call preview.
  - [x] Add unit tests in `TelemetryChatClientTests` verifying live token increments across `StreamingChatCompletionUpdate.ToolCallUpdates` chunks and deduplication on the final `FunctionCallContent` update.
  - [x] Verify all non-E2E tests pass via `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.

- [x] **Step 11.50 (TaskDiskSyncCoordinator & Markdown Sync Performance Hardening — $O(N^2) \to O(N)$ In-Memory Indexing, Hash Diffing & WSL UNC Parallelism):**
  - [x] Implement upfront directory indexing in `TaskMarkdownSyncService.cs` (`DirectoryTaskIndex` / snapshot).
  - [x] Refactor `SyncAllTasksToDiskAsync` and `SyncAllTasksFromDiskAsync` to resolve filenames and detect duplicate/stale files in $O(1)$ from the index.
  - [x] Implement write-skipping when generated markdown hash matches the existing index hash for both primary and clone targets.
  - [x] Parallelize remote WSL clone directory reading with bounded concurrency (`Parallel.ForEachAsync`).
  - [x] Refactor workspace startup sync loop in `Program.cs` to run concurrently with `Task.WhenAll`.
  - [x] Ensure all unit tests in `NightCodeForge.Core.Tests` and `NightCodeForge.Web.Tests` pass.
  - [x] Verify test suite passes with `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.

- [x] **Step 11.51 (Remove Implicit Sequential Dependencies in `propose_tasks`):**
  - [x] Remove implicit `i - 1` / `previousTaskId` dependency chaining from `BacklogManagementToolModule.ProposeTasksAsync`, `BacklogMutationToolService.ProposeTasksAsync` / `ResolveProposalDependencies`, and `IdeationService.ParseProposals`.
  - [x] Update the Ideation system prompt in `IdeationService` to reflect that intra-batch tasks are independent unless explicitly linked.
  - [x] Update/add unit tests in `NightCodeForge.Agents.Tests` (`BacklogMutationToolServiceTests.cs`, `BacklogManagementToolModuleTests.cs`, `IdeationServiceTests.cs`) and verify all non-E2E tests pass via `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.

- [x] **Step 11.52 (Synchronize Ideation Proposal View When Agent Updates Proposed Tasks):**
  - [x] Update `IdeationProposalViewModel.FromProposal` and `IdeationProposalViewModel.SyncFromTask` in `IdeationSessionState.cs` so `SyncFromTask` runs authoritatively after initial `proposal.AttachmentIds` mapping, clears `DependsOnTitles`, and replaces `SelectedDependencyIds` and `SelectedAttachmentIds` from the persisted `ForgeTask`.
  - [x] Ensure `Ideation.razor` (both `ToolCallCompleted` and `IdeationStreamUpdateKind.Completed`) and `IdeationSessionState.SyncProposalsWithWorkspaceTasks` reflect agent backlog mutations without re-injecting stale dependencies or re-adding cancelled/rejected proposals.
  - [x] Add unit tests in `NightCodeForge.Web.Tests` (`IdeationSessionStateTests.cs`) and verify all non-E2E tests pass via `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.

- [x] **Step 11.53 (Schedule `Open` Task When Blocking Dependencies Are Removed):**
  - [x] Add `ITaskJobQueue.IsJobActive` (checking `Enqueued`, `Scheduled`, `Processing`, `Awaiting` states in `HangfireTaskJobQueue`) and clear stale `LastHangfireJobId` on early exit at `EnsureReadyForExecutionAsync`.
  - [x] Add `ITaskOrchestrator.TryScheduleOpenTaskIfReadyAsync` verifying `Open` status, `!IsWaitingForHuman`, `!HasExecutionRun`, closed prerequisites across both `_taskRepository` and `_dependencyStore`, and `!IsJobActive(task.LastHangfireJobId)`.
  - [x] Invoke it from both `TaskMutationService.UpdateDependenciesAsync` and `BacklogMutationToolService.EditTaskAsync` after dependency updates while keeping `BacklogMutationToolService` within the `<= 10` constructor parameter ceiling (`ConstructorParameterCeilingTests`).
  - [x] Add unit tests in `NightCodeForge.Core.Tests`, `NightCodeForge.Infrastructure.Tests`, `NightCodeForge.Web.Tests`, and `NightCodeForge.Agents.Tests`, and verify all non-E2E tests pass via `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.

- [x] **Step 11.54 (Store OpenAI-Compatible & Ollama Cloud Search API Keys in OS Keyring via `Pmad.KeySharp`):**
  - [x] Define `IApiKeySecretStore` and `SecretStoreException` in `NightCodeForge.Core` and implement the `Pmad.KeySharp`-backed singleton store in `NightCodeForge.Infrastructure` with normalized endpoint keys, Ollama Cloud Search coordinates, thread-safe caching, change notifications, `Keyring.IsAvailable()` / headless read fallback, and fail-fast domain exceptions.
  - [x] Remove `ApiKey` from `OpenAiCompatibleOptions` and `WebSearchSettings`, scrub legacy `"ApiKey"` entries in `LlmConfigurationWriter` and `WebSearchSettingsService`, and emit redacted startup/load warnings when legacy plaintext keys remain.
  - [x] Update `OpenAiCompatibleChatClientFactory`, `OpenAiCompatibleModelCatalogService`, `OllamaWebSearchService`, and `CompanionEndpoints` (`/api/companion/config`) to resolve keys via `IApiKeySecretStore`.
  - [x] Update `OllamaRouterGatewayCard.razor` & `WebSearchSettingsTab.razor` (via extracted presentation helpers) to use write-only credential UX, status badges, preserve-on-blank Save, explicit Clear, and Air-Gapped mode lockdown, plus update `docs/CRUCIBLE.md`.
  - [x] Add isolated `Pmad.KeySharp` integration tests and unit/component tests across `Core.Tests`, `Infrastructure.Tests`, `Agents.Tests`, and `Web.Tests`, and verify `ConstructorParameterCeilingTests` and all tests pass.

- [x] **Step 11.55 (Benchmark Verification Environment Parity, .NET SDK Resilience & Vitest Matching):**
  - [x] Configure `core.longpaths true` in `BenchmarkWorkspaceManager.ProvisionAsync` before `git checkout --detach FETCH_HEAD`.
  - [x] Support deterministic per-stack dependency provisioning / container parity for Python, Node (JS/TS), and Rust (with `$HOME/.cargo/bin` on default `PATH`) without contaminating `model_patch`.
  - [x] Add `.NET` `global.json` SDK roll-forward resilience (`DotNetGlobalJsonResilienceScope`) for C# execution and verification without polluting `git diff` patches.
  - [x] Support subdirectory `.sln`/test `.csproj` discovery (`DiscoverDotNetTargets`) in C# verification command resolution and repository-specific test config flags.
  - [x] Normalize ` > ` in `TestAssertionEvaluator.NormalizeTestIdentifier` for Vitest JUnit XML matching.
  - [x] Verify all non-E2E tests pass via `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.

- [x] **Step 11.56 (Benchmark Timeout Telemetry Preservation, Summary Aggregation & Language-Scoped Skills):**
  - [x] Propagate real accumulated `PromptTokens`, `CompletionTokens`, `TotalTokens`, and `TokensPerSecond` on benchmark timeout / abnormal termination into `BenchmarkInstanceResult`.
  - [x] Update `BenchmarkSummaryAggregator` so unstarted / zero-token error runs do not depress `AverageTokensPerSecond`.
  - [x] Scope C# stack skills (`csharp-nav`, `codecondenser`) to C# repositories in benchmark policy/skill resolution.
  - [x] Reconcile `DispatcherRepairs` (`TotalHits`) with explicit breakdown counters in `LenientDispatchTelemetry` / `ToolCallTelemetryBreakdown`.
  - [x] Verify all non-E2E tests pass via `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.

- [x] **Step 11.57 (Crucible `ask` Tool Lenient Parsing, Error Diagnostics & Transcript Turn Timestamps):**
  - [x] Upgrade `Pmad.AI` to `0.0.6` for built-in top-level `parameters` / `arguments` envelope unwrapping in `LenientToolDispatcher` (and project any new telemetry counter), with NightCodeForge regression tests for `ask`.
  - [x] Support both `string` and `{label, description}` object entries for `QuestionItem.Options` in `ask` tool binding/parsing.
  - [x] Surface actionable schema/parameter binding error diagnostics to the model instead of `"Error: Function failed."`.
  - [x] Preserve and render real per-turn elapsed timestamps in Crucible transcripts (`CrucibleConversationCoordinator`, `InMemoryCrucibleConversationCoordinator`, `SessionTranscriptService`).
  - [x] Verify all non-E2E tests pass via `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.

- [x] **Step 11.58 (Benchmark Multi-Stack Verification Parity, Solution Discovery & Verification Log Persistence):**
  - [x] Update `.NET` subdirectory solution discovery to deprioritize `docs`/`doc`/`resources`/`scripts`/`tools` and prefer solutions containing test projects.
  - [x] Replace `ExitCode`-only Mocha verification on `axios__axios-5892` (and equivalent suites) with structured JUnit XML reporting or bind-mount-safe test scoping.
  - [x] Ensure Python benchmark verification uses compatible runtimes and pinned repository dependencies so legacy SWE-bench repos do not fail collection/import.
  - [x] Persist verification command stdout/stderr (`VerificationLog`) to disk under the benchmark output directory and reference the log path on `BenchmarkInstanceResult`.
  - [x] Verify all non-E2E tests pass via `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.

- [x] **Step 11.59 (Benchmark ProjectConfig Propagation, Clean `global.json` Scoping & Code Review Verdict Alignment):**
  - [x] Supply a language-accurate `WorkspaceProjectConfig` (build/test commands per stack) to benchmark sessions and avoid misleading non-TaskReview runs toward missing `docs/tasks/` paths.
  - [x] Hide `DotNetGlobalJsonResilienceScope` `global.json` relaxations from `git status` / `git diff` during agent execution while restoring exact original bytes and index state on disposal.
  - [x] Align `v1-code-review.jsonl` `RequestChanges` / `Approve` expectations and `CodeReviewAndFix` verdict/whitespace handling with Tier 1 vs. Tier 2 policy.
  - [x] Verify all non-E2E tests pass via `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.

- [x] **Step 11.60 (Base Image Timezone Data (`tzdata`/`tzdata-legacy`), Host-Mounted Rust Cache & Python CodeReview Image Parity):**
  - [x] Bump default base image to `ncf-agent-base:v6` / `nightcodeforge-agent:v6`, install `tzdata` and `tzdata-legacy`, pre-create `/cache/cargo` with `ENV CARGO_HOME=/cache/cargo`, and add `v5` legacy alias resolution, with unit tests.
  - [x] Wire persistent writable `/cache/cargo` (`CARGO_HOME=/cache/cargo`, pre-created non-root host cache, drift detection, preamble override respect) alongside read-only host `~/.cargo` / `~/.rustup` SDK mounts, and add a fast pre-flight diagnostic for `Implementation`/`CodeReview` Rust instances in `ContainerSandbox` lacking a mountable host `cargo`/`rustc` toolchain, with unit tests.
  - [x] Add compatible `custom_container_image` values (`python:3.9` for `ncf-cr-py-001`, `python:3.11` for `ncf-cr-py-002`) across `v1-code-review.jsonl` and matching manifests, and harden non-managed custom images against unavailable `en_US.UTF-8` locale exports and missing `/ncf-home`/`/cache/*` directories, with unit and dataset parity tests.
  - [x] Verify all non-E2E tests pass via `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.

- [x] **Step 11.61 (Benchmark Solution Discovery, Dataset Sync, Node Provisioning & Review Grading Accuracy):**
  - [x] Update `BenchmarkTestCommandResolver.DiscoverDotNetTargets` to deprioritize low-priority and auxiliary `.Analyzer`/`.Sandbox`/`.Benchmarks`/`.Samples` solutions, rank by referenced test-project count then total project count, and preserve test `.csproj` fallback, with unit tests.
  - [x] Add `--manifest` support (`run` and `dataset validate`, wired in `benchmarks/run-benchmark.ps1`), manifest metadata overlay, and sibling crafted-dataset synchronization so updated manifest/review fields apply without manual re-imports, with unit tests.
  - [x] Update `WrapNodeContainerCommand` with direct `--ignore-scripts` fallback when native postinstall downloads are blocked by `BlockedAntiCheatHosts`, incomplete `node_modules` detection/repair, and Node sandbox setup guidance in benchmark prompt/config framing, with unit tests.
  - [x] Update `BenchmarkVerifier.EvaluateExpectedFindings` so findings with `symbol_or_line_hint` and substantial keyword matches are not zeroed out for omitting the literal filename (preserving strict grounding without symbol hints), propagate `request_changes` `reason` through `CrucibleAgentHarness`/`AgentRunResult`/`BenchmarkAgentOutcome`/evaluated corpus, and set `FailToPassTotal`/`PassToPassTotal` to `0` when tests are skipped on `Approve`/`RequestChanges`, with unit tests.
  - [x] Add explicit `standard`/`difficult`/`expert` rubric criteria to `StandardWorkflowDefinitions`'s `TaskReview` stage directive, audit `v1-task-review.jsonl`, and calibrate `VerifyTaskReviewAsync` difficulty scoring (passing adjacent `difficult`/`expert` tiers with partial credit while failing missed or false escalations), with unit tests.
  - [x] Verify all non-E2E tests pass via `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.

- [x] **Step 11.62 (Custom Image Library ABI Isolation, Distro Rustup Discovery, Mocha Reporter Isolation, Review Corpus Preservation & Agent Command Hygiene):**
  - [x] Exclude host OS multiarch shared-library directories (`/usr/lib/x86_64-linux-gnu`, `/usr/lib/aarch64-linux-gnu`, and equivalent `*-linux-gnu*` paths) from bind-mounting into non-managed custom container images (`!IsManagedBaseImage`) while preserving managed-image mounts, and flag stale host shared-library mounts as drift in `EvaluateMountDrift`, with unit tests.
  - [x] Extend `HostSdkDiscoveryService`, `ContainerMountAndDriftBuilder`, `ContainerEnvironmentFactory`, `PersistentContainerShellSession`, and `BenchmarkToolchainPreflightValidator` to discover, mount, add to `PATH` (without nested bind-mount conflicts or `/usr/bin` mounts), and validate distro-packaged `rustup` toolchains (`$RUSTUP_HOME/toolchains/<active>/bin`) alongside `sh.rustup.rs` (`~/.cargo/bin`) installs while rejecting both non-rustup `/usr/bin/{cargo,rustc}` and toolchain-less `rustup`, with unit tests.
  - [x] Update isolated Node reporter provisioning in `BenchmarkTestCommandResolver` so `mocha-junit-reporter` and `jest-junit` install without conflicting peer dependencies (`mocha@12` ESM shadowing), include workspace `node_modules` on `NODE_PATH`, and guard/prune stale shadowed runner prefixes, with unit tests.
  - [x] Preserve visible pre-`ask` assistant analysis text across `CrucibleAgentHarness` -> `AgentRunResult` -> `BenchmarkAgentOutcome` -> `VerifyTaskReviewAsync` / `BenchmarkLlmJudge` (including parsed `Question.OptionsJson`), and refine `EvaluateExpectedFindings` to allow strong independent keyword + identifier-bounded file-stem/type corroboration alongside symbol corroboration while rejecting ungrounded/short-stem matches, with regression tests covering `ncf-cr-csharp-008` and `ncf-tr-rust-002`.
  - [x] Strip verifier-only reporter/logger flags, env vars, and dangling `--` separators in `ResolveAgentTestCommand` (keeping `ResolveTestCommand` intact), and enforce lockfile-aware monorepo package build script selection (`build:packages`) in `BenchmarkStagePolicyResolver`, with unit tests.
  - [x] Add non-CI `[Trait("Category", "Acceptance")]` live-container integration tests verifying `python:3.9`/`python:3.11` `_ssl` + `pip` & drift, live host `rustup` `cargo`/`rustc` execution in `ncf-agent-base:v6`, and live Node 18 `mocha-junit-reporter` (with stale-prefix recovery) and `jest-junit` JUnit XML generation & parsing.
  - [x] Verify CI-scoped tests (`dotnet test --filter "Category!=Acceptance&Category!=E2E"`), local Step 11.62 `Category=Acceptance` tests (`dotnet test --filter "Category=Acceptance"`), and full-suite completion checks pass.

- [x] **Step 11.63 (Modern-Era Dataset Curation, Python Dependency Pinning, Verification Workspace Hygiene, MaxTurns Diagnostics & TaskReview Anchor Grounding):**
  - [x] Add `pip_constraints` schema/manifest/overlay/importer/writer support, wire `REQUESTS_CA_BUNDLE` + `/tmp/ncf-pip-constraints.txt` / `PIP_CONSTRAINT` into `BenchmarkTestCommandResolver` and `BenchmarkVerifier`, and surface active `pip_constraints` in `BenchmarkStagePolicyResolver.GetSandboxEnvironmentGuidance`.
  - [x] Update `BenchmarkWorkspaceManager.ResetToBaseAsync` to run `git clean -fdx -e node_modules -e .venv` (and harden `DeleteDirectoryRobustly` against cyclic junctions), preventing agent-side `target/` artifact leaks into verification.
  - [x] Update `BenchmarkVerifier.MatchesIdentifierBoundedFileStem` and `EvaluateExpectedFindings` for separator-normalized stem corroboration (`delay_queue` ↔ `DelayQueue`) on `TaskReview` findings, and add `ask` file-path citation guidance in `StandardWorkflowDefinitions`.
  - [x] Surface distinct `MaxTurns` exhaustion diagnostics in `CrucibleBenchmarkRunner` when `turns >= candidate.MaxTurns`.
  - [x] Curate `v1-smoke.manifest.json`, `v1-full.manifest.json`, and `v1-code-review.jsonl` to replace/adapt broken historical instances, harden Python/Node container wrappers & truncated-bracket pytest matching, re-materialize local datasets, and pass live containerized `ncf-bench dataset validate`.
  - [x] Verify all non-E2E/non-Acceptance, Acceptance, and full-suite tests pass.

- [x] **Step 11.64 (Container Shell Command Framing, Sandbox Runtime Parity, MSBuild Crash Resilience & Agent Hygiene):**
  - [x] Isolate `PersistentContainerShellSession.ExecuteFramedCommandAsync` against unbalanced backticks/quotes/heredocs (`csnav` ``ReadOnlyDictionary`2`` hang) while preserving child `stdin` at `/dev/null`, add unit tests and live `ncf-agent-base:v6` unbalanced-backtick/`csnav decompile` acceptance tests.
  - [x] Export `DOTNET_ROLL_FORWARD=LatestMajor` and add writable-directory probing with `/tmp/ncf-pnpm-store` and `/tmp/ncf-npm-cache` fallbacks for `npm_config_store_dir` / `npm_config_cache` in `PersistentContainerShellSession.WriteEnvironmentPreambleAsync`.
  - [x] Add `MSB4166` / `MSB5021` single-node (`-m:1`) retry and infrastructure `Error` classification (preserving `VerificationLog`) in `BenchmarkVerifier` / `CrucibleBenchmarkRunner`.
  - [x] Remove `--no-incremental` from agent `<execution_guidelines>` (preserving `DeterministicStageConstants.DefaultBuildCommand` on deterministic stages), append `--no-build` to custom agent C# `dotnet test` commands, omit unnecessary Node `npm run build` commands when no package build script exists, and exclude `dist/` artifacts from patch extraction.
  - [x] Model dual tool-active vs. tool-less `<request_changes>` branches directly in `StandardWorkflowDefinitions` via `StageDirectiveRenderer` across `TaskOrchestrator`, `DefaultBootstrapPromptBuilder`, `CrucibleAgentHarness`, `ExternalProcessAgentHarnessBase`, and `BenchmarkStagePolicyResolver`, preserving `explicitTargetRouting` and strict pseudo-XML tag routing in `StageSummaryExtractor.Extract`.
  - [x] Update `RoslynSymbolIndexProvider` to filter stop-words, match dot-separated identifier segments, and rank production source symbols ahead of `bench/`/`samples/`/`tests/`.
  - [x] Verify non-E2E/non-Acceptance, Acceptance, and full-suite tests pass.

- [x] **Step 11.65 (Benchmark Dataset Parity, Bug-Triggering MinorFix Validation, Scoring Fairness & Telemetry Accuracy):**
  - [x] Rebase `ncf-tr-py-001` onto a Python 3.11-compatible `psf/requests` commit and pin `python:3.11-bookworm` on Python `TaskReview` entries across `v1-task-review.jsonl`, `v1-smoke.manifest.json`, and `v1-full.manifest.json`.
  - [x] Add disjoint bug-triggering `test_patch` + partitioned `fail_to_pass` / `pass_to_pass` assertions to `MinorFix` entries in `v1-code-review.jsonl` and enforce pre-fix failure on `CandidatePatch + TestPatch` alongside post-fix pass on `GoldPatch + TestPatch` in `BenchmarkDatasetValidator`.
  - [x] Fix `Implementation` `DeterministicScore` (`f2pRate * p2pRate`) and make `TaskReview` verdict scoring symmetric.
  - [x] Reclassify `ncf-tr-csharp-003` to `standard` and refine `StandardWorkflowDefinitions` `TaskReview` rubric wording.
  - [x] Populate `pass_to_pass` regression checks on C# `v1-smoke` and `v1-full` `Implementation` entries where applicable, track pure-LLM `InferenceDurationMs` in `ThinkingAndActivityTracingChatClient` -> `AgentRunMetrics` for `TokensPerSecond`, clarify host vs container/WSL `.NET` SDK versions in `BenchmarkProvenanceProvider`, re-materialize datasets, and pass live `ncf-bench dataset validate`.
  - [x] Verify non-E2E/non-Acceptance, Acceptance, and full-suite tests pass.

- [x] **Step 11.66 (Tool Binding Diagnostics, Question Parser, Symmetric Container Drift & Lifecycle Hardening):**
  - [x] Fix `DiagnosticBindingAIFunction` union schema depth recursion, `[AIParameterNameAttribute]` lookup, and `-?[0-9]` JSON sniffing in `DiagnosticBindingAIFunction`.
  - [x] Preserve sibling `options`/`rationale` on root `"question"` prose/nested JSON and handle `"question": null` in `QuestionItemParser`, and prefer exact `"questions"` / rewrite non-`IReadOnlyList<QuestionItem>` enumerables in `WorkflowInteractionToolModule.LenientAskAIFunction`.
  - [x] Make container drift detection symmetric in `ContainerMountAndDriftBuilder` (online network/env recovery, `ReadonlyRootfs`, cleared/reduced `BlockedHosts`, re-enabled `MountHostDotnetTools`, stale `ProtectCloneWorkingTree`, and consistent null `runInspect` guards).
  - [x] Add per-target caching, WSL symlink checks, scoped `0777` permission widening, and per-path error isolation (with transient `wsl.exe` retry) in `ContainerEnvironmentFactory.EnsureHostPackageCacheDirectoriesOnceAsync`.
  - [x] Export `DOTNET_ROLL_FORWARD=LatestMajor` in `ContainerMountAndDriftBuilder.BuildDockerRunArgs`, expand tilde paths consistently in `ResolveRustupHomePath`/`BuildVolumeMounts`/`ComputePathEnvironmentVariable`, and replace remaining `"none"`/`"RUSTUP_HOME"`/dotnet suffix literals with constants.
  - [x] Harden `BenchmarkTestCommandResolver.WrapPythonContainerCommand` so `pytest --version` probes executability and `pip_constraints` runs unconditionally enforce the isolated venv.
  - [x] Call `FlushTurnToHistory()` in `CrucibleAgentHarness.CompleteWithRequestChangesAsync`, await `state.DrainAsync()` in `InMemoryCrucibleConversationCoordinator.BeginAsync`, and align lock vs eviction scope in `ExecutionEnvironmentProvider`.
  - [x] Balance `RoslynSymbolIndexProvider` composite ranking, fix source-rooted `Sandbox/` classification, replace magic scoring/category values with named constants/enum, and short-circuit `AgentsMdService.StripNoIncrementalFlag`.
  - [x] Verify non-E2E tests (`dotnet test --filter "Category!=Acceptance&Category!=E2E"`) during development and run the full test suite (`dotnet test`) upon completion.

- [x] **Step 11.67 (Benchmark Anti-Cheat CDN/Audit Telemetry, Python Child Image & TaskReview Parity — `feat/bench` only):**
  - [x] Add package-browsing CDNs and source mirrors (`unpkg.com`, `cdn.jsdelivr.net`, `esm.sh`, `skypack.dev`, `cdnjs.cloudflare.com`, `deps.dev`, `fuget.org`, `nuget.info`, `sourcegraph.com`, `grep.app`, `searchcode.com`) to `BenchmarkDefaults.BlockedAntiCheatHosts` while keeping primary package registries unblocked, and add post-run bash anti-cheat audit telemetry (`results.json`, `BenchmarkCandidateSummary`, `BenchmarkReportFormatter`), with unit tests.
  - [x] Synchronize `TaskReview` `ephemeralTask.Id` and full non-truncated `ephemeralTask.Title` from on-disk task markdown frontmatter in `CrucibleBenchmarkRunner`, with unit tests.
  - [x] Align `TaskReview` network access (`disableNetwork: false` with `BlockedAntiCheatHosts`) in `CrucibleBenchmarkRunner.BuildExecutionScope` and preserve/verify strict `0.0` `DeterministicScore` enforcement for `ModifiedFilesOutsideDocsTasks` in `BenchmarkVerifier.VerifyTaskReviewAsync`, with unit tests.
  - [x] Build on-demand `ncf-bench-python-3.11:v1` child image (`ripgrep`, `git`, `jq`, `procps`, `curl`, `ca-certificates`, `unzip` on `python:3.11-bookworm`) in `NightCodeForge.Benchmark.Cli`, make `/tmp/ncf-bench-venv` unconditional for unconstrained Python verification in `BenchmarkTestCommandResolver.WrapPythonContainerCommand`, update Python dataset/manifest entries (`v1-smoke.manifest.json`, `v1-full.manifest.json`, `v1-code-review.jsonl`, `v1-task-review.jsonl`) and re-materialize local datasets, with unit tests and live Python `ncf-bench dataset validate --verify` passing.
  - [x] Verify zero changes outside `NightCodeForge.Benchmark.Cli`, `NightCodeForge.Benchmark.Cli.Tests`, `benchmarks/datasets/`, and `docs/`, and run `dotnet test`.

- [x] **Step 11.69 (Benchmark Anti-Cheat Auditor Precision, Reporting & Provenance Completeness, TaskReview Guidance Parity & Dataset Hygiene — `feat/bench` only):**
  - [x] Make `BenchmarkAntiCheatAuditor` target-repo-aware for cache reads, anchor decompiler detection to command position and non-workspace targets, add primary package registry fetch telemetry without modifying `BlockedAntiCheatHosts`, and add unit tests.
  - [x] Preserve default `StandardWorkflowDefinitions` directives and `ProjectConfig`/build-test capabilities in `TaskReview`, append `sandboxGuidance` to `TaskReview` bootstrap prompts, audit reverted mid-run bash writes outside `docs/tasks/` into `ToolCallTelemetryBreakdown`, and add unit tests.
  - [x] Record non-null effective `OptimizationFlags` in `BenchmarkRunProvenance`, persist per-candidate inference settings on `BenchmarkCandidateSummary`, add `ByCategory` aggregation and Markdown/ASCII/JSON tables (single & comparison), record `AgentDurationMs`/`VerificationDurationMs`/`PrewarmDurationMs` on `BenchmarkInstanceResult`, and add unit tests.
  - [x] Reframe `ncf-cr-rust-001` `task_specification` in `benchmarks/datasets/v1-code-review.jsonl` as an unambiguous Tier 1 `MinorFix`, replace `pytest-dev__pytest-10356` with `pytest-dev__pytest-10081` in `benchmarks/datasets/v1-smoke.manifest.json`, re-materialize local `v1-smoke.jsonl`, and pass `ncf-bench dataset validate --dataset ~/.nightcodeforge/benchmarks/datasets/v1-smoke.jsonl --verify`.
  - [x] Verify zero changes outside `src/NightCodeForge.Benchmark.Cli`, `tests/NightCodeForge.Benchmark.Cli.Tests`, `benchmarks/datasets/`, and `docs/`, and pass `dotnet test`.

- [x] **Step 11.70 (Detect Empty Assistant Turns & `FinishReason.Length` + Drop `MaxOutputTokens` Generation):**
  - [x] Track `FinishReason` across both streaming (`AgentResponseUpdate.FinishReason`) and non-streaming (`AgentResponse.FinishReason`) passes in `CrucibleAgentHarness`, scoped to the final model call of each pass.
  - [x] Detect empty assistant passes distinctly from prior `chatHistory` messages and trigger the continuation-nudge / fail-fast circuit-breaker flow in `CrucibleAgentHarness` and `InterruptedGenerationDetector`.
  - [x] Prevent `PerServiceCallChatHistoryPersistingChatClient` from persisting `UsageContent`-only / empty assistant messages and enforce clean chat history alternation before injecting `TruncationContinuationPrompt`.
  - [x] Remove `MaxOutputTokens` / `max_tokens` / `num_predict` generation and configuration across `Core`, `Agents`, `Infrastructure` (with forward EF Core migration), `Installer`, `Web`, and `Benchmark.Cli`, while keeping `CrucibleCompactionOptions.ReserveTokens` and `TriggerThresholdTokens` intact.
  - [x] Add/update unit and integration tests across affected test projects and verify all tests pass (including E2E).

- [x] **Step 11.71 (Benchmark Dataset Hygiene, Anti-Cheat Precision & Verification Logging/Error Reporting — `feat/bench` only):**
  - [x] Refine `BenchmarkAntiCheatAuditor` to eliminate false positives on local inline script URL literals, unversioned/wildcarded/variable third-party NuGet and Cargo cache reads, dependency-scoped `find` commands, and third-party cache `.nupkg` reads while strictly preserving true-positive detection, and add unit tests.
  - [x] Collapse verbatim 2x duplicated `problem_statement` text in `ExternalBenchmarkDatasetImporterBase`, add dataset hygiene diagnostics in `BenchmarkDatasetValidator`, and add unit tests.
  - [x] Replace underspecified/image-coupled `v1-full` C# entries (`polly-1579`, `polly-1898`, `ardalis__cleanarchitecture-546`), backfill verified `pass_to_pass` tests on zero-`pass_to_pass` implementation entries, reframe `ncf-cr-js-002` `task_specification` in `benchmarks/datasets/v1-code-review.jsonl`, update `CuratedDatasetsValidationTests`, re-materialize local datasets, and validate with `ncf-bench dataset validate --verify`.
  - [x] Emit Vitest `default` + `junit` reporters (`--outputFile.junit=...`) and strip `--outputFile.<reporter>` for agent commands in `BenchmarkTestCommandResolver` and `vuejs/core` manifests, prioritize deduplicated compiler/build/runtime error lines over trailing warnings in `BenchmarkVerifier` zero-result failure summaries, isolate `restsharp__restsharp-1962` to `DownloadFileTests` with `xunit.parallelizeTestCollections=false`, and add unit tests.
  - [x] Verify zero changes outside `src/NightCodeForge.Benchmark.Cli`, `tests/NightCodeForge.Benchmark.Cli.Tests`, `benchmarks/datasets/`, and `docs/`, and pass `dotnet test`.

- [x] **Step 11.72 (Benchmark Verifier Scoring, Dataset Specifications & TaskReview PWD Parity):**
  - [x] Fix `BenchmarkVerifier` & `TestResultParsers`: ignore line-1 leading UTF-8 BOM (`\uFEFF`) in `IsWhitespaceOnlyPatch`, zero anchor credit on wrong `Approve` verdicts in `VerifyCodeReviewAsync`, exclude symbol/file-stem duplicate keywords in `EvaluateExpectedFindings`, diff-scope `Ready` (with multi-word span stripping) and exclude `UpdatedTaskMarkdown` on `NeedsClarification` in `VerifyTaskReviewAsync`, and append missing JUnit failure details to `VerificationLog`.
  - [x] Fix dataset & manifest bugs (`benchmarks/datasets/`): `ncf-cr-csharp-010`, `ncf-cr-csharp-003`/`004` & `v1-task-review.jsonl` duplicate keywords, `ncf-tr-csharp-006`, `ncf-tr-rust-001` difficulty, `pallets__flask-5014` (`v1-smoke` & `v1-full`), and `tokio-rs__axum-691`, updating `CuratedDatasetsValidationTests`.
  - [x] Mount benchmark agent containers across all categories at `/workspace/task-<nnn>` (`BenchmarkDefaults.DefaultBenchmarkTaskId = 1` or frontmatter `id` for `TaskReview`) using existing `ForgeTask.Id`, `SandboxMountTable.ForWorkspace`, and `SandboxScopeDescriptor` runtime interfaces (with zero runtime changes), align `TaskReview` bootstrap prompt with `[ForgeTask Specification Document]:`, and strip `/workspace/task-<nnn>` in `TaskReview` mutation auditing.
  - [x] Add unit tests in `NightCodeForge.Benchmark.Cli.Tests`, and verify full `dotnet test` passes.

- [x] **Step 11.73 (Implementation Benchmark Dataset Curation & Problem Statement Hygiene):**
  - [x] Replace unsolvable/contradictory `v1-full` `Implementation` instances (`serilog__serilog-1955`, `spectreconsole__spectre-console-1503`, `axios__axios-6539`, `devlooped__moq-1076`) with verified, self-contained replacements preserving suite count, language/stack distribution, `pass_to_pass` coverage, and `v1-smoke` parity.
  - [x] Curate retained ambiguous/misclassified entries (`serilog__serilog-1903` replacement, `spectreconsole__spectre-console-1308` reclassifying modified `TextPathTests` to `fail_to_pass` alongside `GH-1307` with `pass_to_pass` backfill, `polly-1316` reclassifying `Ctor_Defaults`/`Ctor_Generic_Defaults` to `fail_to_pass` with `pass_to_pass` backfill, `pytest-dev__pytest-10356`, `vuejs__core-11899`, `spectreconsole__spectre-console-1338`, and `spectreconsole__spectre-console-1513`).
  - [x] Extend `ExternalBenchmarkDatasetImporterBase`, `BenchmarkDatasetValidator`, and `BenchmarkVerificationResult` to detect/strip outside-code external HTML `<img>` tags, strip outside-code boilerplate HTML PR-checklist comments and collapse duplicated issue blocks followed by trailing PR text at import time, and fail `Implementation` validation when `BaseCommit + test_patch` produces `ParsedOutcomeCount > 0` with failing `pass_to_pass` tests (while tolerating `ParsedOutcomeCount == 0` compile errors).
  - [x] Update `CuratedDatasetsValidationTests` and `BenchmarkDatasetValidatorTests`, add unit tests in `NightCodeForge.Benchmark.Cli.Tests`, re-materialize local `~/.nightcodeforge/benchmarks/datasets/` from raw upstream exports, pass `ncf-bench dataset validate --verify`, and verify full `dotnet test` passes.

- [x] **Step 11.75 (Recalibrate Task Difficulty Rubric for PR-Sized Tasks & Break Escalation Feedback Loop — `main`):**
  - [x] Update `StandardWorkflowDefinitions` `TaskReview` `StageDirective` with the PR-calibrated `standard` / `difficult` / `expert` rubric, explicit non-escalation on file count / routine plumbing / test migrations, and symmetric downgrade/preservation wording.
  - [x] Add aligned tier guidance to `IdeationSystemPromptBuilder` and calibrate `difficulty` parameter descriptions on `propose_tasks` and `edit_task` in `BacklogManagementToolModule`.
  - [x] Update `AgentMemoryGuidelines.Pipeline` to forbid recording per-task difficulty escalations as precedents in workspace memory.
  - [x] Update `StandardWorkflowDefinitionsTests`, add mid-pipeline downgrade coverage in `Step125BTaskDifficultyTests`, add/update `NightCodeForge.Agents.Tests` coverage, verify `AppDbContext.EnsureDefaultWorkflowsAsync` sync in `WorkflowDefinitionReconciliationTests`, and pass `dotnet test`.

- [x] **Step 11.76 (Benchmark TaskReview Dataset & Verifier Alignment with PR-Calibrated Difficulty Rubric — `feat/bench`):**
  - [x] Confirm `BenchmarkStagePolicyResolver` retains 1:1 `TaskReview` directive parity with `StandardWorkflowDefinitions` and update `BenchmarkStagePolicyResolverTests` invariants.
  - [x] Audit `benchmarks/datasets/v1-task-review.jsonl`, add multi-file `standard` anti-false-escalation (`ncf-tr-ts-003`) and genuine `difficult`-tier (`ncf-tr-csharp-009`) `Ready` coverage (both starting with frontmatter `difficulty: standard`), and mirror in `v1-smoke.manifest.json` and `v1-full.manifest.json` preserving stack-mix bounds and superset parity.
  - [x] Add `BenchmarkVerifierAndJudgeTests` coverage for symmetric downgrade / preservation alongside false-escalation and missed-escalation checks.
  - [x] Update `CuratedDatasetsValidationTests` to require `standard`, `difficult`, and `expert` `Ready` coverage in both `v1-full` and `v1-smoke`, re-materialize via `ncf-bench dataset build`, pass `ncf-bench dataset validate`, and pass `dotnet test`.

- [x] **Step 11.74A (Crucible Harness Loop Guards & Prefill/Cached-Token Telemetry — `main`, `v0.1.0`):**
  - [x] Add session-wide total interruption-nudge cap and clear turn-budget exhaustion distinction in `CrucibleAgentHarness`, plus a stage-scoped turn 1–2 narration-only single continuation nudge for `Implementation` and `TaskReview` (explicitly exempting `CodeReviewAndFix` and triage).
  - [x] Extend `AgentRunMetrics` with optional `PrefillDurationMs` and propagate provider-reported `CachedInputTokens` and prefill duration through `ThinkingAndActivityTracingChatClient`, `CrucibleAgentHarness`, and `InMemoryCrucibleConversationCoordinator`.
  - [x] Add unit tests in `NightCodeForge.Core.Tests` and `NightCodeForge.Agents.Tests` and verify `dotnet test` passes.

- [x] **Step 11.74 (Benchmark Verifier `NeedsClarification` Matching, `pytest-10356` Addendum, Anti-Cheat Precision & Runner Resilience — `main`, `v0.1.0` after 11.74A; `feat/bench` synced until `v0.2`):**
  - [x] Allow `TaskReview` `NeedsClarification` verification (`BenchmarkVerifier` + `v1-task-review.jsonl`) to pass on strong independent keyword coverage without requiring internal file paths inside `ask()` questions, clarify `list[Mark]` return type in `v1-full.manifest.json` for `pytest-dev__pytest-10356`, and update `CuratedDatasetsValidationTests`.
  - [x] Eliminate heredoc URL false positives in `BenchmarkAntiCheatAuditor`, recognize `/workspace/task-<nnn>` roots, separate target-package vs third-party dependency cache signals with severity buckets, surface raw + clean Pass@1 in `BenchmarkSummaryAggregator` / `summary.md`, and add opt-in `--disqualify-on-anticheat` on `ncf-bench run`.
  - [x] Classify zero-token completions as retryable `Error` in `CrucibleBenchmarkRunner` and persist `cached_input_tokens`, `input_tokens_per_second`, `reviewer_feedback`, `reviewer_rejection_reason`, and `pending_questions` in `results.json` (plus candidate aggregates in `summary.md`), including live `AgentRunMetrics.PrefillDurationMs` wiring and Step 11.74A/telemetry end-to-end tests.
  - [x] Harden `ncf-cr-py-001` (`netloc is None` guard + scheme-less test) and scope `ncf-tr-csharp-004`, re-materialize via `ncf-bench dataset build`, validate via `ncf-bench dataset validate --verify` / `validate-golden`, and pass full `dotnet test`.

- [x] **Step 11.77 (Scoped Synthetic Priming Lifecycle & Conflict-Resolution Hygiene — `main`, `v0.1.0`):**
  - [x] Suppress `PendingSyntheticPriming` emission (and clear preexisting entries) on passing terminal deterministic stages with no downstream agentic stage in `TaskOrchestrator`.
  - [x] Clear `PipelineDataBagKeys.PendingSyntheticPriming` in `TaskMergeAndCascadeCoordinator.InitiateConflictResolutionAsync`, `TaskWorkspacePreparer.MaterializeConflictMarkersForImplementationAsync`, and `TaskLifecycleMutationCoordinator.RequestChangesAsync`.
  - [x] Bind `SyntheticPrimingExecution` to its target stage (`TargetStageId`) and enforce active-conflict and target-stage consumption guards in `TaskOrchestrator` and `DefaultBootstrapPromptBuilder`.
  - [x] Add unit tests in `NightCodeForge.Core.Tests` and verify `dotnet test --filter "Category!=Acceptance&Category!=E2E"` and full `dotnet test` pass.





