# 🎯 Step 11.72: Benchmark Verifier Scoring, Dataset Specifications & TaskReview PWD Parity

> **Parent Plan:** [docs/fixes/README.md](../../fixes/README.md)  
> **Target Framework:** .NET 10 (C# 13)  
> **Status:** Completed  
> **Target Projects:** `NightCodeForge.Benchmark.Cli`, `NightCodeForge.Benchmark.Cli.Tests`, `benchmarks/datasets/`  
> **Dependencies:** [Step 11.71](STEP_11_71_BENCHMARK_DATASET_HYGIENE_AND_ANTICHEAT_PRECISION.md) (Completed), `BenchmarkVerifier`, `TestResultParsers`, `CrucibleBenchmarkRunner`, `SandboxMountTable`, `SandboxScopeDescriptor`, `CuratedDatasetsValidationTests`  
> **Aligns With:** `AGENTS.md`, `docs/PLAN.md`

> [!IMPORTANT]
> **Specification Disclaimer:** This document is a behavioral specification. It defines required behaviors, architectural invariants, and verification criteria. Specific internal helper names and implementation details remain at the discretion of the implementer within these constraints.

---

## 1. Context & Motivation

Review of the ongoing `v1-full` benchmark run (`v1-full-Qwen3.8-27B-latest-plus3-20261130-221005`, 94 completed evaluations: `Qwen3.8-27B:latest` 89/89 with 63 passed / 13 failed / 13 timed out, and `Flint:latest` 5/89 passed) identified three concrete clusters of verifier, dataset specification, and harness bugs that distort scoring and agent behavior:

1. **Verifier Scoring, Classification & Log Diagnostics (`BenchmarkVerifier`, `TestResultParsers`):**
   - **Vacuous `TaskReview` anchor scoring via initial-spec leakage:** `CrucibleBenchmarkRunner` always reads `docs/tasks/<id>.md` into `outcome.UpdatedTaskMarkdown` (even when `RunStatus == WaitingForHuman` and the agent never edited the file), and `VerifyTaskReviewAsync` runs `EvaluateExpectedFindings` across the full `UpdatedTaskMarkdown` + `questionText` + `Summary`. Because the initial `task_specification` already contains the target file/stem and ≥ 2 expected keywords in 14 of 15 `TaskReview` instances (including 5 of 6 `NeedsClarification` instances), unmodified initial prompts automatically earn `anchorScore = 1.0`. This masked vacuous `NeedsClarification` questions and awarded `0.5` deterministic credit to wrong-verdict `Ready` runs (`ncf-tr-py-002`, `ncf-tr-rust-002`).
   - **UTF-8 BOM (`\uFEFF`) stripping misclassified as `MinorFix`:** In `ncf-cr-csharp-010`, the reviewer approved the PR without modifying code and only stripped a leading UTF-8 BOM (`\uFEFF`) from `SecretValueBackspaceNullMask.Output.verified.txt`. Because `char.IsWhiteSpace('\uFEFF')` is `false` in .NET, `IsWhitespaceOnlyPatch` returned `false`, causing `ClassifyCodeReviewVerdict` to misclassify an `Approve` verdict as `MinorFix` (`score = 0.5` instead of `0.0`) and risking false failures on `Approve` instances with BOM normalization.
   - **Free `0.4` anchor credit awarded to wrong `Approve` verdicts (`CodeReview`):** On `ncf-cr-csharp-004` (`ExpectedVerdict = MinorFix`), the reviewer missed the bug and approved the PR, yet earned `anchorScore = 1.0` (`deterministic_score = 0.4`) because `VerifyCodeReviewAsync` evaluated `outcome.Summary` unconditionally and `EvaluateExpectedFindings` matched a single symbol-duplicate keyword (`Measure`) from a benign PR summary. Similarly, `ncf-cr-csharp-003`, `004`, and `010` repeated `symbol_or_line_hint` inside `keywords`.
   - **Mocha verification logs omit failure assertions:** `--reporter mocha-junit-reporter` suppresses Mocha's console failure details, leaving failed verification logs (`axios__axios-6539.log`) with no assertion messages or stack traces.

2. **Dataset & Manifest Specification Bugs (`benchmarks/datasets/`):**
   - **`ncf-cr-csharp-010` inverted `task_specification` (`v1-code-review.jsonl`):** Stated *"...including whitespace-masked characters where a space mask was echoed"*, directly contradicting `expected_findings` (*"Extra IsWhiteSpace check skips cursor erase when a visible space mask was echoed"*) and `test_patch` (`Should_Erase_Whitespace_Mask_Character_On_Backspace`). This caused a careful reviewer that caught the `IsWhiteSpace` check to conclude it matched the spec and approve.
   - **`ncf-tr-csharp-006` invalid against `base_commit` (`v1-task-review.jsonl`):** Asked to add `ExportHtml` *"alongside the existing text and HTML encoders"* and referenced ANSI hyperlinks, whereas at `base_commit` `e2a674815dcbe9589cc87723dd6410f64aaff682`, `HtmlEncoder` and `RecorderExtensions.ExportHtml` already exist, no SVG encoder exists, and `Segment` has no hyperlink concept. Re-aligning the task around `ExportSvg` restores a valid, self-contained `NeedsClarification` spec.
   - **`ncf-tr-rust-001` difficulty rubric mismatch (`v1-task-review.jsonl`):** Tagged `expected_difficulty: "difficult"` even though the fix is a localized ~6-line single-method guard in `crates/regex/src/word.rs`, which matches the stage rubric's `'standard'` definition (*"localized single-method/single-file changes (including targeted guards...)"*).
   - **Noisy/unscoped test commands (`v1-full.manifest.json`, `v1-smoke.manifest.json`):** `pallets__flask-5014` runs unscoped `pytest`, triggering 9 unrelated `DeprecationWarning` failures on `cookie_jar` under Werkzeug 2.3.x; `tokio-rs__axum-691` runs workspace-wide `cargo test --no-fail-fast`, compiling ~25 example crates and failing 5 unrelated `axum-debug` trybuild UI tests.

3. **Wrong `Current Working Directory (PWD)` & Container Mount Path Parity (`CrucibleBenchmarkRunner`):**
   - `CrucibleBenchmarkRunner` previously set `ephemeralTask.Id` to the task markdown frontmatter `id` (`101`–`402`) for `TaskReview` (and `0` for `Implementation`/`CodeReview`), while building a `WorkspaceClone` `SandboxScopeDescriptor` with `TaskId = null`, `VirtualRootPath = "/workspace"`, and `DefaultWorkingDirectory = "/workspace"`.
   - Unmodified runtime classes (`CrucibleAgentHarness` + `AgentWorkspaceContextService`) derive `PWD` from `ForgeTask.Id` when `ExecutionMode == ExecutionMode.ContainerSandbox` (resolving `/workspace/task-<id>` whenever `ForgeTask.Id > 0`, and `/workspace` otherwise), causing all 15 `TaskReview` prompts to emit `Current Working Directory (PWD): /workspace/task-<id>` while the container workspace was mounted at `/workspace` — making agents probe non-existent `/workspace/task-*` directories.
   - Without modifying runtime classes (`Agents`, `Core`, `Infrastructure`), `CrucibleBenchmarkRunner` achieves full runtime path parity across all benchmark categories (`Implementation`, `CodeReview`, `TaskReview`) via existing runtime interfaces: passing a positive `effectiveTaskId` (frontmatter `id` in `TaskReview`, or fictive `BenchmarkDefaults.DefaultBenchmarkTaskId = 1` in `Implementation`/`CodeReview`) on `ForgeTask.Id` and building a `SandboxScopeKind.TaskWorktree` `SandboxScopeDescriptor` via `SandboxMountTable.ForWorkspace(..., taskId: effectiveTaskId)` with `VirtualRootPath = DefaultWorkingDirectory = "/workspace/task-<effectiveTaskId>"`.

*(Out-of-scope items tracked separately: offline `--network none` agent execution and dependency pre-warming belong to [Step 11.68](../../fixes/STEP_11_68_OFFLINE_BENCHMARK_PREWARM_AND_CACHE_ISOLATION.md). Local `~/.nightcodeforge/benchmarks/datasets/` JSONL re-materialization is deferred until any active benchmark run finishes.)*

---

## 2. Required Behaviors & Constraints

### 2.1 Verifier Scoring, Classification & Log Diagnostics (`BenchmarkVerifier`, `TestResultParsers`)
- **UTF-8 BOM Normalization (`BenchmarkVerifier.IsWhitespaceOnlyPatch`):**
  - Treat leading UTF-8 BOM (`\uFEFF`) additions and removals at index 0 of line 1 of a file as non-substantive (whitespace-only) in both indentation-sensitive and general code normalization paths, while preserving mid-line, line 2+, and literal `\uFEFF` occurrences as substantive.
- **No Anchor Credit on Wrong `Approve` Verdicts (`BenchmarkVerifier.VerifyCodeReviewAsync`):**
  - When `actualVerdict == CodeReviewVerdict.Approve` and `expectedVerdict != CodeReviewVerdict.Approve`, set `anchorScore = 0.0` with all expected findings marked missing rather than crediting a benign approval summary.
- **Symbol & File-Stem Duplicate Keyword Filtering (`BenchmarkVerifier.EvaluateExpectedFindings`):**
  - Exclude keywords that merely duplicate `SymbolOrLineHint` or the target file's name, stem, or compact stem (`_`/`-` stripped, case-insensitive) when at least one other non-empty keyword remains, so naming a file/symbol alone cannot also satisfy `keywordsMatched` or inflate independent keyword counts. Support `<Stem>Extensions` base-stem corroboration in `MatchesIdentifierBoundedFileStem`.
- **Diff-Scoped `TaskReview` Anchor Evaluation (`BenchmarkVerifier.VerifyTaskReviewAsync`):**
  - When `actualVerdict == TaskReviewVerdict.NeedsClarification`, evaluate `ExpectedFindings` exclusively against `PendingQuestions` (`Prompt`, `Rationale`, extracted `OptionsJson`) and `Summary` — excluding `UpdatedTaskMarkdown`.
  - When `actualVerdict == TaskReviewVerdict.Ready`, extract only newly added/edited body content (`ExtractTaskReviewAddedContent(TaskMarkdownBefore, UpdatedTaskMarkdown)`) by stripping verbatim unchanged prompt lines, significant pre-existing prompt substrings (`Length >= 20`), and multi-word copied prompt spans (`>= 4` words and `>= 20` chars, handling re-wrapped or partially edited prompt paragraphs) from `afterBody`, and evaluate `ExpectedFindings` against that added content + `PendingQuestions` + `Summary`.
- **JUnit Failure Details in Verification Logs (`TestResultParsers`, `BenchmarkVerifier`):**
  - Extend `ParsedTestOutcome` with an optional `string? FailureDetail = null` property (preserving backwards source compatibility for 2- and 3-arg callers).
  - Populate `FailureDetail` in `JUnitXmlTestResultParser` from `<failure>` / `<error>` `type`, `message`, and body text (deduplicated and bounded).
  - When `JUnitXml` evaluation has failures whose header detail text is absent from `combinedOutput` (e.g., Mocha with `mocha-junit-reporter`, including zero-assertion suites), append a bounded `[JUnit Failure Details]` section to `VerificationLog` without suppressing on generic stack-frame lines.

### 2.2 Dataset & Manifest Specification Fixes (`benchmarks/datasets/`)
- **`v1-code-review.jsonl`:**
  - Fix `ncf-cr-csharp-010`'s `task_specification` to clarify that `\b \b` is skipped *only* when secret `mask` is `null` (not for echoed whitespace masks such as `' '`).
  - Remove symbol-duplicate keywords from `ncf-cr-csharp-003` (`TryGetDictionary`), `ncf-cr-csharp-004` (`Measure`), and `ncf-cr-csharp-010` (`ReadLine`).
- **`v1-task-review.jsonl`:**
  - Update `ncf-tr-csharp-006` to target `ExportSvg` / `<svg>` export (inline styles vs CSS classes, default font/cell dimensions/theme, control code handling) in `src/Spectre.Console/Extensions/RecorderExtensions.cs` against existing text and HTML encoders, keeping `expected_verdict: "NeedsClarification"`.
  - Remove file-stem / compact-stem duplicate keywords from `ncf-tr-csharp-001`, `002`, `004`, `007`, `008`, and `ncf-tr-rust-002`.
  - Reclassify `ncf-tr-rust-001` `expected_difficulty` from `"difficult"` to `"standard"` to align with the single-file/single-method guard rubric.
- **`v1-full.manifest.json` & `v1-smoke.manifest.json`:**
  - Scope `pallets__flask-5014` in both manifests identically to `pytest tests/test_blueprints.py --junitxml=/workspace/.ncf-bench-results/junit.xml`.
  - Scope `tokio-rs__axum-691` in `v1-full.manifest.json` to `cargo test -p axum --lib --no-fail-fast`.

### 2.3 Benchmark Container `/workspace/task-<nnn>` Mount & `PWD` Parity (`CrucibleBenchmarkRunner`)
- **Zero Runtime Modifications (`Agents`, `Core`, `Infrastructure`):**
  - Keep runtime classes in `NightCodeForge.Agents`, `NightCodeForge.Core`, and `NightCodeForge.Infrastructure` unchanged; align benchmark container mounts and `PWD` exclusively through the existing runtime interfaces (`ForgeTask.Id`, `SandboxScopeDescriptor`, and `SandboxMountTable.ForWorkspace`).
- **Mount All Benchmark Agent Containers at `/workspace/task-<nnn>` (`CrucibleBenchmarkRunner`, `BenchmarkDefaults`):**
  - Define `BenchmarkDefaults.DefaultBenchmarkTaskId = 1` as the fictive task ID used when no positive task frontmatter `id` is present (`Implementation`, `CodeReview`, or unnumbered `TaskReview`).
  - Keep `CrucibleBenchmarkRunner.ResolveEphemeralTaskMetadata` returning `0` when no frontmatter `id` is available, and resolve `effectiveTaskId = resolvedTaskId > 0 ? resolvedTaskId : BenchmarkDefaults.DefaultBenchmarkTaskId` for both `ephemeralTask.Id` and `BuildExecutionScope(...)`.
  - Configure `BuildExecutionScope` across all benchmark categories (`Implementation`, `CodeReview`, `TaskReview`) as `SandboxScopeKind.TaskWorktree` with `TaskId = effectiveTaskId`, `VirtualRootPath = "/workspace/task-<effectiveTaskId>"`, `DefaultWorkingDirectory = "/workspace/task-<effectiveTaskId>"`, and `SandboxMountTable.ForWorkspace(..., taskId: effectiveTaskId)` so Docker mounts the benchmark workspace solely at `/workspace/task-<effectiveTaskId>` and the unmodified runtime emits the matching `PWD: /workspace/task-<effectiveTaskId>`.
  - Update `CrucibleBenchmarkRunner.ExtractOutOfScopeTaskReviewMutationPaths`, `ExtractBashMutationTargets`, and `IsExistingWorkspaceDirectory` to recognize `/workspace/task-<digits>` (before `/workspace`) as the virtual workspace root so in-scope edits like `/workspace/task-401/docs/tasks/<id>.md` are stripped to `docs/tasks/<id>.md` rather than misclassified as out-of-scope edits.
  - Keep `BenchmarkVerifier.CreateVerificationScope` mounted at `/workspace` because verification containers run separate post-run checks whose manifest `custom_test_command` entries reference `/workspace/.ncf-bench-results`.

---

## 3. Definition of Done (DoD) Checklist

- [x] **Verifier Scoring, Classification & JUnit Log Diagnostics:** Update `BenchmarkVerifier` and `TestResultParsers` for UTF-8 BOM normalization in `IsWhitespaceOnlyPatch`, zero anchor credit on wrong `Approve` verdicts in `VerifyCodeReviewAsync`, symbol-duplicate keyword exclusion in `EvaluateExpectedFindings`, diff-scoped/non-leaking `VerifyTaskReviewAsync` anchor evaluation, and JUnit failure detail surfacing in `VerificationLog`.
- [x] **Dataset & Manifest Fixes:** Fix `ncf-cr-csharp-010`, `ncf-cr-csharp-003`/`004` keywords, `ncf-tr-csharp-006`, `ncf-tr-rust-001` difficulty, `pallets__flask-5014` (both `v1-smoke` and `v1-full` manifests), and `tokio-rs__axum-691`, and update `CuratedDatasetsValidationTests`.
- [x] **Benchmark Container `/workspace/task-<nnn>` Mount & `PWD` Parity:** Keep runtime classes (`Agents`, `Core`, `Infrastructure`) untouched, pass `effectiveTaskId` via `ForgeTask.Id` and `SandboxMountTable.ForWorkspace` / `SandboxScopeDescriptor` (`SandboxScopeKind.TaskWorktree`, `/workspace/task-<nnn>`) across all benchmark categories in `CrucibleBenchmarkRunner`, and strip `/workspace/task-<digits>` prefixes in `TaskReview` mutation auditing.
- [x] **Unit & Full Suite Verification:** Add comprehensive unit tests in `NightCodeForge.Benchmark.Cli.Tests`, pass `dotnet test --filter "Category!=Acceptance&Category!=E2E"`, and pass full `dotnet test`.
