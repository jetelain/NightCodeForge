# NightCodeForge Showcase Assets & Update Guide

The scripts in `scripts/showcase/` generate and refresh the frozen NightCodeForge showcase bundle and exported HiDPI screenshots into `%USERPROFILE%\.nightcodeforge\showcase\` from the live instance at `%LOCALAPPDATA%\NightCodeForge\data\nightcodeforge.db`.

## Layout

- **Repository (`scripts/showcase/`):**
  - `update-showcase.ps1` — PowerShell wrapper to refresh screenshots, re-curate the bundle, or serve the frozen snapshot locally.
  - `showcase-recipe.json` — Declarative workspace/task selection, lifecycle curation, and anonymization recipe passed to `ncf-showcase snapshot`.
- **Generated User Artifacts (`%USERPROFILE%\.nightcodeforge\showcase\`):**
  - `bundle/` — Self-contained frozen showcase bundle (`nightcodeforge.db`, `nightcodeforge_hangfire.db`, `showcase-overlay.json`, and optional materialized `attachments/`).
  - `screenshots/` — Exported HiDPI PNG screenshots (`3840×2160` desktop, `780×1688` mobile) and `capture-report.json`.

---

## Updating Screenshots When Future NightCodeForge Features Land

### 1. UI / CSS / Component Changes Only (Same Data & Schema)

When NightCodeForge's layout, theme, or components change without needing new database entities:

```powershell
.\scripts\showcase\update-showcase.ps1
```

This rebuilds `NightCodeForge.Web` and `NightCodeForge.Showcase.Cli`, boots the existing frozen `bundle\` on an ephemeral port, and regenerates all screenshots in `screenshots\`.

---

### 2. New NightCodeForge Feature, Schema Migration, or New Workflow Data

When a new feature lands (e.g., new DB columns/tables, new task states, new telemetry fields, or richer live tasks you want reflected in the showcase):

```powershell
.\scripts\showcase\update-showcase.ps1 -ReSnapshot
```

What `-ReSnapshot` does safely:
1. Opens `%LOCALAPPDATA%\NightCodeForge\data\nightcodeforge.db` **strictly read-only** via SQLite's online backup API (safe even while NightCodeForge is running).
2. Applies any new EF Core migrations to the copied bundle database, prunes to curated workspaces/tasks, freezes git diffs into `ReviewFiles`, re-anchors timestamps to `UtcNow - 2m`, scrubs secrets/paths, resets pause flags, seeds `nightcodeforge_hangfire.db`, and snapshots `http://localhost:11434` into `showcase-overlay.json`.
3. Rebuilds `NightCodeForge.Web` and re-captures all screenshots into `screenshots\`.

> **Tip:** Edit `scripts/showcase/showcase-recipe.json` before running `-ReSnapshot` if you want to pin specific task IDs (`rolePins`), select specific workspaces (`workspaceSelection`), or add workspace/string anonymization rules (`anonymization`). Pass `-ShowcaseDir`, `-SourceDb`, `-RecipePath`, or `-GatewayUrl` to override defaults.

---

### 3. Adding Screenshots for a New Page or Feature Tab

- **Ad-hoc / custom manifest (`showcase-shots.json`):**
  Create a `showcase-shots.json` manifest and pass it via `-ShotsPath`:
  ```powershell
  .\scripts\showcase\update-showcase.ps1 -ShotsPath path\to\showcase-shots.json
  ```
- **Permanent default catalog update:**
  Add the new shot in `src/NightCodeForge.Showcase.Cli/Capture/DefaultShowcaseShotCatalog.cs` (and update tests in `tests/NightCodeForge.Showcase.Cli.Tests/`), then run `.\scripts\showcase\update-showcase.ps1`.
  See [src/NightCodeForge.Showcase.Cli/README.md](../../src/NightCodeForge.Showcase.Cli/README.md) for the full `showcase-shots.json` schema, supported route tokens, action types, and capture modes.

---

### 4. Interactive Browsing / Demo Video Recording

To boot the frozen bundle interactively on loopback without modifying live data or running background workers:

```powershell
.\scripts\showcase\update-showcase.ps1 -Serve -Port 5099
```

Press `Ctrl+C` in the terminal to stop the host cleanly.

---

### 5. Manual Checklist for Major NCF Feature Releases

When shipping a major new NightCodeForge feature:
1. Run `NightCodeForge.Web` once or verify the live DB has representative examples of the new feature.
2. If the feature adds new `showcase-overlay.json` fields or DB telemetry, verify `ShowcaseOverlayGenerator.cs` / `ShowcaseLifecycleCurator.cs` populates them during `snapshot`.
3. Run `.\scripts\showcase\update-showcase.ps1 -ReSnapshot` (and `-Headed` if debugging a new shot's `actions`).
4. Review `%USERPROFILE%\.nightcodeforge\showcase\screenshots\capture-report.json` and inspect the new PNGs visually.
