# NightCodeForge Crucible Benchmark Datasets

This directory stores **pinned selection manifests** and **crafted NightCodeForge-native review scenarios** under version control:

- `v1-smoke.manifest.json` — Fast regression suite (28 instances: ~54% C#, ~21% TS/JS, ~14% Python, ~11% Rust) across Implementation, Code Review, and ForgeTask Review.
- `v1-full.manifest.json` — Overnight model selection suite (89 instances: ~53% C#, ~20% TS/JS, ~16% Python, ~11% Rust) across Implementation, Code Review, and ForgeTask Review.
- `v1-code-review.jsonl` — 18 crafted Code Review scenarios (`Approve`, `MinorFix`, `RequestChanges`) testing Tier-1 surgical fixes, false-positive rates, and Tier-2 rejections with regression-test enforcement.
- `v1-task-review.jsonl` — 15 crafted ForgeTask Review scenarios (`Ready`, `Ready` + difficulty escalation, `NeedsClarification`) testing symbol grounding, YAML frontmatter preservation, difficulty escalation, and `ask` tool usage.

## Importing External Implementation Datasets

Large third-party Implementation patches and test suites are **not** committed to git. Materialize them locally under `~/.nightcodeforge/benchmarks/datasets/` automatically via `ncf-bench dataset build` (or its thin platform wrappers, with zero Python, `jq`, or `curl` dependencies) or manually via `ncf-bench dataset import` + `merge`:

### Automated Dataset Materialization (`ncf-bench dataset build`)

`ncf-bench dataset build` downloads and caches upstream HuggingFace datasets (`swe-sharp-bench` CSV, `swebench-multilingual` Parquet, `swebench-verified` Parquet), converts them in pure managed C#, and imports + merges `v1-smoke.jsonl` and `v1-full.jsonl`:

```powershell
# Windows (PowerShell) — materialize both v1-smoke and v1-full
.\benchmarks\build-datasets.ps1

# Materialize only v1-smoke
.\benchmarks\build-datasets.ps1 -Suite v1-smoke

# Force re-download and reconversion of raw upstream files
.\benchmarks\build-datasets.ps1 -RefreshRaw

# Offline rebuild from already-cached raw JSONLs
.\benchmarks\build-datasets.ps1 -NoDownload -NoBuild
```

```bash
# Linux / macOS (Bash) or direct CLI
./benchmarks/build-datasets.sh
./benchmarks/build-datasets.sh --suite v1-smoke
./benchmarks/build-datasets.sh --refresh-raw
./benchmarks/build-datasets.sh --no-download --no-build

# Or directly via ncf-bench:
ncf-bench dataset build --suite all
```

### Manual Import (`ncf-bench dataset import`)

```bash
# C# / .NET (SWE-Sharp-Bench)
ncf-bench dataset import \
  --source swe-sharp-bench \
  --input /path/to/swe-sharp-bench.jsonl \
  --manifest benchmarks/datasets/v1-smoke.manifest.json \
  --out ~/.nightcodeforge/benchmarks/datasets/v1-smoke-csharp.jsonl

# TypeScript / JavaScript / Rust (SWE-bench Multilingual — pinned in v1-smoke / v1-full)
ncf-bench dataset import \
  --source swebench-multilingual \
  --input /path/to/swebench-multilingual.jsonl \
  --manifest benchmarks/datasets/v1-smoke.manifest.json \
  --out ~/.nightcodeforge/benchmarks/datasets/v1-smoke-multilingual.jsonl

# Multi-SWE-bench exports (use with manifests targeting "source": "multi-swe-bench" or omitting "source")
ncf-bench dataset import \
  --source multi-swe-bench \
  --input /path/to/multi-swe-bench.jsonl \
  --manifest /path/to/custom.manifest.json \
  --out ~/.nightcodeforge/benchmarks/datasets/custom-multiswe.jsonl

# Python (SWE-bench Verified)
ncf-bench dataset import \
  --source swebench-verified \
  --input /path/to/swebench-verified.jsonl \
  --manifest benchmarks/datasets/v1-smoke.manifest.json \
  --out ~/.nightcodeforge/benchmarks/datasets/v1-smoke-python.jsonl
```

### Merging Imported Splits into a Unified Suite (`ncf-bench dataset merge`)

Always use `ncf-bench dataset merge` (never PowerShell `Get-Content` / `Out-File` or shell concatenation, which can introduce UTF-8 mojibake on Windows) to assemble the per-source JSONL splits plus sibling crafted review files in exact manifest order and strict UTF-8 without BOM:

```bash
ncf-bench dataset merge \
  --manifest benchmarks/datasets/v1-smoke.manifest.json \
  --input ~/.nightcodeforge/benchmarks/datasets/v1-smoke-csharp.jsonl \
  --input ~/.nightcodeforge/benchmarks/datasets/v1-smoke-multilingual.jsonl \
  --input ~/.nightcodeforge/benchmarks/datasets/v1-smoke-python.jsonl \
  --out ~/.nightcodeforge/benchmarks/datasets/v1-smoke.jsonl
```

## Pre-Flight Dataset Validation

Verify gold patches, candidate diffs, and task markdown frontmatter inside `NightCodeForgeContainerExecutor` before running model sweeps:

```bash
ncf-bench dataset validate --dataset ~/.nightcodeforge/benchmarks/datasets/v1-smoke-csharp.jsonl
ncf-bench dataset validate --dataset benchmarks/datasets/v1-code-review.jsonl --no-verify
ncf-bench dataset validate --dataset benchmarks/datasets/v1-task-review.jsonl
```

### Resumable Golden Patch Revalidation Script (`benchmarks/validate-golden.ps1`)

After changing NightCodeForge container management, verification wrappers, or test scorers, use `benchmarks/validate-golden.ps1` to revalidate the full suite (defaults to `v1-full`) with once-upfront compilation, incremental `summary.json`/`summary.md`/`validation.log` persistence, and `-Resume` support:

```powershell
# Revalidate the full v1-full suite (89 instances) with container verification
.\benchmarks\validate-golden.ps1 -CleanContainers

# Revalidate the fast v1-smoke suite (28 instances)
.\benchmarks\validate-golden.ps1 -Suite v1-smoke -CleanContainers

# Scope validation to specific stacks or categories
.\benchmarks\validate-golden.ps1 -Language csharp -CleanContainers
.\benchmarks\validate-golden.ps1 -Language python,rust -CleanContainers
.\benchmarks\validate-golden.ps1 -Category implementation -CleanContainers

# Fast patch-application and frontmatter-only check (no containers)
.\benchmarks\validate-golden.ps1 -Suite v1-full -NoVerify

# Resume an interrupted or partially failing validation (skips already-passed instances)
.\benchmarks\validate-golden.ps1 -Resume "$env:USERPROFILE\.nightcodeforge\benchmarks\validations\v1-full-<timestamp>" -CleanContainers
```

## Running Benchmarks with OllamaRouter

All commands below assume `ollama-router` is running and reachable at its default endpoint (`http://localhost:11434`; omit `--endpoint` to use this default, or pass `--endpoint <url>` to override).

If `ncf-bench` is not installed globally, replace `ncf-bench` with:

```bash
dotnet run --project src/NightCodeForge.Benchmark.Cli -- <command and flags>
```

### 1. Single Model Run

```bash
ncf-bench run \
  --dataset benchmarks/datasets/v1-code-review.jsonl \
  --provider ollama-router \
  --endpoint http://localhost:11434 \
  --models qwen3-coder:30b \
  --out benchmark-results/v1-cr-qwen3
```

### 2. Multi-Model Sweep (Comma-Separated `--models`)

Pass multiple model names in `--models` alongside optional `--judge-model`, `--filter`, `--limit`, `--concurrency`, and `--resume` flags:

```bash
ncf-bench run \
  --dataset benchmarks/datasets/v1-code-review.jsonl \
  --provider ollama-router \
  --endpoint http://localhost:11434 \
  --models qwen3-coder:30b,qwen2.5-coder:32b,deepseek-coder-v2:16b \
  --judge-model qwen3:32b \
  --judge-provider ollama-router \
  --judge-endpoint http://localhost:11434 \
  --concurrency 1 \
  --out benchmark-results/v1-cr-sweep

# Resume an interrupted run without re-running completed (candidate, instance) pairs:
ncf-bench run \
  --dataset benchmarks/datasets/v1-code-review.jsonl \
  --provider ollama-router \
  --endpoint http://localhost:11434 \
  --models qwen3-coder:30b,qwen2.5-coder:32b,deepseek-coder-v2:16b \
  --resume benchmark-results/v1-cr-sweep

# Subset quick check by instance ID or limit:
ncf-bench run \
  --dataset benchmarks/datasets/v1-task-review.jsonl \
  --provider ollama-router \
  --endpoint http://localhost:11434 \
  --models qwen3-coder:30b \
  --filter ncf-tr-csharp-001,ncf-tr-csharp-003 \
  --limit 2
```

### 3. Multi-Candidate Sweep with `--config candidates.json`

Use `--config` instead of `--models` when comparing models with distinct `thinkingEffort`, `contextWindowTokens`, `routingTarget` (`auto` | `local` | `remote`), or `enableStackSkills` settings:

```json
{
  "candidates": [
    {
      "candidateId": "qwen3-coder-30b-skills",
      "displayName": "Qwen3 Coder 30B (Skills On)",
      "modelName": "qwen3-coder:30b",
      "thinkingEffort": "medium",
      "contextWindowTokens": 65536,
      "routingTarget": "auto",
      "enableStackSkills": true
    },
    {
      "candidateId": "qwen3-coder-30b-noskills",
      "displayName": "Qwen3 Coder 30B (Skills Off)",
      "modelName": "qwen3-coder:30b",
      "thinkingEffort": "medium",
      "contextWindowTokens": 65536,
      "routingTarget": "remote",
      "enableStackSkills": false
    },
    {
      "candidateId": "deepseek-v2-16b-local",
      "displayName": "DeepSeek Coder V2 16B (Local)",
      "modelName": "deepseek-coder-v2:16b",
      "thinkingEffort": "low",
      "contextWindowTokens": 32768,
      "routingTarget": "local",
      "enableStackSkills": true
    }
  ]
}
```

Launch the sweep using `--config`:

```bash
ncf-bench run \
  --dataset ~/.nightcodeforge/benchmarks/datasets/v1-smoke-csharp.jsonl \
  --provider ollama-router \
  --endpoint http://localhost:11434 \
  --config candidates.json \
  --out benchmark-results/v1-smoke-csharp
```

### 4. Comparing Benchmark Reports

```bash
# Single run summary
ncf-bench report benchmark-results/v1-cr-sweep

# Cross-run / cross-branch regression comparison against a baseline
ncf-bench report \
  benchmark-results/v1-cr-baseline \
  benchmark-results/v1-cr-candidate \
  --baseline benchmark-results/v1-cr-baseline \
  --format markdown
```

## Running Benchmarks with OpenRouter (Free Models)

Pass `--provider openrouter` (which defaults `--endpoint` to `https://openrouter.ai/api/v1`) and set `OPENROUTER_API_KEY` (or `NCF_BENCHMARK_API_KEY` / `OPENAI_API_KEY`) before launching a run.

A curated manifest of current `:free` tool-calling models is maintained at `benchmarks/candidates/openrouter-free.candidates.json`.

```powershell
# Set your API key once in the current PowerShell session
$env:OPENROUTER_API_KEY = "sk-or-v1-..."

# 1-instance smoke check against a single free model
.\benchmarks\run-benchmark.ps1 `
  -Provider openrouter `
  -Models "particle-ai/particle-1:free" `
  -Limit 1 `
  -CleanContainers

# Multi-candidate sweep across curated OpenRouter :free models
.\benchmarks\run-benchmark.ps1 `
  -Provider openrouter `
  -Config .\benchmarks\candidates\openrouter-free.candidates.json `
  -Suite v1-smoke `
  -Concurrency 1 `
  -CleanContainers
```

Free-tier caveats:
- Keep `-Concurrency 1` (OpenRouter free endpoints enforce ~20 RPM and 50–1,000 RPD rate limits depending on account credit balance; `ncf-bench` automatically retries HTTP `429` with `Retry-After` backoff).
- Use `-Resume <out-dir>` (or `--resume <out-dir>`) to continue interrupted or rate-limited sweeps without re-running already-completed `(candidate, instance)` pairs.
- Free `:free` models may be rotated or retired by upstream providers; inspect `https://openrouter.ai/api/v1/models` if a model ID returns HTTP 404.

## Running on Ubuntu Server (Linux)

For multi-day unattended sweeps against a local Ollama instance on Ubuntu Server, native bash scripts are provided alongside the PowerShell wrappers:

```bash
# 1. One-time server provisioning (Docker, .NET 8/10 SDKs, rustup, companion tools, base images)
./benchmarks/setup-ubuntu.sh
# Reconnect SSH (or run `newgrp docker`) if your user was just added to the docker group.

# 2. Materialize datasets directly on the server (downloads & caches upstream HuggingFace sources, or scp v1-*.jsonl from your workstation)
./benchmarks/build-datasets.sh

# 2b. Provide build-time SixLabors license (or OPENROUTER_API_KEY) in ~/.config/ncf-bench/env (sourced automatically by the .sh scripts)
install -d -m 700 ~/.config/ncf-bench
printf 'export SixLaborsLicenseKey=%q\n' "$SixLaborsLicenseKey" > ~/.config/ncf-bench/env
chmod 600 ~/.config/ncf-bench/env

# 3. Validate golden patches
./benchmarks/validate-golden.sh --suite v1-smoke --clean-containers

# 4. Run benchmarks inside tmux against local Ollama (http://localhost:11434)
tmux new -s bench
./benchmarks/run-benchmark.sh --provider ollama --models "Flint:latest" --suite v1-full --clean-containers

# Resume an interrupted run
./benchmarks/run-benchmark.sh --provider ollama --models "Flint:latest" --suite v1-full --resume ~/.nightcodeforge/benchmarks/results/v1-full-Flint-latest-<timestamp> --clean-containers

# Update NightCodeForge on the server (pulls latest, rebuilds CLI, auto-rebuilds datasets on manifest changes, refreshes aged Docker images)
./benchmarks/update-server.sh
```


