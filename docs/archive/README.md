# 🏛️ Completed Planning & Specifications Archive

> **Historical MVP Phases & Completed Post-MVP Steps**  
> *Parent Index:* [docs/PLAN.md](../PLAN.md) | *Active Fixes:* [docs/fixes/README.md](../fixes/README.md) | *Active Features:* [docs/features/README.md](../features/README.md)

---

## 1. Completed MVP & Foundation Phases (Phases 1–10)

| Phase | Archived Specification | Sub-Steps Directory | Focus & Delivered Capabilities |
| :--- | :--- | :--- | :--- |
| **Phase 1** | [01_FOUNDATION_DOMAIN_AND_WORKFLOW.md](01_FOUNDATION_DOMAIN_AND_WORKFLOW.md) | — | .NET 10 solution setup, domain entities, DAG dependency engine, workspace concurrency lock, extensible workflow engine with `PipelineDataBag`, differential quality gates, and `docs/tasks/` markdown sync. |
| **Phase 2** | [02_GIT_SUBSYSTEM_AND_EXT4_MIRROR.md](02_GIT_SUBSYSTEM_AND_EXT4_MIRROR.md) | — | Native Git CLI (`CliWrap`), branch isolation, WIP commits, noise-filtered diffs (`-U2`), working clone at `~/.nightcodeforge/wks/{id}`, remote path translation, and host mirror synchronization. |
| **Phase 3** | [03_QUEUE_AND_ORCHESTRATION_ENGINE.md](03_QUEUE_AND_ORCHESTRATION_ENGINE.md) | — | Hangfire single-worker GPU queue (`WorkerCount = 1`), clean `WaitingForHuman` interruption lifecycle, cascade unblocking when dependencies close, and startup crash recovery (`IStartupRecoveryService`). |
| **Phase 4** | [04_HARNESSES_TOOLS_AND_LOCAL_OPTIMIZATIONS.md](04_HARNESSES_TOOLS_AND_LOCAL_OPTIMIZATIONS.md) | — | Unified harness abstraction, OllamaRouter integration, canonical tools & `EditorConfigFileApplier`, container sandbox sentinel REPL, Crucible / Pi / ACP engines, modular skills & MCP, and the 7 local LLM optimizations. |
| **Phase 4B** | [04B_EXECUTION_ENVIRONMENT_AND_WORKFLOW_ALIGNMENT.md](04B_EXECUTION_ENVIRONMENT_AND_WORKFLOW_ALIGNMENT.md) | — | Unix-only agent enforcement, Windows WSL2 mandatory requirement, Windows Crucible UNC path access, container `/workspace` tool call remapping, 3-channel task intake, manual promotion, and 7-stage main workflow progression. |
| **Phase 5** | [05_BLAZOR_WEB_UI_AND_TELEMETRY.md](05_BLAZOR_WEB_UI_AND_TELEMETRY.md) | [`phase-5/`](phase-5/) (14 steps) | Blazor Interactive Server UI, obsidian/indigo dark theme, workspace provisioning wizard, SignalR telemetry hub, ideation chat, visual DAG backlog, question inbox, review room with diffs, and task execution inspector. |
| **Phase 6** | [06_END_TO_END_TESTING_AND_HARDENING.md](06_END_TO_END_TESTING_AND_HARDENING.md) | — | End-to-end workflow simulation, chaos & sudden reboot resilience, multi-workspace VRAM protection validation, and empirical benchmark validation. |
| **Phase 7** | [07_PLAYWRIGHT_END_TO_END_ACCEPTANCE_TEST_PLAN.md](07_PLAYWRIGHT_END_TO_END_ACCEPTANCE_TEST_PLAN.md) | — | Playwright automated browser test suite driving workspace creation, task ideation, promotion, execution, deterministic gates, and diff review. |
| **Phase 8** | [08_DATABASE_DRIVEN_WORKFLOWS_AND_STAGES.md](08_DATABASE_DRIVEN_WORKFLOWS_AND_STAGES.md) | [`phase-8/`](phase-8/) (8 steps) | Database-persisted `WorkflowDefinition` & `StageDefinition`, dynamic C# stage dispatcher, default 6-stage seeding, and permanent ideation chat persistence in SQLite. |
| **Phase 9** | [09_CODEBASE_REMEDIATION_AND_ROBUSTNESS.md](09_CODEBASE_REMEDIATION_AND_ROBUSTNESS.md) | [`phase-9/`](phase-9/) (20 steps) | Architectural cleanup aligning with `AGENTS.md`: elimination of optional constructor parameters, hard errors on missing database records, constants/enums, and clean-break pruning. |
| **Phase 10** | [10_MVP_FINAL_POLISH.md](10_MVP_FINAL_POLISH.md) | [`phase-10/`](phase-10/) (4 steps) | MVP Final Polish: EF Core migrations, comprehensive namespace and module README.md documentation hierarchy, overall 360° code review, and interactive Crucible `ask` tool. |

