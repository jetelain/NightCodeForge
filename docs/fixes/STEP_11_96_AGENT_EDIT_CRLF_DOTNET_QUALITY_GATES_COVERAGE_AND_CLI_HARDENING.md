# 🛠️ Step 11.96: Agent `edit` CRLF Integrity, .NET Quality Gates (`testCommand` / MTP / Coverage) & `ncf` CLI Hardening

> **Bug Fix & .NET Workflow Step (CRLF `edit` Normalization, Custom `testCommand` & MTP Support, Multi-Project Cobertura Deduplication & `ncf` CLI Hardening)**  
> *Parent Plan:* [Bug Fixes & Resiliency Roadmap](README.md)  
> *Target Release:* `v0.1.0` (Priority 3 — High)  
> *Target Framework:* .NET 10 (C# 13) | *Status:* Completed  
> *Target Projects:* [`src/NightCodeForge.Core`](../../src/NightCodeForge.Core), [`src/NightCodeForge.Agents`](../../src/NightCodeForge.Agents), [`src/NightCodeForge.Cli`](../../src/NightCodeForge.Cli), [`tests/NightCodeForge.Core.Tests`](../../tests/NightCodeForge.Core.Tests), [`tests/NightCodeForge.Agents.Tests`](../../tests/NightCodeForge.Agents.Tests), [`tests/NightCodeForge.Cli.Tests`](../../tests/NightCodeForge.Cli.Tests)  
> *Aligns With:* [AGENTS.md](../../AGENTS.md), [docs/PLAN.md](../PLAN.md)

> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Problem Statement & Motivation

Reviewing end-to-end `.NET` development workflows (agent editing, deterministic build/test/coverage gates, and `ncf` CLI onboarding) surfaces four high/medium reliability gaps for Windows + `.NET` repositories:
1. **`edit` Tool Fails or Corrupts Windows CRLF Files (`replace_all: false`):** EOL normalization (`\n` ↔ `\r\n`) in `WorkspaceFileToolModule` runs only in the `replaceAll == true` branch. With the default `replaceAll == false`, multi-line LLM edits (`\n`) miss exact matching against Windows CRLF files—throwing `"exact oldText not found"` immediately on whitespace-sensitive files (`.yml`/`.yaml`/`.py`), and falling through on `.cs`/`.csproj`/`.razor`/`.slnx` to `ApplyIndentationTolerantEdit`, where clamping negative indent deltas (`Math.Max(0, ...)`) destroys outdented lines (closing `}`, `else`) and asymmetric blank-line trimming duplicates blank lines.
2. **Custom `testCommand` Discarded & .NET 10 MTP Broken by `test-with-coverage`:** Default pipeline composite stages run `test-with-coverage` (`CoverageCommand`), yet `CodeStackPresets.ResolveConfig` discards any explicit `testCommand` from `.nightcodeforge/config.json` (or `PipelineDataBag`) that cannot be augmented by `TryDeriveDotNetCoverageCommand` (chained `dotnet test A.csproj && dotnet test B.csproj`, env-prefixed `ASPNETCORE_ENVIRONMENT=Testing dotnet test`, or `./scripts/test.sh`), silently replacing it with the generic preset `dotnet test --no-build --collect:"XPlat Code Coverage" --logger trx`. For .NET 10 Microsoft.Testing.Platform (`dotnet test -- --coverage --report-trx`), both `DotNetCliCommandHelper` and `AuditCommand` inject incompatible VSTest-only flags (`--collect`, `--logger`, `--filter`) before `--` (while VSTest RunSettings commands such as `dotnet test ... -- RunConfiguration.DisableAppDomain=true` DO expect flags before `--`). Additionally, `DeterministicSastStage` skips `DeterministicStagePathHelper.ResolveConfigRoot`, ignoring uncommitted host `.nightcodeforge/config.json` SAST settings in WSL2 mode, while stage-configured `DeterministicStageConfig.Command` overrides for `DeterministicBuild`, `DeterministicTest`, and `DeterministicTestWithCoverage` are unreachable dead code in `WorkflowStageRegistry` and the stage classes.
3. **Multi-Project Cobertura Coverage Double-Counting & `/bin/` Fixture Contamination:** All multi-project built-in `.NET` templates (`WebApp`, `WebApi`, `CliTool`) contain two test projects referencing `Core`. `CoverletCoverageParser.AggregateCoverageAsync` naively sums `CoveredLines` and `ValidLines` across every `coverage.cobertura.xml` file without deduplicating shared assemblies/lines, skewing coverage downward and risking false coverage-ratchet failures. Both `CoverletCoverageParser` and `TestDiagnosticsParser` also omit `/bin/` from their ignored directories (and check full host paths rather than workspace-relative paths), allowing test-fixture artifacts in `bin/` to be parsed.
4. **`ncf init`, Nested-`.csproj` Discovery, `EditorConfigService` & `CliProcessHelper` Gaps:** Re-running `ncf init` ignores an existing custom `formatCommand` in `.nightcodeforge/config.json` (failing with `MSB1011` in multi-solution repos); `CodeStackPresets.ApplyDotNetSolutionTarget` emits bare root `dotnet build` (`MSB1003`) for repos with no `.sln`/`.slnx` and nested `.csproj` files; `EditorConfigService` uses an unbounded cache without invalidation, case-insensitive keys on Linux, and a bare `catch { }` block; and `CliProcessHelper.CreateCommandSpec` fails when commands have POSIX `KEY=VAL` env prefixes (including on Windows where `cmd.exe` rejects POSIX `KEY=VAL` syntax).

---

## 2. Required Behaviors & Constraints

### 2.1 Agent `edit` Tool CRLF Normalization & Indentation-Tolerant Outdent Fix
- **Affected Files:**
  [`WorkspaceFileToolModule.cs`](../../src/NightCodeForge.Agents/Tools/WorkspaceFileToolModule.cs)
- **Requirements:**
  1. **Unified EOL Normalization for `replaceAll: false`:** Normalize `\n` ↔ `\r\n` consistently for `replaceAll == false` (matching `replaceAll == true`) before exact matching so multi-line LLM edits succeed cleanly on Windows CRLF `.yml`/`.yaml`/`.py`/`.cs`/`.csproj`/`.razor`/`.slnx` files while preserving the target file's original line ending style. Canonicalize `\r\n`/`\r` before converting to `\r\n` (never producing `\r\r\n`), normalize multi-line `newText` EOLs to match the target file even when `oldText` is single-line, and reject empty `oldText` consistently for `replaceAll == false`.
  2. **Preserve Outdented Lines & Blank-Line Parity in `ApplyIndentationTolerantEdit`:** Compute relative indentation deltas without clamping negative line deltas to zero prematurely (clamp only the final resulting column at `0` so outdented closing braces or `else` lines retain proper alignment), preserve tab/space indentation units when computing outdent deltas, and maintain leading/trailing blank-line parity between `oldText` and `newText` (preserving intentional blank-line additions/deletions and empty `newText` deletions without duplicating symmetric blank lines).

### 2.2 Preserve Custom `testCommand`, Support .NET 10 MTP & SAST/Stage Config Consistency
- **Affected Files:**
  [`CodeStack.cs`](../../src/NightCodeForge.Core/Domain/CodeStack.cs),
  [`DotNetCliCommandHelper.cs`](../../src/NightCodeForge.Core/Workflow/DotNetCliCommandHelper.cs),
  [`AuditCommand.cs`](../../src/NightCodeForge.Cli/Commands/AuditCommand.cs),
  [`DeterministicStageConfig.cs`](../../src/NightCodeForge.Core/Workflow/Configuration/DeterministicStageConfig.cs),
  [`DeterministicStagePathHelper.cs`](../../src/NightCodeForge.Core/Workflow/Stages/DeterministicStagePathHelper.cs),
  [`DeterministicSastStage.cs`](../../src/NightCodeForge.Core/Workflow/Stages/DeterministicSastStage.cs),
  [`WorkflowStageRegistry.cs`](../../src/NightCodeForge.Core/Workflow/WorkflowStageRegistry.cs),
  [`DeterministicBuildStage.cs`](../../src/NightCodeForge.Core/Workflow/Stages/DeterministicBuildStage.cs),
  [`DeterministicTestStage.cs`](../../src/NightCodeForge.Core/Workflow/Stages/DeterministicTestStage.cs),
  [`DeterministicTestWithCoverageGate.cs`](../../src/NightCodeForge.Core/Workflow/Stages/DeterministicTestWithCoverageGate.cs)
- **Requirements:**
  1. **Never Silently Discard Explicit `.NET` Custom `testCommand`:** In `CodeStackPresets.ResolveConfig`, when `preset.Name == CodeStack.DotNet` and `.nightcodeforge/config.json` (or `PipelineDataBag`) specifies an explicit `testCommand` without an explicit `coverageCommand` and `TryDeriveDotNetCoverageCommand` cannot augment it (e.g., chained commands, env-prefixed commands, or custom scripts), fall back to the user's explicit `testCommand` rather than overwriting it with `preset.CoverageCommand` (scoping this fallback to `.NET` so `ncf init`-generated Node/Python/Rust/Go configs that persist `preset.TestCommand` without `coverageCommand` continue to use their stack `CoverageCommand`).
  2. **Distinguish .NET 10 MTP from VSTest RunSettings `--`:** Detect Microsoft.Testing.Platform (MTP) when tokens after standalone `--` start with `-` (e.g., `dotnet test -- --coverage`, `dotnet test -- --report-trx`, `dotnet test -- --treenode-filter ...`) OR when native `.NET 10` MTP options (`--coverage`, `--report-trx`, `--coverage-output-format`, `--treenode-filter`, `--filter-uid`, `--filter-class`, `--filter-namespace`, `--filter-method`, `--project`, `--solution`) appear on `dotnet test`. Preserve existing VSTest RunSettings `-- Key=Value` handling (continuing to insert VSTest flags before `--`), never inject VSTest-only flags (`--collect:"XPlat Code Coverage"`, `--logger trx`, `--filter`) into MTP commands in `DotNetCliCommandHelper.TryDeriveDotNetCoverageCommand` and `AuditCommand.AuditTestFastFeedbackAsync`, and also skip `--nologo` when MTP is detected in `AuditCommand`.
  3. **SAST Config Root & Stage `DeterministicStageConfig.Command` Overrides:** Update `DeterministicSastStage` to resolve config root via `DeterministicStagePathHelper.ResolveConfigRoot` (matching Format/Build/Test stages) so uncommitted host `.nightcodeforge/config.json` SAST settings take effect in WSL2 mode. Wire up `DeterministicStageConfig.Command` for `DeterministicBuild`, `DeterministicTest`, and `DeterministicTestWithCoverage` in `WorkflowStageRegistry` and the stage classes (matching `DeterministicFormat` and `DeterministicSast`) with nullable override semantics (`null` falls through to `config.json`/preset; non-null stage overrides take precedence), specifically ensuring `DeterministicTestWithCoverageGate` passes `null` (never `WorkflowDefaults.DefaultCoverageTestCommand`) when unconfigured so repo `config.json` commands are not shadowed.

### 2.3 Multi-Project Cobertura Coverage Deduplication & `/bin/` Artifact Exclusion
- **Affected Files:**
  [`CoverletCoverageParser.cs`](../../src/NightCodeForge.Core/Workflow/CoverletCoverageParser.cs),
  [`TestDiagnosticsParser.cs`](../../src/NightCodeForge.Core/Workflow/TestDiagnosticsParser.cs)
- **Requirements:**
  1. **Merge Coverage by Package/Class/Line:** Update `CoverletCoverageParser.AggregateCoverageAsync` to deduplicate shared assemblies across multiple `coverage.cobertura.xml` files by reading direct `<class>/<lines>/<line>` elements (falling back to `<methods>/<method>/<lines>/<line>` only if direct `<lines>` is absent, avoiding Coverlet's duplicate `<methods>`/`<lines>` nodes) and merging line-level hit coverage per `(package, class, normalizedFilename, lineNumber)` via hit union (`hits > 0`) rather than naively summing `CoveredLines` and `ValidLines`, while preserving root `lines-covered`/`lines-valid` fallback for summary-only Cobertura reports (`<packages />` with no `<line>` nodes) and non-Cobertura formats.
  2. **Exclude `/bin/` Artifacts (Workspace-Relative):** Ignore `/bin/` directories alongside `/.git/`, `/node_modules/`, and `/obj/` case-insensitively against the **workspace-relative path** (rather than full host paths, so repos located under directories like `C:\bin\repo` or `/usr/local/bin/repo` are not excluded) when discovering `.trx` and `coverage*.xml` artifacts in both `CoverletCoverageParser` and `TestDiagnosticsParser`.

### 2.4 `ncf init` Custom Format Command, Nested `.csproj` Detection & `EditorConfigService` Hygiene
- **Affected Files:**
  [`InitCommand.cs`](../../src/NightCodeForge.Cli/Commands/InitCommand.cs),
  [`CodeStack.cs`](../../src/NightCodeForge.Core/Domain/CodeStack.cs),
  [`EditorConfigService.cs`](../../src/NightCodeForge.Agents/Tools/EditorConfig/EditorConfigService.cs),
  [`CliProcessHelper.cs`](../../src/NightCodeForge.Cli/Common/CliProcessHelper.cs)
- **Requirements:**
  1. **Honor Custom `formatCommand` on `ncf init` Re-Run:** Read existing `.nightcodeforge/config.json` `formatCommand` during `ncf init` (in both normal and `--dry-run` modes) so re-running `ncf init` on multi-solution repos does not fail with `MSB1011` by falling back to bare `preset.FormatCommand`. Only split into `dotnet restore <target>` + `--no-restore` when the effective `formatCommand` is a single `dotnet format` invocation; run custom or chained format commands directly without bare `dotnet restore`, and skip formatting when `formatCommand` is explicitly empty.
  2. **Nested `.csproj`/`.fsproj` Target Discovery:** Update `CodeStackPresets.ApplyDotNetSolutionTarget` to discover `.csproj`/`.fsproj` files up to 2 levels deep and target a nested project ONLY when there are no root solutions, no root projects, no nested solutions, and **exactly one** unambiguous nested project (leaving ambiguous multi-project repos untouched rather than emitting bare root `dotnet build` `MSB1003` or guessing).
  3. **`EditorConfigService` Cache Invalidation & No Silent Catch:** Replace the bare `catch { }` block in `EditorConfigService` with structured logging via a required `ILogger<EditorConfigService>` (per `AGENTS.md`), use OS-appropriate path key comparison (`Ordinal` on Linux, `OrdinalIgnoreCase` on Windows/macOS), bound cache size, and invalidate cached entries across the ancestor directory chain (detecting both edits to existing `.editorconfig` files and newly added closer `.editorconfig` files).
  4. **POSIX Env Prefix Support in `CliProcessHelper`:** Parse leading POSIX `KEY=VAL` environment assignments (including multiple assignments and quoted values) into `ProcessStartSpec.EnvironmentVariables` (merged with caller-supplied env vars) and dispatch the remaining command normally on Windows (avoiding `cmd.exe` failure on POSIX `KEY=VAL` syntax), and extract similarly or route via `/bin/sh -c` on Unix so `ncf audit` executes env-prefixed `buildCommand`/`testCommand` cleanly across platforms.

---

## 3. Non-Goals / Out of Scope

- Rewriting built-in `.NET` Clean Architecture project templates.
- Adding full Roslyn Razor symbol indexing to `RoslynSymbolIndexProvider`.

---

## 4. Verification & Acceptance Criteria

1. **Unit & Integration Tests (`NightCodeForge.Core.Tests`, `NightCodeForge.Agents.Tests`, `NightCodeForge.Cli.Tests`):**
   - [x] Verify `WorkspaceFileToolModule` `edit` with `replaceAll: false` succeeds on CRLF `.yml`/`.cs`/`.razor` files while preserving CRLF (without `\r\r\n` double-CR artifacts and including single-line `oldText` -> multi-line `newText`), preserves outdented lines and tab/space units in fuzzy mode, rejects empty `oldText`, and avoids duplicating blank lines.
   - [x] Verify `CodeStackPresets.ResolveConfig` preserves `.NET` chained/env-prefixed/scripted `testCommand` instead of replacing it with `preset.CoverageCommand` (while keeping non-`.NET` stack `CoverageCommand` behavior intact), and `DotNetCliCommandHelper` / `AuditCommand` detect .NET 10 MTP (avoiding VSTest flags and `--nologo`) while preserving VSTest RunSettings `--` flag placement.
   - [x] Verify `CoverletCoverageParser.AggregateCoverageAsync` deduplicates shared assembly lines across multiple Cobertura reports (ignoring duplicate `<methods>` line nodes and preserving summary-only `<packages />` fallback) and excludes `/bin/` artifacts workspace-relatively alongside `TestDiagnosticsParser`.
   - [x] Verify `DeterministicSastStage` uses `DeterministicStagePathHelper.ResolveConfigRoot`, `WorkflowStageRegistry` / build & test stages honor nullable `DeterministicStageConfig.Command` overrides without shadowing `config.json`, `ncf init` honors custom `formatCommand` (normal & `--dry-run`), unambiguous single nested `.csproj` repos resolve a valid build target, `EditorConfigService` logs parse errors and refreshes on `.editorconfig` edits/additions, and `CliProcessHelper` extracts/executes `FOO=bar ...` commands cleanly on both Windows and Unix.
2. **Regression Gate:**
   - [x] Run `dotnet test --filter "Category!=Acceptance&Category!=E2E"` and confirm all tests pass.
