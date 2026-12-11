# 🎨 Step 11.88: `ncf` CLI Hardening & Web UI / CSS Cleanup

> **Bug Fix, CLI Ergonomics & CSS Hygiene Step (`ncf init`/`audit`, UI State Polish & 3-Layer Pure CSS Conformance)**  
> *Parent Plan:* [Bug Fixes & Resiliency Roadmap](README.md)  
> *Source Audit:* [v0.1.0 Mainstream Readiness Audit](../V0_1_MAINSTREAM_READINESS_AUDIT.md)  
> *Audit IDs:* `M10`, `M11`, `M13`, `M14`, `L3`  
> *Target Release:* `v0.1.1` / `v0.2`  
> *Target Framework:* .NET 10 (C# 13) | *Status:* Proposed  
> *Target Projects:* [`src/NightCodeForge.Cli`](../../src/NightCodeForge.Cli), [`src/NightCodeForge.Core`](../../src/NightCodeForge.Core), [`src/NightCodeForge.Infrastructure`](../../src/NightCodeForge.Infrastructure), [`src/NightCodeForge.Web`](../../src/NightCodeForge.Web), [`tests/NightCodeForge.Cli.Tests`](../../tests/NightCodeForge.Cli.Tests), [`tests/NightCodeForge.Web.Tests`](../../tests/NightCodeForge.Web.Tests)  
> *Aligns With:* [AGENTS.md](../../AGENTS.md), [docs/PLAN.md](../PLAN.md)

> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Problem Statement & Motivation

Several CLI edge cases and Web UI / CSS hygiene issues degrade onboarding polish:
1. **`M10` — `ncf init` Un-Restored `dotnet format` & `.editorconfig` EOF Append:** `InitCommand` runs `dotnet format --no-restore` before `dotnet restore` has populated `obj/`, and `EditorConfigPreparer` appends `root = true` + `[*]` at EOF, breaking `.editorconfig` precedence and overriding existing user C# rules.
2. **`M11` — `ncf audit` Compound Commands & Template Pillar 5 Failures:** `CliProcessHelper.SplitCommandLine` uses `UseShellExecute = false` without a shell wrapper (and `AuditCommand` blindly appends `--nologo`/`--filter`), breaking compound commands (`&&`, `||`, `;`). Meanwhile, freshly scaffolded template workspaces do not generate `.nightcodeforge/config.json` or `.agents/skills/`, causing `ncf audit` Pillar 5 to report `Blocker`.
3. **`M13` — Web UI Version & State Polish Bugs:** `NavMenu.razor` hardcodes `v1.0.0-rc`; `DevQueue.razor` hardcodes `WorkerCount = 1` / `Worker: 1`; `OllamaRouterClusterMonitor.razor` displays `"Checking cluster targets..."` indefinitely when OllamaRouter is offline; `Ideation.razor` renders the live chat pane and quick prompts underneath `<WorkspaceEmptyStateHero />`; and `Monitoring.razor` calls `InvokeAsync(StateHasChanged)` without a `_disposed` guard and swallows manual reconnect failures at `LogDebug`.
4. **`M14` — CSS & Markup Hygiene Drift:** `TopNavBar.razor` uses undefined Bootstrap classes (`bg-danger-subtle`, `border`, `border-danger-subtle`) plus static inline `style=`; `Transcripts.razor`, `Backlog.razor`, and `Inbox.razor` use undefined `.spinner-border` (invisible spinners); `GitSync.razor` duplicates class tokens; and 482 inline `style=` attributes remain under a legacy `MaxInlineStyleAttributes = 782` ceiling in `CssArchitectureGuardrailTests`.
5. **`L3` — Unstyled Fallback Pages:** `NotFound.razor` and `Error.razor` render unstyled / stock ASP.NET Core `ASPNETCORE_ENVIRONMENT=Development` boilerplate with no home navigation.

---

## 2. Required Behaviors & Constraints

### 2.1 `ncf init` & `ncf audit` Robustness (`M10`, `M11`)
- **Affected Files:** [`InitCommand.cs`](../../src/NightCodeForge.Cli/Commands/InitCommand.cs), [`EditorConfigPreparer.cs`](../../src/NightCodeForge.Core/Services/EditorConfigPreparer.cs), [`AuditCommand.cs`](../../src/NightCodeForge.Cli/Commands/AuditCommand.cs), [`CliProcessHelper.cs`](../../src/NightCodeForge.Cli/Common/CliProcessHelper.cs), [`SkillsInstaller.cs`](../../src/NightCodeForge.Cli/Services/SkillsInstaller.cs), [`ConfigBootstrapper.cs`](../../src/NightCodeForge.Cli/Services/ConfigBootstrapper.cs), [`Constants.cs`](../../src/NightCodeForge.Cli/Common/Constants.cs), [`NightCodeForge.Cli.csproj`](../../src/NightCodeForge.Cli/NightCodeForge.Cli.csproj), [`NightCodeForge.Core.csproj`](../../src/NightCodeForge.Core/NightCodeForge.Core.csproj), [`WorkspaceHygieneWriter.cs`](../../src/NightCodeForge.Infrastructure/Templates/WorkspaceHygieneWriter.cs), [`WorkspaceTemplateService.cs`](../../src/NightCodeForge.Infrastructure/Templates/WorkspaceTemplateService.cs)
- **Requirements:**
  1. **`M10`:** Ensure `ncf init` runs `dotnet restore` before `dotnet format --no-restore` (or runs `dotnet format` with restore enabled) when targeting a `.NET` repo. Update `EditorConfigPreparer` so `root = true` is placed only at the top of `.editorconfig` (when absent) and managed NCF baseline defaults retain `ManagedBlockConstants.Header`/`Footer` (required by `AuditCommand` Pillar 5) while being inserted **before** existing user sections (or updated in-place) so user rules below retain precedence over `[*]` defaults.
  2. **`M11`:** Execute `BuildCommand` and `TestCommand` in `ncf audit` through the platform shell (`cmd.exe /c` on Windows, `/bin/sh -c` on Unix) when shell operators (`&&`, `||`, `;`, `|`) are present, and only append `--nologo`/`--filter` directly to simple single `dotnet` invocations.
  3. **Shared Pillar 5 Template Scaffolding (`M11`):** Because `AuditCommand` Pillar 5 checks `.nightcodeforge/config.json` (matching `NcfVersion`), `ManagedBlockConstants.Header` in `.gitignore`/`.editorconfig`, and all 3 embedded skills (`ncf-backlog`, `ncf-backlog-migrator`, `ncf-project-readiness` in `.agents/skills/*/SKILL.md`)—and `NightCodeForge.Infrastructure` cannot reference `NightCodeForge.Cli`—lift/share the embedded `skills/**/*` resources, `SkillsInstaller`, `ConfigBootstrapper`, and `NcfVersion` into `NightCodeForge.Core` (or `Infrastructure`) so `WorkspaceHygieneWriter` / `WorkspaceTemplateService` emit fully Pillar 5-compliant workspaces out of the box with a single source of truth.

### 2.2 Web UI Version, State & Disposal Fixes (`M13`, `L3`)
- **Affected Files:** [`NavMenu.razor`](../../src/NightCodeForge.Web/Components/Layout/NavMenu.razor), [`DevQueue.razor`](../../src/NightCodeForge.Web/Components/Pages/DevQueue.razor), [`OllamaRouterClusterMonitor.razor`](../../src/NightCodeForge.Web/Components/Monitoring/OllamaRouterClusterMonitor.razor), [`Ideation.razor`](../../src/NightCodeForge.Web/Components/Pages/Ideation.razor), [`Monitoring.razor`](../../src/NightCodeForge.Web/Components/Pages/Monitoring.razor), [`NotFound.razor`](../../src/NightCodeForge.Web/Components/Pages/NotFound.razor), [`Error.razor`](../../src/NightCodeForge.Web/Components/Pages/Error.razor)
- **Requirements:**
  1. Replace hardcoded `v1.0.0-rc` in `NavMenu.razor` with the assembly/informational product version (noting `NightCodeForge.Web.csproj`/`Cli.csproj` currently set `<Version>1.0.0</Version>` and should be aligned to `0.1.0` when cutting `v0.1.0`).
  2. Bind `DevQueue.razor` worker counts and badges to `WorkerStateService.Current.EffectiveWorkerCount` (or shared `MaxConcurrentInferenceTasks` clamping) instead of hardcoded `1`.
  3. Update `OllamaRouterClusterMonitor.razor` to show an explicit offline/unreachable state (with retry action) rather than `"Checking cluster targets..."` forever when `OllamaRouter` is disconnected.
  4. In `Ideation.razor`, render `<WorkspaceEmptyStateHero />` **exclusively** (`if/else`) when `ActiveWorkspace == null` instead of rendering the live chat pane and quick-prompt chips underneath it.
  5. Add a `_disposed` guard around `InvokeAsync(StateHasChanged)` callbacks in `Monitoring.razor`, and surface manual SignalR reconnect errors visibly in the UI (logging at `LogWarning`/`LogError` instead of `LogDebug`).
  6. Style `NotFound.razor` and `Error.razor` with the Forge layout/theme and a clear **Return to Dashboard** link, removing default ASP.NET Core `ASPNETCORE_ENVIRONMENT=Development` boilerplate.

### 2.3 Pure-CSS 3-Layer Conformance & Spinner/Markup Cleanup (`M14`)
- **Affected Files:** [`TopNavBar.razor`](../../src/NightCodeForge.Web/Components/Layout/TopNavBar.razor), [`Transcripts.razor`](../../src/NightCodeForge.Web/Components/Pages/Transcripts.razor), [`Backlog.razor`](../../src/NightCodeForge.Web/Components/Pages/Backlog.razor), [`Inbox.razor`](../../src/NightCodeForge.Web/Components/Pages/Inbox.razor), [`RestartPipelineModal.razor`](../../src/NightCodeForge.Web/Components/Monitoring/RestartPipelineModal.razor), [`Tasks.razor`](../../src/NightCodeForge.Web/Components/Pages/Tasks.razor), [`Triage.razor`](../../src/NightCodeForge.Web/Components/Pages/Triage.razor), [`GitSync.razor`](../../src/NightCodeForge.Web/Components/Pages/GitSync.razor), [`HostDirtyReconcileDrawer.razor`](../../src/NightCodeForge.Web/Components/GitSync/HostDirtyReconcileDrawer.razor), [`components.css`](../../src/NightCodeForge.Web/wwwroot/css/components.css), [`CssArchitectureGuardrailTests.cs`](../../tests/NightCodeForge.Web.Tests/CssArchitectureGuardrailTests.cs)
- **Requirements:**
  1. Define a canonical Forge spinner primitive (reusing `.spinner-pulse` or adding a shared spinner class within `components.css`'s 1,000-line budget—currently 849 lines) and replace all six undefined `.spinner-border` usages (`Transcripts.razor`, `Backlog.razor`, `Inbox.razor`, `RestartPipelineModal.razor`, `Tasks.razor`, and `Triage.razor`) so loading indicators animate visibly.
  2. Replace undefined Bootstrap classes (`bg-danger-subtle`, `border`, `border-danger-subtle`) and static inline `style=` in `TopNavBar.razor` with Forge CSS classes in `TopNavBar.razor.css` / `components.css`.
  3. Deduplicate repeated class tokens in `GitSync.razor` and `HostDirtyReconcileDrawer.razor`; migrate static inline `style="..."` attributes (currently 438 static + 44 runtime-computed = 482 total under legacy ceiling `782`) on all targeted components/pages (and remaining static inline styles in tracked batches or completely) into colocated `*.razor.css` / Layer-2 classes per `AGENTS.md`, lowering `MaxInlineStyleAttributes` to the actual post-cleanup count; and add duplicate-class-token guardrail checks in `CssArchitectureGuardrailTests` (stripping `@(...)` Razor expressions before tokenizing).

---

## 3. Non-Goals / Out of Scope

- Changing `AGENTS.md` 3-layer CSS architecture or adding Node/npm/Bootstrap dependencies (must remain pure CSS).

---

## 4. Verification & Acceptance Criteria

1. **Unit, Component & Guardrail Tests (`NightCodeForge.Cli.Tests`, `NightCodeForge.Web.Tests`):**
   - `M10`: Verify `EditorConfigPreparer` preserves `root = true` at top and `ManagedBlockConstants.Header` while inserting defaults before existing user sections; verify `ncf init` restores before formatting.
   - `M11`: Verify `ncf audit` handles compound `BuildCommand` / `TestCommand` strings (`&&`) and newly scaffolded template workspaces emit `.nightcodeforge/config.json` and all 3 `.agents/skills/*/SKILL.md` files to pass Pillar 5.
   - `M13` & `L3`: bUnit tests verifying dynamic version display, `WorkerStateService` worker badges, offline monitor state, `Ideation` empty-workspace exclusivity, `Monitoring` disposal safety, and styled `NotFound`/`Error` pages.
   - `M14`: Verify `CssArchitectureGuardrailTests` passes with tightened inline-style ceiling, zero duplicate class tokens in `GitSync.razor` and `HostDirtyReconcileDrawer.razor`, zero `.spinner-border` references across Razor components, and `components.css` under 1,000 lines.
2. **Regression Gate:** Run `dotnet test --filter "Category!=Acceptance&Category!=E2E"` and confirm all tests pass.
