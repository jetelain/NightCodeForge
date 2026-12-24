# 🗓️ Step 12.63D: Scheduled Tasks UI, Dependency Upgrade Policy Settings & Upgrade Review Diagnostics

> **Feature Implementation Step — Schedules Portfolio View, Policy Settings Tab & Upgrade Review UX**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Companion Steps:* [Step 12.63A: Scheduled TaskKind, Cron Trigger Engine, Markdown Sync & Generic Check-and-Update Workflow](STEP_12_63A_SCHEDULED_TASK_KIND_CRON_ENGINE_AND_CHECK_WORKFLOW.md) | [Step 12.63B: Deterministic Dependency Scanner, Maturity/Vulnerability Policy Engine & Ecosystem Adapters](STEP_12_63B_DETERMINISTIC_DEPENDENCY_SCANNER_AND_POLICY_ENGINE.md) | [Step 12.63C: Conditional Pipeline Routing, Deterministic Upgrade Workflow & Mandatory Silent-Breaking-Change Review](STEP_12_63C_DEPENDENCY_UPGRADE_WORKFLOW_AND_BREAKING_CHANGE_REVIEW.md)  
> *Related Steps:* [Step 12.54D: Per-Epic Overview, Scoped Kanban Board & Scoped Visual DAG UI](STEP_12_54D_PER_EPIC_OVERVIEW_KANBAN_AND_DAG_UI.md) | [Step 12.44: CSS Architecture Rationalization & Scoped Styles](../archive/phase-12/STEP_12_44_CSS_ARCHITECTURE_RATIONALIZATION_AND_SCOPED_STYLES.md) | [Step 12.60: Review Room Diff Ergonomics & Navigation](../archive/phase-12/STEP_12_60_REVIEW_ROOM_DIFF_ERGONOMICS_AND_NAVIGATION.md) | [Step 12.61: Global Command Palette](../archive/phase-12/STEP_12_61_GLOBAL_COMMAND_PALETTE.md)  
> *Source Policy:* [AGENTS.md](../../AGENTS.md)  
> *Project Target:* `src/NightCodeForge.Web`, `tests/NightCodeForge.Web.Tests`, `tests/NightCodeForge.Acceptance.Tests`  
> *Status:* Planned (`v0.3`) | *Target Framework:* .NET 10 (C# 13)

> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Executive Objective & Problem Statement

Once scheduled tasks, deterministic dependency policies, and the hybrid `dependency-upgrade` workflow exist (Steps 12.63A–C), maintainers need clear visibility and safe controls across the Web UI:

1. **Discoverable Schedule Management:** Users need one place to inspect active cron schedules (dependency upgrades, external contract/schema/data-snapshot monitors, custom scripts), see why a run was skipped or auto-paused, inspect `NoChanges` run logs, and trigger a dry-run or immediate run.
2. **Confidence in Dependency Policies:** Before turning on autonomous dependency upgrades, maintainers want to tune release-age cooldowns, vulnerability-only vs always-latest modes, and package rules—and preview the exact outcome via a live dry-run scan.
3. **High-Signal Upgrade Reviews:** In Review Room and Task Inspector, reviewers should immediately see which packages changed, whether the fix agent had to intervene, what silent breaking changes the review agent checked, and whether the anti-downgrade guard passed.

This step delivers the **`⏰ Schedules` portfolio view**, **Scheduled task authoring**, the **`📦 Dependencies` workspace Settings tab**, and the **Dependency Upgrade Summary Card** in Review Room and Task Inspector.

---

## 2. Target UX & Architecture

```mermaid
flowchart TB
    subgraph Entry ["Navigation & Entry Points"]
        BacklogSwitch["Backlog View Switcher:\n[🎯 Epics | ⏰ Schedules | 📊 Kanban | 🕸️ Visual DAG]"]
        Routes["/schedules & /w/{WorkspaceId}/schedules\n+ Ctrl+K Command Palette"]
        SettingsTab["Settings -> Workspace ->\n📦 Dependencies Tab"]
    end

    BacklogSwitch --> SchedulesView["⏰ Schedules Portfolio\nCards, Enable Toggle, Run Now,\nDry-Run Preview, Run History Drawer"]
    Routes --> SchedulesView
    SettingsTab --> DryRun["Interactive Scan Now (Dry-Run)\n& 1-Click Create Schedule"]
    SchedulesView --> ChildRuns["Spawned Child Tasks\n(Parent Schedule Pill Badge)"]
    ChildRuns --> ReviewCard["Review Room / Task Inspector /\nTask Detail Upgrade Summary Card"]
```

---

## 3. Required Behaviors & Constraints

### 3.1 Schedules Portfolio View (`/schedules` & Backlog Integration)
1. **View Switcher & Bookmarkable Routes:**
   - Extend [`Backlog.razor`](../../src/NightCodeForge.Web/Components/Pages/Backlog.razor) with an **`⏰ Schedules`** view alongside `🎯 Epics` ([Step 12.54D](STEP_12_54D_PER_EPIC_OVERVIEW_KANBAN_AND_DAG_UI.md)), `📊 Kanban`, and `🕸️ Visual DAG`.
   - Expose bookmarkable routes `/schedules` and `/w/{WorkspaceId:int}/schedules`, and register quick navigation entries in the global Command Palette ([Step 12.61](../archive/phase-12/STEP_12_61_GLOBAL_COMMAND_PALETTE.md)).
2. **Schedule Card Content & Actions:**
   - Each card MUST display: `#ID`, title, trigger badge (`📦 Dependency Upgrade`, `🌐 Check & Update`, `📜 Script Check`), human-readable cron description alongside the raw 5-field expression and next run UTC/local timestamp, enabled toggle, spawn policy summary (`Open` vs `Suggested`, merge mode), and last outcome badge (`Spawned #ID`, `No Changes`, `Findings Recorded`, `Skipped Overlap`, `Skipped Air-Gapped`, `Skipped Paused`, `Failed`, `Paused: Circuit Breaker`).
   - Quick actions: **▶️ Run Now**, **🔍 Dry-Run Preview** (live in-memory evaluation), **✏️ Edit**, **📜 Run History** (drawer backed by persisted `Cron` and `Manual` `ScheduledTaskRunLog` rows), and **View Child Runs**.
   - Display a clear warning banner and 1-click **Re-Enable** action on schedules paused by the consecutive-failure circuit breaker.
3. **Kanban & Retention Hygiene:**
   - Keep `TaskKind.Scheduled` template definitions out of mergeable Kanban columns (mirroring Step 12.54D's Epic hygiene). Active `TaskKind.Scheduled` definitions displayed in `⏰ Schedules` MUST NOT be hidden by `TaskRecencyAndRetentionHelper`'s 7-day backlog cutoff. Spawned child runs appear normally in Kanban with a clickable **Parent Schedule** pill badge and `Scheduled` origin indicator.

### 3.2 Scheduled Task Authoring & Editing
1. **Creation & Edit Forms ([`CreateTask.razor`](../../src/NightCodeForge.Web/Components/Pages/CreateTask.razor) & [`TaskCreationModal.razor`](../../src/NightCodeForge.Web/Components/Backlog/TaskCreationModal.razor)):**
   - Extend the **Kind** selector to `Task`, `Epic`, and `Scheduled`.
   - When `Kind == Scheduled`:
     - Hide `Parent Epic` (1-level hierarchy invariant).
     - Show a **Schedule** picker with common presets (Daily, Weekly Monday, Bi-weekly, Monthly) plus custom 5-field cron input with live validation, timezone selector, and **next 3 scheduled run timestamps** preview.
     - Show **`ScheduledTriggerKind`** selector with contextual fields:
       - `DependencyUpgrade`: inherit Workspace Dependency Policy or configure per-schedule overrides (mode, cooldown days, grouping).
       - `AgenticCheckAndUpdate`: starter prompt templates for **External Contract, Schema & Data-Snapshot Monitors** (including *"External Pricing / Model Catalog Snapshot"*, *"Upstream OpenAPI / JSON Schema Contract Drift"*, and *"Bundled Reference Data & Expiring Fixture Refresh"*), workflow selector defaulting to `scheduled-check-and-update`, external-network toggle (so Air-Gapped governance applies), and note referencing allowed `mdfetch`/egress domains.
       - `DeterministicScript`: script selector/path under `.nightcodeforge/scripts/` with optional arguments for [Step 12.63A](STEP_12_63A_SCHEDULED_TASK_KIND_CRON_ENGINE_AND_CHECK_WORKFLOW.md)'s self-contained `v0.3` probe trigger (protocol-aligned with deferred `v0.4+` [Step 12.9](STEP_12_9_CUSTOM_SCRIPTS_FOR_DETERMINISTIC_STEPS.md), not dependent on it).
     - Show **Spawn Policy** controls: `SpawnedTaskStatus` (`Open` default / `Suggested`), inherited **`MergeMode`** (`ManualReviewRequired` default / `Automatic` / `ExternalPullRequest`), `OverlapPolicy` (`SkipIfActiveRun` default for delivery triggers / `CancelAndReplace` / `SkipIfTriggerRunning`), and `MaxConsecutiveFailures`.
2. **Task Detail View ([`TaskDetailDrawer.razor`](../../src/NightCodeForge.Web/Components/Backlog/TaskDetailDrawer.razor) & [`TaskDetail.razor`](../../src/NightCodeForge.Web/Components/Pages/TaskDetail.razor)):**
   - On `TaskKind.Scheduled`: show schedule summary, Run History log table, recent spawned child runs, and **Run Now** / **Dry-Run** / **Enable-Disable** controls (replacing Git diff/merge controls).
   - On spawned child runs: show clickable **Parent Schedule** pill link.

### 3.3 Workspace Dependency Policy Settings Tab (`DependencyPolicySettingsTab.razor`)
1. **Settings Integration ([`Settings.razor`](../../src/NightCodeForge.Web/Components/Pages/Settings.razor)):**
   - Add a **`📦 Dependencies`** tab under **Workspace Settings**, decomposed into cohesive sub-sections/sub-components (**Upgrades & Ecosystems** here; extended with **Supply-Chain Integrity** in [Step 12.64B](STEP_12_64B_PACKAGE_INTEGRITY_SIGNATURES_AND_PROVENANCE.md) and **Licenses & SBOM** in [Step 12.64C](STEP_12_64C_TRANSITIVE_VULNERABILITIES_LICENSE_POLICY_AND_SBOM.md)), providing controls for:
     - `PolicyMode` (`Always Latest` vs `Vulnerabilities Only`), `MaxSemVerBump`, `VulnerabilityTargetStrategy`, and `MinVulnerabilitySeverity`.
     - `MinimumReleaseAgeDays` (`0..365`), `BypassAgeRuleForVulnerabilities` toggle + `BypassAgeMinSeverity`.
     - `IncludePrerelease`, `GroupingStrategy`, `MaxPackagesPerRun`, `AllowAutoMergeMajor`, and enabled ecosystems toggles (`NuGet`, `npm`).
     - Ordered **`PackageRules` editor** (add, edit, reorder, remove rules with glob pattern, ecosystem filter, action/override, optional custom age cooldown, and optional `GroupName`).
2. **Interactive "Scan Now (Dry-Run)" Preview:**
   - Runs the deterministic scanner ([Step 12.63B](STEP_12_63B_DETERMINISTIC_DEPENDENCY_SCANNER_AND_POLICY_ENGINE.md)) without spawning tasks or using GPU resources.
   - Displays a filterable table of discovered dependencies: package name, ecosystem, current version, latest/target version, publish age, CVE/advisory badge(s), and exact policy verdict (`Selected`, `Held Back (Age)`, `Missing Timestamp`, `Not Vulnerable`, `Deprecated`, `Ignored by Rule`, `SemVer Cap`, `Deferred`, `Already Latest`).
   - Includes a 1-click **"Create Scheduled Dependency Upgrade Task"** action pre-filling `CreateTask` / modal with `Kind = Scheduled`, `ScheduledTriggerKind.DependencyUpgrade`, and a weekly cron default.

### 3.4 Review Room & Task Inspector Upgrade Context
1. **Dependency Upgrade Summary Card:**
   - Render a dedicated reusable summary component across [`Review.razor`](../../src/NightCodeForge.Web/Components/Pages/Review.razor) (alongside [`SecurityReviewPanel.razor`](../../src/NightCodeForge.Web/Components/Review/SecurityReviewPanel.razor)), [`TaskInspector.razor`](../../src/NightCodeForge.Web/Components/Pages/TaskInspector.razor), and [`TaskDetail.razor`](../../src/NightCodeForge.Web/Components/Pages/TaskDetail.razor) whenever a task carries `DependencyUpgradeManifest` data:
     - **Path Taken Badge:** *"Initial Build & Test Passed — Fix Agent Skipped"* vs *"Fix Agent Remediated Failures"*.
     - **Upgraded Packages Table:** direct & notable transitive bumps (`From -> To`), bump type, publish age, CVE badges, and release-notes links.
     - **Silent Breaking-Change Risk Assessment:** structured panel displaying `dependency-review`'s `RiskLevel` (`Low` / `Medium` / `High`), checked compatibility areas, findings, and release-note highlights.
     - **Guardrail Status Badges:** `Anti-Downgrade Passed/Failed` and any `MergeMode.Automatic` downgrade notice (e.g., *"Downgraded to Manual Review: High Risk"* or *"Major bump"*).
     - **Parent Schedule Link:** clickable pill linking directly to the owning `TaskKind.Scheduled` definition.

### 3.5 Presentation Separation & Pure-CSS 3-Layer Hygiene (`AGENTS.md` Compliance)
1. **Service-Layer Extraction & Modular Decomposition:**
   - Keep cron humanization, next-3-runs calculation, schedule CRUD orchestration, dry-run table projection/filtering, and `DependencyUpgradeManifest` / risk-assessment parsing inside dedicated C# services under `src/NightCodeForge.Web/Services/` (`IScheduledTaskUiService`, `IDependencyPolicyUiService`, `DependencyUpgradePresentationHelper`). Razor `@code` blocks handle UI state binding and event dispatch only.
   - Decompose `DependencyPolicySettingsTab.razor` into clean sub-sections/sub-components (Upgrades & Ecosystems, Supply-Chain Integrity, Licenses & SBOM) so each component stays concise and maintainable.
2. **Pure-CSS 3-Layer & Scoped Styles:**
   - Place all new page- and component-specific styles in colocated `*.razor.css` files.
   - Enforce **zero inline `<style>` tags** and **zero static `style="..."` attributes** (reserve `style=` strictly for runtime-computed values).
   - Reference only custom properties defined in [`theme.css`](../../src/NightCodeForge.Web/wwwroot/css/theme.css) or declared locally in the same stylesheet.
   - Support all 4 responsive breakpoints (`> 1024px`, `<= 1024px`, `<= 767.98px`, `<= 479.98px`), and avoid `transform: scale(...)` animations on clickable controls so Playwright actionability stability checks remain reliable.

---

## 4. Deliverables & Testing Checklist

- [ ] **Web UI Services (`NightCodeForge.Web/Services`):**
  - [ ] Implement `IScheduledTaskUiService`, `IDependencyPolicyUiService`, and `DependencyUpgradePresentationHelper` with cron humanization, next-run preview, dry-run projection, and manifest/risk parsing.
- [ ] **Schedules Portfolio & Authoring (`NightCodeForge.Web/Components`):**
  - [ ] Add `⏰ Schedules` view and `/schedules` + `/w/{WorkspaceId:int}/schedules` routes to [`Backlog.razor`](../../src/NightCodeForge.Web/Components/Pages/Backlog.razor), Command Palette entries, and schedule cards with run-history drawer and circuit-breaker alert.
  - [ ] Extend [`CreateTask.razor`](../../src/NightCodeForge.Web/Components/Pages/CreateTask.razor), [`TaskCreationModal.razor`](../../src/NightCodeForge.Web/Components/Backlog/TaskCreationModal.razor), [`TaskDetailDrawer.razor`](../../src/NightCodeForge.Web/Components/Backlog/TaskDetailDrawer.razor), [`TaskDetail.razor`](../../src/NightCodeForge.Web/Components/Pages/TaskDetail.razor), and [`KanbanCard.razor`](../../src/NightCodeForge.Web/Components/Backlog/KanbanCard.razor) for `Kind = Scheduled` and parent-schedule badges.
- [ ] **Dependency Policy Settings & Upgrade Review Card (`NightCodeForge.Web/Components`):**
  - [ ] Add `DependencyPolicySettingsTab.razor` in [`Settings.razor`](../../src/NightCodeForge.Web/Components/Pages/Settings.razor) with policy controls, ordered `PackageRules` editor, live **"Scan Now (Dry-Run)"** table, and 1-click schedule creation.
  - [ ] Add reusable Dependency Upgrade Summary Card across [`Review.razor`](../../src/NightCodeForge.Web/Components/Pages/Review.razor), [`TaskInspector.razor`](../../src/NightCodeForge.Web/Components/Pages/TaskInspector.razor), and [`TaskDetail.razor`](../../src/NightCodeForge.Web/Components/Pages/TaskDetail.razor).
- [ ] **Automated Testing (`*.Tests`):**
  - [ ] Unit tests for cron humanization/next-run validation, dry-run verdict filtering, and upgrade-manifest/assessment parsing.
  - [ ] bUnit tests for schedule cards (including circuit-breaker state), `DependencyPolicySettingsTab` dry-run preview & rules editor, and Upgrade Summary Card (fix-skipped vs fix-ran states).
  - [ ] Verify `CssArchitectureGuardrailTests` passes; run `dotnet test --filter "Category!=Acceptance&Category!=E2E"` during development and the full suite (including E2E) on completion per [AGENTS.md](../../AGENTS.md).
