# 5. Troubleshooting, Maintenance & v0.1 Security

When a task stalls, a build fails unexpectedly, or your environment drifts, work through these diagnostics from fastest to deepest.

## Diagnostic Toolkit

### 1. Server Status & Logs (`ncf server`)

```bash
# Check overall health, URL, and launcher state
ncf server status

# Tail the last 100 lines of the application log (add -f to stream live)
ncf server logs --tail 100 -f

# Inspect the launcher supervisor log instead
ncf server logs --launcher --tail 100
```

### 2. Dev-Queue & Task Inspector

- **`/dev-queue`** — Check whether a task is waiting on a workspace lock, paused globally, or blocked by a prerequisite DAG dependency.
- **`/inspector`** — Review the exact tool calls, command outputs, and error messages for a failing stage.

### 3. Sandbox Toolchains, Container Shell & Environment Doctor

- **`/settings` → 📦 Sandbox Toolchains** — Inspect the detected container runtime (Docker/Podman, rootless, SELinux, architecture), view/build/prune managed `v7` base and stack images (`ncf-agent-base:v7`, `ncf-agent-{stack}:v7`, `ncf-stack-*`), inspect/clear/re-provision named volumes (`ncf-ms-playwright-{arch}`, `ncf-android-sdk-{arch}`, `ncf-acp-tools-{arch}`, `ncf-cache-cargo-{arch}`), and verify container-native companion tools (`csnav`, `mdfetch`, `codecondenser`, `ncf`, `agy`).
- **Container Shell (`/diagnostics/shell`)** — Run **Environment Doctor** checks (runtime/UID/SELinux, `/workspace` writability, image freshness, `DOTNET_ROLL_FORWARD`, workloads, `JAVA_HOME`/`ANDROID_HOME`/licenses, cache fallbacks, and named volume mounts), recreate a stale container cleanly, or open an interactive diagnostic shell.

### 4. Forge Doctor (Installer Maintenance Hub)

Run `ncf installer` to open the **Maintenance Hub** and execute **Forge Doctor**, which verifies host prerequisites (Git, Docker/WSL2, .NET SDK, launcher binaries, and provider connectivity).

### 5. Transcript Friction Analysis (`ncf transcript`)

Analyze saved Markdown transcripts to spot repeated build errors, slow loops, or noisy tool reads:

```bash
# Summarize recent transcripts in the current repository
ncf transcript ./docs/transcripts --verbose

# Export machine-readable output
ncf transcript ./docs/transcripts --json --limit 25
```

## Common Issues & Fixes

| Symptom | Likely Cause | Fix |
| :--- | :--- | :--- |
| Tasks stay queued without starting | Operations paused, Standby lock active, or prerequisite unclosed | Check top bar for `Resume Operations` or `Standby (Locked)`, and check `/backlog` for unclosed `depends_on` prerequisites. |
| Container creation or exec fails | WSL2 or container daemon (`docker`/`podman` inside WSL2) stopped | Start WSL2 and the Docker/Podman service inside WSL2 (or on Linux), verify with `docker info` inside WSL2, then re-run **Environment Doctor** in `/diagnostics/shell`. |
| Local GPU runs out of memory / slows down | Competing GPU workload or VRAM not reclaimed | Click **Pause Operations** to unload models; watch for the `GPU Reclaim Incomplete` badge if a local model process still holds VRAM. |
| Deterministic baseline gate fails immediately | Wrong command in `.nightcodeforge/config.json` or dirty repo formatting | Run `ncf audit` and verify `buildCommand`, `testCommand`, and `formatCommand` run cleanly on `baseBranch`. |
| `Standby (Locked)` in top bar | Ownership was handed off to another machine | Import the return bundle in `/handoff`, or use **Reclaim** (`ncf handoff reclaim`) if switching back directly. |
| `NETSDK1147` (`maui-tizen` / `android` workload missing on Linux) | Multi-targeted `.NET` MAUI repo lacks explicit workloads in `.nightcodeforge/config.json` | Add `"dotnetWorkloads": ["maui-android", "maui-tizen"]` and `"includeAndroidSdk": true` under `"container"` in `.nightcodeforge/config.json`, then clear any pinned stock `ContainerImage` in Workspace Settings. |
| `.nightcodeforge/config.json` workloads or stacks are ignored | Workspace `ContainerImage` is pinned to a stock tag (e.g., `ncf-agent-dotnet:v7` or `ncf-agent-base:latest`) | Open **Settings → Workspace Settings** and click **Use Auto-Resolved Stack Image** (leaving `ContainerImage` blank). |
| Android SDK or `agy` volume empty / missing | Named volume (`ncf-android-sdk-{arch}` or `ncf-acp-tools-{arch}`) not yet provisioned (or blocked by `AirGappedMode`) | Open **Settings → 📦 Sandbox Toolchains** and click **Re-provision** on the volume (requires online access once; offline runs reuse the populated volume `:ro`). |
| Headless Chromium fails to launch or renders tofu boxes | Outdated pre-12.45C image, missing browser download, or sandbox flags | Rebuild managed images (auto-triggered online via `ncf.dockerfile.sha12`), install Chromium via `Microsoft.Playwright.Program.Main(["install", "chromium"])` into `PLAYWRIGHT_BROWSERS_PATH` (`/cache/ms-playwright`), launch with `--no-sandbox --disable-dev-shm-usage`, and write PNGs to gitignored `artifacts/ui-audit/` for NCF's vision `read` tool. |

