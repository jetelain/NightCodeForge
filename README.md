# 🌙 NightCode**Forge**

> Your autonomous AI engineering team — local-first, cloud-able, and sandboxed by default.

[![.NET 10](https://img.shields.io/badge/.NET-10.0-purple.svg)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![User Guide](https://img.shields.io/badge/Docs-User%20Guide-emerald.svg)](docs/guide/README.md)
[![Architecture Docs](https://img.shields.io/badge/Docs-Architecture-teal.svg)](docs/ARCHITECTURE.md)
[![Crucible Harness](https://img.shields.io/badge/Docs-Crucible%20Harness-firebrick.svg)](docs/CRUCIBLE.md)
[![Implementation Plan](https://img.shields.io/badge/Roadmap-Plan-orange.svg)](docs/PLAN.md)

---

## 🎯 Project Overview

🌙 **NightCodeForge** is an asynchronous developer queue and multi-agent orchestrator built for software engineering workflows—combining **deterministic** build/test gates with **autonomous AI agents** running in isolated containers.

Stop micro-managing and babysitting coding agents. Define your goals, let agents work autonomously in their own Git worktrees and sandboxes while you keep coding on your repository, and review or auto-merge their work when it's ready.

---

## 🧭 Key Pillars

### 1. Local-First, and Cloud-Able
Run 100% on your own hardware, scale to the cloud when you want, or mix both per workflow stage:
* **Local AI Made Easy *(v0.1.0 Setup Wizard)*:** No guesswork picking quantizations or context sizes—the OOBE setup wizard (via OllamaRouter integration) inspects your GPU/VRAM, benchmarks candidate models on your hardware, and automatically recommends and configures the best models for each role.
* **Ollama & [OllamaRouter](https://github.com/jetelain/OllamaRouter):** Run models locally on your workstation GPU and/or a dedicated LAN GPU server, with optional **Cloud Overflow** when you need extra capacity or zero-VRAM diagnostics.
* **Any OpenAI-Compatible Provider:** Connect to **OpenRouter**, vLLM, LM Studio, DeepSeek, or OpenAI endpoints (with API keys stored securely in your OS keyring via `Pmad.KeySharp`).
* **Google AI Subscription via Antigravity CLI:** First-class **Antigravity (`agy acp`)** integration via the Agent Client Protocol (ACP) so you can use your Google AI subscription directly inside NightCodeForge.

### 2. Air-Gapped or GitHub-Integrated
* **100% Local & Air-Gapped Capable:** Workflows, task backlog, markdown mirroring (`docs/tasks/`), code review (`Review Room`), and Git management (`CliWrap` + isolated worktrees) all run locally on your machine. The web dashboard is hardened for offline/air-gapped use with zero external runtime dependencies.
* **Optional GitHub Integration:** Connect via GitHub App Device Flow to intake and triage GitHub issues automatically, push branches and open Pull Requests (`MergeMode.ExternalPullRequest`), and sync PR-merge closures bi-directionally.

### 3. No More Agent Micro-Management
* **Workflow-Guided, Containerized Autonomy:** Tasks progress through structured deterministic + agent stages (Task Review → Baseline → Implementation → Quality Gates → Code Review & Fixes → Verification) inside ephemeral `ContainerSandbox` environments.
* **Keep Working on Your Repo:** Agents execute in isolated Git worktrees (`~/.nightcodeforge/wks/{id}/task-{id}`), leaving your main working directory untouched.
* **Flexible Delivery (`MergeMode`):** Review diffs side-by-side in the **Review Room** (`ManualReviewRequired`), deliver via **GitHub Pull Request** (`ExternalPullRequest`), or let passing commits **auto-squash & merge** (`Automatic`).
* **Non-Blocking Context Switching:** When an agent needs clarification via `ask`, NightCodeForge snapshots its memory, commits a Git WIP checkpoint, and immediately frees the worker for the next task. Once you answer in the **Inbox**, the task resumes with `llm-urgent` priority.
* **VRAM-Safe by Default, Scalable to N Workers:** Defaults to `WorkerCount = 1` to prevent VRAM thrashing on single-GPU setups, and scales to `N` concurrent workers (`MaxConcurrentInferenceTasks`) for cloud APIs or multi-GPU fleets.

### 4. Your New Agile Development Team
* **You — Product Manager:** Set goals, prioritize the backlog, answer high-level questions in the Inbox, and approve final deliverables.
* **Ideation Chat — Project Manager / Architect:** Explore your codebase interactively, refine specs, and propose structured tasks with DAG dependencies.
* **[NightCode Assay](https://github.com/jetelain/NightCodeAssay) — Test Scribe *(Companion App)*:** Exploratory testing companion that discovers your active LLM configuration and hands off structured test reports and bug tasks directly into NightCodeForge.
* **Crucible & Antigravity — The Developers:** **Crucible** (native C# harness built on `Microsoft.Extensions.AI`) and **Antigravity** (`agy acp`) implement features, run builds/tests, and apply code review fixes.
* **Local Control-Plane API & `ncf` Operator CLI *(Planned `v0.2`)*:** `Pmad.LocalApi`-secured `/api/v1/*` API, `ncf` forensics/remediation/automation/ideation/overwatch CLI, live flat GPU concurrency (`12.73`), Epics & Task Kinds (`12.54A–D`), and the `ncf-operator` skill (`12.68A–E`) allowing external agents and scripts to operate NightCodeForge cleanly ahead of autonomous Night Watch.
* **NightWatch — Retrospective & Reliability *(Planned `v0.3`)*:** Autonomous monitoring, in-flight environment recovery, and idle-GPU deep transcript/workspace analysis to propose self-improvement tasks (`12.34A/B/C`, `12.35B`).

### 5. Security & Guardrails
* **Container Isolation (Available Now):** Agents run in `ContainerSandbox` (Docker/Podman on ext4) with explicit, declarative mount tables—no unrestricted access to your host filesystem. Untrusted external issue triage runs under `RestrictedReadOnly` (`:ro` mount, `--network none`, `--read-only`, `--cap-drop=ALL`).
* **OS Keyring Secret Storage (Available Now):** API keys and GitHub tokens are stored in your OS keyring via `Pmad.KeySharp`.
* **DevSkim & DiffGuard Security Gates (Available Now):** Diff-scoped static SAST scanning (`DevSkim`, `12.7`) and AI-assisted diff security guardrails (`Pmad.DiffGuard`, `12.7C`) detect risky agent changes and downgrade auto-merge to manual review in the Review Room and Inspector.
* **Transcript & Stream Secret Redaction (Available Now):** Centralized `ISecretRedactor` sanitizes active API keys, GitHub PATs, Bearer/JWT tokens, `.env` secrets, and connection-string passwords across SignalR/Blazor streams, SQLite `ConversationTurns`, `docs/transcripts/*.md`, bash spill files, and exported Handoff bundles.
* **Strict Network Egress Filtering *(Planned `v0.2`)*:** Envoy egress proxy sidecar + `iptables` redirection for strict domain-level allowlisting (`12.21A/B`).
* **Secure Web UI Access *(Planned `v0.2`)*:** User authentication and session protection for the Blazor Web UI and SignalR hubs (`12.43`) when accessed over LAN or Tailscale Serve.

> [!IMPORTANT]
> **`v0.1` Network Trust Boundary:** NightCodeForge `v0.1` assumes a **trusted LAN or private Tailscale tailnet** and does not yet include Web UI user authentication (shipping in `v0.2` via `12.43`). Do **not** expose the Web UI to untrusted public networks or Tailscale Funnel. The Hangfire dashboard (`/hangfire`) is restricted strictly to local loopback connections (`127.0.0.1` / `::1`).

---

## ✨ Additional Capabilities

* 🔗 **Task Dependency Graph (DAG):** Define prerequisite dependencies with automatic cycle detection; dependent tasks unlock automatically when prerequisites merge.
* 📁 **Markdown Task Mirroring (`docs/tasks/`):** Active tasks sync bidirectionally with date-prefixed Markdown files (`YYYY-MM-DD-<slug>.md`).
* 📜 **Native `AGENTS.md` & Modular Skills (`SKILL.md`):** Automatically injects repository conventions and stack-specific skills across harnesses.
* 📎 **Attachments & Multimodal Vision:** Attach specs, logs, or screenshots to tasks; agents can inspect images directly in-loop.
* 📱 **Mobile-Ready PWA & Tailscale Serve:** Monitor progress, answer Inbox questions, and review diffs from your phone or tablet.
* ⏱️ **Telemetry, Transcripts & Cost Tracking:** Live SignalR terminal streaming, turn-by-turn markdown transcripts (`docs/transcripts/`), token metrics, and estimated cost tracking.
* 🖥️ **Shipped `v0.1.0` Web UI Surfaces:**
  * `/handoff` — Cross-machine `.ncf-handoff` bundle export/import, Taildrop transfer, and atomic Standby/Active instance handover.
  * `/diagnostics/shell` — Container & environment inspection, Environment Doctor checks, container recreation, and dual-pipeline diagnostic shell.
  * `/files` — Git branch repository file browser with syntax highlighting and task cross-links.
  * `/memory` — Two-tier Agent Memory Explorer for repository and workspace-local Markdown memory files.

---

## 🚀 Quickstart: Native AOT Installer (OOBE) & `ncf` CLI

> 📖 **New to NightCodeForge?** Start with the concise [**v0.1 User Guide**](docs/guide/README.md) for a step-by-step walkthrough from installation to your first merged task.

### Option A: Native AOT Desktop Installer & OOBE Wizard (Recommended)
1. Download or build the Native AOT **`NightCodeForge.Installer`** binary (`src/NightCodeForge.Installer`) for Windows or Linux (runs in pure software rendering with zero GPU VRAM overhead).
2. Follow the **OOBE Setup Wizard** to check prerequisites (Git, Docker/WSL2, .NET SDK, `ncf` CLI), configure your LLM provider (**Ollama / OllamaRouter** with hardware micro-benchmarking, or **OpenAI-compatible** cloud/local endpoints), and install the **`NightCodeForge.Launcher`** host supervisor.
3. Re-open the **Maintenance Hub** anytime to run **Forge Doctor** diagnostics, upgrade components, or manage your installation.

### Option B: Build from Source & Repository Onboarding (`ncf` CLI)

End-user installation is supported exclusively via the **Native AOT Install Wizard (`NightCodeForge.Installer`, Option A)**. Contributors and developers building from source can use `install-cli.ps1` and `publish.ps1` to build and stage local binaries, and onboard repositories with the `ncf` CLI:

```bash
# Build and install CLI tool locally from source:
.\install-cli.ps1

# Or build, install CLI tool, and install NightCodeForge skills globally (~/.gemini/config/skills/ and ~/.agents/skills/):
.\install-cli.ps1 -InstallSkills

# Or publish and install Web application locally from source:
.\publish.ps1

# Install skills globally on demand:
ncf skills install --global

# In your target repository:
ncf init        # Deterministic preparation (idempotent)
ncf audit       # 5-pillar readiness scorecard (🟢 / 🟡 / 🔴)

# Manage your local NightCodeForge instance & open the Web UI:
ncf server status   # Check health, URL, PID, launcher state (--json supported)
ncf server start    # Start detached and wait for readiness (also stop / restart / logs)
ncf web review      # Auto-start if needed & open the current repo's Review Room (aliases: ui, open)
```

### What `ncf init` Does Deterministically
1. **`.gitignore` Merge:** Safely merges NCF entries inside managed markers without clobbering user rules.
2. **`.editorconfig` Enforcement:** Ensures `root = true`, LF line endings, and UTF-8 charset to prevent phantom diffs.
3. **Stack Detection:** Identifies `.NET`, `Node.js`, `Python`, `Rust`, or `Go` via `CodeStackPresets`.
4. **Agent Skills Installation:** Installs packaged skills (`ncf-backlog`, `ncf-backlog-migrator`, `ncf-project-readiness`) into `.agents/skills/`.
5. **Configuration Bootstrap:** Writes `.nightcodeforge/config.json` with build/test/format commands and base branch.
6. **Baseline Format Pass:** Runs the stack formatter to guarantee a clean starting baseline.

---

## 🏗️ Architecture at a Glance

```mermaid
flowchart TD
    subgraph Team ["Your Agile AI Team"]
        PM["👤 You (Product Manager)"]
        Ideation["💡 Ideation Chat (PM / Architect)"]
        Assay["🧪 NightCode Assay (Test Scribe)"]
        NightWatch["🦉 NightWatch (v0.3 Retrospective)"]
    end

    subgraph Core ["Orchestration Engine"]
        DepEngine["DAG Dependency Engine"]
        Pipeline["Workflow Pipeline\n(Review ➔ Baseline ➔ Implement ➔ Gates ➔ Review & Fix ➔ Verify)"]
        Hangfire["Hangfire Priority Queues\n(1 Worker VRAM-Safe Default • N Workers for Cloud/Multi-GPU)"]
    end

    subgraph Agents ["Sandboxed Execution & Harnesses"]
        Sandbox["📦 ContainerSandbox\n(Isolated Git Worktree + Declarative Mounts)"]
        Crucible["🔥 Crucible (Native C#)"]
        Antigravity["✨ Antigravity CLI (agy acp)"]
    end

    subgraph Providers ["Local-First & Cloud-Able Providers"]
        Ollama["Ollama / OllamaRouter\n(Host GPU + LAN Server + Cloud Overflow)"]
        OpenAI["OpenAI-Compatible\n(OpenRouter, vLLM, LM Studio, OpenAI)"]
        GoogleAI["Google AI Subscription\n(via Antigravity CLI)"]
    end

    subgraph Delivery ["Local or GitHub Delivery"]
        LocalGit["Local Git Merge\n(Review Room or Auto-Merge)"]
        GitHub["GitHub Integration (Optional)\n(Issues Triage & Pull Requests)"]
    end

    Team --> Core
    Core --> Hangfire
    Hangfire --> Sandbox
    Sandbox --> Crucible
    Sandbox --> Antigravity
    Crucible --> Ollama
    Crucible --> OpenAI
    Antigravity --> GoogleAI
    Core --> LocalGit
    Core -.-> GitHub
```

---

## 🛠️ Technology Stack

| Component | Technology | Rationale |
| :--- | :--- | :--- |
| **Framework** | .NET 10 / C# | High-performance backend, CLI, and reactive UI |
| **Web UI** | ASP.NET Core Blazor (Interactive Server) | Air-gapped hardened, low-latency developer dashboard |
| **Telemetry** | ASP.NET Core SignalR | Live terminal streaming and instant UI reactivity |
| **Background Queue** | Hangfire with SQLite storage | Priority queues (`WorkerCount = 1` default, configurable to `N`) |
| **Git Operations** | `CliWrap` | Native Git CLI execution on isolated worktrees |
| **AI Abstractions** | `Microsoft.Extensions.AI` & ACP | Crucible native C# harness + Antigravity (`agy acp`) |
| **Inference Gateway** | [OllamaRouter](https://github.com/jetelain/OllamaRouter) | Local GPU + LAN server routing with optional cloud overflow |
| **Database & Secrets** | EF Core (SQLite WAL) & `Pmad.KeySharp` | Zero-friction local persistence + OS keyring secret storage |

---

## 📚 Documentation Links

* 📖 **User Guide (`v0.1`):** [docs/guide/README.md](docs/guide/README.md)
* 📐 **Forge System Architecture:** [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md)
* 🔥 **Crucible Harness Specification:** [docs/CRUCIBLE.md](docs/CRUCIBLE.md)
* 🧠 **Crucible Context Compaction:** [docs/CRUCIBLE_CONTEXT_COMPACTION.md](docs/CRUCIBLE_CONTEXT_COMPACTION.md)
* 🤝 **ACP Harness Specification:** [docs/ACP.md](docs/ACP.md)
* 🗺️ **Implementation Roadmap:** [docs/PLAN.md](docs/PLAN.md)
* 🛡️ **Fixes & Resiliency Roadmap:** [docs/fixes/README.md](docs/fixes/README.md)
* 🚀 **Features Roadmap (`v0.2` / `v0.3` / `v0.4+`):** [docs/features/README.md](docs/features/README.md)

---

## 📄 License

This project is licensed under the [MIT License](LICENSE).