---

## 2. Completed Bug Fixes, Onboarding & Hardening (Phase 11 Archive)

- **Master Archive Summary:** [11_EXTEND_FEATURES.md](11_EXTEND_FEATURES.md)
- **Step Specifications Directory:** [`phase-11/`](phase-11/) (100 completed steps: `11.2`, `11.7`, `11.12`, `11.13`, `11.15`, `11.17`, `11.18`, `11.20`, `11.21`, `11.22`, `11.23`, `11.24`, `11.25`, `11.26`, `11.27`, `11.28`, `11.29`, `11.30`, `11.31`, `11.32`, `11.33`, `11.34`, `11.35`, `11.36`, `11.37A`, `11.37B`, `11.38A`, `11.38B`, `11.38C`, `11.38D`, `11.39A`, `11.39B`, `11.40`, `11.41`, `11.42`, `11.43A`, `11.43B`, `11.44`, `11.45`, `11.46`, `11.47`, `11.48`, `11.49`, `11.49B`, `11.49C`, `11.50`, `11.51`, `11.52`, `11.53`, `11.54`, `11.55`, `11.56`, `11.57`, `11.58`, `11.59`, `11.60`, `11.61`, `11.62`, `11.63`, `11.64`, `11.65`, `11.66`, `11.67`, `11.68`, `11.69`, `11.70`, `11.71`, `11.72`, `11.73`, `11.74A`, `11.74`, `11.75`, `11.76`, `11.77`, `11.78`, `11.79`, `11.80`, `11.81`, `11.82`, `11.83`, `11.84`, `11.85`, `11.86`, `11.87`, `11.88`, `11.89`, `11.90`, `11.91`, `11.92`, `11.93`, `11.94`, `11.95`, `11.96`, `11.97`, `11.98`, `11.99`, `11.100`, `11.101`, `11.102`, `11.103`)
- **Remaining Fixes:** Tracked in [`docs/fixes/README.md`](../fixes/README.md) (Step `11.43C`)

---

## 3. Completed Post-MVP Features (Phase 12 Archive)

- **Master Archive Summary:** [12_EXTEND_FEATURES.md](12_EXTEND_FEATURES.md)
- **Step Specifications Directory:** [`phase-12/`](phase-12/) (104 completed steps: `12.1A`, `12.1B`, `12.2A`, `12.2B`, `12.2C`, `12.2D`, `12.3`, `12.4`, `12.5A`, `12.5B`, `12.6`, `12.7A`, `12.7B`, `12.7C`, `12.8A`, `12.8B`, `12.8C`, `12.11A`, `12.11B`, `12.11C`, `12.11D`, `12.13A`, `12.13B`, `12.14`, `12.16A`, `12.16B`, `12.17`, `12.18A`, `12.18B`, `12.18C`, `12.19`, `12.20A`, `12.20B`, `12.21A`, `12.21B`, `12.22A`, `12.22B`, `12.23A`, `12.23B`, `12.23C`, `12.24`, `12.25A`, `12.25B`, `12.26`, `12.27`, `12.29`, `12.30`, `12.31`, `12.32A`, `12.32B`, `12.33A`, `12.33B`, `12.35A`, `12.36A`, `12.36B`, `12.37`, `12.38`, `12.39`, `12.40`, `12.41`, `12.42`, `12.43`, `12.44`, `12.45A`, `12.45B`, `12.45C`, `12.46A`, `12.46B`, `12.47`, `12.48`, `12.50`, `12.51A`, `12.51B`, `12.52A`, `12.52B`, `12.54A`, `12.54B`, `12.54C`, `12.54D`, `12.55A`, `12.55B`, `12.55C`, `12.56`, `12.57`, `12.58A`, `12.58B`, `12.59`, `12.60`, `12.61`, `12.62`, `12.66`, `12.68A`, `12.68B`, `12.68C`, `12.68D`, `12.68E`, `12.69`, `12.70`, `12.71`, `12.72`, `12.73`, `12.74`, `12.75`, `12.76`)
- **Remaining Features:** Tracked in [`docs/features/README.md`](../features/README.md)

---

## 4. Historical & Retired `v0.1` Documents

| Document | Description |
| :--- | :--- |
| [PI.md](PI.md) | Historical/archived Pi JSONL RPC harness specification (`PiRpc` removed in Step 12.5A). |
| [V0_1_MAINSTREAM_READINESS_AUDIT.md](V0_1_MAINSTREAM_READINESS_AUDIT.md) | Pre-release `v0.1.0` Mainstream Readiness Audit (remediated across Steps `11.78`–`11.93`). |
| [MANUAL_UAT_PLAN_V0_1.md](MANUAL_UAT_PLAN_V0_1.md) | Completed `v0.1.0` manual user acceptance test plan across 10 user-journey tracks. |

