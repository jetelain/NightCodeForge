---
name: ncf-operator
version: 1
description: Safely diagnose, inspect, sync tasks, and operate a live NightCodeForge instance through the ncf CLI control plane without touching SQLite, Hangfire, or WSL internals directly.
---

# NightCodeForge Operator Skill (`ncf-operator`)

Use this skill when acting as an operator or external coding agent diagnosing, troubleshooting, or managing a live NightCodeForge server via the `ncf` CLI.

> **Golden Rule:** Always interact with NightCodeForge exclusively through `ncf` HTTP control-plane commands. Never open `nightcodeforge.db`, mutate Hangfire tables, delete `.git/*.lock` files manually, or manipulate WSL container internals directly.

## 1. Attribution & Output Hygiene
- Pass `--as agent` on every mutating `ncf` command so audit history (`ForgeTaskHistory` / `ExecutionLogs`) records `cli:agent`.
- Pass `--json` when scripting or inspecting structured output.
- Never pass raw API keys via `--api-key`. Rely on the local `default-key.dat`, `--api-key-file`, `--api-key-stdin`, or `NCF_API_KEY`.

## 2. Read-Only Forensics First
Before taking any corrective action, inspect the current state:
1. Check whether the host process is running:
   ```bash
   ncf server status --json
   ```
2. Check global orchestrator status, queues, paused state, and ownership mode (`Active` vs `Standby`):
   ```bash
   ncf status --json
   ```
3. Inspect the target task, its exact logs, diff, and agent conversations:
   ```bash
   ncf task show <id> --json
   ncf task logs <id> --include-stage-output --tail 200 --json
   ncf task diff <id> --json
   ncf task conversations <id> --tail 50 --json
   ```
4. Always inspect both **`ncf task diff`** and exact **`qualityGateMetrics`** (build, test, coverage, warning, SAST failure reasons) before deciding whether a failure is caused by a real code defect, a flaky test, or environment/infrastructure friction.

## 3. Environment Diagnostics & Safe Recovery
Run `ncf doctor` before retrying environment-related failures:
```bash
ncf doctor --workspace <id|name> --json
ncf doctor --task <id> --json
```
Exit code `3` indicates one or more failed health checks.

For recoverable operational or harness friction, prefer targeted remediation primitives:
- **Stale Git locks** (safe; skips locks held by an active `git` process):
  ```bash
  ncf env purge-locks --workspace <id|name> [--task <id>] --as agent --json
  ```
- **Corrupted or drifted sandbox container**:
  ```bash
  ncf env recreate-container --workspace <id|name> [--task <id>] [--readonly] --as agent --json
  ```
- **Stuck or misbehaving sticky LLM router session**:
  ```bash
  ncf env reset-affinity --task <id> --stage <stageId> --as agent --json
  # or:
  ncf env reset-affinity --session-id <sessionId> --as agent --json
  ```
- **Retry current failed stage with a one-shot recovery hint**:
  ```bash
  ncf task retry-stage <id> --hint "Brief actionable note for the next run" [--purge-locks] [--recreate-container] --as agent --json
  ```
  Router session affinity is released by default; pass `--no-release-affinity` only when preserving affinity is intentional.
- **Pause / resume global queue admission**:
  ```bash
  ncf ops pause --as agent --json
  ncf ops resume --as agent --json
  ```

## 4. Authoring & Syncing Tasks (Single Authoring Surface)
Task creation, editing, and multi-task DAG authoring stay on `docs/tasks/*.md` following `ncf-backlog` conventions:
1. Write or update Markdown task files in `docs/tasks/*.md`.
2. Immediately trigger synchronous validation and ID allocation:
   ```bash
   ncf task sync --workspace <id|name> --as agent --json
   ```
   On invalid YAML frontmatter, missing title, duplicate ID, unresolved dependency, or cycle, the server aborts atomically and reports the exact `file` and error details.
3. Promote suggested tasks (preview first with `--dry-run`):
   ```bash
   ncf task promote <id...> --priority 2 --merge-mode manual --dry-run --json
   ncf task promote <id...> --priority 2 --merge-mode manual --as agent --json
   ```

## 5. Answering Clarification Questions & Requesting Changes
- Answer pending `WaitingForHuman` questions:
  ```bash
  ncf task answer <id> --question <qid> --answer "Your answer" --as agent --json
  # or bulk JSON via file / stdin:
  ncf task answer <id> --file answers.json --as agent --json
  ```
- Return a `Ready` task to revision:
  ```bash
  ncf task request-changes <id> --notes "Explain required changes" --as agent --json
  ```
- Restart a task while preserving existing worktree changes:
  ```bash
  ncf task restart <id> --mode preserve-work [--hint "..."] --as agent --json
  ```
- Return a blocked or wrong-spec task to neutral `Suggested` status **before** reworking `docs/tasks/*.md` and running `ncf task sync` (`suspend` is an alias for `demote`):
  ```bash
  ncf task demote <id> [--reason "Why this task is paused"] [--confirm] --as agent --json
  # or:
  ncf task suspend <id> [--reason "Why this task is paused"] [--confirm] --as agent --json
  ```
  - For unstarted `Open` tasks (no execution run and no open PR), `--confirm` is not required.
  - For started tasks or tasks with an open GitHub PR, the server returns `409 CONFIRMATION_REQUIRED` and the CLI exits with code `2` unless `--confirm` is explicitly provided after human approval.
  - Preserves spec, attachments, dependencies (downstream tasks stay DAG-blocked), execution records, and audit history. Restores previously `Cancelled` tasks out of `docs/tasks/archive/` on sync. Does **not** automatically close any remote GitHub PR.

## 6. Mandatory Human Confirmation Before Destructive Commands
**NEVER** run any of the following irreversible or high-impact commands without explicit human user confirmation:
- `ncf task approve <id> --confirm` (merges code into base branch, closes an Epic, or opens/closes a PR)
- `ncf task reject <id> --confirm` (permanently rejects and archives the task)
- `ncf task cancel <id> --confirm` (cancels active/queued execution and archives the task)
- `ncf task restart <id> --mode hard-reset --confirm` (discards all worktree changes and resets to base branch)

The CLI refuses to run these commands without `--confirm` (exiting with code `2`). Always summarize the impact (task ID, status, diff summary, and quality-gate metrics) and wait for explicit user approval first.
