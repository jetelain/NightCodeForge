# 🎛️ Step 12.55C: Sandbox Customization Settings UI, Diagnostics & Handoff UX

> **Feature Implementation Step — Two-Tier Management UI, Live Diagnostics & Handoff Readiness UX**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Companion Steps:* [Step 12.55A: Sandbox Customization Domain, Keyring Secret Store, Two-Tier Catalog & Handoff Bindings](STEP_12_55A_SANDBOX_CUSTOMIZATION_DOMAIN_KEYRING_AND_HANDOFF_BINDINGS.md) | [Step 12.55B: Sandbox Runtime Mounts, Secret-Safe Env Injection, Drift Detection & Agent Prompt Context](STEP_12_55B_SANDBOX_RUNTIME_MOUNTS_ENV_DRIFT_AND_AGENT_CONTEXT.md)  
> *Related Steps:* [Step 12.22B: Diagnostic Bash Console Web UI](../archive/phase-12/STEP_12_22B_DIAGNOSTIC_BASH_CONSOLE_WEB_UI.md) | [Step 12.44: CSS Architecture Rationalization & Scoped Styles](../archive/phase-12/STEP_12_44_CSS_ARCHITECTURE_RATIONALIZATION_AND_SCOPED_STYLES.md) | [Step 12.52B: Handoff Web UI, CLI, Taildrop & Launcher Swap](../archive/phase-12/STEP_12_52B_HANDOFF_WEB_UI_CLI_TAILDROP_AND_LAUNCHER_SWAP.md)  
> *Source Policy:* [AGENTS.md](../../AGENTS.md)  
> *Project Target:* `src/NightCodeForge.Web`, `tests/NightCodeForge.Web.Tests`  
> *Status:* Proposed (`v0.2`) | *Target Framework:* .NET 10 (C# 13)

> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Executive Objective & Problem Statement

Steps 12.55A and 12.55B establish the two-tier sandbox customization backend and runtime wiring, but users need an intuitive, secret-safe Blazor UI to configure global and per-workspace environment variables, manage OS keyring secrets, attach read-only `/workspace/refs/<alias>` reference mounts, preview effective sandbox permissions across trust tiers, and resolve missing secrets or host paths after Handoff.

---

## 2. Current Baseline & Target Architecture

```mermaid
flowchart LR
    Settings["Settings.razor\nGlobal: GlobalSandboxCustomizationTab\nWorkspace: WorkspaceSandboxCustomizationTab"] --> UiSvc["ISandboxCustomizationUiService\n(Validation, DTO Mapping,\nKeyring & Bindings Updates)"]
    UiSvc --> Stores["12.55A Repositories\n+ ISandboxSecretStore (KeySharp)\n+ IMachineBindingsStore"]
    UiSvc --> CacheInv["IExecutionEnvironmentProvider\nCache Invalidation / Recreate"]

    Diag["/diagnostics/shell\nDiagnosticShellUiHelper"] --> UiSvc
    Handoff["/handoff\nHandoffReadinessChecklistService"] --> UiSvc
```

---

## 3. Required Behaviors & Constraints

### 3.1 UI Service Separation & CSS Architecture (`AGENTS.md` Compliance)
1. **Dedicated UI Orchestration Service:**
   - Introduce `ISandboxCustomizationUiService` / `SandboxCustomizationUiService` in `src/NightCodeForge.Web/Services/` to encapsulate all DTO mapping, client-facing validation (env var regex, reserved denylist, POSIX alias slug, duplicate alias checks, self-reference prevention, live target clone/directory availability checks), `ISandboxSecretStore` mutations, `IMachineBindingsStore` updates, and `IExecutionEnvironmentProvider` invalidation / container recreation.
   - Keep Razor components focused strictly on presentation, layout, and user interaction—zero business logic, parsing, or direct repository queries inside `@code` blocks.
2. **CSS Hygiene & Guardrails:**
   - Place all component-specific styling in colocated `*.razor.css` files using tokens from `wwwroot/css/theme.css` and the 4-tier responsive breakpoints (`> 1024px`, `<= 1024px`, `<= 767.98px`, `<= 479.98px`).
   - Zero `<style>` tags in `.razor` files, zero static inline `style="..."` attributes, and no `transform: scale(...)` animations on clickable controls so [`CssArchitectureGuardrailTests`](../../tests/NightCodeForge.Web.Tests/CssArchitectureGuardrailTests.cs) and Playwright actionability checks pass.

### 3.2 Global Settings Tab (`GlobalSandboxCustomizationTab.razor`)
1. **Navigation Integration:**
   - Register a new Global Settings tab in [`Settings.razor`](../../src/NightCodeForge.Web/Components/Pages/Settings.razor) (e.g., `🧩 Sandbox Env & Refs`).
2. **Global Environment Variables & Secrets Management:**
   - Provide CRUD for Global definitions (`Name`, `IsSecret`, value input, `ExposurePolicy` selector between `Opt-in per workspace` [default for secrets] and `All workspaces`, `Allow in Ideation (-ro)` toggle, and optional `Description`).
   - **Zero plaintext secret round-trip:** Once saved as a secret, the UI MUST NEVER fetch or populate the raw secret value back into HTML inputs; display a masked indicator (`•••••••• (OS Keyring)`) with explicit **Update Secret** and **Clear Secret** actions, plus an actionable availability banner if the host OS keyring is unavailable.
3. **Global Reusable Reference Mounts Management:**
   - Provide CRUD for Global reusable `HostDirectory` or `WorkspaceClone` reference definitions (`Alias`, source selector/path, optional `Description`).
   - Display the fixed virtual path preview (`/workspace/refs/<alias>`), an immutable `Read-Only (:ro)` badge, live backing-path/clone existence status, and an indicator when a `HostDirectory` path is overridden locally in `config/machine-bindings.json` (allowing users to edit the machine-local override directly).

### 3.3 Workspace Settings Tab (`WorkspaceSandboxCustomizationTab.razor`)
1. **Navigation Integration:**
   - Register a dedicated Workspace Settings tab in [`Settings.razor`](../../src/NightCodeForge.Web/Components/Pages/Settings.razor) (e.g., `🧩 Env & Refs`, alongside `Confinement & Sandboxing`) and add a contextual shortcut link inside [`WorkspaceSettingsTab.razor`](../../src/NightCodeForge.Web/Components/Workspaces/WorkspaceSettingsTab.razor).
2. **Workspace Environment Variables & Secrets Panel:**
   - **Global Catalog Bindings:** Display all global variables with opt-in/opt-out toggles (`AllWorkspaces` vs `OptIn`), override action (creating a workspace-scoped value that shadows the global entry), and status badges (`Inherited`, `Overridden`, `Opted Out`, `Keyring Set`, `Missing in Keyring`).
   - **Workspace-Local Variables:** CRUD table/form for workspace-only variables and secrets with masked secret handling, `Allow in Ideation (-ro)` toggle, and immediate inline validation errors for reserved names or invalid POSIX identifiers.
3. **Workspace Reference Mounts (`/workspace/refs/<alias>`) Panel:**
   - **Link Sibling Workspace:** Picker listing other workspaces (strictly excluding the active workspace), auto-suggesting a sanitized POSIX `Alias`, showing the target workspace's `Working Clone` readiness (`clone/` present vs missing), and accepting an optional `Description`. No host-working-tree or `:rw` option is exposed.
   - **Attach Global Reference:** Picker to bind reusable global reference mounts with an optional per-workspace `Alias` override.
   - **Mount Host Directory:** Form for workspace-local `HostDirectory` path, live existence indicator, `Alias`, and `Description` (plus machine-binding override editing when active).
   - Every mount row displays `/workspace/refs/<alias>`, source kind (`Sibling Working Clone` / `Host Directory` / `Global Ref`), and an immutable `Read-Only (:ro)` badge.
4. **Effective Sandbox Preview & Apply Action:**
   - Render a compact read-only summary comparing active mounts and env var names (never secret values) across `Standard` and `Ideation (-ro)` scopes—explicitly noting that Stage 0 Triage (`-triage-ro`) and `SystemNightwatch` receive none.
   - Automatically invalidate cached workspace environments on save and provide an explicit **Apply & Recreate Sandbox** button calling `IExecutionEnvironmentProvider.RecreateEnvironmentContainerAsync`.

### 3.4 Diagnostics (`/diagnostics/shell`) & Handoff (`/handoff`) Integration
1. **Diagnostics & Environment Doctor:**
   - Surface `/workspace/refs/<alias>` mount verification (`RO` / missing) and custom env var presence status (`SET` / `MISSING`) in [`DiagnosticShellUiHelper`](../../src/NightCodeForge.Web/Services/DiagnosticShellUiHelper.cs) and the `/diagnostics/shell` UI without ever displaying secret values.
2. **Handoff Readiness & Rebinding UX:**
   - Extend [`HandoffReadinessChecklistService`](../../src/NightCodeForge.Web/Services/HandoffReadinessChecklistService.cs) and the `/handoff` apply/post-import checklist to surface:
     - Sandbox secrets (`IsSecret == true`) required by imported workspaces or global entries that are not yet populated in the target machine's OS keyring, with deep links to Settings.
     - `HostDirectory` reference mounts whose paths do not exist on the target machine, with inline machine-binding path inputs persisted to `config/machine-bindings.json`.

---

## 4. Deliverables & Testing Checklist

- [ ] **Web Services (`NightCodeForge.Web`):**
  - [ ] Implement `ISandboxCustomizationUiService` / `SandboxCustomizationUiService` for Global & Workspace CRUD, validation, keyring secret updates, machine-binding overrides, effective tier preview, and sandbox cache invalidation/recreation.
  - [ ] Extend [`DiagnosticShellUiHelper`](../../src/NightCodeForge.Web/Services/DiagnosticShellUiHelper.cs) and [`HandoffReadinessChecklistService`](../../src/NightCodeForge.Web/Services/HandoffReadinessChecklistService.cs) for custom ref/env checks and Handoff missing-secret / unbound-host-ref surfacing.
- [ ] **Razor Components & Scoped Styles (`NightCodeForge.Web`):**
  - [ ] Create `GlobalSandboxCustomizationTab.razor` (+ `.razor.css`) and `WorkspaceSandboxCustomizationTab.razor` (+ `.razor.css`) and wire both into [`Settings.razor`](../../src/NightCodeForge.Web/Components/Pages/Settings.razor) (with shortcut in [`WorkspaceSettingsTab.razor`](../../src/NightCodeForge.Web/Components/Workspaces/WorkspaceSettingsTab.razor)).
  - [ ] Update `/diagnostics/shell` and `/handoff` UI views to render custom ref/env status and machine-binding inputs cleanly.
- [ ] **Automated Testing (`NightCodeForge.Web.Tests`):**
  - [ ] Unit tests for `SandboxCustomizationUiService`, `DiagnosticShellUiHelper`, and `HandoffReadinessChecklistService`.
  - [ ] bUnit tests for `GlobalSandboxCustomizationTab` and `WorkspaceSandboxCustomizationTab` verifying secret masking (raw secret never rendered), reserved env var rejection, POSIX alias & self-link validation, immutable `:ro` display, and `Standard` vs `Ideation (-ro)` preview.
  - [ ] Run [`CssArchitectureGuardrailTests`](../../tests/NightCodeForge.Web.Tests/CssArchitectureGuardrailTests.cs), `dotnet test --filter "Category!=Acceptance&Category!=E2E"`, and Playwright E2E acceptance tests covering sandbox customization flows per [AGENTS.md](../../AGENTS.md).
