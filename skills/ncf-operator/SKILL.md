---
name: ncf-operator
version: 3
description: Safely diagnose, monitor reactively, tune runtime ops, inspect queues/LLM/egress/workflows/friction/metrics/logs, sync tasks, and operate a live NightCodeForge instance through the ncf CLI control plane without touching SQLite, Hangfire, or WSL internals directly.
---

# NightCodeForge Operator Skill (`ncf-operator`)

Use this skill when acting as an operator or external coding agent diagnosing, overwatching, troubleshooting, or managing a live NightCodeForge server via the `ncf` CLI.

> **Golden Rule:** Always interact with NightCodeForge exclusively through `ncf` HTTP control-plane commands. Never open `nightcodeforge.db`, mutate Hangfire tables, delete `.git/*.lock` files manually, or manipulate WSL container internals directly.

## 1. Attribution & Output Hygiene
- Pass `--as agent` on every mutating `ncf` command so audit history (`ForgeTaskHistory` / `ExecutionLogs`) records `cli:agent`.
- Pass `--json` when scripting or inspecting structured output.
- **Never pass raw secrets or API keys as CLI arguments** (`--api-key`, `KEY=VALUE` with `--secret`). Rely on the local `default-key.dat`, `--api-key-file`, `--api-key-stdin`, or `NCF_API_KEY`. For sandbox secrets, use `--secret` strictly with `--value-env <ENV_VAR>` or `--stdin`.

## 2. Reactive Overwatch First (Avoid Polling Loops)
Prefer the live SSE watch stream over repeatedly polling `ncf status`:
```bash
ncf watch [--workspace <id|name>] [--events task_status_changed,stage_failed,waiting_for_human,egress_blocked,concurrency_changed,operations_paused] --json
```
Under `--json`, `ncf watch` emits one compact NDJSON event per line and keeps alive cleanly with zero polling overhead.

## 3. Read-Only Forensics & Compact Diagnostics First
Before pulling large raw transcripts or taking any corrective action, inspect compact high-signal state first:
1. Check whether the host process is running:
   ```bash
   ncf server status --json
   ```
2. Check global orchestrator status, queues, paused state, and ownership mode (`Active` vs `Standby`):
   ```bash
   ncf status --json
   ncf queue list --json
   ```
3. **Always run `ncf task friction <id> --json` before pulling full `ncf task conversations <id>` transcripts** — it gives loop counts, repeated tool failures, truncation counts, top friction categories, and affected stages without blowing context windows:
   ```bash
   ncf task show <id> --include-friction --json
   ncf task friction <id> --json
   ncf task logs <id> --include-stage-output --tail 200 --json
   ncf task diff <id> --json
   # Only pull raw conversations when friction digest needs deeper inspection:
   ncf task conversations <id> --tail 50 --json
   ```
4. Check bounded instance/workspace metrics and redacted logs (`app` or `hangfire` only):
   ```bash
   ncf metrics [--workspace <id|name>] [--days 7] --json
   ncf logs --source app --level Warning --tail 100 --json
   ncf logs --source hangfire --tail 100 --json
   ```
5. Always inspect both **`ncf task diff`** and exact **`qualityGateMetrics`** (build, test, coverage, warning, SAST failure reasons) before deciding whether a failure is caused by a real code defect, a flaky test, or environment/infrastructure friction.

## 4. Check Egress, LLM Gateway & Workflows Before Tuning
- **Container restores or outbound network calls failing?** Check Envoy blocked egress telemetry first (distinguishes `egressEnabled: false` from active blocks):
  ```bash
  ncf egress blocked [--workspace <id|name>] [--task <id>] [--tail 50] --json
  ```
- **Before changing model profiles (`ncf config profile set`) or GPU concurrency (`ncf ops concurrency`)**, inspect live gateway health, resident VRAM models, and the model catalog:
  ```bash
  ncf llm status --json
  ncf llm models [--search <text>] --json
  ncf ops concurrency --json
  ```
  Prefer graceful idle-boundary scaling when jobs are in flight:
  ```bash
  ncf ops concurrency <N> --when-idle --as agent --json
  ```
  Use `ncf llm preload <model> [--context-tokens <N>] --as agent --json` only when warming up a model present in the catalog.
- **Selecting `workflow:` frontmatter values in `docs/tasks/*.md`?** Inspect persisted workflows first:
  ```bash
  ncf workflow list [--workspace <id|name>] --json
  ncf workflow show <code> [--workspace <id|name>] --json
  ```

