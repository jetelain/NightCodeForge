# 📖 Step 12.72: In-App Offline User Guide (`/guide`)

> **Feature Implementation Step — Single-Source Embedded User Guide Reader for Air-Gapped & Local-First Web UI**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Related Steps:* [Step 12.19: Air-Gapped Web App Hardening](../archive/phase-12/STEP_12_19_AIR_GAPPED_WEB_APP_HARDENING.md) | [Step 12.44: CSS Architecture Rationalization & Scoped Styles](../archive/phase-12/STEP_12_44_CSS_ARCHITECTURE_RATIONALIZATION_AND_SCOPED_STYLES.md) | [Step 12.61: Global Command Palette](../archive/phase-12/STEP_12_61_GLOBAL_COMMAND_PALETTE.md) | [Step 12.66: `ncf` CLI Server Control & Web Launcher](../archive/phase-12/STEP_12_66_CLI_SERVER_CONTROL_AND_WEB_LAUNCHER.md)  
> *Source Policy:* [AGENTS.md](../../AGENTS.md)  
> *Target Projects:* [`src/NightCodeForge.Web`](../../src/NightCodeForge.Web), [`src/NightCodeForge.Cli`](../../src/NightCodeForge.Cli), [`tests/NightCodeForge.Web.Tests`](../../tests/NightCodeForge.Web.Tests), [`tests/NightCodeForge.Cli.Tests`](../../tests/NightCodeForge.Cli.Tests)  
> *Status:* Planned (`v0.2`) | *Target Framework:* .NET 10 (C# 13)
>
> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Executive Objective & Motivation

NightCodeForge `v0.1` publishes its user guide as canonical Markdown under [`docs/guide/`](../guide/README.md) and as generated static HTML under `docs/website/guide/`. That keeps `v0.1` lean, but offline/air-gapped users and mobile PWA users cannot browse the guide directly inside the running dashboard without leaving the app or opening GitHub.

This step embeds the **exact same `docs/guide/*.md` source files** into `NightCodeForge.Web` at build time so the running instance always serves a version-locked, 100% offline user guide at `/guide` with zero duplicated documentation.

---

## 2. Requirements & Constraints

### 2.1 Single-Source Build-Time Embedding
- Embed `docs/guide/*.md` directly from the repository into `NightCodeForge.Web` (for example via MSBuild `<EmbeddedResource>` globbing). Do **not** copy or fork guide Markdown files into `src/` or `wwwroot/`.
- Adding, removing, or renaming a numbered chapter in `docs/guide/` must automatically reflect in the compiled app on the next build with no manual registration table.
- Works identically in normal mode, air-gapped mode, Showcase mode, and **Standby** mode (read-only, no database or workspace dependency).

### 2.2 Reader Service & UI Separation (`AGENTS.md`)
- Keep all Markdown loading, chapter ordering, title/slug derivation, heading (`<h2>`) Table-of-Contents extraction, and relative link rewriting out of `.razor` `@code` blocks in a dedicated, unit-testable service (e.g., `IUserGuideService` / `UserGuideService`).
- Chapter ordering: `README.md` maps to slug `overview` (route `/guide`), followed by remaining `*.md` chapters sorted ordinally (`01-install-and-setup`, `02-prepare-repository`, etc.).
- Unknown chapter slugs must fail cleanly with a clear not-found state and link back to `/guide` (no silent fallback content fabrication).
- **Link rewriting rules:**
  - Sibling guide links (`README.md`, `02-prepare-repository.md#anchor`) rewrite to internal Blazor routes (`/guide`, `/guide/02-prepare-repository#anchor`).
  - Links pointing outside `docs/guide/` (such as `../../README.md` or `../ARCHITECTURE.md`) rewrite to `https://github.com/jetelain/NightCodeForge/blob/main/<repo-relative-path>` with `rel="noopener noreferrer"` and an external indicator.
  - Inline code copy, tables, and GitHub-style alerts (`[!NOTE]`, `[!TIP]`, `[!IMPORTANT]`, `[!WARNING]`, `[!CAUTION]`) must render cleanly.

### 2.3 Presentation & CSS Architecture
- Add a global Blazor page at `@page "/guide"` and `@page "/guide/{Slug}"` using existing `MarkdownRenderer.razor` and canonical `.forge-markdown` styles.
- Colocate page-specific layout styles (chapter sidebar, prose column, "On This Page" TOC, Previous/Next cards) in `Guide.razor.css`.
- Must pass `CssArchitectureGuardrailTests`:
  - Zero inline `<style>` tags in `.razor` files.
  - Zero static inline `style="..."` attributes.
  - Reference only CSS custom properties from `wwwroot/css/theme.css` (or locally scoped variables).
  - Follow the 4-tier responsive breakpoints (`> 1024px`, `<= 1024px`, `<= 767.98px`, `<= 479.98px`).
- Zero external CDN requests; 100% air-gapped safe.

### 2.4 Navigation & Discovery
- Add a subtle `User Guide` link in the sidebar `System` section (`NavMenu.razor`) or help icon in `TopNavBar.razor`.
- Register a `User Guide` global action (plus optional chapter entries) in the Global Command Palette (`Ctrl+K` / `Cmd+K`).
- Add `guide` (`Route: "/guide"`, `IsGlobalOnly: true`) to `WebPageCatalog` so `ncf web guide` opens the in-app guide directly.
- Surface a non-intrusive "Read User Guide" shortcut in the empty-workspace/first-run state (`Home.razor` / Settings) linking to `/guide`.

---

## 3. Verification & Acceptance Criteria

- **Unit tests (`NightCodeForge.Web.Tests`):** Verify chapter discovery and ordering from embedded resources, title/TOC extraction, sibling `.md` -> `/guide/...` rewriting, external repo link rewriting, and missing-slug handling.
- **Component tests (bUnit):** Verify `/guide` renders overview, chapter navigation updates active state and Previous/Next links, and invalid slugs render the clean not-found view.
- **CLI test (`NightCodeForge.Cli.Tests`):** Verify `ncf web guide` resolves to `/guide` (global-only, not workspace-prefixed).
- **CSS guardrails:** `CssArchitectureGuardrailTests` pass cleanly.
- **Offline verification:** `/guide` renders all chapters with zero network requests and works while the instance is in Standby mode.
