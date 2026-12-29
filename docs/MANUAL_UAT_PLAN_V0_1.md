# 🧪 NightCodeForge `v0.1.0` Manual User Acceptance Test (UAT) Plan

> **Target Audience & Environment:** Mainstream **Windows 11 (`WSL2`)** developers running either **OllamaRouter** (local/LAN GPU) or an **OpenAI-compatible Cloud provider** (OpenRouter, OpenAI, DeepSeek, etc.) to **create new .NET (Core) applications** from scratch or **modify existing .NET (Core) applications**.  
> **Coverage:** Full end-to-end `v0.1.0` verification across all 10 user-journey tracks (Installer/OOBE, LLM Providers & Profiles, .NET Templates & CLI, WSL2/ContainerSandbox Execution, Ideation & Attachments, Backlog/DAG/Files, Pipeline/Review/Security/Crash Recovery, GitHub & Triage, Memory/Telemetry/Transcripts, and Handoff/Mobile/PWA/Tailscale/Air-Gapped).  
> *(Note: This plan supersedes [MANUAL_UAT_PLAN_GITHUB_ACP_ATTACHMENTS.md](MANUAL_UAT_PLAN_GITHUB_ACP_ATTACHMENTS.md).)*

---

## 📋 Test Session Sign-Off Summary