## 5. Queue & Safe Runtime Remediation
Run `ncf doctor` before retrying environment-related failures (exit code `3` indicates one or more failed health checks):
```bash
ncf doctor --workspace <id|name> --json
ncf doctor --task <id> --json
```

Targeted safe runtime remediation primitives:
- **Promote a queued inference job to `llm-urgent`**:
  ```bash
  ncf queue promote-urgent <taskId> --as agent --json
  ```
- **Reorder waiting inference jobs by priority/age** (admin scope):
  ```bash
  ncf queue reorder --as agent --json
  ```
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
- **Pause / resume global queue admission**:
  ```bash
  ncf ops pause --as agent --json
  ncf ops resume --as agent --json
  ```

## 6. Configuration Parity & Granular Helpers
- Export / apply full declarative config (includes `llm`, `profiles`, `security`, `web-search`, `optimization`, `sandbox`, `egress`, and `mdfetch-safety`):
  ```bash
  ncf config export -o ncf-config.yaml --json
  ncf config apply -f ncf-config.yaml --dry-run --json
  ```
- Tune a single agent profile slot (catalog-validated unless `--skip-catalog-check` is passed offline):
  ```bash
  ncf config profile set --role <role> [--difficulty <d>] --model <id> [--thinking <effort>] [--workspace <id|name>] --as agent --json
  ```
- Manage sandbox environment variables, keyring secrets, and read-only `:ro` reference mounts:
  ```bash
  ncf config sandbox env-set MY_VAR=value [--scope standard|ideation|both] [--workspace <id|name>] --as agent --json
  ncf config sandbox env-set MY_SECRET --secret --value-env MY_SECRET_HOST_ENV [--workspace <id|name>] --as agent --json
  ncf config sandbox env-unset MY_VAR [--workspace <id|name>] --as agent --json
  ncf config sandbox ref-add docs /path/to/docs [--workspace <id|name>] --as agent --json
  ncf config sandbox ref-remove docs [--workspace <id|name>] --as agent --json
  ```
- Onboard, link GitHub, verify sandbox build/test readiness, and manage multi-solution `.NET` repos:
  ```bash
  ncf init --solution <relative-path> [--allow-no-tests]
  ncf workspace add <path> --github <owner/repo|auto> [--pr-delivery] [--pr-draft] [--issue-triage] [--issue-scope <assigned-or-unassigned|assigned-only|all>] [--issue-label <label>] [--task-mirroring] [--configure-hygiene] [--playwright-deps] --as agent --json
  ncf workspace github-test [<id|name>] --json
  ncf workspace verify [<id|name>] [--skip-tests] [--timeout <sec>] --as agent --json
  ncf config show github --workspace <id|name> --json
  ncf config set github enabled=true repositoryOwner=<owner> repositoryName=<repo> --workspace <id|name> --as agent --json
  ```

## 7. Authoring & Syncing Tasks (Single Authoring Surface)
1. Write or update Markdown task files in `docs/tasks/*.md` following `ncf-backlog` conventions (choosing `workflow:` from `ncf workflow list --json`).
2. Immediately trigger synchronous validation and ID allocation:
   ```bash
   ncf task sync --workspace <id|name> --as agent --json
   ```
3. Promote suggested tasks (preview first with `--dry-run`):
   ```bash
   ncf task promote <id...> --priority 2 --merge-mode manual --dry-run --json
   ncf task promote <id...> --priority 2 --merge-mode manual --as agent --json
   ```

## 8. Answering Clarification Questions & Requesting Changes
- Answer pending `WaitingForHuman` questions:
  ```bash
  ncf task answer <id> --question <qid> --answer "Your answer" --as agent --json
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
  ```

## 9. Mandatory Safety Boundaries & Human Confirmation
**NEVER** run any of the following irreversible, privileged, or security-relaxing actions without explicit human user authorization:
- `ncf task approve <id> --confirm` (merges code into base branch, closes an Epic, or opens/closes a PR)
- `ncf task reject <id> --confirm` (permanently rejects and archives the task)
- `ncf task cancel <id> --confirm` (cancels active/queued execution and archives the task)
- `ncf task restart <id> --mode hard-reset --confirm` (discards all worktree changes and resets to base branch)
- Relaxing `egress` allowlists or `mdfetch-safety` rules (cloud metadata deny endpoints like `169.254.169.254/32` are hardcoded immutable and always rejected if omitted)
- Passing raw secrets or API keys via CLI arguments or non-loopback plain HTTP URLs

Always summarize the impact (task ID, status, diff summary, friction digest, and quality-gate metrics) and wait for explicit user approval first.
