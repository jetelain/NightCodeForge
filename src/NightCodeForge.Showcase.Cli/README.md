# NightCodeForge Showcase CLI (`ncf-showcase`)

`NightCodeForge.Showcase.Cli` (`ncf-showcase`) is the standalone CLI tool for creating scrubbed, self-contained NightCodeForge showcase bundles and capturing deterministic HiDPI screenshots with Playwright Chromium against `NightCodeForge.Web --showcase`.

---

## 1. Prerequisites

1. **Build the web host and showcase CLI:**
   ```bash
   dotnet build src/NightCodeForge.Web/NightCodeForge.Web.csproj
   dotnet build src/NightCodeForge.Showcase.Cli/NightCodeForge.Showcase.Cli.csproj
   ```
   > **Note:** `capture` and `serve` launch the compiled `NightCodeForge.Web.dll` directly on an ephemeral loopback port (`--contentRoot src/NightCodeForge.Web` in `Development`, or a published folder with `--web-dll`), so `NightCodeForge.Web` must be built before running them.

2. **Install Playwright Chromium (one-time per machine):**
   ```powershell
   pwsh src/NightCodeForge.Showcase.Cli/bin/Debug/net10.0/playwright.ps1 install chromium
   ```

---

## 2. Generating Screenshots

> **Quick Local Refresh Script:** For recurring refreshes against your local `%LOCALAPPDATA%\NightCodeForge` instance (outputting `bundle/` and `screenshots/` to `%USERPROFILE%\.nightcodeforge\showcase\`), see [`scripts/showcase/update-showcase.ps1`](../../scripts/showcase/update-showcase.ps1) and [the showcase update guide](../../scripts/showcase/README.md).

### Option A — One-Step End-to-End (`run`)

Clones and curates a live `nightcodeforge.db`, boots `NightCodeForge.Web --showcase`, exports all screenshots + `capture-report.json`, and tears everything down cleanly:

```bash
dotnet run --project src/NightCodeForge.Showcase.Cli -- run \
  --source-db path/to/nightcodeforge.db \
  --out ./showcase-assets
```

Optional flags:
- `--recipe <showcase-recipe.json>`: Select workspaces/tasks, pin specific tasks to lifecycle roles, and apply anonymization/path normalization rules.
- `--shots <showcase-shots.json>`: Use a custom shot manifest instead of the built-in 9-shot catalog.
- `--attachments-dir <dir>`: Source directory containing workspace attachments (`wks/{workspaceId}/...`).
- `--gateway-url <url>`: Probe a live Ollama or OllamaRouter endpoint at snapshot time to capture real cluster/VRAM topology into `showcase-overlay.json`.
- `--reference-now <isoUtc>`: Override the UTC reference anchor (defaults to `UtcNow - 2m`).
- `--bundle <bundleDir>` / `--keep-bundle`: Persist the intermediate showcase bundle instead of deleting the temporary folder after capture.
- `--headed` / `--port <N>` / `--timeout <seconds>` / `--web-dll <path>` / `--web-project <dir>`.

### Option B — Two-Step (`snapshot` then `capture`)

Use two steps when you want to inspect, version, or re-shoot an existing frozen bundle repeatedly without touching the live database again:

```bash
# 1. Create a portable, scrubbed showcase bundle (opens source DB strictly read-only)
dotnet run --project src/NightCodeForge.Showcase.Cli -- snapshot \
  --source-db path/to/nightcodeforge.db \
  --out-dir ./showcase-bundle \
  --recipe ./showcase-recipe.json \
  --gateway-url http://localhost:11434

# 2. Export HiDPI PNG/WebP screenshots + capture-report.json
dotnet run --project src/NightCodeForge.Showcase.Cli -- capture \
  --bundle ./showcase-bundle \
  --out ./showcase-assets
```

A curated bundle contains:
- `nightcodeforge.db` (WAL-safe online backup, pruned, curated across all 8 lifecycle states, timestamp-shifted, secrets scrubbed, pause/deferral flags cleared)
- `nightcodeforge_hangfire.db` (fresh Hangfire SQLite storage synced to curated task IDs, including `Processing`, enqueued, and `Failed` jobs)
- `showcase-overlay.json` (hydrated active tasks, LLM/shell telemetry, gateway topology, resident models, and concurrency locks)
- `attachments/wks/{workspaceId}/...` (materialized attachments with symlinked files copied into regular files and scrubbed `SourceRef` metadata)

Exported assets are accompanied by `<out>/capture-report.json`, recording resolved routes, viewport names, formats, exact pixel dimensions, byte sizes, and capture timestamps.

### Option C — Interactive Browsing & Video/GIF Recording (`serve`)

Boots `NightCodeForge.Web --showcase --showcase-dir <bundle>` in read-only mode on a loopback port and keeps running until `Ctrl+C`:

```bash
dotnet run --project src/NightCodeForge.Showcase.Cli -- serve \
  --bundle ./showcase-bundle \
  --port 5099
```

### Example `showcase-recipe.json`

All recipe fields are optional (`{}` uses automatic richness-based selection, secret scrubbing, and default gateway topology):

```json
{
  "workspaceSelection": {
    "workspaceIds": [1],
    "primaryWorkspaceId": 1,
    "maxWorkspaces": 2
  },
  "taskSelection": {
    "maxTasksPerWorkspace": 20,
    "autoFillRichTasks": true
  },
  "rolePins": {
    "readyTaskId": 42,
    "runningTaskId": 45,
    "waitingForHumanTaskId": 41,
    "failedTaskId": 39
  },
  "referenceNowBufferMinutes": 2,
  "captureGitDiffs": true,
  "anonymization": {
    "normalizeHostPaths": true,
    "workspaceRewrites": [
      {
        "workspaceId": 1,
        "name": "Acme Cloud Platform",
        "emoji": "🚀",
        "colorCode": "#6366f1",
        "repositoryPath": "/workspace/acme-platform",
        "gitHubOwner": "acme-oss",
        "gitHubRepo": "acme-platform"
      }
    ],
    "stringReplacements": [
      {
        "pattern": "InternalCorp",
        "replacement": "AcmeCorp",
        "isRegex": false,
        "ignoreCase": false
      }
    ]
  }
}
```

---

## 3. Built-In Default Shot Catalog

When `--shots` is omitted, `capture` executes the 9 built-in shots across two HiDPI viewport profiles (`desktop` = `1920×1080 @2x` → `3840×2160 px`, `mobile` = `390×844 @2x` → `780×1688 px`), producing 12 PNG files:

| Shot ID | Route | Viewports | Output File(s) |
| :--- | :--- | :--- | :--- |
| `home-overview` | `/` | `desktop`, `mobile` | `home-overview-desktop.png`, `home-overview-mobile.png` |
| `backlog-kanban` | `/w/{workspaceId}/backlog` | `desktop`, `mobile` | `backlog-kanban-desktop.png`, `backlog-kanban-mobile.png` |
| `backlog-dag` | `/w/{workspaceId}/backlog` *(clicks Visual DAG)* | `desktop` | `backlog-dag.png` |
| `review-room` | `/w/{workspaceId}/review/{readyTaskId}` | `desktop` | `review-room.png` |
| `question-inbox` | `/inbox` | `desktop`, `mobile` | `question-inbox-desktop.png`, `question-inbox-mobile.png` |
| `task-inspector` | `/w/{workspaceId}/inspector/{runningTaskId}` | `desktop` | `task-inspector.png` |
| `monitoring-live` | `/monitoring` | `desktop` | `monitoring-live.png` |
| `dev-queue` | `/dev-queue` | `desktop` | `dev-queue.png` |
| `ideation-chat` | `/w/{workspaceId}/ideation` | `desktop` | `ideation-chat.png` |

---

## 4. Adding a New Screenshot Case

### Method 1: Declaratively via `showcase-shots.json` (No Code Changes)

Pass `--shots path/to/showcase-shots.json` to `capture` or `run`. Each shot defines an `id`, `route`, optional `output`, `viewports`, optional pre-capture `actions`, and `capture` settings.

#### Supported Route Tokens
Resolved automatically from the bundle's `nightcodeforge.db`:
- `{workspaceId}` — Primary curated workspace ID
- `{readyTaskId}` — Primary `Ready` task with frozen review diffs
- `{runningTaskId}` — Primary active `Running` task
- `{closedTaskId}` — Primary `Closed` task
- `{waitingTaskId}` — Primary `WaitingForHuman` task with pending `Question`
- `{failedTaskId}` — Primary `Failed` task

#### Supported Action Types
Executed in order after Blazor loads:
- `Click`: Clicks `selector`. Set `waitUntilVisibleSelector` to retry safely while Blazor Interactive Server attaches its SignalR circuit (recommended for tab/view toggles).
- `WaitForSelector`: Waits for `selector` to become visible.
- `SelectOption`: Selects `value` on `<select>` matching `selector`.
- `ScrollIntoView`: Scrolls `selector` into view.
- `WaitMs`: Waits `value` (or `timeoutMs`) milliseconds.

#### Supported Capture Modes & Formats
- **Modes (`capture.mode`):**
  - `Viewport` (default) — Captures the configured viewport dimensions.
  - `FullPage` — Captures the full scrollable page height.
  - `Selector` — Crops to `capture.selector` bounding box with optional `paddingPx`.
- **Formats (inferred from `output` extension):** `.png` (default), `.webp` (via Chromium CDP with optional `capture.quality`, default `92`), or `.jpg`/`.jpeg`.
- **Output Naming:**
  - If `output` is omitted: `{id}.png` for single-viewport shots, or `{id}-{viewport}.png` for multi-viewport shots.
  - If `output` contains `{viewport}` (e.g. `"custom-{viewport}.webp"`), `{viewport}` is replaced with the viewport profile/inline name.
  - If `output` has no `{viewport}` placeholder and multiple viewports are listed, `-{viewport}` is inserted before the file extension.

#### Example Custom `showcase-shots.json`

```json
{
  "reducedMotion": true,
  "hideCarets": true,
  "defaultStabilizeMs": 250,
  "viewports": {
    "desktop": { "width": 1920, "height": 1080, "deviceScaleFactor": 2, "isMobile": false, "hasTouch": false },
    "mobile": { "width": 390, "height": 844, "deviceScaleFactor": 2, "isMobile": true, "hasTouch": true }
  },
  "shots": [
    {
      "id": "monitoring-shell-tab",
      "route": "/monitoring",
      "output": "monitoring-shell.png",
      "viewports": ["desktop"],
      "actions": [
        {
          "type": "Click",
          "selector": "#tab-shell-ops",
          "waitUntilVisibleSelector": ".shell-ops-feed, table"
        }
      ],
      "capture": {
        "mode": "Viewport",
        "waitForSelector": "#signalr-connection-badge",
        "stabilizeMs": 300
      }
    },
    {
      "id": "home-hero-card",
      "route": "/",
      "output": "home-hero-{viewport}.webp",
      "viewports": [
        "desktop",
        { "name": "wide", "width": 1680, "height": 960, "deviceScaleFactor": 2 }
      ],
      "capture": {
        "mode": "Selector",
        "selector": ".home-hero-banner",
        "paddingPx": 12,
        "waitForSelector": ".home-hero-banner",
        "quality": 90
      }
    }
  ]
}
```

---

### Method 2: Adding Permanently to the Built-In Default Catalog

To make a new shot part of the default `capture` / `run` output:

1. **Add the shot definition** to `DefaultShowcaseShotCatalog.CreateDefaultManifest()` in [`DefaultShowcaseShotCatalog.cs`](Capture/DefaultShowcaseShotCatalog.cs).
2. **Add any new route token (if needed):**
   - Resolve it in [`ShowcaseBundleTokenResolver.cs`](Capture/ShowcaseBundleTokenResolver.cs) and ensure [`ShowcaseLifecycleCurator.cs`](Snapshot/ShowcaseLifecycleCurator.cs) guarantees that entity exists in curated bundles.
3. **Register any new loading spinner selector (if needed):**
   - If the new page displays a transient loading indicator before data renders, add its CSS selector to `TransientLoadingSelectors` in [`PlaywrightCaptureRunner.cs`](Capture/PlaywrightCaptureRunner.cs).
4. **Update the unit and Playwright E2E tests:**
   - Update `DefaultShotCatalog_IncludesAllNineRequiredWebsiteShots` in `tests/NightCodeForge.Showcase.Cli.Tests/Capture/ShowcaseCaptureUnitTests.cs`.
   - Update the expected shot count and file assertions in `tests/NightCodeForge.Showcase.Cli.Tests/E2E/ShowcasePlaywrightCaptureE2ETests.cs`.
5. **Verify:**
   ```bash
   dotnet test tests/NightCodeForge.Showcase.Cli.Tests
   ```

---

## 5. Readiness Checks, Error Gating & Troubleshooting

Before capturing each shot, `PlaywrightCaptureRunner` automatically:
- Waits for `.forge-layout` and `window.Blazor !== undefined`.
- Waits for transient loading indicators (`.backlog-loading-state`, `#review-loading-state`, `#inbox-loading`, `.timeline-loading-state`, `.gs-loading-state`, `.wf-loading-state`, `.spinner-pulse`) to disappear.
- Executes configured `actions` and waits for `capture.waitForSelector`.
- Waits for `#signalr-connection-badge` (when present, e.g. `/monitoring`) to settle on `SignalR Live`.
- Waits for `document.fonts.ready` + two `requestAnimationFrame` ticks + `stabilizeMs` (with `ReducedMotion` and hidden carets enabled by default).
- **Fails fast on broken UI states:** Any uncaught `pageerror`, HTTP `5xx` response, or visible `.forge-error-boundary`, `#blazor-error-ui`, `#components-reconnect-modal`, `#backlog-paused-banner`, or `#gamer-mode-paused-card` aborts the run with the failing shot ID, viewport, route, and diagnostic details.

**Tips:**
- Use `--headed` during `capture` to watch Chromium navigate and click in real time when authoring complex `actions`.
- Increase `--timeout 60` on slower CI runners or heavy full-page captures.
- If `capture` reports that `NightCodeForge.Web.dll` cannot be found, build `src/NightCodeForge.Web/NightCodeForge.Web.csproj` first or pass `--web-dll <path>`.
