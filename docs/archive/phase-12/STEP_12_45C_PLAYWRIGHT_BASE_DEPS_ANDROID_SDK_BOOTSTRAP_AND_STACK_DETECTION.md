# 🧩 Step 12.45C: Base Playwright Runtime, Android SDK Auto-Bootstrap, JDK-Only Layer & Deeper Stack Detection

> **Phase 12 Implementation Step (Extend Features — Cross-Platform Execution Sandboxing Follow-Up)**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Preceding Steps:* [Step 12.45A: Cross-Platform Layered Container Images, Named Toolchain Volumes & Runtime Hardening](../archive/phase-12/STEP_12_45A_CROSS_PLATFORM_LAYERED_CONTAINER_IMAGES_AND_TOOLCHAIN_VOLUMES.md) | [Step 12.45B: Sandbox Toolchain Management UI, Environment Doctor & Multi-Distro/macOS Installer Alignment](../archive/phase-12/STEP_12_45B_SANDBOX_TOOLCHAIN_UI_DIAGNOSTICS_AND_MULTI_DISTRO_INSTALLER.md)  
> *Source Policy:* [AGENTS.md](../../AGENTS.md) | [docs/ARCHITECTURE.md](../ARCHITECTURE.md)  
> *Project Target:* `src/NightCodeForge.Core`, `src/NightCodeForge.Infrastructure`, `src/NightCodeForge.Agents`, `src/NightCodeForge.Web`, `tests/NightCodeForge.Core.Tests`, `tests/NightCodeForge.Infrastructure.Tests`, `tests/NightCodeForge.Agents.Tests`, `tests/NightCodeForge.Web.Tests` | *Status:* Planned (`v0.2` — awaiting review) | *Target Framework:* .NET 10 (C# 13)

> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Executive Objective & Problem Statement

Steps [12.45A](../archive/phase-12/STEP_12_45A_CROSS_PLATFORM_LAYERED_CONTAINER_IMAGES_AND_TOOLCHAIN_VOLUMES.md) and [12.45B](../archive/phase-12/STEP_12_45B_SANDBOX_TOOLCHAIN_UI_DIAGNOSTICS_AND_MULTI_DISTRO_INSTALLER.md) replaced host-ABI SDK bind-mounting with `ncf-agent-base:v7`, layered multi-stage stack images (`ncf-stack-{sha12}:v7`), and architecture-qualified named volumes (`ncf-ms-playwright-{arch}`, `ncf-android-sdk-{arch}`). Empirical testing against a real `.NET 10` MAUI Blazor Hybrid + Playwright repository (`ComicGenCLI`) identified four concrete follow-up gaps:

1. **Headless Chromium Fails on Standard `v7` Images:** `PLAYWRIGHT_BROWSERS_PATH=/cache/ms-playwright` and `ncf-ms-playwright-{arch}` are already wired, and `Microsoft.Playwright.Program.Main(["install", "chromium"])` works in pure .NET, yet `Chromium.LaunchAsync()` fails without the 21 Ubuntu 24.04 `t64` Chromium shared libraries and `fonts-noto-color-emoji` (tofu boxes for UI icons/emoji). The opt-in `includePlaywrightDeps` layer also still lists pre-`t64` package names and omits 6 required libraries plus emoji fonts.
2. **Unpopulated Android SDK Volume (`ncf-android-sdk-{arch}`):** Managed MAUI/Android stack images mount `ncf-android-sdk-{arch}` at `/opt/android-sdk` and export `ANDROID_HOME`/`ANDROID_SDK_ROOT`, but nothing automatically bootstraps Android `cmdline-tools`, `platform-tools`, `build-tools`, API platform packages, or accepted licenses into the volume.
3. **Brittle / Shallow Stack Auto-Detection & Pinned-Image Blind Spot:** Project marker scanning stops at depth `2`, skips `Directory.Build.props` / `Directory.Packages.props`, misses conditional `<UseMaui Condition="...">true</UseMaui>`, and can be bypassed silently when a workspace's `ContainerImage` is pinned to a stock managed image (such as `ncf-agent-dotnet:v7`).
4. **Duplicate OpenJDK Bloat on Auto-Composed MAUI/Android Images:** Auto-composing `CodeStack.Jvm` solely for `.NET` MAUI/Android currently runs `apt-get install maven gradle`, pulling Ubuntu's default OpenJDK (~250 MB) alongside Temurin JDK 21.

### Confirmed Design Decisions
1. **Bake Playwright Chromium runtime libraries + `fonts-noto-color-emoji` directly into `ncf-agent-base:v7`** (so headless Chromium works out of the box across all stacks without requiring derived `ncf-stack-*` rebuilds).
2. **Auto-bootstrap `ncf-android-sdk-{arch}`** on first `IncludeAndroidSdk` container creation (plus 1-click **Re-provision** in `ContainerToolchainsTab.razor`).
3. **Keep non-Android `.NET` workloads such as `maui-tizen` explicit** in `.nightcodeforge/config.json` (`container.dotnetWorkloads`), paired with clear diagnostic guidance.
4. **Deepen stack auto-detection** (`maxDepth: 4`, `Directory.Build.props` / `Directory.Packages.props`, conditional `<UseMaui ...>true</UseMaui>`), **split JDK-only composition from full Maven/Gradle `jvm`**, and surface a clear **pinned stock image override warning + 1-click auto-resolve** in `WorkspaceSettingsTab.razor`.

---

## 2. Behavioral Specifications

### 2.1 Base Image Chromium Runtime & Dockerfile-Hash Auto-Rebuild

1. **Lean-Plus-Chromium `ncf-agent-base:v7`:**
   - Install the 21 empirically verified Ubuntu 24.04 `t64` Chromium runtime shared libraries directly in `DefaultAgentBaseDockerfile` (`ncf-agent-base:v7`):
     - `libglib2.0-0t64`, `libnss3`, `libnspr4`, `libdbus-1-3`, `libatk1.0-0t64`, `libatk-bridge2.0-0t64`, `libatspi2.0-0t64`, `libcups2t64`, `libdrm2`, `libgbm1`, `libxkbcommon0`, `libx11-6`, `libxcomposite1`, `libxdamage1`, `libxext6`, `libxfixes3`, `libxrandr2`, `libxcb1`, `libpango-1.0-0`, `libcairo2`, `libasound2t64`.
   - Install `fonts-noto-color-emoji` alongside existing `fonts-liberation` and `fonts-dejavu-core` so UI icons and Unicode emoji render accurately in headless Chromium screenshots instead of tofu boxes.
   - Keep `includePlaywrightDeps: true` strictly for optional extra multi-browser/virtual-display dependencies (`xvfb`, `libxshmfence1`, Firefox/WebKit shared libraries) without duplicating packages already baked into `ncf-agent-base:v7`.
2. **Dockerfile Content-Hash Stamp & Auto-Rebuild:**
   - Stamp all managed images (`ncf-agent-base:v7`, `ncf-agent-{stack}:v7`, `ncf-stack-{sha12}:v7`, and arch-qualified `ncf-agent-base-{arch}:v7`) with a normalized Dockerfile content-hash OCI label (`ncf.dockerfile.sha12=<sha12>`).
   - Extend image freshness inspection in `ContainerStackImageBuilder` to read `{{.Created}}`, `{{.Architecture}}`, and the `ncf.dockerfile.sha12` label:
     - When online and a local managed image's `ncf.dockerfile.sha12` label is missing or differs from the expected Dockerfile hash, treat the image as stale and rebuild automatically (preserving per-tag `SemaphoreSlim` locking).
     - When `AirGappedMode` is `true`, preserve the existing local image and log an actionable warning rather than attempting an online rebuild.

### 2.2 Automatic Android SDK Named Volume Bootstrapping (`ncf-android-sdk-{arch}`)

1. **DB-Free Android SDK Volume Provisioner:**
   - Introduce an architecture-aware, DB-free Android SDK provisioner registered in `AddNightCodeForgeExecutionInfrastructure()` (zero EF Core, Hangfire, or SignalR dependencies).
   - **Constructor ceiling compliance (`AGENTS.md`):** `ContainerEnvironmentFactory` is already at **10/10** constructor parameters and `SandboxToolchainManagementService` is at **9/10**. Compose/group volume provisioners cleanly (e.g., via a cohesive collaborator service/facade wrapping ACP + Android SDK provisioning) rather than exceeding **10** constructor parameters or adding optional service constructor parameters.
2. **Automatic First-Use Bootstrapping:**
   - When creating a `ContainerSandbox` environment with `IncludeAndroidSdk == true` (excluding `SystemNightwatch` and `RestrictedReadOnly`), inspect `ncf-android-sdk-{arch}` (honoring any `container.platform` override such as `linux/amd64` on ARM64 hosts).
   - If the volume is unpopulated (missing `cmdline-tools/latest/bin/sdkmanager`, `platform-tools`, a matching `platforms/android-*` API directory, or accepted license files under `/opt/android-sdk/licenses`), serialize provisioning per volume name with an async `SemaphoreSlim` lock and bootstrap it inside a short-lived managed container (`-v ncf-android-sdk-{arch}:/opt/android-sdk:rw`):
     - Install Android `cmdline-tools` (`latest`), `platform-tools`, `build-tools`, and the required Android API platform(s) (defaulting to the `.NET 10` Android target API, e.g., `android-36`, and honoring an optional `container.androidApiLevels` list in `.nightcodeforge/config.json` when specified — validated against strict `^[0-9]+$` / `^android-[0-9]+$` rules).
     - Accept Android SDK licenses deterministically into `/opt/android-sdk/licenses`.
     - Ensure container-writable permissions so non-root `Standard` containers can use the SDK cleanly (and `RestrictedReadOnly` containers can consume it `:ro`).
     - In `AirGappedMode`, **fail fast** with a clear exception containing the volume name and remediation instructions when `ncf-android-sdk-{arch}` is unpopulated (never attempting network downloads).
   - Fail fast with captured stdout/stderr if online bootstrapping fails.
3. **Optional `androidApiLevels` Configuration:**
   - Extend `WorkspaceContainerConfig` with optional `AndroidApiLevels` (`List<string>?`, e.g., `["android-36"]` or `["35", "36"]`), validated before interpolation (no shell injection).
   - Preserve existing `config.json` keys cleanly via `WorkspaceContainerConfigStore`.
4. **UI & Environment Doctor Integration:**
   - In `SandboxToolchainManagementService` / `ContainerToolchainsTab.razor`, wire **Re-provision** on `ncf-android-sdk-{arch}` to run the Android SDK provisioner (disabled with clear guidance when `AirGappedMode` is `true`) and display readiness details (`cmdline-tools`, `platform-tools`, installed API platforms, license status).
   - Upgrade `EnvironmentDoctorProbe` to validate `ANDROID_HOME` (`/opt/android-sdk`) readiness: `cmdline-tools/latest/bin/sdkmanager`, `platform-tools/adb`, installed `platforms/android-*`, and `/opt/android-sdk/licenses`.

### 2.3 Explicit Non-Android Workloads (`maui-tizen`) & Diagnostics

1. **Keep `maui-tizen` Explicit:**
   - Do **not** auto-inject `maui-tizen` (or other non-Android OS workloads such as `maui-ios` / `maui-maccatalyst`) during auto-detection.
   - Auto-detection continues adding only `maui-android` (when `<UseMaui ...>true</UseMaui>` is detected) or `android` (when only `net*-android` is detected) when no explicit Android workload is present in `container.dotnetWorkloads`.
   - All explicitly configured workloads in `container.dotnetWorkloads` (e.g., `["maui-android", "maui-tizen"]`) are preserved verbatim, lowercased, deduplicated, regex-validated, and installed at image build time.
2. **Actionable Diagnostics & UI Guidance:**
   - In `EnvironmentDoctorProbe`, when a workspace uses MAUI with plain `net*-` (non-OS) TFM targeting alongside `net*-android` and `maui-tizen` is not listed in `dotnet workload list`, emit an informational/warning hint explaining that adding `"maui-tizen"` to `container.dotnetWorkloads` in `.nightcodeforge/config.json` resolves `NETSDK1147` on Linux.
   - Add concise help text next to the `.NET Workloads` field in `WorkspaceSettingsTab.razor` and `WizardStep3Environment.razor` giving `"maui-android, maui-tizen"` as an example for multi-targeted MAUI projects on Linux.

### 2.4 Deeper Auto-Detection, JDK-Only Composition & Pinned-Image Override Clarity

1. **Deeper Marker Auto-Detection (`ContainerStackImageBuilder`):**
   - Increase `EnumerateLimitedFiles` scan depth from `maxDepth: 2` to `maxDepth: 4` (continuing to skip hidden directories, `bin`, `obj`, `node_modules`).
   - Include `Directory.Build.props` and `Directory.Packages.props` when scanning for `<UseMaui ...>true</UseMaui>`, `net*-android`, and `Microsoft.Playwright`.
   - Match conditional MAUI declarations (e.g., `<UseMaui Condition="...">true</UseMaui>`) using a safe regex rather than literal substring matching.
   - Handle Windows/WSL2 path resolution cleanly when locating existing workspace directories so WSL-hosted repos are never skipped during stack detection.
   - Note: Because Chromium runtime libraries move into `ncf-agent-base:v7`, `DetectPlaywrightMarkers` only needs to auto-enable optional `includePlaywrightDeps` if extra multi-browser/display dependencies are requested or configured (keeping default Playwright `.NET`/Node/Python repos on fast stock stack images unless extra deps are needed).
2. **JDK-Only Composition vs. Full `CodeStack.Jvm`:**
   - Distinguish **JDK-only** (Temurin `eclipse-temurin:{ver}-jdk` copied to `/opt/java/openjdk`, `JAVA_HOME=/opt/java/openjdk`, `/opt/java/openjdk/bin` on `PATH`, **no** `apt-get install maven gradle`) from full **`CodeStack.Jvm`** (Temurin JDK + `maven` + `gradle`).
   - When JDK is auto-composed solely for `.NET` MAUI/Android (i.e., `CodeStack.Jvm` was not detected from `pom.xml`/`build.gradle*` and was not explicitly requested in `container.stacks`), emit the **JDK-only** layer — eliminating ~250 MB of redundant Ubuntu OpenJDK packages.
   - Preserve full `maven` + `gradle` installation whenever `CodeStack.Jvm` is genuinely detected or explicitly requested.
3. **Pinned Stock Managed Image Warning & 1-Click Auto-Resolve (`WorkspaceSettingsTab.razor`):**
   - When a workspace's persisted `ContainerImage` is pinned to a stock managed image (e.g., `ncf-agent-dotnet:v7`, `ncf-agent-base:v7`) while `.nightcodeforge/config.json` or repo auto-detection resolves to a *different* derived managed image (e.g., `ncf-stack-<sha12>:v7`), display a clear warning banner explaining that the pinned image bypasses the workspace's resolved stack layers/workloads.
   - Provide a 1-click **"Use Auto-Resolved Stack Image"** action that clears `ContainerImage` (to `null` / blank auto-resolve) and shows the updated resolved `ncf-stack-*` tag.
   - Keep `@code` strictly presentational, styles in colocated `WorkspaceSettingsTab.razor.css` using `theme.css` tokens, zero `<style>` tags, and zero static `style="..."` attributes (`CssArchitectureGuardrailTests`).

---

## 3. Definition of Done (DoD) Checklist

- [ ] **Base Image Chromium Runtime & Hash Auto-Rebuild:** `DefaultAgentBaseDockerfile` (`ncf-agent-base:v7`) installs the 21 Ubuntu 24.04 `t64` Chromium shared libraries + `fonts-noto-color-emoji`; `includePlaywrightDeps` retains only non-base extra multi-browser/display deps; all managed images carry `ncf.dockerfile.sha12` and auto-rebuild on hash mismatch online (preserving local images with a warning in `AirGappedMode`).
- [ ] **Android SDK Auto-Bootstrap:** DB-free Android SDK volume provisioner registered in `AddNightCodeForgeExecutionInfrastructure()` (keeping all ctors `<= 10` params with 0 optional params); auto-bootstraps `ncf-android-sdk-{arch}` (`cmdline-tools`, `platform-tools`, `build-tools`, API platform(s), accepted licenses) on first `IncludeAndroidSdk` container creation (respecting `container.platform` and optional validated `container.androidApiLevels`), fails fast in `AirGappedMode`, wires **Re-provision** & readiness display into `ContainerToolchainsTab.razor`, and validates readiness/licenses in `EnvironmentDoctorProbe`.
- [ ] **Explicit `maui-tizen` & Diagnostics:** Auto-detection adds only `maui-android`/`android` (never `maui-tizen`), preserves explicit `dotnetWorkloads` verbatim, and surfaces `NETSDK1147` / `maui-tizen` hints in `EnvironmentDoctorProbe`, `WorkspaceSettingsTab.razor`, and `WizardStep3Environment.razor`.
- [ ] **Deeper Detection, JDK-Only Layer & Pinned-Image UX:** `maxDepth: 4` scanning includes `Directory.Build.props` / `Directory.Packages.props` and conditional `<UseMaui ...>true</UseMaui>`; `.NET` MAUI/Android auto-composes JDK-only (without `maven`/`gradle` bloat) while pure/explicit `jvm` retains `maven`/`gradle`; `WorkspaceSettingsTab.razor` flags pinned stock managed images that bypass a resolved `ncf-stack-*` image and provides 1-click auto-resolve.
- [ ] **Verification:** Add/update unit, bUnit, `ConstructorParameterCeilingTests`, `CssArchitectureGuardrailTests`, and live Docker acceptance tests (headless Chromium launch + screenshot write on `ncf-agent-dotnet:v7`, and `ncf-android-sdk-{arch}` bootstrap + license/platform check); run `dotnet test --filter "Category!=Acceptance&Category!=E2E"` during implementation and execute the full test suite (`dotnet test`) upon completion.
