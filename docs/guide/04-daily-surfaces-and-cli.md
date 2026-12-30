# 4. Day-to-Day Surfaces, Mobile & CLI

Once your first task is merged, here is a quick reference to every major Web UI surface, mobile workflow, and `ncf` command shipped in `v0.1`.

## Web UI Navigation Map

### Workflow
| Page | Route | Purpose |
| :--- | :--- | :--- |
| **Ideation Chat** | `/ideation` | Architect chat, spec refinement, and structured task proposals |
| **Backlog & DAG** | `/backlog` | Kanban status view, promotion from `Suggested` to `Open`, and dependency graph |
| **All Tasks** | `/tasks` | Searchable list of tasks (including completed/older history) |
| **Untrusted Intake** | `/triage` | `RestrictedReadOnly` triage queue for external GitHub issues |
| **Agent Memory** | `/memory` | Two-tier Markdown memory explorer (shared repo memory + workspace-local memory) |
| **Repository Files** | `/files` | Git branch file browser with syntax highlighting and cross-links to related tasks |

### Execution
| Page | Route | Purpose |
| :--- | :--- | :--- |
| **Live Telemetry** | `/monitoring` | Real-time SignalR streaming output for active workers |
| **Task Inspector** | `/inspector` | Turn-by-turn conversation stream, tool call cards, diffs, and security findings |
| **Question Inbox** | `/inbox` | Answer pending agent `ask` questions with Markdown & option chips |
| **Review Room** | `/review` | Side-by-side diff review, hunk navigation, viewed tracking, and merge/request-changes |
| **Git & Host Sync** | `/git-sync` | Inspect Git worktree state and host repository synchronization |
| **Dev-Queue & Locks** | `/dev-queue` | Queue visibility and active workspace/task lock inspection |

### System
| Page | Route | Purpose |
| :--- | :--- | :--- |
| **Settings** | `/settings` | Two-scope settings (**Global System** vs **Workspace**) covering LLM optimizations, Agent Profiles, Workflows, Host SDK Inspector, Global Skills, Gateway/VRAM, Web Search, Tailscale, Notifications, Security & Guardrails, Confinement, GitHub, and Memory |
| **Transcripts & AI** | `/transcripts` | Browse saved turn-by-turn Markdown transcripts (`docs/transcripts/*.md`) and cost/token metrics |
| **Container Shell** | `/diagnostics/shell` | Environment Doctor checks, container recreation, and interactive diagnostic shell |
| **Handoff Mode** | `/handoff` | Export/import `.ncf-handoff` bundles and switch Active/Standby ownership between machines |

### Fast Navigation Shortcuts

- **Command Palette (`Ctrl+K` / `Cmd+K`):** Jump to any workspace, page, task, or global action without touching the mouse.
- **Quick Note:** Capture an idea straight into the active workspace's Ideation Backlog from anywhere.
- **Workspace Switcher:** Switch between repositories from the top-left dropdown (with visual color/emoji accents).

## Desktop ↔ Laptop Handoff (`/handoff`)

Working across a desktop workstation and a laptop? **Handoff Mode** transfers state safely so two instances never diverge:

- **Active** instance runs tasks normally; **Standby** instance locks operations (`Standby (Locked)` in the top bar) while ownership is on the other machine.
- Use **`/handoff`** in the Web UI or the CLI:

```bash
# Inspect ownership state and machine path bindings
ncf handoff status
ncf handoff bindings

# Export a bundle (optionally sending directly via Taildrop)
ncf handoff export --output ./session.ncf-handoff
ncf handoff export --send-to my-laptop

# Import on the destination machine
ncf handoff import ./session.ncf-handoff --auto-bind
ncf handoff import --from-taildrop --auto-bind

# Reclaim ownership if you are switching back without a return bundle
ncf handoff reclaim
```

## Mobile PWA & Tailscale Serve

Monitor progress, answer Inbox questions, and review diffs from your phone or tablet on your private Tailscale network:

1. Open **Settings → Global System Settings → Remote & Tailscale**.
2. Enable Tailscale Serve and verify the private tailnet URL.
3. Scan the displayed **QR code** from your phone and install NightCodeForge to your home screen as a **PWA**.
4. Open **Settings → Global System Settings → Web Notifications** to receive alerts for Inbox questions and pending reviews.

> [!WARNING]
> Only use **Tailscale Serve** (private tailnet). Do **not** enable public **Tailscale Funnel** on `v0.1` — Web UI user authentication arrives in `v0.2`. See [5. Troubleshooting, Maintenance & v0.1 Security](05-troubleshooting-and-safety.md).

## `ncf` CLI Quick Reference

| Command | Purpose |
| :--- | :--- |
| `ncf init [path]` | Prepare a repository (`--dry-run`, `--skip-format`, `--stack <name>`) |
| `ncf audit [path]` | Run the 5-pillar readiness audit (exit codes `0` / `1` / `2`) |
| `ncf skills [install\|list\|show]` | Install (`--global`, `--dir`, `--dry-run`), list, or show embedded skills |
| `ncf server status [--json]` | Check host health, listening URL, PID, and launcher state |
| `ncf server start\|stop\|restart` | Control the local NightCodeForge host (`--timeout`, `--no-wait`, `--foreground`, `--force`) |
| `ncf server logs` | View logs (`--tail <N>`, `--follow`/`-f`, `--launcher`) |
| `ncf web [page]` | Open the Web UI (aliases: `ui`, `open`; flags: `--no-start`, `--no-open`, `--root`, `--timeout <sec>`) |
| `ncf transcript [path]` | Analyze execution transcripts for friction & metrics (`--verbose`, `--json`, `--limit <N>`) |
| `ncf handoff <subcommand>` | Sovereign machine handoff (`status`, `bindings`, `export`, `import`, `reclaim`) |
| `ncf installer` | Launch the Installer GUI Maintenance Hub |
| `ncf upgrade` | Upgrade in-place (`--include-ollamarouter`, `--prerelease`, `--air-gapped`, `--bundle <path>`) |

Supported `ncf web [page]` shorthand names:
`home`, `ideation`, `triage`, `backlog`, `tasks`, `new`, `new-task`, `inspector`, `review`, `inbox`, `files`, `memory`, `monitoring`, `transcripts`, `git-sync`, `dev-queue`, `settings`, `diagnostics`, `shell`, `handoff`.

Run `ncf <command> --help` for full options on any command.

---

**Previous:** [← 3. Your First Task: End-to-End Workflow](03-first-task-workflow.md) · **Next:** [5. Troubleshooting, Maintenance & v0.1 Security →](05-troubleshooting-and-safety.md)