## Security Guardrails in v0.1

NightCodeForge builds multiple defense-in-depth layers into local execution:

- **Container Isolation (`ContainerSandbox`):** Agents execute inside isolated Docker/Podman containers with explicit declarative mount tables—never unrestricted access to your host filesystem. Untrusted external GitHub issue triage runs under **`RestrictedReadOnly`** (`:ro` mount, `--network none`, `--read-only`, `--cap-drop=ALL`).
- **OS Keyring Secret Storage:** Provider API keys and GitHub tokens are stored in your OS keyring via `Pmad.KeySharp`.
- **Automatic Secret Redaction (`ISecretRedactor`):** Active API keys, GitHub PATs, Bearer/JWT tokens, `.env` secrets, and connection-string passwords are redacted across live SignalR streams, SQLite `ConversationTurns`, `docs/transcripts/*.md`, bash spill files, and exported `.ncf-handoff` bundles.
- **DevSkim & DiffGuard Gates:** Diff-scoped static SAST (`DevSkim`) and AI-assisted diff security guardrails (`Pmad.DiffGuard`) detect risky changes and automatically downgrade `Automatic` merge tasks to manual review.

> [!IMPORTANT]
> **`v0.1` Network Trust Boundary:** NightCodeForge `v0.1` assumes a **trusted LAN or private Tailscale tailnet**. It does **not** yet include Web UI user authentication (planned for `v0.2` via Step `12.43`) or Envoy egress allowlisting (`12.21A/B`). Do **not** expose the Web UI to untrusted public networks or Tailscale Funnel. The Hangfire dashboard (`/hangfire`) is restricted strictly to loopback connections (`127.0.0.1` / `::1`).

## Air-Gapped Operation

NightCodeForge is designed to run cleanly without internet access:

- The Blazor Web UI serves all fonts, CSS, and assets locally with zero external CDN runtime dependencies.
- All workflows, backlog mirroring (`docs/tasks/`), code review, and Git operations run locally on your machine.
- Web search tooling deactivates cleanly in air-gapped configurations.
- Future updates can be applied offline via `ncf upgrade --air-gapped --bundle <path>`. Optional pre-exported OCI container image archives (`ncf-agent-base-v7-{arch}.tar`, `ncf-agent-{stack}-v7-{arch}.tar`) placed in the bundle directory are loaded automatically via `docker load -i` / `podman load -i`.

---

**Previous:** [← 4. Day-to-Day Surfaces, Mobile & CLI](04-daily-surfaces-and-cli.md) · **Back to:** [User Guide Home](README.md)
