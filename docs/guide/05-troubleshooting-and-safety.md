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

### 3. Container Shell & Environment Doctor (`/diagnostics/shell`)

Open **Container Shell (`/diagnostics/shell`)** to:

- Run **Environment Doctor** checks against the workspace's runtime and mount configuration.
- Recreate a stale or broken task container cleanly.
- Open an interactive diagnostic shell inside the environment to reproduce failing commands directly.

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
- Future updates can be applied offline via `ncf upgrade --air-gapped --bundle <path>`.

---

**Previous:** [← 4. Day-to-Day Surfaces, Mobile & CLI](04-daily-surfaces-and-cli.md) · **Back to:** [User Guide Home](README.md)
