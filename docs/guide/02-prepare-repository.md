# 2. Prepare & Onboard a Repository

Before sending agents into a repository, prepare it deterministically with `ncf init`, verify readiness with `ncf audit`, and register it as a workspace in the Web UI.

## Step 1: Prepare the Repo with `ncf init`

Run `ncf init` from the root of your target Git repository (or pass the path explicitly):

```bash
cd /path/to/your-repo

# Preview changes first (optional)
ncf init --dry-run

# Apply deterministic repository preparation
ncf init
```

Useful flags:

- `--dry-run` — Preview every file change without modifying disk or running formatting.
- `--skip-format` — Skip the initial baseline formatting pass.
- `--stack <name>` — Override automatic stack detection (`dotnet`, `node`, `python`, `rust`, or `go`).

### What `ncf init` Does

1. **`.gitignore` Merge** — Safely adds NightCodeForge entries inside managed marker comments without overwriting your existing rules.
2. **`.editorconfig` Enforcement** — Ensures `root = true`, LF line endings, and UTF-8 charset to prevent phantom diffs between host and Linux containers.
3. **Stack Detection** — Detects `.NET`, `Node.js`, `Python`, `Rust`, or `Go` presets.
4. **Agent Skills Installation** — Installs packaged skills (`ncf-backlog`, `ncf-backlog-migrator`, `ncf-project-readiness`) into `.agents/skills/`.
5. **Configuration Bootstrap** — Writes `.nightcodeforge/config.json` with build/test/format commands and base branch.
6. **Baseline Format Pass** — Runs the stack formatter once so agents start from a clean baseline.

> [!TIP]
> To install NightCodeForge skills globally (for example into `~/.gemini/config/skills/` and `~/.agents/skills/`), run `ncf skills install --global`.

## Step 2: Verify Readiness with `ncf audit`

Check that your repository passes all 5 readiness pillars:

```bash
ncf audit
```

| Exit Code | Meaning |
| :--- | :--- |
| `0` | **Healthy** — all 5 pillars passed verification |
| `1` | **Warnings** — advisory issues present (safe to proceed, worth reviewing) |
| `2` | **Blockers** — critical issues detected that should be fixed before running tasks |

## Step 3: Customize `.nightcodeforge/config.json`

`ncf init` generates a clean starting configuration using camelCase keys. You can tailor commands and timeouts to match your repository:

```json
{
  "codeStack": "dotnet",
  "buildCommand": "dotnet build --no-restore",
  "testCommand": "dotnet test --no-build",
  "formatCommand": "dotnet format",
  "ignoreFormatFailures": true,
  "buildTimeoutSeconds": 300,
  "testTimeoutSeconds": 300,
  "ncfVersion": "1.0.0",
  "baseBranch": "main"
}
```

Key fields:

- `codeStack` — Preset identifier (`dotnet`, `node`, `python`, `rust`, `go`).
- `buildCommand` / `testCommand` / `formatCommand` — Deterministic commands executed during quality gates.
- `ignoreFormatFailures` — When `true`, formatting issues do not hard-fail the pipeline gate.
- `buildTimeoutSeconds` / `testTimeoutSeconds` — Timeout bounds per deterministic command.
- `baseBranch` — Target branch that task worktrees branch from and merge back into.

## Step 4: Add Project Conventions (`AGENTS.md` & Skills)

NightCodeForge automatically injects repository conventions into agent sessions:

- **`AGENTS.md`** (at the repository root) — Document your architecture rules, test filter commands, coding conventions, and "never do" rules.
- **`.agents/skills/`** — Add modular `SKILL.md` guides for stack- or repo-specific workflows.

## Step 5: Onboard the Workspace in the Web UI

1. Open the Web UI (`ncf web`).
2. Click the **`➕`** button next to the workspace dropdown in the top bar to launch the **Workspace Creation Wizard**.
3. Choose how to add the project:
   - **Local Git discovery** (point to your prepared repo)
   - **Remote repository clone**
   - **From-scratch Clean Architecture template**
4. Open **Settings → Workspace Settings** to review:
   - **Confinement & Sandboxing** — Container sandbox configuration and execution environment.
   - **Workspace Agent Profiles** — Override global models or escalation settings for this repo if needed.
   - **GitHub Integration *(optional)*** — Connect via GitHub App Device Flow to intake issues and deliver Pull Requests.
   - **Delivery Mode (`MergeMode`)**:
     - `ManualReviewRequired` — Review side-by-side diffs in the Review Room before merging.
     - `ExternalPullRequest` — Push branches and open/sync GitHub Pull Requests.
     - `Automatic` — Squash-merge passing tasks automatically (still downgraded to manual review if security guardrails flag a risk).

---

**Previous:** [← 1. Install & First-Run Setup](01-install-and-setup.md) · **Next:** [3. Your First Task: End-to-End Workflow →](03-first-task-workflow.md)
