# 3. Your First Task: End-to-End Workflow

This walkthrough takes you from an idea to a reviewed, merged commit without disturbing your working directory.

## Step 1: Capture & Specify a Task

NightCodeForge supports four ways to create tasks:

1. **Ideation Chat (`/ideation`) — Best for Exploring & Scoping**
   - Chat with the architect agent about your repository to clarify design choices.
   - Use **Quick Note** in the top bar anytime to capture a rough idea into your backlog without leaving your current page.
   - When ready, the agent proposes structured task cards (including prerequisite dependencies). Review and accept the ones you want into the backlog.
2. **Direct Task Creation (`/tasks/new` or `New Task`) — Best for Clear Specs**
   - Write the title and specification directly.
   - Select task difficulty, optional prerequisite dependencies, and attach specs, logs, or screenshots (images can be inspected directly by multimodal agents).
3. **Markdown Backlog (`docs/tasks/`)**
   - Active tasks mirror bidirectionally with date-prefixed Markdown files (`docs/tasks/YYYY-MM-DD-<slug>.md`).
4. **Untrusted Intake (`/triage`)**
   - When GitHub Integration is enabled, external issues are triaged safely under a `RestrictedReadOnly` sandbox (`:ro` mount, `--network none`, `--read-only`, `--cap-drop=ALL`) before ever touching your backlog.

## Step 2: Organize & Promote in Backlog & DAG (`/backlog`)

- Newly created or accepted tasks start in **`Suggested`** so you can refine them, reorder priorities, or wire prerequisite dependencies (`depends_on`) before spending compute.
- Promote a task to **`Open`** when you are ready for NightCodeForge to pick it up.
- **DAG Dependency Safety:** If Task B depends on Task A, Task B stays blocked until Task A merges and closes—cycles are rejected automatically.

## Step 3: Autonomous Sandboxed Execution

Once a task is promoted to `Open`, the background queue schedules it:

- **Your repo stays untouched:** Each task executes inside an isolated Git worktree (`~/.nightcodeforge/wks/{id}/task-{id}`) mounted into an ephemeral `ContainerSandbox`.
- **Standard workflow pipeline:**
  ```text
  Task Review ──▶ Baseline ──▶ Implementation ──▶ Quality Gates ──▶ Code Review & Fixes ──▶ Verification
  ```
- **VRAM-safe by default:** The queue defaults to `WorkerCount = 1` so single-GPU workstations never thrash VRAM. Cloud or multi-GPU setups can raise concurrency in settings.
- **Watch live:** Open **Live Telemetry (`/monitoring`)** to stream execution output in real time, or **Task Inspector (`/inspector`)** to inspect each stage's conversation, tool calls, diffs, and security findings.

## Step 4: Answer Clarifying Questions in Question Inbox (`/inbox`)

Agents do not guess blindly when a spec is ambiguous. When an agent invokes `ask`:

1. NightCodeForge snapshots its memory, commits a Git WIP checkpoint, and immediately releases the worker so the next task can run.
2. The top bar pill and sidebar badge highlight pending questions.
3. Open **Question Inbox (`/inbox`)**, read the Markdown prompt (and click quick option chips if provided), and submit your answer.
4. Your task automatically resumes with `llm-urgent` priority.

## Step 5: Review & Ship in the Review Room (`/review`)

When a task finishes verification, open **Review Room (`/review`)**:

- Inspect side-by-side diffs with file/hunk navigation and viewed-file tracking.
- Check any **DevSkim** (SAST) or **DiffGuard** (AI diff security guardrail) findings attached to the diff.
- Take action with the sticky review bar:
  - **Approve & Merge** (`ManualReviewRequired`) — Squash-merges onto your `baseBranch`.
  - **Request Changes** — Sends your feedback back into the loop for the agent to fix.
  - **External Pull Request** (`ExternalPullRequest`) — Reviews and syncs cleanly with your GitHub PR lifecycle.
  - **Automatic Merge** (`Automatic`) — Clean tasks auto-merge; any security guardrail risk automatically downgrades the task to manual review.

## Need Your Machine Back? ("Gamer Mode")

Click **`Pause Operations`** in the top navigation bar at any time:

- Stops dispatching new background agent work.
- For local Ollama/OllamaRouter setups, unloads GPU VRAM so you can game or run dedicated local workloads immediately.
- Click **`Resume Operations`** when you are done—deferred tasks pick right back up.

---

**Previous:** [← 2. Prepare & Onboard a Repository](02-prepare-repository.md) · **Next:** [4. Day-to-Day Surfaces, Mobile & CLI →](04-daily-surfaces-and-cli.md)
