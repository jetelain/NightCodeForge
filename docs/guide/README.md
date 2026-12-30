# NightCodeForge User Guide (v0.1)

Welcome to **NightCodeForge** — a local-first, cloud-able multi-agent orchestrator and asynchronous developer queue built for real software engineering workflows.

## The 30-Second Mental Model

Stop babysitting coding agents in a single terminal tab:

1. **You** act as the Product Manager: define goals, prioritize the backlog, answer clarifying questions, and approve final deliverables.
2. **NightCodeForge** runs autonomous AI agents (via **Crucible** or **Antigravity ACP**) in **isolated Git worktrees** (`~/.nightcodeforge/wks/{id}/task-{id}`) and **sandboxed containers** (`ContainerSandbox`), leaving your main working directory untouched.
3. **Structured pipelines** combine deterministic build/test/format gates with agentic review and fix loops before anything hits your branch.

```text
Capture / Ideation ──▶ Backlog & DAG ──▶ Sandboxed Execution ──▶ Inbox (if asked) ──▶ Review Room / Merge
```

## Guide Chapters

| Chapter | Topic | What You Will Learn |
| :--- | :--- | :--- |
| [**1. Install & First-Run Setup**](01-install-and-setup.md) | OOBE & Providers | System requirements, the Native AOT Installer wizard, choosing Ollama/OllamaRouter, OpenAI-compatible, or Antigravity ACP, and starting the server. |
| [**2. Prepare & Onboard a Repository**](02-prepare-repository.md) | `ncf init` & Workspaces | Deterministic repo setup, `ncf audit` 5-pillar scorecard, `.nightcodeforge/config.json`, `AGENTS.md`, and adding a workspace in the Web UI. |
| [**3. Your First Task: End-to-End Workflow**](03-first-task-workflow.md) | Core Daily Loop | Ideation Chat, direct task creation, DAG dependencies, live execution monitoring, answering `ask` questions in Inbox, and merging from the Review Room. |
| [**4. Day-to-Day Surfaces, Mobile & CLI**](04-daily-surfaces-and-cli.md) | Power Usage | Full Web UI navigation map, Command Palette (`Ctrl+K`), Desktop ↔ Laptop Handoff, mobile PWA with Tailscale Serve, and the `ncf` CLI reference. |
| [**5. Troubleshooting, Maintenance & v0.1 Security**](05-troubleshooting-and-safety.md) | Ops & Guardrails | Logs, Environment Doctor, Container Shell, Forge Doctor, common fixes, security guardrails, and the `v0.1` trusted-network boundary. |

## Related Documentation

- [**Project README**](../../README.md) — Overview, key pillars, and technology stack
- [**System Architecture**](../ARCHITECTURE.md) — Deep dive into orchestrator internals and workflow stages
- [**Crucible Harness**](../CRUCIBLE.md) — Native C# agent harness specification
- [**Roadmap (`v0.2` / `v0.3` / `v0.4+`)**](../PLAN.md) — Upcoming security, operator CLI, and automation milestones