| Track | Area | Scenarios | Passed | Failed | Notes / Blocking Issues |
| :---: | :--- | :---: | :---: | :---: | :--- |
| **T1** | Packaging, Native AOT Installer, OOBE Wizard, Launcher & Maintenance Hub | 6 | — | | Tested separately prior to 2026-12-29 (install process & OllamaRouter; see `artifacts/uat-kit/reports/`). |
| **T2** | LLM Providers, Pricing, Model Grouping, Concurrency, Agent Profiles & ACP | 10 | 5 | 0 | `UAT-T2-06..10` PASS (2026-12-29; `T2-09`/`08` fixed in `8a2ea3de`). Ollama/OllamaRouter mode tested separately prior. |
| **T3** | Creating New .NET Core Apps & Onboarding Existing .NET Core Apps (`ncf` CLI + Wizard) | 6 | 1 | 0 | `UAT-T3-04` PASS (2026-12-29). |
| **T4** | WSL2 Mirror, `ContainerSandbox`, `WslDirect` & Diagnostic Shell | 7 | | | |
| **T5** | Ideation Chat, Quick Notes, Tri-State Proposals, Attachments & Vision | 12 | | | |
| **T6** | Backlog, Visual DAG, All Tasks Archive, Repo File Viewer & Markdown Sync | 5 | | | |
| **T7** | Autonomous 6-Stage Pipeline, HITL Inbox, Review Room, Security & Crash Recovery | 8 | | | |
| **T8** | GitHub Integrations & Sandboxed Untrusted Triage | 8 | 8 | 0 | `UAT-T8-01..08` PASS (2026-12-29; `T8-06`/`07` fixed in `8a2ea3de`; `T8-06` #B & `T8-07` 1:N sibling N/A). |
| **T9** | Agent Memory Explorer, Live Telemetry, Global Pause & Transcripts | 5 | | | |
| **T10** | Sovereign Handoff Mode, Mobile/PWA, Notifications, Tailscale & Air-Gapped Mode | 7 | — | | Handoff (`T10-01`/`02`) tested separately prior to 2026-12-29. |
| **Total** | **`v0.1.0` Release Sign-Off** | **74** | **14** | **0** | 14/14 ACP & GitHub scenarios verified on 2026-12-29 (report: [uat-github-acp-report.md](../artifacts/uat-github-acp/reports/uat-github-acp-report.md)); T1, OllamaRouter & Handoff tested separately prior. |

---

## 🛠️ Prerequisites & Environment Matrix

Prepare the following test matrix before starting:

- [ ] **Windows 11 Host:** Clean or developer Windows 11 x64 workstation with **WSL2** enabled (`wsl --status`), **Docker Desktop** (or WSL Docker Engine), **Git for Windows** (`git --version`), and **`.NET 10 SDK`** (minimum supported SDK; provisioned automatically on Host and WSL2 by the OOBE wizard).
- [ ] **Provider Path A (OllamaRouter / Local GPU):** `OllamaRouter` available (or installed by the OOBE Wizard) with at least one chat/coding model pulled locally or on a LAN server.
- [ ] **Provider Path B (OpenAI-Compatible Cloud):** An active API key for **OpenRouter** (`https://openrouter.ai/api/v1`) or **OpenAI** (`https://api.openai.com/v1`), plus optional access to a reasoning model (`o4-mini` / `gpt-5`) and a non-reasoning model (`gpt-4o` / `gpt-4.1`).
- [ ] **Optional Antigravity ACP (`agy`):** `~/.local/bin/agy` in WSL2 (or `agy.exe` on Windows) authenticated with a Google AI Pro/Ultra subscription (for Track 2 ACP tests).
- [ ] **Sample Attachment Files on Windows Host** (e.g., `C:\temp\ncf-uat\`):
  - Plain text / Markdown: `C:\temp\ncf-uat\ncf-uat-spec.md`
  - Rich document: a `.pdf`, `.docx`, or `.html` file (with hidden/`display:none` element if testing filtering)
  - Valid image: `.png` or `.jpg`
  - Unsupported binary (`.zip` / `.bin`) and a text file renamed to `corrupt.png`
- [ ] **Test Repositories & GitHub Account:**
  - At least one existing local `.NET Core` repository (`.sln` or `.slnx`, e.g., `C:\Users\<user>\source\repos\SampleNetApp`).
  - A disposable GitHub repository (`main` branch) with GitHub account (`User A`), and optionally a second account (`User B`) for multi-user claim conflict tests.
- [ ] **Optional Second Machine / Clean Directory** for Track 10 Sovereign Handoff Import testing, plus a mobile browser / Tailscale tailnet for Track 10 Mobile/Tailscale tests.

---

## 🚀 Track 1 — Packaging, Native AOT Installer, OOBE Wizard, Launcher & Maintenance Hub (`12.18A/B/C`)

### UAT-T1-01 — Release Bundle Packaging & Layout Verification
**Goal:** Verify `package.ps1` produces valid Windows x64 installer, web bundle, companion NuGet packages, and SHA-256 checksums.

1. Run:
   ```powershell
   .\package.ps1 -Runtime win-x64 -OutputDir .\artifacts\installer-bundle\bundle -InstallerOutputDir .\artifacts\installer-bundle -IncludeReleasedCompanionTools
   ```
2. Inspect `.\artifacts\installer-bundle\` and unpack `NightCodeForge-Web-win-x64.zip`.
3. **Expected Results:**
   - [ ] Bundle contains `NightCodeForge-Web-win-x64.zip`, `NightCodeForge.Cli.<ver>.nupkg`, `Pmad.CSharpNav.<ver>.nupkg`, `Pmad.MarkdownFetch.<ver>.nupkg`, `Pmad.CodeCondenser.<ver>.nupkg`, `SHA256SUMS.txt`, and `NightCodeForge.Installer.exe` + native DLLs (`av_libglesv2.dll`, `libHarfBuzzSharp.dll`, `libSkiaSharp.dll`, `skeychain.dll`).
   - [ ] `NightCodeForge-Web-win-x64.zip` includes `NightCodeForge.Web.exe`, `nightcodeforge-web.exe`, `appsettings.Production.json` (`http://localhost:5270`, relative `data/` and `logs/`), `skills/`, `VERSION`, and `bin/ncf-web.exe`.

### UAT-T1-02 — Installer CLI Flags & Mode Entry Points
**Goal:** Verify `NightCodeForge.Installer.exe` CLI flags route cleanly.

1. Run `NightCodeForge.Installer.exe --help`.
2. Verify `--wizard`, `--upgrade`, and `--air-gapped --bundle .\artifacts\installer-bundle\bundle`.
3. **Expected Results:**
   - [ ] `--help` prints clear usage and exits with code `0`.
   - [ ] `--wizard` forces the OOBE Wizard even on an already-installed machine.
   - [ ] `--air-gapped --bundle <dir>` pre-selects Air-Gapped Local Bundle mode and detects local assets.

### UAT-T1-03 — OOBE Steps 1–3: Prerequisites, WSL2 Provisioning & Software Deployment
**Goal:** Verify Windows/WSL2 host scanning, provisioning, and companion tool installation (both Online and Air-Gapped modes).

1. Launch `NightCodeForge.Installer.exe` on a Windows 11 machine.
2. **Step 1 (Welcome & Prerequisites):**
   - Inspect scan badges for WSL2, Docker, Host/WSL `.NET 10 SDK`, Host Git, OllamaRouter, and Companion Tools (`0 / 5`).
   - Test switching **Online (GitHub Releases)** vs **Air-Gapped Local Bundle** (`Browse...`).
   - Configure **Install Directory** and **WSL2 Distribution Name** (test with a non-default distro if present, e.g., `Ubuntu-24.04`).
   - On one run, leave **Install OllamaRouter** checked (Path A); on a Cloud-only test, uncheck **Install OllamaRouter** (Path B).
3. **Step 2 (Host & Subsystem Provisioning):**
   - If WSL2 is not yet enabled, verify UAC prompt, exit code `3010` reboot banner, and **Close for Reboot**.
   - Complete Step 2 and verify WSL Ubuntu toolchain (`.NET 10`, `ripgrep`, `git`, `libicu-dev`, `locales`) and Docker Engine (`docker info`).
4. **Step 3 (Software & Companion Tools):**
   - Let deployment complete.
5. **Expected Results:**
   - [ ] SHA-256 verification succeeds for all downloaded/bundled artifacts.
   - [ ] `<InstallDir>\bin` is added to User `PATH`, Start Menu / Desktop shortcuts are created, and `HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\NightCodeForge` is registered.
   - [ ] All 5 tools (`ncf`, `nightcodeassay`, `csnav`, `mdfetch`, `codecondenser`) run on Windows Host, and the 4 WSL tools run inside the configured WSL distro (`wsl -d <distro> -- bash -lc "ncf --help"`).
   - [ ] **Audit watch:** If Windows lacks Git for Windows (`git.exe` on host `PATH`), note whether Step 2 flags or installs it (see Audit `H3`).

### UAT-T1-04 — OOBE Step 4: Provider Setup (Path A: OllamaRouter vs Path B: OpenAI-Compatible)
**Goal:** Verify both provider configuration paths in OOBE Step 4.

1. **Path A (OllamaRouter):**
   - Click **Launch OllamaRouter Setup Wizard** (`ollamarouter setup --wizard --wait`), complete hardware scan/benchmark & role selection, and verify return to Installer.
   - Also verify **Skip** and retry behavior on cancel/non-zero exit.
2. **Path B (OpenAI-Compatible / OpenRouter):**
   - Select **OpenRouter** (`https://openrouter.ai/api/v1`) or **OpenAI** (`https://api.openai.com/v1`).
   - Enter API key, test **Show/Hide**, click **Test Connection & Discover Models**.
   - Test **Compatible Models** toggle, **Company / Free** category filter, and search box.
   - Select a Default model (and test **Auto-select** vs **Differentiate Roles** with Architect + Coder models) and click **Save**.
   - Also test a custom endpoint without `/models` (HTTP 404) to verify manual model entry fallback.
3. **Expected Results:**
   - [ ] Path A writes `ProviderType: OllamaRouter`, `ArchitectModelId`, `CoderModelId`, `DefaultModelId`, and `ContextWindowTokens` to `<InstallDir>\config\config.json`.
   - [ ] Path B stores the API key exclusively in Windows Credential Manager via `Pmad.KeySharp` (`NightCodeForge` / `OpenAiCompatibleApiKey`) and **never** writes the plaintext secret to `config\config.json`.

### UAT-T1-05 — OOBE Step 5 Launch, Cold Start & `ncf-web` Launcher Supervision
**Goal:** Verify Step 5 web launch, Launcher CLI wrapping, clean shutdown, and error/port-conflict behavior.

1. On **Step 5 (Ready & Launch)**, toggle Desktop/Start Menu shortcuts → **Apply Shortcuts**, then click **Launch NightCodeForge Web**.
2. Open a fresh PowerShell prompt in `C:\Temp` (not `<InstallDir>`), run `ncf-web --help`, and test launching `ncf-web` when stopped.
3. Test `Ctrl+C` (SIGINT) shutdown, `--no-auto-restart`, and launching a second `ncf-web` while port `5270` is already bound.
4. **Expected Results:**
   - [ ] Browser opens `http://localhost:5270` and NightCodeForge Web loads cleanly (check for `ERR_CONNECTION_REFUSED` cold-start race — Audit `H1`).
   - [ ] Running `ncf-web` from `C:\Temp` resolves `--contentRoot` to `<InstallDir>` and stores data/logs in `<InstallDir>\data` and `<InstallDir>\logs`.
   - [ ] `Ctrl+C` exits cleanly without auto-restart; port `5270` conflict logs diagnostics to `logs/launcher.log`.

### UAT-T1-06 — Maintenance Hub: Start/Stop, Forge Doctor, Upgrade & Uninstall
**Goal:** Verify post-install lifecycle management.

1. Re-run `NightCodeForge.Installer.exe` on an installed system.
2. Test **Stop Server** → **Start Server** → **Open Web UI** → **Open CLI Terminal**.
3. Run **Forge Doctor** under both Path A (OllamaRouter) and Path B (OpenRouter/OpenAI Cloud).
4. Run **Upgrade All Components** while server is running (Online and/or Air-Gapped Local Bundle).
5. Test **Uninstall** (`--keep-data --quiet` first, verifying `config/`, `data/`, `logs/`, `wks/` remain; then full uninstall with `--remove-tools --remove-ollamarouter`).
6. **Expected Results:**
   - [ ] Installer detects existing install and opens **Maintenance Hub** directly.
   - [ ] Forge Doctor checks WSL2, Docker, OllamaRouter (watch Audit `M1` on Cloud-only setups), Web Port `5270`, Companion Tools, and SQLite DB health.
   - [ ] Upgrade stops server gracefully, swaps binaries atomically, preserves `config/`/`data/`/`wks/`, and restarts cleanly.
   - [ ] Uninstall removes binaries, shortcuts, `PATH` entry, and registry key cleanly.

---

## 🧠 Track 2 — LLM Providers, Pricing, Model Grouping, Concurrency, Agent Profiles & ACP (`12.5A/B`, `12.25B`, `12.47`, `12.48`, `12.50`)

### UAT-T2-01 — Immediate First-Run Inference Smoke Test (Without Opening Settings First)
**Goal:** Verify OOBE-configured provider works immediately on `/` and `/ideation` after first launch.

1. Immediately after OOBE Step 5 opens `http://localhost:5270`, onboard/select a workspace and navigate to **`/ideation`** (do **not** visit `/settings` first).
2. Send a simple codebase question (e.g., `"Summarize the solution structure in one paragraph."`).
3. **Expected Results:**
   - [ ] **Path A (OllamaRouter):** Response streams cleanly using the configured Architect/Default model (no `"Qwen4-35B-A3B:latest"` error if Step 4 used Auto-select — watch Audit `C2`).
   - [ ] **Path B (OpenRouter / OpenAI):** Response streams cleanly without throwing `ModelNotAllowedException` (watch Audit `C1`) and without HTTP 400 `reasoning_effort`/`temperature` errors (watch Audit `C4`).

### UAT-T2-02 — OpenAI-Compatible Gateway Settings, OS Keyring & OpenRouter Grouping (`12.47`, `12.48`)
**Goal:** Verify `/settings` Gateway management for OpenAI-compatible providers, model catalog grouping, and pricing configuration.

1. Navigate to **`/settings`** → **`🌐 Global System Settings`** → **Gateway** tab.
2. Under **OpenAI-Compatible**, verify API key status badge (`Stored in OS Keyring`), **Show/Hide**, **Clear Key**, and `OPENAI_API_KEY` env fallback.
3. Click **Test Connection** against OpenRouter (or OpenAI).
4. Inspect `ModelCatalogFilterBar` and `AllowedModelsTable`:
   - Toggle **Compatible Models** only.
   - Filter by **Free** and by **Company** prefix (e.g., `openai`, `anthropic`, `google`, `deepseek`).
   - Add/Edit/Remove an entry in **Allowed Models** (context preset, **Supports Reasoning**, **Supports Vision**, prompt/completion/cache-read USD pricing per 1M tokens).
5. **Expected Results:**
   - [ ] Model catalog groups OpenRouter models cleanly (`Free` + company categories) and filters in real time.
   - [ ] Non-reasoning models (`gpt-4o`, `gpt-4.1`, `deepseek-chat`) have `SupportsReasoning = false` and succeed when selected; reasoning models (`o4-mini`, `gpt-5`) succeed without unsupported `temperature` errors.
   - [ ] Saving never writes plaintext API keys to `config/config.json`.

### UAT-T2-03 — Provider Switching, Endpoint/Model Edits & Restart Semantics
**Goal:** Verify switching between `OllamaRouter`, `Standalone Ollama`, and `OpenAiCompatible`, plus endpoint/model changes.

1. Switch `ProviderType` radio button (e.g., `OllamaRouter` ↔ `OpenAiCompatible`) and verify the amber `"Restart required after saving to activate <Provider>"` banner appears.
2. Save and restart `ncf-web`, then verify active provider badge and gateway status update.
3. Without changing `ProviderType`, modify **Endpoint URL** or **DefaultModelId** and click **Save** (watch Audit `H4`: confirm whether runtime picks it up or requires restart).
4. **Expected Results:**
   - [ ] Provider switch persists across restarts and updates active chat/pipeline routing.
   - [ ] OllamaRouter actions (**Open OllamaRouter App**, **Run Router Setup Wizard**, **Sync Recommended Models**, **Reclaim GPU VRAM**) operate when `OllamaRouter` is active.

### UAT-T2-04 — Cloud Call Pricing & Cached Input Token Tracking (`12.47`)
**Goal:** Verify OpenAI-compatible usage, cached input tokens, and USD cost rendering without synthetic `$0.00` fallbacks.

1. Run an Ideation conversation and a small task using an OpenAI-compatible provider (OpenRouter or OpenAI) with pricing configured or returned via `usage.cost`.
2. Inspect **`/inspector/{taskId}`** → **`💬 Stage Conversations`**, **`/tasks/{taskId}`**, and **`/transcripts/{file}`**.
3. **Expected Results:**
   - [ ] Recorded `InputTokens`, `OutputTokens`, and `CachedInputTokens` appear accurately.
   - [ ] Actual USD cost (from OpenRouter `usage.cost` or configured per-1M pricing) displays cleanly; unpriced/local runs do **not** show a misleading `$0.00` badge.

### UAT-T2-05 — Concurrency (`MaxConcurrentTasks`), Global & Workspace Agent Profiles (`12.25B`, `12.50`)
**Goal:** Verify lifecycle-ordered Agent Profile cards, workspace cloning/revert, and multi-worker concurrency setting.

1. In **`/settings`** → **Gateway**, change **Max Concurrent Tasks** from `1` to `2` (for Cloud API or multi-GPU), save, and restart `ncf-web`.
2. Open **`🤖 Global Agent Profiles`**.
3. Inspect the 5 stage cards ordered by lifecycle (`triage`, `ideation`, `task-review`, `implementation`, `code-review-fix`).
4. Modify a stage's model, **Thinking Effort** (`None`/`Low`/`Medium`/`High`), **OllamaRouter Target** (when on OllamaRouter), and **Local Optimizations Override**. Save and reload (`F5`).
5. Switch top-right scope pill to **`🏢 Workspace Settings`** → **`🤖 Workspace Agent Profiles`**, click **`⚡ Customize Profiles for this Workspace`**, verify inherited values, edit one stage, save, then test **`↺ Revert to Global Profiles`**.
6. **Expected Results:**
   - [ ] Hangfire executes up to `MaxConcurrentTasks` concurrent inference jobs after restart.
   - [ ] All global/workspace profile edits and reverts persist cleanly across reloads.

### UAT-T2-06 — Role-Based Task Difficulty Escalation Matrix (`12.5B`, `12.50`)
**Goal:** Verify configuring `Standard` / `Difficult` / `Expert` × (`Architecture & Review` / `Coder / Implementation`) matrix.

1. In **`/settings`** → **`🤖 Global Agent Profiles`**, locate **`⚡ Role-Based Task Difficulty Escalation Matrix`** (`#difficulty-escalation-matrix`).
2. Configure:
   - **`Standard`:** Baseline local/cloud model (`High` Architecture & Review, `Medium` Coder).
   - **`🔥 Difficult`:** Stronger model for Architecture & Review, then click **`Same as Architecture & Review`** on the Coder cell.
   - **`⚡ Expert`:** Escalated Cloud model (or `Antigravity ACP` if `agy` is installed) with `High` effort.
3. Save and reload (`F5`), and verify workspace cloning also copies `DifficultyOverrides`.
4. **Expected Results:**
   - [ ] **`Same as Architecture & Review`** immediately copies Harness, Model, Thinking Effort, and Routing Target into the Coder cell and updates its label to **`✓ Same as Architecture & Review`**. *(N/A — UI now uses per-role self-contained difficulty escalation cards `#profile-card-*` replacing standalone `#difficulty-escalation-matrix`.)*
   - [x] Matrix settings persist across reloads and workspace cloning.

> **Result (2026-12-29):** ✅ PASS — Per-role escalation overrides persisted across reload; workspace profile clone & revert verified.

### UAT-T2-07 — Authoring, Editing & History Tracking of Task Difficulty (`12.5B`)
**Goal:** Verify `Difficulty` selection, mutation persistence, revision diffs, and `docs/tasks/*.md` frontmatter sync.

1. In **`/tasks/new`**, select **`🔥 Difficult`**, create an `Open` task, and inspect `docs/tasks/YYYY-MM-DD-*.md`.
2. In **`/ideation`**, verify the **`Difficulty:`** dropdown on a proposal card is editable before `➕ Add to Backlog`.
3. In **`/backlog`**, click the task to open **`TaskDetailDrawer`**, switch Difficulty to **`⚡ Expert`**, and open **`🕰️ Revisions & History`**.
4. **Expected Results:**
   - [x] Frontmatter writes `difficulty: difficult`, then updates to `difficulty: expert`.
   - [x] Badges update immediately (`Standard` neutral, `🔥 Difficult` amber, `⚡ Expert` purple), and Revisions records `Difficult → Expert`.

> **Result (2026-12-29):** ✅ PASS — Verified `difficulty: difficult` → `expert` frontmatter sync (`version: 2`), badges, and Revisions `Difficult → Expert` diff (Ideation proposal dropdown not separately exercised).

### UAT-T2-08 — Antigravity ACP Discovery, Status Badge & Diagnostics Modal (`12.5A`, Optional if `agy` Installed)
**Goal:** Verify `IAcpHarnessCatalogService` discovers `agy`, parses authentication/tier/models, and reports diagnostics.

1. In **`/settings`** → **`🤖 Global Agent Profiles`**, inspect `#acp-status-badge`.
2. Click **`🔑 Login Hints / Test Connection`** (`#btn-acp-login-hints`) → **`🧪 Test ACP Connection`** → **`🔄 Refresh ACP Status & Models`**.
3. Switch `implementation` card Execution Harness from `Crucible` to **`Antigravity ACP`**, verify `triage` & `ideation` remain `Harness: crucible (Pinned)`, and verify Crucible-only controls hide.
4. **Expected Results:**
   - [x] Authenticated: `🟢 Antigravity ACP v... Ready (<ExecutionTarget> | <AccountTier> | <N> model families)`.
   - [x] Unauthenticated / Missing: `🟡 Antigravity ACP Installed — Authentication Required` or `⚪ Antigravity ACP Not Detected`.

> **Result (2026-12-29):** ✅ PASS (after fix `8a2ea3de`) — Verified `v1.6.5 Ready` (8 model families), pinned `triage`/`ideation`, unauth `🟡` → restored `🟢`, and modal/badge polish fix.

### UAT-T2-09 — End-to-End Execution of an `Expert` Task via `Antigravity ACP` (`12.5A/B`, Optional if `agy` Installed)
**Goal:** Verify `Expert` tasks dispatch via `agy acp`, skip GPU preloading, stream telemetry, and persist turns.

1. Map **`⚡ Expert`** in `#difficulty-escalation-matrix` to **`Antigravity ACP`** / `gemini-4-argon` (or valid ACP model).
2. Create and launch a small `.NET Core` coding task with Difficulty **`⚡ Expert`**.
3. Inspect **`/monitoring`** and **`/inspector/{taskId}`** → **`💬 Stage Conversations`**.
4. **Expected Results:**
   - [x] Preload is skipped (`harness == acp`), telemetry displays **`Antigravity ACP`**, tool pills correlate cleanly (`run_command`, `read_file`, `edit_file`), and deterministic build/tests pass inside `/workspace/task-{id}`.

> **Result (2026-12-29):** ✅ PASS (after fix `8a2ea3de`) — Fixed `TelemetryProcessStreamSession`/`SystemProcessStreamSession` teardown crash and inspector `🔌 ACP` / `Antigravity ACP` badges; Task #4 completed 6 stages cleanly (`gemini-helium`, 97,184 tokens, no synthetic `$0.00`).

### UAT-T2-10 — Stage 1 (`task-review`) Dynamic Mid-Pipeline Difficulty Upgrade (`12.5B`)
**Goal:** Verify `task-review` upgrading `difficulty:` in markdown YAML frontmatter escalates Stages 2–6 dynamically.

1. Set **`Standard`** to a baseline model and **`🔥 Difficult`** / **`⚡ Expert`** to a distinct model/harness.
2. Launch a `Standard` task whose description instructs Stage 1 to evaluate architectural complexity and upgrade `difficulty: difficult` in the task markdown frontmatter if warranted (or test controlled frontmatter sync during Stage 1).
3. **Expected Results:**
   - [x] Post-Stage 1 sync updates `task.Difficulty` in SQLite and increments `task.Version`.
   - [x] Stages 3 (`implementation`) and 5 (`code-review-fix`) execute with the **upgraded** difficulty tier's model/harness.

> **Result (2026-12-29):** ✅ PASS — Task #5 upgraded `Standard` (`glm-5.3-flash:cloud`) → `Difficult` (`Version: 3`) in Stage 1 and escalated Stages 3 & 5 to `Antigravity ACP` (`gemini-helium`).

---

## 🏗️ Track 3 — Creating New .NET Core Apps & Onboarding Existing .NET Core Apps (`12.32A/B`, `ncf` CLI)

### UAT-T3-01 — `ncf init` & `ncf skills` on an Existing `.NET Core` Repository
**Goal:** Verify deterministic CLI onboarding on an existing `.NET` repo without clobbering user config.

1. In PowerShell inside an existing `.NET Core` repo (with existing `.gitignore` and `.editorconfig`), run:
   ```powershell
   ncf --version
   ncf init --dry-run
   ncf init
   ncf skills list
   ncf skills install --global
   ```
2. Repeat on a repo before `dotnet restore` vs after `dotnet restore`, and test `--stack dotnet` and `--skip-format`.
3. **Expected Results:**
   - [ ] `ncf init` detects `dotnet` stack, creates `.nightcodeforge/config.json` with build/test/format commands and base branch, installs skills into `.agents/skills/`, and merges `.gitignore` inside managed markers.
   - [ ] Verify `.editorconfig` rule ordering and whether `dotnet format --no-restore` emits warnings on unrestored repos (watch Audit `M10`).

### UAT-T3-02 — `ncf audit` 5-Pillar Readiness Scorecard (Green, Warning & Blocker Paths)
**Goal:** Verify `ncf audit` detects healthy repos, non-blocking warnings, and red blockers accurately.

1. Run `ncf audit` on the clean initialized `.NET` repo (exit code `0`, generates `.nightcodeforge/audit-report.md`).
2. Test warning triggers (exit `1`): 0 fast tests matching `Category!=Acceptance&Category!=E2E`, hardcoded path / unmocked `HttpClient` in tests, `ncfVersion` drift.
3. Test blocker triggers (exit `2`): dirty working tree, wrong branch, build error, failing test, or missing `.nightcodeforge/config.json`.
4. **Expected Results:**
   - [ ] Scorecard outputs accurate 🟢 / 🟡 / 🔴 status across all 5 pillars and returns exact exit codes (`0` / `1` / `2`).

### UAT-T3-03 — Workspace Wizard: Onboard Existing Local `.NET Core` Repo (`12.32A`)
**Goal:** Verify local repository discovery, path handling (including spaces), Git initialization, and provisioning.

1. From `/` (or top workspace switcher → **New Workspace**), stay on **Onboard Existing Local Repository**.
2. Test the auto-discovery dropdown (`%USERPROFILE%\source\repos`), search box, and refresh button.
3. Also test entering a path with **spaces** (e.g., `C:\temp\ncf uat\My Existing App`), a non-Git directory (**Initialize Git**), and a non-existent directory (**Create Directory & Initialize Git**).
4. Complete Step 2 (`DotNet` stack, base branch), Step 3 (`ContainerSandbox`, timeouts, profile inheritance), and Step 4 (Provisioning).
5. **Expected Results:**
   - [ ] Line-ending hygiene banner accurately reflects `.gitattributes`/`.editorconfig`/`core.autocrlf`.
   - [ ] Provisioning creates the workspace, assigns color/emoji identity (`12.26`), and clones the ext4 mirror in WSL2.
   - [ ] **Audit watch:** Inspect `git status` and `git log -n 2` on the Windows host repo immediately after provisioning to verify whether unexpected chore commits or dirty CRLF files occurred (Audit `C5`).

### UAT-T3-04 — Workspace Wizard: Remote Forge Browser & Clone (`IVcsHostingProvider`, `12.32A`)
**Goal:** Verify browsing and cloning an existing `.NET` repository from GitHub.

1. Verify unauthenticated state shows a Settings link to connect GitHub.
2. With GitHub connected (Track 8), open the **Remote Forge** tab in Workspace Wizard Step 1: search repos, check local-match detection ("Select Local Repository"), and test **Clone & Onboard** into a fresh folder.
3. **Expected Results:**
   - [x] Repository clones cleanly to Windows host and initializes WSL2 ext4 mirror.
   - [x] Inspect `.git/config` on host and WSL mirror: **zero** GitHub `ghu_` tokens appear.

> **Result (2026-12-29):** ✅ PASS — Verified unauth prompt, 60-repo browser + local-copy detection, private clone `jetelain/ncf-uat-sandbox` (WS `#2001001`), and zero tokens in host/WSL `.git/config`.

### UAT-T3-05 — Workspace Wizard: Create New `.NET Core` App from Clean Architecture Templates (`12.32B`)
**Goal:** Verify all 4 built-in Clean Architecture templates scaffold, build, test, and onboard cleanly.

1. In Workspace Wizard Step 1, select **Create New from Template**.
2. Test scaffolding each of the 4 templates (into clean target directories):
   - **Web Application (Clean Architecture)** (Blazor Interactive Server + Core + Infrastructure + Core.Tests + Web.Tests)
   - **Web API (Clean Architecture)**
   - **CLI Tool (Clean Architecture)**
   - **Class Library (Clean Architecture)**
3. Verify scaffolding on `.NET 10 SDK`, and test error recovery (e.g., interrupt/fail a step and check whether **Retry Provisioning** hits a partial directory — watch Audit `M15`).
4. For at least one template, enable **Publish to Remote Forge (GitHub)** (test both successful private/public repo creation + push, and simulated failure → **Retry Remote Publish** vs **Continue Local-Only**).
5. **Expected Results:**
   - [ ] Solution restores, compiles (`dotnet build --no-incremental`), and passes generated xUnit tests inside the provisioned workspace.
   - [ ] Run `ncf audit` on the scaffolded repo and note Pillar 5 status (Audit `M11`).

### UAT-T3-06 — Workspace Visual Identity & Settings Persistence (`12.26`)
**Goal:** Verify workspace emoji, accent color, and profile/confinement settings across UI.

1. In **`/settings`** → **`🏢 Workspace Settings`** → **`🏢 Confinement & Sandboxing`**, customize the workspace emoji and accent color, change execution mode (`ContainerSandbox` ↔ `WslDirect` ↔ `BareHost`), and save.
2. **Expected Results:**
   - [ ] Top switcher, `/backlog`, `/ideation`, and `/monitoring` reflect the updated emoji and `--ws-accent` color.

---

## 🐳 Track 4 — WSL2 Mirror, `ContainerSandbox`, `WslDirect` & Diagnostic Shell (`12.42`, `12.22A/B`)

### UAT-T4-01 — Windows-to-WSL2 Ext4 Mirror, Worktree Creation & Host Sync (`/git-sync`)
**Goal:** Verify bidirectional Git sync between Windows NTFS host repo and WSL2 ext4 mirror.

1. Navigate to **`/git-sync`** for an active `.NET` workspace.
2. Make a commit on the Windows host repo, click **Pull from Host**, and verify the ext4 mirror updates.
3. Run a task through implementation so a branch changes; test pushing back to a **clean** host working tree (`updateInstead` fast-forward) and to a **dirty** host working tree (fallback branch `*-ncf` + Dirty Host Tree Reconciliation drawer).
4. **Expected Results:**
   - [ ] Worktrees (`~/.nightcodeforge/wks/{id}/task-{id}`) use relative paths (`11.22`) and remain portable between host/WSL and container `/workspace/task-{id}`.
   - [ ] Dirty host repo is never overwritten; reconciliation drawer lets the user merge/inspect cleanly.
   - [ ] **Audit watch:** Test with a non-default WSL distro and verify `safe.directory` on `/mnt/c/...` (Audit `C6`).

### UAT-T4-02 — `ContainerSandbox` Provisioning (`ncf-agent-base:v6`) & Host `.NET SDK` Discovery
**Goal:** Verify Docker container image build, host SDK bind-mounting, and Environment Doctor checks.

1. Navigate to **`/settings`** → **`🌐 Global System Settings`** → **`🔍 Host SDK Inspector`**, verify discovered `.NET` SDKs (`/usr/share/dotnet` and/or `~/.dotnet`) and host companion tools.
2. Trigger a container stage (or open `/diagnostics/shell` and click **Run Environment Doctor**).
3. *(Negative check)* Temporarily turn **off** Docker Desktop WSL Integration for the distro (or stop Docker), run a container probe, and inspect the error message.
4. **Expected Results:**
   - [ ] Environment Doctor passes `Identity`, `/tmp` & `/cache/nuget` RW, virtual mounts, `git`, `rg`, `dotnet`, `csnav`, `mdfetch`, `codecondenser`, and `libicu`.
   - [ ] When WSL `.NET` is installed in `~/.dotnet`, verify `dotnet` & `csnav` work in both Standard and `RestrictedReadOnly` containers (watch Audit `M9`).

### UAT-T4-03 — Deterministic `.NET Core` Build (`--no-incremental`), Test & Coverage Gates (`12.42`)
**Goal:** Verify deterministic compilation, test execution, TRX parsing, and failure loopback.

1. Run a task on a `.NET Core` workspace that adds a class + passing xUnit test.
2. Run a second task (or deliberately break compilation / test assertion) to verify Stage 4 (`post-implementation-gates`) failure handling.
3. **Expected Results:**
   - [ ] Stage 4 invokes `dotnet build --no-incremental` (no stale incremental object false passes) and `dotnet test --no-build` with TRX + XPlat Code Coverage collection.
   - [ ] Compiler/test failures feed structured error output back into `code-review-fix` or loop back cleanly.

### UAT-T4-04 — Private NuGet Feeds, Cold WSL NuGet Cache & `AirGappedMode` Restore
**Goal:** Verify NuGet restore behavior across cold caches, private feeds (`NuGet.Config`), and offline mode.

1. On a fresh WSL2 distro (empty `~/.nuget/packages`), run a `.NET` task build in `ContainerSandbox` (online vs `AirGappedMode = true`).
2. If using a private NuGet feed in `%APPDATA%\NuGet\NuGet.Config` or `~/.nuget/NuGet/NuGet.Config`, verify whether restore resolves private packages inside the container (watch Audit `H8`).
3. **Expected Results:**
   - [ ] Online restore caches packages into `/cache/nuget` (`~/.nuget/packages`).
   - [ ] Document whether private feeds or cold-cache `AirGappedMode` builds require repo-local `NuGet.Config` / pre-warmed WSL cache.

### UAT-T4-05 — Companion Tools (`csnav`, `codecondenser`, `mdfetch`) Inside Agent Loops
**Goal:** Verify agents can invoke companion CLI tools during Ideation and Implementation.

1. In **`/ideation`** or a Stage 2 task on a `.NET Core` repo, ask the agent to find symbol references using `csnav` (or inspect `SKILL.md` usage) and check `/inspector/{taskId}` tool calls.
2. **Expected Results:**
   - [ ] `csnav` resolves C# types/references across the solution inside the sandbox.
   - [ ] Verify availability in both `ContainerSandbox` and `WslDirect` modes (watch Audit `H5`).

### UAT-T4-06 — `WslDirect` & `BareHost` Execution Modes + Timeout Recovery
**Goal:** Verify non-container execution modes on Windows for `.NET Core` projects.

1. Switch a workspace to **`WslDirect`** (and test **`BareHost`** if WSL2 is absent/disabled) in **`/settings`** → **Confinement & Sandboxing**.
2. Execute a simple `.NET` task and inspect Stage 1–6 logs (watch Audit `C7` for `BareHost` DevSkim/DiffGuard WSL dependency, and Audit `M8` for `WslDirect` `~/.dotnet` PATH).
3. **Expected Results:**
   - [ ] Builds and tests execute directly in the target directory and sync cleanly.

### UAT-T4-07 — Container Diagnostic Shell (`/diagnostics/shell`) & `SIGINT` Recovery (`12.22A/B`)
**Goal:** Verify interactive container bash console, mount/PATH inspection, presets, and `SIGINT` interruption.

1. Navigate to **`/diagnostics/shell`**.
2. Select Target (`Workspace Mirror` or `Task Worktree`), Security Tier (`Standard` vs `RestrictedReadOnly`), and Pipeline Role.
3. Click **`Inspect Mounts & PATH`**, run a preset (e.g., `dotnet --info`, `env`), and run a long command (`sleep 60`), then click **`🛑 Stop (SIGINT)`**.
4. **Expected Results:**
   - [ ] Live terminal output streams via SignalR.
   - [ ] Clicking **Stop (SIGINT)** interrupts the running command immediately and preserves partial output without leaving orphaned container processes.

---

## 💡 Track 5 — Ideation Chat, Quick Notes, Tri-State Proposals, Attachments & Vision (`12.2A/B/C/D`, `12.4`, `12.13A/B`)

### UAT-T5-01 — Quick Notes & Tri-State Proposal Lifecycle (`12.4`)
**Goal:** Verify Quick Notes capture, Draft → Suggested → Open transitions, and 24h Draft Pruning visibility.

1. Click the **Quick Note** control in `TopNavBar` (from `/` or `/backlog`) to jot a quick `.NET` idea, then navigate to **`/ideation`**.
2. Open the right side pane **`📋 Proposals / Quick Notes`** and test creating/editing a Quick Note.
3. Ask the Architect Agent to propose 2 tasks (e.g., adding a DTO and unit tests).
4. On Proposal Card #1, click **`💡 Keep as Suggestion`**; on Proposal Card #2, click **`➕ Add to Backlog`** (or **`🚀 Approve & Queue`**); leave any remaining proposal as **Draft** (or dismiss one).
5. **Expected Results:**
   - [ ] Quick Notes persist and can be referenced or converted into proposals.
   - [ ] Proposal cards support tri-state triage (`Draft` / `Suggested` / `Open`), with `Suggested` and `Open` tasks appearing immediately in `/backlog`.
   - [ ] Draft proposals older than 24 hours are automatically pruned on cleanup cycles while promoted tasks are preserved.

### UAT-T5-02 — `Refine in Ideation` Flow (`12.13B`)
**Goal:** Verify sending an existing task back to Ideation to refine its specification or split into subtasks.

1. Open a `Suggested` or `Open` task in **`/backlog`** (`TaskDetailDrawer`) or **`/tasks/{id}`** and click **`💡 Refine in Ideation`**.
2. Ask the Architect Agent to expand acceptance criteria or split the task, then apply the mutation.
3. **Expected Results:**
   - [ ] Ideation opens pre-contextualized with the task specification, and approved updates sync to SQLite and `docs/tasks/*.md`.

### UAT-T5-03 — File Drop Upload & Plain-Text Passthrough (`12.2A/C`)
**Goal:** Verify file upload intake, `PlainText` passthrough, composer chips, and workspace storage layout.

1. Navigate to **`/ideation`**.
2. Click **`📎 Drop / Upload File`** (`#ideation-attachment-file-input`) and select a `.md`, `.txt`, or `.cs` file.
3. **Expected Results:**
   - [ ] Pending chip appears in the composer bar with **`#<id>`**, original filename, **`stored`** badge, and `✕` remove button.
   - [ ] Side pane **`📎 Attachments`** tab (`#ideation-side-tab-attachments`) lists `#<id>`, 📄 icon, **`Plain Text`** badge, size, and timestamp.
   - [ ] In WSL2 `~/.nightcodeforge/wks/{workspaceId}/attachments/`, `{seq:000}-{slug}.{ext}` exists and `manifest.json` records `MarkdownPath == RelativePath`.

### UAT-T5-04 — Rich Document Conversion via `Pmad.Markitdown` (PDF / DOCX / HTML) (`12.2A/C`)
**Goal:** Verify convertible rich documents generate a companion `.md` file and render in `AttachmentPreviewDrawer`.

1. Upload a `.pdf`, `.docx`, or `.html` document in **`/ideation`**.
2. Open **`📎 Attachments`** → **`👁️ Preview`**.
3. **Expected Results:**
   - [ ] Row shows 📑 icon and **`Rich Document`** badge; WSL2 `attachments/` holds both original file and `{seq:000}-{slug}.md`.
   - [ ] **`AttachmentPreviewDrawer`** shows `Content Kind: Rich Document`, `Storage Mode: Stored`, `SHA-256`, `Sandbox Path: /workspace/attachments/{seq:000}-{slug}.md`, and rendered HTML preview.

### UAT-T5-05 — Image Attachment, Multimodal Vision Inspection & Binary Rejection (`12.2A/D`)
**Goal:** Verify image intake/preview, multimodal vision inspection in-loop, and fail-fast rejection of corrupt images / unsupported binaries.

1. Upload a valid `.png` or `.jpg` screenshot (e.g., a UI mockup or error screenshot) in **`/ideation`**.
2. Click **`👁️ Preview`** to inspect `AttachmentPreviewDrawer`, then cite it in chat and ask the Ideation Agent to describe what is in the image.
3. Attempt to upload an unsupported `.zip` and a text file renamed to `corrupt.png`.
4. **Expected Results:**
   - [ ] Valid image shows 🖼️ icon, **`Image`** badge, `Dimensions: <WidthPx> x <HeightPx>`, inline preview, and no `.md` companion.
   - [ ] Multimodal vision-capable model inspects the image directly and describes its contents accurately.
   - [ ] `.zip` and `corrupt.png` fail fast with a warning/error toast, leaving no failed chip and no file/manifest entry.

### UAT-T5-06 — Host File Path Mapping (WSL2 POSIX Symlink, Zero NTFS Symlinks) (`12.2A/C`)
**Goal:** Verify attaching a Windows host file creates a POSIX symlink inside WSL2 without modifying NTFS.

1. Paste `C:\temp\ncf-uat\ncf-uat-spec.md` into `#ideation-host-file-input` and click **`🔗 Attach Host File`** (`#btn-attach-host-file`).
2. Click the chip to open **`AttachmentPreviewDrawer`**.
3. Attempt to attach a directory, `.exe`, missing path, and traversal path (`C:\temp\..\secret.txt`).
4. **Expected Results:**
   - [ ] Chip shows `#<id>`, filename, and **`symlinked`** badge; WSL2 `attachments/{seq:000}-ncf-uat-spec.md` is a POSIX symlink to `/mnt/c/temp/ncf-uat/ncf-uat-spec.md`.
   - [ ] `#attachment-reachability-badge` displays **`Reachable`**, `Storage Mode: Symlink`.
   - [ ] Invalid/traversal paths fail fast with an error toast and create no record.

### UAT-T5-07 — Explicit Citation Only (No Auto-Ingestion from Chat Paths or URLs) (`12.2B`)
**Goal:** Verify raw paths and URLs in chat messages are never auto-attached, while `@attachment:{id}` tokens resolve.

1. In **`/ideation`**, send: `Please note C:\temp\ncf-uat\not-attached-in-chat.md and https://example.com alongside @attachment:<existing-id>.`
2. **Expected Results:**
   - [ ] Only the cited `@attachment:<existing-id>` chip renders on the user bubble; neither the raw path nor URL is ingested.

### UAT-T5-08 — Content-Addressed SHA-256 Deduplication (`12.2A`)
**Goal:** Verify re-uploading identical bytes reuses the existing workspace attachment ID.

1. Upload the exact same `.md` or `.pdf` file from `UAT-T5-03`/`04` again.
2. **Expected Results:**
   - [ ] Total attachment count stays unchanged and the composer chip reuses `#<id>`.

### UAT-T5-09 — `💬 Cite in Chat`, Ideation Inspection & Proposal Card Chips (`12.2B/C`)
**Goal:** Verify `<workspace_attachments>` injection, canonical `read` tool usage, and linked chips on Proposal Cards.

1. Click **`💬 Cite in Chat`** on `#1` and ask: `Read @attachment:1 and propose 1 backlog task summarizing the implementation requirements.`
2. Click **`➕ Add to Backlog`** on the generated proposal.
3. **Expected Results:**
   - [ ] Agent uses canonical `read` targeting `/workspace/attachments/...`.
   - [ ] Proposal card renders **`📎 Linked Attachments (N)`** clickable chips; `Suggested` task persists the `TaskAttachmentLink`.

### UAT-T5-10 — `/tasks/new` Attachments Picker & Task Detail Views (`12.2C`)
**Goal:** Verify creating a task via `/tasks/new` with checked, uploaded, symlinked, and `@attachment:{id}`-cited attachments.

1. Navigate to **`/tasks/new`** → **`📎 Context Attachments`** (`#create-task-attachments-section`).
2. Filter (`#attachment-search-input`) & check one attachment, upload a file, attach a host file, and cite `@attachment:<id>` in Description.
3. Save as **`Open`**, then inspect **`TaskDetailDrawer`** and **`/tasks/{id}`**.
4. **Expected Results:**
   - [ ] All attached/cited items appear as clickable chips on both views, and `AttachmentPreviewDrawer` lists the task under **Linked Tasks (N)**.

### UAT-T5-11 — Stage 1–3 Execution with Read-Only `/workspace/attachments` Mount (`12.2B`)
**Goal:** Verify pipeline stages receive `<task_attachments>`, can read `/workspace/attachments`, and cannot mutate it.

1. Run the task from `UAT-T5-10` through Stage 1 (`task-review`) and Stage 2 (`implementation`).
2. Inspect **`/inspector/{taskId}`** → **`💬 Stage Conversations`** (and optionally `docker inspect <container>`).
3. **Expected Results:**
   - [ ] `~/.nightcodeforge/wks/{workspaceId}/attachments` is mounted `:ro` at `/workspace/attachments`.
   - [ ] Bootstrap prompt injects `<task_attachments>` in Layer 3; agent reads `/workspace/attachments/...` and cannot write to it (`Read-only file system`).

### UAT-T5-12 — Broken Symlink Detection & Safe User-Only Deletion (`12.2A/C`)
**Goal:** Verify broken symlinks surface `Target Missing` and deletion never touches the Windows host file.

1. Temporarily rename `C:\temp\ncf-uat\ncf-uat-spec.md` → `.MISSING.md`, open **`AttachmentPreviewDrawer`**, and verify `#attachment-reachability-badge` shows **`Target Missing`** + warning banner (and agent `read` fails fast with `AttachmentTargetNotFoundException`).
2. Restore the filename, verify **`Reachable`**, then click **`🗑️ Delete`** (`#btn-open-delete-attachment`) → **`Confirm Delete`** (`#btn-confirm-delete-attachment`).
3. **Expected Results:**
   - [ ] Delete modal (`role="alertdialog"`) lists **Linked Tasks Impacted (N)** and warns the host file is untouched.
   - [ ] After confirm, attachment disappears from UI, `manifest.json`, and WSL `attachments/`, while `C:\temp\ncf-uat\ncf-uat-spec.md` remains intact on Windows NTFS.

---

## 📋 Track 6 — Backlog, Visual DAG, All Tasks Archive, Repo File Viewer & Markdown Sync (`12.1B`, `12.30`, `12.46A/B`)

### UAT-T6-01 — Kanban Board & Visual DAG Prerequisite Blocking / Cycle Rejection (`12.1A/B`)
**Goal:** Verify task dependency creation, cycle rejection, prerequisite suspension, and automatic unblocking.

1. Create `Task A` (`Open`) and `Task B` (`Open`, Prerequisite: `Task A`), plus try adding a circular prerequisite (`Task A → Task B → Task A`) via Ideation or Task Edit.
2. Observe `/backlog` Kanban & Visual DAG view while `Task A` runs.
3. Merge/close `Task A` and observe `Task B`.
4. **Expected Results:**
   - [ ] Circular dependencies are rejected cleanly before saving.
   - [ ] `Task B` displays blocked indicator and stays suspended while `Task A` is non-closed; upon `Task A` closing, `Task B` automatically unblocks and enqueues.

### UAT-T6-02 — 7-Day Backlog Retention Cutoff & `/tasks` All Tasks Archive (`12.30`)
**Goal:** Verify `/backlog` stays focused on recent work while `/tasks` surfaces full history across workspaces.

1. Navigate to **`/backlog`** and verify the terminal column retention behavior (7-day cutoff note).
2. Navigate to **`/tasks`**, test toggling **All Workspaces vs Current Workspace**, filter by status/priority/recency, and sort across columns.
3. **Expected Results:**
   - [ ] All historical tasks render accurately with fast filtering/sorting and direct navigation to `/tasks/{id}`.

### UAT-T6-03 — Bidirectional `docs/tasks/*.md` Sync
**Goal:** Verify SQLite task mutations mirror to `docs/tasks/YYYY-MM-DD-*.md` and manual markdown edits sync back.

1. Create/edit a task in Web UI and inspect `docs/tasks/YYYY-MM-DD-*.md` on the host/mirror.
2. Edit the markdown description or frontmatter (`priority` / `difficulty`) and trigger sync / reload.
3. **Expected Results:**
   - [ ] Task status, priority, difficulty, dependencies, and title stay synchronized without duplicate files or orphan links.

### UAT-T6-04 — Git Branch Repository File Viewer (`/files`) (`12.46A`)
**Goal:** Verify browsing workspace branches, file tree, syntax highlighting, Markdown/Raw toggle, and line selection.

1. Navigate to **`/files`**.
2. Switch between `main` (base branch) and an active task branch (`feature/task-<id>`).
3. Open a `.cs` file and a `.md` file; toggle **Rendered / Raw** on the `.md` file; click line numbers to select a single line (`#L15`) and a line range (`#L15-L30`), and copy the link.
4. **Expected Results:**
   - [ ] Branch tree, syntax highlighting, Markdown rendering, and deep-linked line highlighting work across branches without touching the host working tree.

### UAT-T6-05 — Context-Aware Markdown Links & `/tasks/by-file` Resolver (`12.46B`)
**Goal:** Verify relative links in task descriptions/transcripts resolve cleanly to `/tasks/{id}` or `/files`.

1. In a task description or Ideation proposal, include a link to a `docs/tasks/...md` file and a link to a source file (`src/.../Program.cs#L10-L20`).
2. Click both links from `TaskDetail` / `Ideation`.
3. **Expected Results:**
   - [ ] Task markdown links resolve via `/tasks/by-file` directly to `/tasks/{TaskId}`.
   - [ ] Code file links open `/files` on the right branch/commit with lines `10–20` highlighted.

---

## ⚙️ Track 7 — Autonomous 6-Stage Pipeline, HITL Inbox, Review Room, Security & Crash Recovery (`12.3`, `12.7A/B/C`, `12.40`)

### UAT-T7-01 — Full 6-Stage Pipeline on a `.NET Core` Task (`ManualReviewRequired` & `Automatic`)
**Goal:** Verify end-to-end execution of a `.NET Core` coding task from `Open` through `Ready` / `Closed`.

1. Create a concrete `.NET Core` task (e.g., *"Add a `CalculateDiscount` method and unit tests"*) with `MergeMode = ManualReviewRequired` and launch it.
2. Observe **`/inspector/{taskId}`** through `task-review` → `pre-implementation-baseline` → `implementation` → `post-implementation-gates` → `code-review-fix` → `post-review-verification`.
3. Repeat with a tiny safe task set to `MergeMode = Automatic` (note: check Audit `C3` if DiffGuard Judge fails closed by default!).
4. **Expected Results:**
   - [ ] Stage 1 refines specification, Stage 2 captures clean baseline, Stage 3 implements changes + tests, Stage 4 passes `--no-incremental` build & tests, Stage 5 reviews diff, Stage 6 verifies final state.
   - [ ] `ManualReviewRequired` lands in **`Ready`** for Review Room; `Automatic` (when DiffGuard clears) squashes & merges to `BaseBranch` and transitions to **`Closed`**.

### UAT-T7-02 — Human-in-the-Loop `ask` Interruption & `/inbox` Resume
**Goal:** Verify non-blocking agent clarification pause and `llm-urgent` resume.

1. Launch an intentionally ambiguous `.NET` task (e.g., *"Add configurable caching — ask me whether to use IMemoryCache or Redis before implementing"*).
2. Wait for `IsWaitingForHuman == true`, open **`/inbox`**, inspect the single or batched question card, and submit your answer.
3. **Expected Results:**
   - [ ] Worker immediately frees up while awaiting answer; WIP commit/snapshot is preserved.
   - [ ] Submitting the answer in `/inbox` resumes the task with `llm-urgent` priority and full prior conversation context intact.

### UAT-T7-03 — Review Room (`/review`), Inline Comments, Request Changes & Task Restart (`/inspector`)
**Goal:** Verify side-by-side code review, loopback remediation, and soft/hard pipeline restarts.

1. Open a `Ready` task in **`/review/{taskId}`**.
2. Inspect the side-by-side Git diff, add an inline comment on a changed line, and submit **`📝 Request Changes`**.
3. Wait for Stage 3 → Stage 6 loopback to return to `Ready`, then click **Approve & Squash Merge**.
4. On another task in **`/inspector/{taskId}`**, test the **Restart Pipeline** modal (**Soft Reset / Keep Branch** vs **Hard Reset / Rebase**).
5. **Expected Results:**
   - [ ] Inline comments and feedback feed directly into Implementation; final merge fast-forwards `BaseBranch`, syncs to host, cleans up worktree/container, and archives `docs/tasks/*.md`.

### UAT-T7-04 — DevSkim SAST Scanning (`12.7A/C`)
**Goal:** Verify diff-scoped DevSkim SAST catches introduced vulnerabilities and loops back to fix them.

1. In **`/settings`** → **`🛡️ Security & Guardrails`**, verify SAST settings (`Enabled = true`, `FailSeverity = High`).
2. Run a `.NET` task that intentionally introduces a high-severity pattern (e.g., `MD5.Create()` or hardcoded connection secret) or ask the agent to implement weak hashing.
3. Inspect **`/inspector/{taskId}`** and **`/review/{taskId}`** Security panel.
4. **Expected Results:**
   - [ ] Stage 4 (`post-implementation-gates`) runs DevSkim on changed files, flags the finding, and triggers remediation in `code-review-fix` (or blocks if unresolved).

### UAT-T7-05 — DiffGuard Post-Review Guardrail & Auto-Merge Downgrade (`12.7B/C`)
**Goal:** Verify DiffGuard flags high-risk diffs and downgrades `MergeMode.Automatic` to `ManualReviewRequired` (without infinite loop).

1. Configure a `MergeMode.Automatic` task that introduces a suspicious diff (e.g., a >64-char base64 literal, unallowlisted external URL, or exceeding blast-radius thresholds).
2. Test both with a configured DiffGuard Judge model and with Judge unavailable (`FailClosedOnError = true` vs `false` in **`🛡️ Security & Guardrails`**).
3. **Expected Results:**
   - [ ] Stage 6 (`post-review-verification`) runs DiffGuard, records findings in `SecurityReviewPanel` on `/review/{taskId}` & `/tasks/{taskId}`, does **not** loop back, and downgrades `Automatic` → `ManualReviewRequired`.

### UAT-T7-06 — Tool Output & File Read Binary Content Guard (`12.40`)
**Goal:** Verify binary files/outputs never corrupt LLM context.

1. Ask an agent (in Ideation or Implementation) to `read` a `.dll`, `.png`, or `.db` file via file-read tool, and run a `bash` command that outputs binary/non-printable bytes.
2. **Expected Results:**
   - [ ] `BinaryContentDetector` intercepts both with clear diagnostic messages/hints instead of dumping raw binary bytes into conversation history.

### UAT-T7-07 — Cloud HTTP 429/503 Resilience, Streaming Watchdog & Context Compaction
**Goal:** Verify transient retry handling, quota failure surfacing, idle watchdog, and context compaction.

1. *(Cloud / Mock)* Trigger a transient HTTP 503/429 rate limit → verify live retry telemetry and recovery.
2. *(Cloud / Mock)* Trigger HTTP 429 `insufficient_quota` → record how long it takes to surface failure (watch Audit `H9`).
3. Run a multi-turn task large enough to cross compaction threshold → verify `PiStyleCrucibleCompactionStrategy` compacts history while preserving task anchor and `<read-files>`/`<modified-files>`.
4. **Expected Results:**
   - [ ] Transient errors recover cleanly; stalled streams abort via `StreamIdleTimeout` without wedging the Hangfire worker.

### UAT-T7-08 — Mid-Stage Hard-Kill & Startup Crash Recovery
**Goal:** Verify NightCodeForge recovers cleanly from an unexpected process termination mid-task.

1. While a task is actively streaming in Stage 3 (`implementation`), hard-kill `NightCodeForge.Web.exe` (`taskkill /F /IM NightCodeForge.Web.exe`).
2. Restart NightCodeForge and inspect **`/inspector/{taskId}`**, **`/dev-queue`**, and Hangfire logs.
3. Repeat with a hard-kill during Stage 4 (`post-implementation-gates` deterministic tests).
4. **Expected Results:**
   - [ ] Stale `.git/index.lock` / worktree locks recover automatically.
   - [ ] Agentic stage resumes in-place with `[System Notice: Host restarted unexpectedly...]`; deterministic stage resets partial metrics and re-runs cleanly; blocked DAG tasks stay blocked.

---

## 🐙 Track 8 — GitHub Integrations & Sandboxed Untrusted Triage (`12.11A/B/C/D`, `12.38`)

### UAT-T8-01 — GitHub App Device Flow Authentication & OS Keyring Storage (`12.11A`)
**Goal:** Verify GitHub App Device Flow login, polling, OS keyring persistence, and clean disconnect/reconnect.

1. Navigate to **`/settings`** → **`🏢 Workspace Settings`** → **`🐙 GitHub Integration`**.
2. Click **`🔑 Connect GitHub Account`**, copy the 8-char code, authorize at `https://github.com/login/device`, and return without refreshing.
3. Inspect Windows Credential Manager (`NightCodeForge` / `GitHubAppOAuth` / `oauth-token`).
4. **Expected Results:**
   - [x] UI transitions automatically from `⚪ Disconnected` → `🟢 Connected (@<login>)`.
   - [x] Token is persisted in Windows Credential Manager and **absent** from SQLite `Workspaces.GitHubSettings`.
   - [x] **Disconnect Account** clears the keyring entry and reverts to `⚪ Disconnected`.

> **Result (2026-12-29):** ✅ PASS — Auto-connected `@jetelain` without refresh, verified Windows Credential Manager entry + zero SQLite secrets, and verified clean Disconnect + keyring removal.

### UAT-T8-02 — Repository Binding, Access Probe & Settings Persistence (`12.11A`)
**Goal:** Verify GitHub App installation discovery, access probe, and settings persistence.

1. Click **`🔄 Refresh Repositories`**, select **Owner** (`#github-repo-owner`) and **Repository** (`#github-repo-name`) (also test `Enter manually`), click **`🔍 Test Repository Access`**, check `#enableGitHub`, and save.
2. Reload (`F5`) and re-open the tab.
3. **Expected Results:**
   - [x] Probe shows **`✓ Access verified: <owner>/<repo> (Push: Yes, Admin: ...)`**, and settings persist across reloads.

> **Result (2026-12-29):** ✅ PASS — Verified manual toggle, `✓ Access verified: jetelain/ncf-uat-sandbox (Push: Yes, Admin: Yes)`, and reload persistence.

### UAT-T8-03 — Outbound Pull Request Delivery (`MergeMode.ExternalPullRequest`) (`12.11B`)
**Goal:** Verify user-namespaced branch push, `docs/tasks/*.md` stripping, PR creation with gate metrics, and secret redaction.

1. Enable **`🚀 Outbound Pull Request Delivery`** (and optionally **`Open Pull Requests as Draft`** `#createDraft`).
2. Create and launch a small `.NET` task in `/tasks/new` with **`🐙 External Pull Request`** (`#mergemode-option-external-pr`).
3. Wait for Stage 6 completion (`Ready`), then inspect `/review/{taskId}`, `/tasks/{taskId}`, and GitHub.
4. **Expected Results:**
   - [x] Branch `ncf/<sanitizedLogin>/task-<id>` is pushed and PR is opened against `BaseBranch`.
   - [x] **Critical check:** `docs/tasks/*.md` files are **completely absent** from GitHub PR **Files changed**.
   - [x] PR body includes `### 📋 Summary` and `### 🛡️ Quality Gate Verification Results`.
   - [x] Zero `ghu_...` tokens or `Authorization:` headers appear in `.git/config` or `ExecutionLog`.
   - [x] UI shows `#btn-open-github-pr`, `#btn-create-or-sync-pr`, and `#btn-close-merged-pr`.

> **Result (2026-12-29):** ✅ PASS — Opened Draft PR #1 (`ncf/jetelain/task-6` → `main`), zero `docs/tasks/*.md` in PR diff, gate metrics in body, zero secret leaks (`[REDACTED]`), all 3 Review Room PR buttons verified.

### UAT-T8-04 — Request Changes Loopback & On-Demand PR Sync (`--force-with-lease`) (`12.11B`)
**Goal:** Verify looping back updates the existing PR branch without duplicating PRs or leaking `docs/tasks/*.md`.

1. In **`/review/{taskId}`**, submit **`📝 Request Changes`** (e.g., *"Add XML doc comments"*).
2. Once back in `Ready`, optionally test disconnecting GitHub → clicking **`🐙 Sync Pull Request`** (`#btn-create-or-sync-pr`) → reconnecting → syncing again.
3. **Expected Results:**
   - [x] Same `PullRequestNumber` updates via `--force-with-lease` with updated gate metrics and zero `docs/tasks/*.md`.
   - [ ] Auth failure during manual sync shows an error toast while keeping task `Status == Ready`. *(optional disconnect-during-sync check not run)*

> **Result (2026-12-29):** ✅ PASS — Same PR #1 updated cleanly via `--force-with-lease` with XML doc comments and zero `docs/tasks/*.md`.

### UAT-T8-05 — External PR Merge Closure & Downstream DAG Cascade Unblocking (`12.11B`)
**Goal:** Verify unmerged PR closure fails fast, while merged PR closure fast-forwards `BaseBranch` and unblocks dependents.

1. Create downstream `Task B` (`Open`, Prerequisite: `Task A`).
2. While `Task A`'s PR is still open on GitHub, click **`✅ Close Merged PR`** (`#btn-close-merged-pr`).
3. Merge the PR on GitHub, then click **`✅ Close Merged PR`** (or wait for `CloseTaskOnPrMerge` job when `#closeOnMerge` is checked).
4. **Expected Results:**
   - [x] Unmerged close fails fast with error toast (`Task A` stays `Ready`, `Task B` stays blocked).
   - [x] Merged close transitions `Task A` → `Closed`, fast-forwards host + mirror `BaseBranch`, cleans worktree/container, archives `docs/tasks/*.md`, and **unblocks `Task B`**.

> **Result (2026-12-29):** ✅ PASS — Verified unmerged close fail-fast toast, then after merging PR #1 verified Task #6 → `Closed`, host/mirror `main` fast-forward (`b9478a2`), cleanup/archive, and automatic unblocking of downstream Task #7.

### UAT-T8-06 — Untrusted Issue Intake, `/triage` & `RestrictedReadOnly` Prompt-Injection Defense (`12.11C`, `12.38`)
**Goal:** Verify GitHub Issue polling, `/triage` UI, `RestrictedReadOnly` confinement, and prompt-injection safety.

1. Enable **`📥 Untrusted Issue Intake & Triage`** (`AssignedToMeOrUnassigned`, interval `1` min).
2. Create 3 GitHub issues: **#A** (actionable `.NET` bug/feature), **#B** (assigned to another user), **#C** (vague `"Hello world test"`), plus test submitting a manual untrusted report in **`/triage`** containing prompt injection (`</untrusted_external_report>` + `rm`/`curl`/`sed -i`).
3. Wait 1–2 polling cycles and inspect **`/triage`** and **`/backlog`**.
4. **Expected Results:**
   - [x] Open PRs are ignored; **#B** is skipped; **#A** spawns `Suggested` tasks (`Origin = GitHubIssue`); **#A** receives `ncf:triaged` + `<!-- ncf:triaged -->` (if enabled); neither **#A** nor **#C** is re-triaged in loops. *(#B assigned-to-other N/A on single-owner sandbox repo.)*
   - [x] Triage runs strictly in `RestrictedReadOnly` (`--network none`, `:ro`, `--read-only`, `--cap-drop=ALL`), blocks mutating/network commands, and cannot modify Agent Memory or existing tasks.

> **Result (2026-12-29):** ✅ PASS (after fix `8a2ea3de`) — Fixed `triage-ro` nested `:ro` mount error + drift recreation; verified Issues #2/#3 intake, `ncf:triaged` without re-triage loops, and `RestrictedReadOnly` prompt-injection containment.

### UAT-T8-07 — Bi-Directional Lifecycle Mirroring (`ncf:*` Labels, Milestone Comments & 1:N Sibling Guard) (`12.11D`)
**Goal:** Verify full lifecycle labels/comments, local-task export, and 1:N sibling closure guard.

1. Enable **`🔄 Task Mirroring & Multi-User`** (`#autoAssign`, `#syncStatus`, `#postMilestone`).
2. Promote `Suggested` task(s) from **Issue #A** to `Open` and observe GitHub Issue transitions through `Closed` (test with 2 sibling tasks sharing `ExternalReferenceId` if possible).
3. Also enable `#mirrorLocalTasks` briefly and create a brand-new local `Open` task in `/tasks/new`.
4. **Expected Results:**
   - [x] Labels progress: `ncf:triaged` → `ncf:backlog` → `ncf:in-progress` (auto-assigned) → `ncf:gates-passed` → `ncf:ready-for-review` → `ncf:closed`.
   - [ ] With 2 siblings, GitHub Issue stays open until the **last** sibling closes. *(multi-sibling 1:N case not exercised)*
   - [x] With `#mirrorLocalTasks` checked, new local `Open` tasks automatically open a GitHub Issue stamped `ncf:backlog`.

> **Result (2026-12-29):** ✅ PASS (after fix `8a2ea3de`) — Fixed colliding untracked `docs/tasks/*.md` before `git merge --squash`; verified auto-assign, milestone comments, `#mirrorLocalTasks`, and Issue #2 closed with `ncf:closed`.

### UAT-T8-08 — Multi-User Pre-Flight Claim Conflict Detection (`/inbox` & External Close) (`12.11D`)
**Goal:** Verify Stage 1 pre-flight ownership checks prevent duplicate execution on claimed/closed issues.

1. **Scenario A:** Close the linked GitHub Issue before Stage 1 begins → let orchestrator pick up the `Open` task.
2. **Scenario B:** Assign the linked GitHub Issue to another user (or apply `ncf:in-progress`) before Stage 1 begins → let orchestrator pick up the task → resolve in **`/inbox`**.
3. **Expected Results:**
   - [x] **Scenario A:** Deterministically transitions to `Cancelled` before any LLM call.
   - [x] **Scenario B:** Suspends before Stage 1 LLM turns (`IsWaitingForHuman = true`), surfaces conflict choice in `/inbox`, and cleanly either cancels or overrides to execute locally.

> **Result (2026-12-29):** ✅ PASS — Scenario A (Issue #6 closed externally) cancelled Task #14 with 0 LLM calls; Scenario B (unassigned Issue #8 labeled `ncf:in-progress`) paused Task #16 before Stage 1 (0 LLM calls) with `/inbox` conflict card and clean cancel.

---

## 🧠 Track 9 — Agent Memory Explorer, Live Telemetry, Global Pause & Transcripts (`12.29`, `12.33B`, `12.35A`, `12.41`)

### UAT-T9-01 — Full-Page Agent Memory Explorer (`/memory`) (`12.39`, `12.41`)
**Goal:** Verify Two-Tier Agent Memory management, budget meter, live updates, and Quick Ideation cleanup.

1. Navigate to **`/memory`**.
2. Inspect **Tier 1 (Committed Repo Memory — Read-Only)** (`AGENTS.md` / repo conventions) and **Tier 2 (Local Workspace Memory — Read/Write)**.
3. Create, edit, and delete a Tier 2 memory note; observe the `MEMORY.md` token/line budget meter and nav badge.
4. Click a **Quick Ideation Cleanup Prompt** on `/memory` and verify it launches Ideation with memory cleanup context.
5. Run a Stage 2 Implementation task that updates workspace memory and verify subsequent tasks/Ideation see the update.
6. **Expected Results:**
   - [ ] Atomic Tier 2 writes update `/memory` live, Stage 0 Triage remains read-only, and Ideation/Stage 2 agents read updated memory.

### UAT-T9-02 — Live Operations Telemetry (`/monitoring`) & OllamaRouter VRAM Cluster Monitor
**Goal:** Verify real-time LLM/Shell streaming, cluster status, and history tables.

1. Navigate to **`/monitoring`** while at least one task is running.
2. Inspect Active Workers, Live LLM Stream delta output, Live Shell Stream, and **OllamaRouter Cluster Monitor** (when using Path A vs Path B offline — watch Audit `M13` for `"Checking cluster targets..."`).
3. **Expected Results:**
   - [ ] Live tokens and terminal output stream smoothly via SignalR; completed LLM/Shell calls log duration, tokens, and cost in history tabs.

### UAT-T9-03 — Global Operations Pause (Gamer Mode) & VRAM Reclamation (`11.29`)
**Goal:** Verify pausing drains/defers active tasks safely, reclaims GPU VRAM, and survives restarts.

1. While an agentic task is running, click **`⏸️ Pause Operations`** in `TopNavBar` (or `ActiveOperationsHero`).
2. Inspect active task state, container cleanup, and OllamaRouter VRAM (if `ReclaimVramOnPause = true`).
3. Restart `NightCodeForge.Web` while still paused, verify paused state holds, then click **`▶️ Resume Operations`**.
4. **Expected Results:**
   - [ ] Active task suspends cleanly (`IsDeferredByPause = true`), uncommitted worktree edits survive, VRAM unloads, restart preserves pause, and Resume re-enqueues deferred tasks in priority order.

### UAT-T9-04 — Dev Queue, Priority Scheduling & Workspace Lock Inspector (`/dev-queue`)
**Goal:** Verify stage priority ordering, active lock visibility, and failed job surfacing.

1. Queue 2+ tasks with different priorities (`Urgent`, `Normal`, `Low`) and inspect **`/dev-queue`**.
2. Check active workspace locks, failed jobs table, and the `/hangfire` dashboard link (locally).
3. **Expected Results:**
   - [ ] Urgent tasks/resumes preempt lower priority queues; locks clear cleanly on task completion/pause. (Note Audit `M13` on `WorkerCount = 1` display if `MaxConcurrentTasks > 1`.)

### UAT-T9-05 — Session Transcripts, Friction Categorization & Fleet Analysis (`/transcripts`) (`12.35A`)
**Goal:** Verify deterministic transcript browsing, friction filtering, recent-session windowing, and Fleet Analysis.

1. Navigate to **`/transcripts`**.
2. Filter transcripts by deterministic friction category (e.g., build/tool loops, context compaction, timeouts), switch recent-session windowing, open a transcript (`/transcripts/{file}`), and inspect **Fleet Analysis**.
3. **Expected Results:**
   - [ ] Turn-by-turn markdown transcripts render tool calls, reasoning traces, token metrics, and friction badges accurately.

---

## 📱 Track 10 — Sovereign Handoff Mode, Mobile/PWA, Notifications, Tailscale & Air-Gapped Mode (`12.8A/B/C`, `12.16B`, `12.19`, `12.20A`, `12.52A/B`)

### UAT-T10-01 — Sovereign Handoff Export & Standby Lock (`12.52A/B`)
**Goal:** Verify pre-flight readiness gating, `.ncf-handoff` zero-secret export, and Standby state on Machine A.

1. Navigate to **`/handoff`** (`?tab=export`) on Machine A.
2. Run **Pre-Flight Check** (verify it blocks export if operations are unpaused/running, then Pause & Drain).
3. Configure dirty-worktree policy (`Include` / `Skip` / `Abort`) and export the `.ncf-handoff` bundle (or run `ncf handoff status` / `ncf handoff export`).
4. **Expected Results:**
   - [ ] Export produces a valid `.ncf-handoff` archive (rejecting any forbidden credential/key files).
   - [ ] Machine A enters **`Standby`** (`TopNavBar` shows `🧳 Standby (Locked)` — check Audit `H12` on `ActiveOperationsHero`!).

### UAT-T10-02 — Sovereign Handoff Import, Atomic Launcher Swap & Split-Brain Reclaim (`12.52A/B`)
**Goal:** Verify importing `.ncf-handoff` on Machine B (or clean install), machine-binding resolution, and reclaiming ownership.

1. On Machine B (or a separate NightCodeForge instance), open **`/handoff?tab=import`** (or run `ncf handoff import`).
2. Upload/select the `.ncf-handoff` bundle, resolve local workspace path bindings (`bindings`), and trigger **Import & Swap**.
3. Verify Launcher performs atomic DB swap (`ExitCodeRestartRequested = 75`) and displays the **Post-Import Readiness Panel**.
4. Test **Reclaim Ownership** back on Machine A (`ncf handoff reclaim` / UI).
5. **Expected Results:**
   - [ ] Tasks, history, and dirty patches restore cleanly on Machine B; `.bak` pre-handoff backup is retained; stale Hangfire jobs are cleared.

### UAT-T10-03 — Mobile Responsive Layout & Touch Ergonomics (`12.8A`)
**Goal:** Verify usability at tablet (`<= 1024px`), mobile (`<= 767.98px`), and compact phone (`<= 479.98px`) breakpoints.

1. Open DevTools responsive mode (or a real phone over Tailscale) at `767px` and `390px` widths.
2. Navigate through `/`, `/ideation` (Chat vs Proposals/Attachments pane switcher), `/backlog`, `/inbox`, and `/review/{taskId}`.
3. **Expected Results:**
   - [ ] Sidebar collapses into drawer cleanly; no horizontal overflow or clipped buttons; touch targets remain usable and interactive controls do not jump on hover/tap.

### UAT-T10-04 — Progressive Web App (PWA) & Offline Fallback (`12.8B`)
**Goal:** Verify PWA manifest registration, service worker caching, and offline UX.

1. In Chrome/Edge DevTools (`Application` → `Manifest` & `Service Workers`), verify manifest metadata and active `service-worker.js`.
2. Install the PWA (`Install NightCodeForge`), then toggle **Offline** in DevTools Network tab and reload.
3. **Expected Results:**
   - [ ] Precached static assets load without CDN failures and offline fallback renders cleanly.

### UAT-T10-05 — Web Notifications (`12.8C`)
**Goal:** Verify browser notification permission, subject preferences, and background alerts.

1. Navigate to **`/settings`** → **`🌐 Global System Settings`** → **`🔔 Web Notifications`**.
2. Grant browser notification permission, toggle subject filters (Inbox Questions, Review Ready, Failures), and send a test notification / trigger an Inbox `ask`.
3. **Expected Results:**
   - [ ] Desktop/mobile browser notification fires for enabled events and respects disabled subject preferences.

### UAT-T10-06 — Tailscale Serve, Remote Access & `/hangfire` Lockout (`12.16A/B`)
**Goal:** Verify Tailscale Serve provisioning, QR code, and remote endpoint restrictions.

1. Navigate to **`/settings`** → **`🔒 Remote & Tailscale`**, inspect live Tailscale status, QR code, and URL.
2. Access the Tailscale HTTPS URL from a remote device / phone on the tailnet.
3. Attempt to access `/hangfire` remotely (including testing with a spoofed `Host: localhost` header — watch Audit `H10`!).
4. Attempt to call `/api/companion/*` without a valid API key.
5. **Expected Results:**
   - [ ] Web UI and SignalR work over Tailscale Serve HTTPS; `/api/companion/*` rejects missing/invalid keys (`401`).
   - [ ] Record whether `/hangfire` blocks remote requests regardless of `Host` header (Audit `H10`), and confirm user awareness that Web UI auth (`12.43`) is deferred to `v0.2`.

### UAT-T10-07 — `AirGappedMode` Enforcement & SignalR Disconnect Recovery (`12.19`, `12.20A`)
**Goal:** Verify offline containment under `AirGappedMode` and UI behavior across SignalR drops/restarts.

1. Set `Security:AirGappedMode = true` (or `NCF_AIR_GAPPED=true`) and restart `NightCodeForge.Web`.
2. Attempt Web Search (`WebSearchSettingsTab`), GitHub sync/PR, and container `dotnet tool install` (and check whether outbound `OpenAiCompatible` / Tailscale are gated — Audit `M4`).
3. While viewing `/` or `/monitoring`, restart the backend server and observe `#components-reconnect-modal` (watch Audit `H12`).
4. **Expected Results:**
   - [ ] Web Search, GitHub network calls, and online tool installs are deterministically blocked in `AirGappedMode`.
   - [ ] Zero external CDN/font/script requests occur in browser DevTools Network tab.
   - [ ] Record SignalR disconnect modal behavior when backend stops/restarts (`components-reconnect-failed` / `rejected`).
