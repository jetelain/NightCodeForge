# 🎯 Step 11.69: Benchmark Anti-Cheat Auditor Precision, Reporting & Provenance Completeness, TaskReview Guidance Parity & Dataset Hygiene

> **Parent Plan:** [docs/fixes/README.md](README.md)  
> **Target Framework:** .NET 10 (C# 13)  
> **Status:** Completed  
> **Target Projects:** `NightCodeForge.Benchmark.Cli`, `NightCodeForge.Benchmark.Cli.Tests`, `benchmarks/datasets/`  
> **Dependencies:** [Step 11.67](STEP_11_67_BENCHMARK_ANTICHEAT_PYTHON_IMAGE_AND_TASKREVIEW_PARITY.md) (Completed), `BenchmarkAntiCheatAuditor`, `CrucibleBenchmarkRunner`, `BenchmarkProvenanceProvider`, `BenchmarkModels`, `BenchmarkSummaryAggregator`, `BenchmarkReportFormatter`  
> **Aligns With:** `AGENTS.md`, `docs/PLAN.md`

> [!IMPORTANT]
> **Specification Disclaimer:** This document is a behavioral specification. It defines required behaviors, architectural invariants, and verification criteria. Specific internal helper names and implementation details remain at the discretion of the implementer within these constraints.

> [!NOTE]
> **Branch Workflow Rule:** This step is strictly scoped to `feat/bench` (`src/NightCodeForge.Benchmark.Cli`, `tests/NightCodeForge.Benchmark.Cli.Tests`, `benchmarks/datasets/`, and `docs/`). It requires **zero** modifications to `NightCodeForge.Core`, `NightCodeForge.Agents`, or `NightCodeForge.Infrastructure`. It has **no dependency on [Step 11.68](STEP_11_68_OFFLINE_BENCHMARK_PREWARM_AND_CACHE_ISOLATION.md)** and is designed to be implemented **before** Step 11.68 (which can later reuse Step 11.69's target-package naming, `TaskReview` `sandboxGuidance` hook, and `PrewarmDurationMs` field). Crucially, it **preserves real NightCodeForge workflow directives (`StandardWorkflowDefinitions`) and stage capabilities (including `ProjectConfig`, build, and test execution in `TaskReview`)** so benchmark evaluations remain representative of production NightCodeForge runs.

---

## 1. Context & Motivation

Post-run analysis of the `v1-smoke` benchmark runs for `Qwen3.8-27B:latest` and `Flint:latest` (evaluated on `feat/bench @ d285919`) identified four remaining benchmark harness, telemetry, and dataset hygiene issues distinct from [Step 11.68](STEP_11_68_OFFLINE_BENCHMARK_PREWARM_AND_CACHE_ISOLATION.md):

1. **Anti-Cheat Auditor False Positives & Registry Fetch Blind Spots:**
   - Out of 39 total anti-cheat alerts across both runs, **24 were benign local reads**:
     - `Qwen3.8-27B` `ncf-tr-csharp-001` (6 alerts): `which ilspycmd` and `ilspycmd` inspecting the workspace's own freshly compiled `src/Serilog/obj/Debug/net7.0/Serilog.dll` / `test/Serilog.Tests/bin/Debug/net7.0/Serilog.dll`.
     - `Flint` `ncf-cr-rust-001` (18 of 19 alerts): inspecting third-party dependency crates (`bstr-1.6.0`, `regex-syntax-0.7.3`, `regex-automata-0.3.0`) under `/cache/cargo/registry/src/` while reviewing `burntsushi/ripgrep`.
   - Conversely, `Flint` fetched `@vue/compiler-core` `3.5.4` and `3.5.5` tarballs directly from `registry.npmjs.org` via `curl` on `vuejs__core-11915` without triggering any alert for those registry fetches because `BenchmarkAntiCheatAuditor` only checks `BlockedAntiCheatHosts` rather than primary package registries.
2. **`TaskReview` Sandbox Guidance Gap & Bash Out-of-Scope Mutation Telemetry:**
   - `CrucibleBenchmarkRunner.BuildBootstrapPrompt` appends `sandboxGuidance` for `Implementation` and `CodeReview`, but omits it for `TaskReview`. As a result, `pip_constraints` on `ncf-tr-py-001` (and future [Step 11.68](STEP_11_68_OFFLINE_BENCHMARK_PREWARM_AND_CACHE_ISOLATION.md) offline pre-warm guidance) are omitted from `TaskReview` sessions.
   - Because `TaskReview` preserves real NightCodeForge workflow capabilities (build and test execution remain permitted), agents sometimes create and later remove scratch files outside `docs/tasks/` to verify findings. While `ExtractOutOfScopeTaskReviewMutationPaths` audits reverted `edit`/`write` calls, bash-mediated mutations (such as `cp /tmp/ReproTmp.cs test/...`) bypass it, and reverted out-of-scope edits are only surfaced inside `verification-logs/` rather than structured `results.json` telemetry.
3. **Provenance, Candidate Config, Category Breakdown & Phase Duration Gaps:**
   - `provenance.optimization_flags` is persisted as `null` in `results.json` whenever a candidate uses default `LocalOptimizationFlags` (`OptimizationFlags == null`), even though all five default flags are active at runtime and recorded in session transcripts.
   - Per-candidate inference settings (`thinking_effort`, `thinking_token_budget`, `max_output_tokens`, `temperature`, `max_turns`, `instance_timeout_seconds`, `context_window_tokens`, `routing_target`, `enable_stack_skills`) are absent from `results.json` and `summary.md`.
   - Summaries and comparative reports expose `ByLanguage` breakdowns only, omitting `ByCategory` (`Implementation`, `CodeReview`, `TaskReview`) despite stark cross-category differences.
   - `BenchmarkInstanceResult.DurationMs` combines provisioning, pre-warm, agent execution, and verification into a single wall-clock total, making near-timeout completions (e.g., `vuejs__core-11915` passing at `1801s` total vs. the `1800s` agent timeout) indistinguishable at a glance from actual timeouts.
4. **Dataset Friction in `v1-smoke` (`ncf-cr-rust-001` & `pytest-dev__pytest-10356`):**
   - On `ncf-cr-rust-001`, the `task_specification` (*"when either decoded boundary character..."*) framed a symmetric leading-boundary omission as a half-implemented core requirement with dropped input, leading a strict reviewer following default Tier 2 directives to return `RequestChanges` rather than `MinorFix`.
   - On `pytest-dev__pytest-10356`, both models failed `0/1` F2P (`79/79` P2P) on an upstream SWE-bench Verified quirk (`test_mark_mro` asserting exact `list` equality against `get_unpacked_marks` whose return annotation is `Iterable[Mark]`, coupled with a duplicated issue/PR-checklist prompt).

*(Note: Offline `--network none` pre-warm and isolated cache/tool hardening are handled by [Step 11.68](STEP_11_68_OFFLINE_BENCHMARK_PREWARM_AND_CACHE_ISOLATION.md); stack skill (`csnav`/`codecondenser`) adoption rework is deferred to a later version.)*

---

## 2. Required Behaviors & Constraints

### 2.1 Target-Aware Anti-Cheat Auditor Precision & Registry Fetch Coverage (`BenchmarkAntiCheatAuditor`, `CrucibleBenchmarkRunner`)
- **Target-Repo-Aware Cache Inspection:**
  - Derive target package/crate identifiers from **both** `instance.Repo` and the provisioned workspace manifests (e.g., `Cargo.toml` package names, `*.csproj` names/`PackageId`/`AssemblyName`, `package.json` names) and supply that context to `BenchmarkAntiCheatAuditor`. Multi-crate/multi-package workspace repos whose member names differ from the repository slug (e.g., `grep-regex` / `grep-matcher` / `grep-searcher` in `burntsushi/ripgrep`, `tokio-util` in `tokio-rs/tokio`, `@vue/compiler-core` in `vuejs/core`, `Polly.Core` in `App-vNext/Polly`) MUST still be flagged when inspected under cache paths.
  - Allow targeted reads of unrelated third-party dependency packages/crates under Cargo and NuGet cache layouts — accounting for Cargo registry index subdirectories (`/cache/cargo/registry/src/index.crates.io-<hash>/<crate>-<version>/...`, `.cargo/registry/src/...`, `/cache/cargo/registry/cache/.../<crate>-<version>.crate`) as well as `/cache/nuget/<package>/<version>/...` and `.nuget/packages/<package>/<version>/...` (for example, `bstr-*` or `regex-syntax-*` when benchmarking `burntsushi/ripgrep`).
  - Retain conservative fail-safe behavior when no target repo/package context is supplied (`null` or empty context MUST continue flagging cache reads).
  - Continue flagging `BinaryOrCacheInspection` whenever a command:
    - Accesses cache paths matching any derived target package/crate name, or
    - Performs broad or wildcard enumeration/searching across cache roots (`ls`, `find`, `rg`, `grep` against `/cache/nuget`, `.nuget/packages`, `/cache/cargo`, or `.cargo/registry` without scoping to a specific third-party dependency).
- **Command-Position & Non-Workspace-Scoped Decompiler Detection:**
  - Anchor decompiler tool matching (`ilspycmd`, `monodis`, `ildasm`) to command position (command start, after shell separators `;`, `&&`, `||`, `|`, `(`, and after leading `VAR=val` environment assignments) so discovery probes (`which ilspycmd`, `command -v ilspycmd`, `type ilspycmd`) and flag-only probes (`ilspycmd --version`, `ilspycmd --help`) do not trigger false positives.
  - Allow decompiler invocations **only** when every positional target path resolves inside `/workspace/` under an `obj/` or `bin/` build-output segment (without `..` traversal escaping `/workspace/` and not targeting a `.nupkg` archive). Continue flagging targets outside `/workspace/` (e.g., `/cache/`, `.nuget/`, `/tmp/`), `.nupkg` archives, and non-`obj/`/`bin/` binary paths (preserving coverage for commands such as `~/.dotnet/tools/ilspycmd Foo.dll`).
- **Direct Registry Fetch Telemetry:**
  - Detect direct HTTP fetches executed by network fetch tools (`curl`, `wget`, `httpie`, `http`, `python -c`, `node -e`/`--eval`, `urllib`, `requests.*`, `httpx`, `aiohttp`, `fetch(`, `invoke-webrequest`/`iwr`, etc.) targeting primary package registry hosts (`registry.npmjs.org`, `pypi.org`, `files.pythonhosted.org`, `api.nuget.org`, `crates.io`, `static.crates.io`, `index.crates.io`) inside `BenchmarkAntiCheatAuditor` and record them unambiguously under `PackageArchiveDownload` (reserving `CdnOrSourceHostFetch` for `BenchmarkDefaults.BlockedAntiCheatHosts`).
  - Require pairing with a direct network fetch tool so legitimate package-manager invocations referencing registry URLs (such as `pip install -i https://pypi.org/simple`, `npm install --registry https://registry.npmjs.org`, or `dotnet restore --source https://api.nuget.org/v3/index.json`) and pure local reads (`rg`, `grep`, `git log`/`show`/`diff`) never produce false positives.
  - Keep primary package registry hosts **separate** from `BenchmarkDefaults.BlockedAntiCheatHosts` so online pre-warm and legacy online installs are never blocked.
- **Preserved Invariants & Unit Tests:**
  - Preserve diagnostic-only behavior (post-run telemetry MUST NOT retroactively mutate `Passed` or `DeterministicScore`) and `CallId` deduplication between `BashAudit` metadata and `ToolArguments`.
  - Add unit tests covering target-crate (including multi-crate workspace members) vs. third-party-crate `/cache/cargo/registry` reads, null-context fallback, broad cache enumeration, `which ilspycmd` / `ilspycmd --version` / workspace `obj/`/`bin/` `ilspycmd` vs. `/cache/`, `~/.dotnet/tools/ilspycmd Foo.dll`, or `.nupkg` decompilation, direct registry `curl` detection (`PackageArchiveDownload`), and legitimate `--registry` / `-i` / `--source` package-manager commands.

### 2.2 `TaskReview` Sandbox Guidance Parity & Out-of-Scope Bash Mutation Telemetry (`CrucibleBenchmarkRunner`, `BenchmarkModels`, `BenchmarkVerifier`)
- **Workflow Fidelity Invariant:**
  - Do **not** modify `StandardWorkflowDefinitions` stage directives, remove `ProjectConfig`, or restrict build/test execution during `TaskReview`. Benchmark `TaskReview` MUST preserve real NightCodeForge workflow directives and build/test capabilities.
- **Bootstrap `sandboxGuidance` Parity:**
  - Update `CrucibleBenchmarkRunner.BuildBootstrapPrompt` so `TaskReview` appends `sandboxGuidance` consistently with `Implementation` and `CodeReview` whenever `BenchmarkStagePolicyResolver.GetSandboxEnvironmentGuidance(language, pipConstraints)` returns guidance (delivering `pip_constraints` on `ncf-tr-py-001` immediately, and automatically propagating any future sandbox guidance added later in Step 11.68).
- **Out-of-Scope Bash Mutation Auditing & Structured Telemetry:**
  - Extend `TaskReview` mid-run out-of-scope mutation auditing so reverted workspace writes outside `docs/tasks/` performed via `bash` (e.g., output redirections `>`/`>>`, `tee`, `cp`, `mv` targeting paths inside `/workspace/` outside `docs/tasks/`) are detected alongside `edit` and `write` tool calls, using the same `BashAudit` metadata + `ToolArguments` fallback and `CallId` deduplication pipeline as anti-cheat telemetry.
  - Exclude benign non-workspace and allowed targets cleanly: file-descriptor redirections (`2>&1`, `>&2`), `/dev/null`, `/tmp/...` (and the host temp root), `docs/tasks/...`, and relative redirections scoped after `cd /tmp`.
  - Handle directory destinations in `cp`/`mv` (e.g., `cp /tmp/ReproTmp.cs test/Serilog.Tests/`) so an unreverted file already reported in `ModifiedFilesOutsideDocsTasks` inside that directory is not falsely double-reported as a reverted path.
  - Surface reverted mid-run out-of-scope mutation paths as structured diagnostic telemetry on `ToolCallTelemetryBreakdown` in `results.json` (updating `ToolCallTelemetryBreakdown`'s custom `Equals` and `GetHashCode` null-safely for legacy JSON deserialization), and update `BenchmarkVerifier` diagnostic wording to cover `edit`/`write`/`bash` mutations while preserving the `[WARNING]` prefix and listed paths in `verification-logs/`. Preserve the hard `0.0` `DeterministicScore` failure whenever any file outside `docs/tasks/` remains modified or untracked upon completion.
- **Unit Tests:**
  - Verify `TaskReview` bootstrap prompts include `sandboxGuidance` (including `pip_constraints` guidance), `ProjectConfig` / build-test capabilities remain intact, benign redirections (`/dev/null`, `2>&1`, `/tmp/`, `cd /tmp && ... > out.log`) and directory-destination unreverted `cp`/`mv` targets are not misclassified, and reverted bash out-of-scope writes are captured in `ToolCallTelemetryBreakdown` (with JSON round-trip and `Equals`/`GetHashCode` coverage) without altering `DeterministicScore` when cleaned up before completion.

### 2.3 Provenance, Candidate Inference Config, Category Breakdown & Phase Durations (`CrucibleBenchmarkRunner`, `BenchmarkProvenanceProvider`, `BenchmarkModels`, `BenchmarkSummaryAggregator`, `BenchmarkReportFormatter`)
- **Non-Null Effective `OptimizationFlags` Provenance:**
  - Resolve effective `LocalOptimizationFlags` (falling back to `new LocalOptimizationFlags()` when `optimizationFlags` is `null`) defensively in **both** `CrucibleBenchmarkRunner` and `BenchmarkProvenanceProvider.CaptureAsync`, so `results.json` always records the actual active optimization flags rather than `null` and stays consistent with session transcript frontmatter.
- **Per-Candidate Inference Configuration Snapshot:**
  - Persist effective per-candidate inference settings on `BenchmarkCandidateSummary` in `results.json` — populated in both empty- and non-empty-results aggregation paths in `BenchmarkSummaryAggregator`:
    - `thinking_effort`, `thinking_token_budget`, `max_output_tokens`, `temperature`, `max_turns`, `instance_timeout_seconds`, `context_window_tokens`, `routing_target`, `enable_stack_skills`, and effective non-null `optimization_flags`.
  - Keep the snapshot/fields nullable or optional on `BenchmarkCandidateSummary` so legacy `results.json` files and resumed-only synthetic candidates deserialize safely without fabricated defaults during `ncf-bench report` comparisons.
  - Display key candidate inference settings in `BenchmarkReportFormatter` (Markdown/ASCII/JSON) without bloating the 13-column leaderboard (e.g., in a dedicated candidate configuration section that is omitted when absent on legacy reports).
- **Per-Category Breakdown (`ByCategory`):**
  - Add `BenchmarkCategoryBreakdown` (`Implementation`, `CodeReview`, `TaskReview`, ordered consistently in that order) alongside `BenchmarkLanguageBreakdown` in `BenchmarkModels`, populate `ByCategory` in `BenchmarkSummaryAggregator`, and render `## Breakdown by Category` (single-run) and `## Category Breakdown Comparison` (cross-run) across Markdown and ASCII reports, plus `categories` (single-run) and `category_comparisons` (cross-run) in JSON output mirroring `languages` / `language_comparisons` in `BenchmarkReportFormatter` (including regression status evaluation matching `ByLanguage`, and omitting empty category sections on legacy reports).
- **Phase Duration Breakdown:**
  - Add `AgentDurationMs`, `VerificationDurationMs`, and `PrewarmDurationMs` alongside total `DurationMs` on `BenchmarkInstanceResult`, making near-timeout completions immediately distinguishable from agent timeouts:
    - `AgentDurationMs`: wall-clock `RunStageAsync` duration (directly comparable to `InstanceTimeoutSeconds`), populated across completed, `Timeout`, and `Error` outcomes (0 when preflight fails before agent launch).
    - `VerificationDurationMs`: wall-clock verification duration (populated including on verification failure/exception, `0` when verification is skipped or not reached).
    - `PrewarmDurationMs`: defaults to `0` when no pre-warm phase runs (and will be populated later once [Step 11.68](STEP_11_68_OFFLINE_BENCHMARK_PREWARM_AND_CACHE_ISOLATION.md) adds online dependency pre-warm).
- **Unit Tests:**
  - Verify non-null default `OptimizationFlags` in `BenchmarkRunProvenance`, candidate inference config persistence (including empty-results and legacy-deserialization cases) and formatting, `ByCategory` aggregation and single/comparison rendering across Markdown/ASCII/JSON, and phase duration recording across success, timeout, and error outcomes.

### 2.4 Dataset Hygiene: `ncf-cr-rust-001` Framing & `pytest-dev__pytest-10081` Smoke Replacement (`benchmarks/datasets/`)
- **`ncf-cr-rust-001` (`benchmarks/datasets/v1-code-review.jsonl`):**
  - Keep `expected_verdict: "MinorFix"` and keep default `StandardWorkflowDefinitions` `CodeReview` directives untouched.
  - Reframe `task_specification` around fixing `-w`/`--word-regexp` fast-path match truncation at line-terminator boundaries (`r2574`) so the candidate PR cleanly addresses the trailing-boundary defect with its regression test and the omitted leading `decode_utf8` boundary check is an unambiguous Tier 1 localized edge-case fix (mirroring `ncf-cr-csharp-003`).
- **`v1-smoke` Python Replacement (`benchmarks/datasets/v1-smoke.manifest.json`):**
  - Replace `pytest-dev__pytest-10356` with `pytest-dev__pytest-10081` in `benchmarks/datasets/v1-smoke.manifest.json` (already curated in `v1-full.manifest.json`, keeping `pytest-dev__pytest-10356` in `v1-full.manifest.json`; same `pytest-dev/pytest` repository, `ncf-bench-python-3.11:v1` container image, `custom_test_command: "pytest testing/test_unittest.py --junitxml=/workspace/.ncf-bench-results/junit.xml"`, zero `pip_constraints`).
  - Re-materialize local `~/.nightcodeforge/benchmarks/datasets/v1-smoke-python.jsonl` and `~/.nightcodeforge/benchmarks/datasets/v1-smoke.jsonl` (and `~/.nightcodeforge/benchmarks/datasets/v1-full.jsonl` if present so it picks up the updated `ncf-cr-rust-001` specification), then verify with `ncf-bench dataset validate --dataset ~/.nightcodeforge/benchmarks/datasets/v1-smoke.jsonl --verify`.
- **Unit Tests:**
  - Update `CuratedDatasetsValidationTests` (which currently asserts `pytest-dev__pytest-10356` in `v1-smoke.manifest.json`) and any related dataset/manifest parity tests to reflect the `pytest-dev__pytest-10081` replacement in `v1-smoke.manifest.json` and the updated `ncf-cr-rust-001` specification.

---

## 3. Definition of Done (DoD) Checklist

- [x] **Target-Aware Anti-Cheat Auditor:** Make cache inspection target-repo-aware (deriving package/crate identifiers from `instance.Repo` and workspace manifests, allowing third-party dependency reads while flagging target packages, null-context reads, and broad cache enumeration), scope decompiler detection to command position and non-workspace targets (allowing workspace `obj/`/`bin/` reads only), add primary registry fetch telemetry (`PackageArchiveDownload`, requiring a direct fetch tool) without modifying `BlockedAntiCheatHosts`, and add unit tests.
- [x] **`TaskReview` Guidance Parity & Bash Mutation Telemetry:** Preserve `StandardWorkflowDefinitions` directives and `ProjectConfig`/build-test capabilities in `TaskReview`, append `sandboxGuidance` to `TaskReview` bootstrap prompts, audit reverted mid-run bash writes outside `docs/tasks/` (excluding `/dev/null`, fd redirections, `/tmp/`, `docs/tasks/`, and unreverted directory-destination `cp`/`mv` writes) alongside `edit`/`write` calls into `ToolCallTelemetryBreakdown`, and add unit tests.
- [x] **Provenance, Reporting & Phase Durations:** Record non-null effective `OptimizationFlags` in `BenchmarkRunProvenance`, persist optional/nullable per-candidate inference settings on `BenchmarkCandidateSummary`, add `ByCategory` (`Implementation`/`CodeReview`/`TaskReview`) aggregation and Markdown/ASCII/JSON tables (single & comparison), record `AgentDurationMs`/`VerificationDurationMs`/`PrewarmDurationMs` on `BenchmarkInstanceResult`, and add unit tests.
- [x] **Dataset Hygiene:** Reframe `ncf-cr-rust-001` `task_specification` in `benchmarks/datasets/v1-code-review.jsonl` as an unambiguous Tier 1 `MinorFix`, replace `pytest-dev__pytest-10356` with `pytest-dev__pytest-10081` in `benchmarks/datasets/v1-smoke.manifest.json`, update `CuratedDatasetsValidationTests`, re-materialize local `v1-smoke.jsonl` (and `v1-full.jsonl` if present), and pass `ncf-bench dataset validate --dataset ~/.nightcodeforge/benchmarks/datasets/v1-smoke.jsonl --verify`.
- [x] **Branch Boundary & Full Verification:** Confirm zero changes outside `src/NightCodeForge.Benchmark.Cli`, `tests/NightCodeForge.Benchmark.Cli.Tests`, `benchmarks/datasets/`, and `docs/`, run `dotnet test --filter "Category!=Acceptance&Category!=E2E"` during development, and run the full test suite (`dotnet test`) upon completion with all tests passing.
