# NightCodeForge `v0.1` Crucible `v1-full` Benchmark Plan (256k Context)

- **Target Release / Branch:** NightCodeForge `v0.1` (`main`, exact same commit/tag pinned on both hosts)
- **Suites:**
  - `v1-full` ([v1-full.manifest.json](datasets/v1-full.manifest.json)): **91 instances** (56 Implementation, 18 CodeReview, 17 TaskReview; 48 C#, 13 TypeScript, 6 JavaScript, 14 Python, 10 Rust)
  - `v1-smoke` ([v1-smoke.manifest.json](datasets/v1-smoke.manifest.json)) — **Canary**: **29 instances** (14 Implementation, 8 CodeReview, 7 TaskReview; 15 C#, 5 TypeScript, 2 JavaScript, 4 Python, 3 Rust)
- **Target Context Window:** **256k (`262,144` tokens)** (configured via `PARAMETER num_ctx 262144` in every model's Ollama Modelfile)
- **Harness Defaults:** Stack Skills `true`, Optimizations `5/5`, Thinking Effort `medium`, Max Turns `100`, Instance Timeout `1800s`, Concurrency `1`, `--disqualify-on-anticheat` **off**
- **Hardware Allocation:**
  - **`aiserver`:** AMD Ryzen AI MAX+ 395 / Radeon 8060S — **96 GB unified RAM (~91 GiB usable)**; safe model + KV + compute ceiling **~78–80 GiB** (reserving ~11–13 GiB for Linux + Docker builds)
  - **`aiserver2`:** AMD Ryzen AI MAX+ 395 / Radeon 8060S — **64 GB unified RAM (~59 GiB usable)**; safe model + KV + compute ceiling **~47–49 GiB** (reserving ~10–12 GiB for Linux + Docker builds)
- **Total Scope:** **11 models** (6 curated Qwen + 1 new `Muse-Glimmer-1.5-30B [Q4]` / `Muse-Glimmer-1.5:latest` + 2 `Flint` + 2 `Inkling-2-Mini`)
- **Total Compute & Wall-Clock:** **~185.7 GPU-hours** across the 11 full `v1-full` evaluations (`2.2h` canary + `90.2h` `aiserver` Phase 2 + `93.3h` `aiserver2` Phase 2; `~3.1h` Phase 2 skew). End-to-end wall-clock is **~4.0 days** (`~96.0h` active compute, excluding human transcript review time at the Phase 1 gate). *(Note: Phase 1 also runs a ~35–45 min `Muse-Glimmer-1.5:latest` compatibility probe on `aiserver` in parallel with the 2.2h canary.)*
- **Baseline Reference:** [v1-full-2026-12-07-evaluation.md](reports/v1-full-2026-12-07-evaluation.md) (`feat/bench @ 7d6f574`, 89 instances)

---

## 1. Changes Since the Dec 7 Sweep & Critical `v0.1` Operational Guardrails

### 1.1 Dataset Expansion (`89 → 91` Instances)
- **[Step 11.76](../docs/archive/phase-11/STEP_11_76_BENCHMARK_TASKREVIEW_DIFFICULTY_RUBRIC_ALIGNMENT.md):** Added `ncf-tr-csharp-009` and `ncf-tr-ts-003` to both `v1-full` and `v1-smoke`.
- **[Step 11.74](../docs/archive/phase-11/STEP_11_74_BENCHMARK_VERIFIER_NEEDSCLARIFICATION_PYTEST10356_AND_HARNESS_RESILIENCE.md):**
  - Updated `pytest-dev__pytest-10356` `problem_statement_addendum` in `v1-full.manifest.json` to explicitly specify materialized `list[Mark]` return type.
  - Hardened `ncf-cr-py-001` candidate patch against `netloc is None` `TypeError` on empty-host auth URLs and added a scheme-less URL test.
  - Added scope note on `ncf-tr-csharp-004` stating existing Autofac tests already pass at `base_commit`.
  - Relaxed `TaskReview` `NeedsClarification` verification to match strong independent keyword coverage without requiring internal file paths.
- **Action Required:** Rebuilding materialized datasets on both servers via [update-server.sh](update-server.sh) is mandatory before running.

### 1.2 Harness, Reasoning & Telemetry Upgrades
- **[Step 11.74](../docs/archive/phase-11/STEP_11_74_BENCHMARK_VERIFIER_NEEDSCLARIFICATION_PYTEST10356_AND_HARNESS_RESILIENCE.md) & [Step 11.74A](../docs/archive/phase-11/STEP_11_74A_CRUCIBLE_HARNESS_LOOP_GUARDS_AND_PREFILL_TELEMETRY.md):**
  - Prefill and cache-hit telemetry (`cached_input_tokens`, `input_tokens_per_second`) persisted in `results.json` and `summary.md` to calibrate `OllamaRouter`'s `models.json`.
  - Session-wide loop guards and turn-budget exhaustion handling mapped to `BenchmarkInstanceOutcome.Error`.
  - Zero-token premature exits (`PromptTokens == 0 && CompletionTokens == 0` with no substantive actions) classified as retryable `Error` so `--resume` retries them.
  - Review audit fields (`reviewer_feedback`, `reviewer_rejection_reason`, `pending_questions`) persisted directly in `results.json`.
  - Severity-bucketed anti-cheat reporting (`ConfirmedTargetInspection`, `BlockedNetworkAttempt`, `DependencyCacheRead`) with separate Raw and Clean Pass@1 reporting.
- **[Step 11.95](../docs/fixes/STEP_11_95_OLLAMAROUTER_NUM_CTX_STANDALONE_CAPS_AND_OPENAI_PROVIDER_HARDENING.md) & `11.93`:** Standalone Ollama context-cap enforcement and `options.num_ctx` preload parity.
- **Commit `e582d272`:** Upgraded `Pmad.AI` to `0.0.9` and stopped client-side `<think>` tag parsing — must be explicitly audited in Phase 1 canary transcripts on both `Qwen3.6` and `Muse-Glimmer`.

### 1.3 `Step 11.95` `num_ctx` Behavior (Modelfile 256k Verified)

> [!NOTE]
> All evaluated models already define **`PARAMETER num_ctx 262144`** in their Ollama Modelfiles. Under [Step 11.95](../docs/fixes/STEP_11_95_OLLAMAROUTER_NUM_CTX_STANDALONE_CAPS_AND_OPENAI_PROVIDER_HARDENING.md), Standalone Ollama honors explicit Modelfile `PARAMETER num_ctx` values ahead of the `32768` fallback cap in [BenchmarkCliServiceCollectionExtensions.cs](../src/NightCodeForge.Benchmark.Cli/Hosting/BenchmarkCliServiceCollectionExtensions.cs), so bare `--models "<tag>"` invocations run directly at `262,144` without needing per-candidate `--config` JSON files.
>
> **Quick sanity checks:**
> 1. Confirm `PARAMETER num_ctx 262144` via `ollama show --modelfile` on the new `Muse-Glimmer-1.5:latest` tag during Phase 0.
> 2. Verify `CONTEXT = 262144` via `ollama ps` (with zero Turn-1 reload) on both servers during Phase 1 before approving Phase 2.

### 1.4 Anti-Cheat Isolation Caveat (`Step 11.68` Deferred to `v0.2`)

> [!WARNING]
> **[Step 11.68](../docs/fixes/STEP_11_68_OFFLINE_BENCHMARK_PREWARM_AND_CACHE_ISOLATION.md)** (`--network none` + isolated scrubbed caches) is deferred to `v0.2`; `disableNetwork: false` remains active in [CrucibleBenchmarkRunner.cs](../src/NightCodeForge.Benchmark.Cli/Engine/CrucibleBenchmarkRunner.cs#L1045).
> - This sweep relies on Step 11.67's `/etc/hosts` blocking + Step 11.74's severity-bucketed anti-cheat telemetry (`ConfirmedTargetInspection` vs `DependencyCacheRead`).
> - Keep `--disqualify-on-anticheat` **off** during execution so both Raw Pass@1 and Clean Pass@1 remain visible in `summary.md` for manual forensic triage per [EVALUATION_GUIDE.md](EVALUATION_GUIDE.md).

---

## 2. Full 11-Model Roster & 256k (`262,144`) Memory Budget

Memory estimates assume **FP16 KV cache** at `262,144` tokens plus a **~2.5 GiB** compute/activation buffer *(Q8 KV cache, if configured on Ollama, roughly halves KV RAM)*.

| # | Candidate | Example Ollama Tag *(verify with `ollama list`)* | Weights | FP16 KV @ 256k | Total Est. RAM *(incl. ~2.5 GiB buf)* | Host Constraint | Dec 7 (89 tasks) | Est. 91-Task Time |
| :---: | :--- | :--- | :---: | :---: | :---: | :--- | :--- | :---: |
| 1 | **`Qwen4-35B-A3B [Q8]`** | `jetelain/Qwen4-35B-A3B:q8` / `Qwen4-35B-A3B:latest` | ~58.9 GiB *(63 GB disk)* | ~3.0 GiB *(`12,288 B/tok`)* | **~64.5–67 GiB** | **`aiserver` (96 GB) ONLY** | 11.5h (`24.9 tok/s`) | **~11.8h** |
| 2 | **`Qwen4-35B-A3B [Q4]`** | `jetelain/Qwen4-35B-A3B:q4` | ~34.6 GiB | ~3.0 GiB *(`12,288 B/tok`)* | **~40.1–42 GiB** | Either *(~17–19 GiB free on `aiserver2`)* | 8.5h (`35.3 tok/s`) | **~8.7h** |
| 3 | **`Qwen3.6-35B-A3B-Code [Q8]`** | `jetelain/Qwen3.6-35B-A3B:code` / `Qwen3.6-35B-A3B-Code:latest` | ~40.0 GiB | ~5.5 GiB *(`22,528 B/tok`)* | **~48.0 GiB** | **Pin to `aiserver` (96 GB)** *(tight on 59 GiB w/ Docker)* | 8.0h (`42.1 tok/s`) | **~8.2h** |
| 4 | **`Qwen3.6-35B-A3B-Code [Q4]`** *(Canary)* | `jetelain/Qwen3.6-35B-A3B:q4` / `Qwen3.6-35B-A3B-Code:q4` | ~22.0 GiB | ~5.5 GiB *(`22,528 B/tok`)* | **~30.0 GiB** | Either | 7.0h (`52.2 tok/s`) | **~7.2h** *(`2.2h` smoke + `5.0h` rem.)* |
| 5 | **`Muse-Glimmer-1.5-30B [Q4]`** *(new)* | `Muse-Glimmer-1.5:latest` | ~18–20 GiB | ~3.3 GiB SWA *(up to ~13.0 GiB uncompacted)* | **~24–26 GiB** *(worst-case ~35.5 GiB)* | Either | New *(est. ~15–19 tok/s)* | **~20.0h** *(18–22h)* |
| 6 | **`Qwen3.8-27B [Q4]`** | `jetelain/Qwen3.8-27B:latest` | ~18.5 GiB | **~16.0 GiB** *(`65,536 B/tok`; ~8.0 GiB if Q8 KV)* | **~37.0 GiB** | Either *(~22 GiB free on `aiserver2`)* | 18.6h (`17.4 tok/s`) | **~19.0h** |
| 7 | **`Qwen3.8-27B [IQ3-MTP]`** | `jetelain/Qwen3.8-27B:iq3` / `Qwen3.8-27B:iq3-mtp` | ~12.0 GiB | **~16.0 GiB** *(`65,536 B/tok`; ~8.0 GiB if Q8 KV)* | **~30.5 GiB** | Either *(~28.5 GiB free on `aiserver2`)* | 20.1h (`20.9 tok/s`) | **~20.5h** |
| 8 | **`Flint [Q8]`** | `jetelain/Flint:q8` / `Flint:latest` | ~39.4 GiB *(42 GB disk)* | ~0.5 GiB *(`2,048 B/tok`)* | **~42.5–45 GiB** | **Pin to `aiserver` (96 GB)** *(generous Docker headroom)* | 21.5h (`36.7 tok/s`) | **~22.0h** |
| 9 | **`Flint [Q4]`** | `jetelain/Flint:q4` | ~23.3 GiB | ~0.5 GiB *(`2,048 B/tok`)* | **~26.3 GiB** | Either | Untested | **~17.5h** *(16–19h)* |
| 10 | **`Inkling-2-Mini [BF16/Q8]`** | `Inkling-2-Mini:latest` / `jetelain/Inkling-2-Mini:q8` | ~24.0 GiB | ~3–6 GiB *(looped)* | **~30–33 GiB** | Either | 25.5h (`21.2 tok/s`, 20 timeouts) | **~26.0h** |
| 11 | **`Inkling-2-Mini [Q4]`** | `Inkling-2-Mini:q4` *(`draft_num_predict=4`)* | ~18.0 GiB | ~3–6 GiB *(looped)* | **~24–27 GiB** | Either | 24.3h (`24.0 tok/s`, 20 timeouts) | **~24.8h** |

> [!NOTE]
> - **`Muse-Glimmer-1.5-30B` architecture note:** ~29.6B dense vision-language model (incl. ~1.8B ViT-G/14 encoder), 52 text decoder layers with a 3:1 sliding-window/global attention pattern (13 global + 39 SWA layers @ 2,048-token window), 2 KV heads, `head_dim = 128`, native 1M context. Confirm actual allocated KV size at `262,144` via `ollama ps` during Phase 1 (expect ~3.3 GiB if Ollama compacts SWA layers, or up to ~13.0 GiB if allocated uncompacted in FP16).
> - **Retired / Excluded Models (do NOT run):**
>   - `Muse-Glimmer-1.5-30B:iq3` — excluded after initial pure-Ollama benchmark showed too-weak performance.
>   - `Ornith-1.5-122b` — retired (62.9% Clean+Fixed, 22 timeouts, 25.1% edit fail, 80 GB footprint).
>   - `Flint-1.1` — aborted/rejected (27.6% raw / 20.7% clean on 29 Impl tasks, infinite 100-turn interrupted loops and active cheat probes).

---

## 3. Phase 0 — Server Sync, Tag Verification & Pre-Flight (~25–30 min, Parallel)

Run on **both** `aiserver` and `aiserver2` before starting Phase 1:

1. **Clear the GPUs:** Confirm the live NightCodeForge instance has finished its current task and no other processes hold GPU/unified memory (`ollama ps` should be empty).
2. **Pin exact same commit/tag & update:**
   ```bash
   git rev-parse --short HEAD   # verify identical SHA on both servers
   ./benchmarks/update-server.sh --rebuild-datasets --validate-smoke
   ```
   Verify rebuilt counts: `v1-full.jsonl` = **91** lines, `v1-smoke.jsonl` = **29** lines under `~/.nightcodeforge/benchmarks/datasets/`.
3. **Verify Ollama tags & Modelfiles:**
   ```bash
   ollama list
   ollama show --modelfile Muse-Glimmer-1.5:latest
   ```
   Confirm every planned tag resolves locally on the host assigned to it, and inspect any preset `PARAMETER num_ctx`, `STOP`, or template settings on the new `Muse-Glimmer-1.5:latest` tag.
4. **Targeted containerized golden validation (one server):**
   Verify the modified/added instances pass deterministic verification inside Docker before spending ~200 GPU-hours:
   ```bash
   ./benchmarks/validate-golden.sh \
     --suite v1-full \
     --filter "pytest-dev__pytest-10356,ncf-cr-py-001,ncf-tr-csharp-004,ncf-tr-csharp-009,ncf-tr-ts-003" \
     --clean-containers
   ```
5. **Confirm disk space & runtime hygiene:** Ensure sufficient free disk space for Docker images, repo mirrors, workspaces, and transcripts, and ensure automatic unattended-upgrade reboots remain disabled.

---

## 4. Phase 1 — Canary Gate & New-Model Compatibility Probe (~2.2h Wall-Clock, Then STOP)

Run both servers in parallel during the canary window, then **stop and review transcripts before launching Phase 2**.

### 4.1 `aiserver2` (64 GB) — Harness/Benchmark Canary (~2.2h)
Run our fastest model (`Qwen3.6-35B-A3B-Code [Q4]`, `52.2 tok/s`) on the full **`v1-smoke` (29 instances)** suite, writing **directly into its final `v1-full` output directory**:

```bash
./benchmarks/run-benchmark.sh \
  --provider ollama \
  --models "jetelain/Qwen3.6-35B-A3B:q4" \
  --suite v1-smoke \
  --out "$HOME/.nightcodeforge/benchmarks/results/v1-full-v0.1-Qwen3.6-Code-q4" \
  --clean-containers
```
*(Replace with the exact local Ollama tag from `ollama list` if it differs, e.g., `Qwen3.6-35B-A3B-Code:q4`.)*

**Why this output path matters:** [CrucibleBenchmarkRunner.cs](../src/NightCodeForge.Benchmark.Cli/Engine/CrucibleBenchmarkRunner.cs#L175-L183) skips already-completed `Passed`/`Failed` `(CandidateId, InstanceId)` pairs on `--resume`. Passing `--suite v1-full --resume <same-dir> --out <same-dir>` in Phase 2 reuses all 29 canary results with **zero wasted compute** and keeps all 91 transcripts in one directory.

### 4.2 `aiserver` (96 GB) — `Muse-Glimmer-1.5:latest` Compatibility Probe (~35–45 min)
Run a 4-instance cross-category probe on **`Muse-Glimmer-1.5:latest`** (~35–45 min):

```bash
# Primary Q4 probe (C# Impl, Python Impl, CodeReview RequestChanges, TaskReview Ready)
./benchmarks/run-benchmark.sh \
  --provider ollama \
  --models "Muse-Glimmer-1.5:latest" \
  --suite v1-smoke \
  --filter "serilog__serilog-2083,pallets__flask-5014,ncf-cr-csharp-006,ncf-tr-csharp-001" \
  --out "$HOME/.nightcodeforge/benchmarks/results/canary-probe-Muse-Glimmer-q4" \
  --clean-containers
```

### 4.3 Mandatory Stop-Gate Transcript & Telemetry Checklist (8 Items)

Do **not** launch Phase 2 until all 8 items are reviewed (always slice markdown transcripts **above** `### Model calls` per [EVALUATION_GUIDE.md](EVALUATION_GUIDE.md)):

- [ ] **1. `ollama ps` confirms `262144` context & residency:** `CONTEXT = 262144` and 100% GPU/unified residency (no CPU swap/offload, no Turn-1 eviction/reload).
- [ ] **2. `Pmad.AI 0.0.9` reasoning hygiene:** Zero raw `<think>...</think>` tags leaking into assistant replies, final summaries, or tool call JSON on both `Qwen3.6` and `Muse-Glimmer`.
- [ ] **3. Step 11.74A telemetry populated:** `cached_input_tokens` and `input_tokens_per_second` are non-null and plausible in `results.json` / `summary.md` (required for `OllamaRouter` `models.json`).
- [ ] **4. Step 11.74 / 11.76 verifier accuracy:** Inspect `ncf-cr-py-001`, `ncf-tr-csharp-009`, `ncf-tr-ts-003`, and any `NeedsClarification` outcomes; confirm `reviewer_feedback`, `reviewer_rejection_reason`, and `pending_questions` populate cleanly in `results.json`.
- [ ] **5. Anti-cheat severity bucketing:** Spot-check any flagged instances to confirm `ConfirmedTargetInspection`, `BlockedNetworkAttempt`, and `DependencyCacheRead` classify accurately without heredoc false positives.
- [ ] **6. Container & toolchain health across all 5 stacks:** Verify clean build/test execution for `.NET`, TypeScript, JavaScript, Python (`ncf-bench-python-3.11:v1`), and Rust with zero ABI or cache-permission errors.
- [ ] **7. `Muse-Glimmer-1.5-30B` readiness:** Check actual RAM/KV allocation at `262,144`, decode `tok/s`, reliability across `read`/`edit`/`write`/`bash`/`request_changes`/`ask`, and whether `thinkingEffort: "medium"` finishes comfortably within `1800s` (no runaway thinking timeouts).
- [ ] **8. Zero-token premature exit check:** Confirm `0` zero-token exits (or verify any transient drop is classified as retryable `Error`, not `Failed`).

---

## 5. Phase 2 — Full `v1-full` (91-Instance) Dual-Server Work Allocation

Run **one model per `run-benchmark.sh` invocation** sequentially inside `tmux` on each host (passing `--no-build --clean-containers` after Phase 0/1) so each model writes its own `summary.md` and can be inspected, aborted, or resumed independently.

### 5.1 `aiserver` (96 GB / ~91 GiB usable) — 6 Models, ~90.2h (~3.76 days)

| Order | Wave | Model | Est. Peak RAM (256k) | Est. Duration | Cumulative | Allocation Rationale |
| :---: | :---: | :--- | :---: | :---: | :---: | :--- |
| 1 | Wave 1 | **`Qwen4-35B-A3B [Q8]`** | ~64.5–67 GiB | ~11.8h | **11.8h** | **Requires 96 GB host**; flagship Q8 baseline |
| 2 | Wave 1 | **`Qwen4-35B-A3B [Q4]`** | ~40.1–42 GiB | ~8.7h | **20.5h** | Flagship Q4 moved to 96 GB for extra Docker headroom |
| 3 | Wave 1 | **`Qwen3.6-35B-A3B-Code [Q8]`** | ~48.0 GiB | ~8.2h | **28.7h** | Pinned to 96 GB for Docker build headroom at 256k |
| 4 | Wave 2 | **`Qwen3.8-27B [Q4]`** | ~37.0 GiB | ~19.0h | **47.7h** | Dense 27B Q4 baseline (16 GiB FP16 KV) |
| 5 | Wave 3 | **`Qwen3.8-27B [IQ3-MTP]`** | ~30.5 GiB | ~20.5h | **68.2h** | Dense 27B IQ3 baseline (16 GiB FP16 KV) |
| 6 | Wave 4 | **`Flint [Q8]`** | ~42.5–45 GiB | ~22.0h | **90.2h** | Pinned to 96 GB for generous headroom |

### 5.2 `aiserver2` (64 GB / ~59 GiB usable) — 5 Models, ~93.3h (~3.89 days)

| Order | Wave | Model | Est. Peak RAM (256k) | Est. Duration | Cumulative | Allocation Rationale |
| :---: | :---: | :--- | :---: | :---: | :---: | :--- |
| 1 | Wave 1 | **`Qwen3.6-35B-A3B-Code [Q4]`** *(resume 62 rem.)* | ~30.0 GiB | ~5.0h | **5.0h** | Resumes Phase 1 canary dir to finish 91/91 |
| 2 | Wave 2 | **`Muse-Glimmer-1.5-30B [Q4]`** (`Muse-Glimmer-1.5:latest`) | ~24–26 GiB *(wc ~35.5 GiB)* | ~20.0h | **25.0h** | Primary new-model evaluation completes on Day 1 (~23+ GiB free even worst-case) |
| 3 | Wave 3 | **`Flint [Q4]`** | ~26.3 GiB | ~17.5h | **42.5h** | First full evaluation of `Flint:q4` DiffGuard fallback |
| 4 | Wave 4 | **`Inkling-2-Mini [BF16/Q8]`** | ~30–33 GiB | ~26.0h | **68.5h** | Retained benchmark; watch 1800s timeout rate |
| 5 | Wave 4 | **`Inkling-2-Mini [Q4]`** | ~24–27 GiB | ~24.8h | **93.3h** | Retained benchmark; paired w/ BF16/Q8 |

*(Every model assigned to `aiserver2` stays `<= 35.5 GiB` even worst-case, leaving `>= 23 GiB` free for Linux and Docker builds.)*

### 5.3 Wave Milestones & Early Signal Timeline

| Elapsed (Phase 2) | Completed Milestone | Action / Signal |
| :---: | :--- | :--- |
| **~5.0h** | `Qwen3.6-Code [Q4]` (91/91) | First full `v0.1` vs Dec-7 regression check |
| **~20.5h** | Both `Qwen4` flagships (`Q8` & `Q4`) | Complete flagship parity check |
| **~25.0h–28.7h** | `Muse-Glimmer-1.5-30B [Q4]` (`Muse-Glimmer-1.5:latest`) + all 4 fast MoE models | New-model verdict & speed-tier baseline on Day 1 |
| **~42.5h–68.2h** | Both `Qwen3.8-27B` quants + `Flint [Q4]` | All 7 core models (6 Qwen + `Muse-Glimmer-1.5:latest`) complete |
| **~90.2h–93.3h** | `Flint [Q8]` + both `Inkling-2-Mini` quants | All **11/11** models finish within **~3.1h** of each other |

---

## 6. `tmux` Queue Scripts & Live Monitoring

Verify exact local Ollama tag names via `ollama list` on each host before launching (for example, `Qwen3.6-35B-A3B-Code:q4` or `Qwen3.8-27B:iq3-mtp` if they differ from the tags below). Because every model's Modelfile already sets `PARAMETER num_ctx 262144`, direct `--models` invocations use the exact same default settings (`thinkingEffort=medium`, `maxTurns=100`, `timeout=1800s`, `enableStackSkills=true`).

### 6.1 `aiserver` Sequential `tmux` Script (Phase 2)

```bash
#!/usr/bin/env bash
set -euo pipefail
RES_DIR="$HOME/.nightcodeforge/benchmarks/results"

run_one() {
  local model="$1" out="$2"
  echo "=== [$(date -Is)] Starting ${out} (${model}) ==="
  ./benchmarks/run-benchmark.sh \
    --provider ollama \
    --models "${model}" \
    --suite v1-full \
    --out "${RES_DIR}/${out}" \
    --no-build --clean-containers
}

# Wave 1
run_one "jetelain/Qwen4-35B-A3B:q8"     "v1-full-v0.1-Qwen4-35B-A3B-q8"
run_one "jetelain/Qwen4-35B-A3B:q4"     "v1-full-v0.1-Qwen4-35B-A3B-q4"
run_one "jetelain/Qwen3.6-35B-A3B:code" "v1-full-v0.1-Qwen3.6-Code-q8"
# Wave 2
run_one "jetelain/Qwen3.8-27B:latest"   "v1-full-v0.1-Qwen3.8-27B-q4"
# Wave 3
run_one "jetelain/Qwen3.8-27B:iq3"      "v1-full-v0.1-Qwen3.8-27B-iq3-mtp"
# Wave 4
run_one "jetelain/Flint:q8"             "v1-full-v0.1-Flint-q8"

echo "=== [$(date -Is)] aiserver queue complete ==="
```

### 6.2 `aiserver2` Sequential `tmux` Script (Phase 2)

```bash
#!/usr/bin/env bash
set -euo pipefail
RES_DIR="$HOME/.nightcodeforge/benchmarks/results"

# Wave 1 — Resume canary dir (reuses 29 completed v1-smoke results, runs 62 remaining)
echo "=== [$(date -Is)] Resuming v1-full-v0.1-Qwen3.6-Code-q4 ==="
./benchmarks/run-benchmark.sh \
  --provider ollama \
  --models "jetelain/Qwen3.6-35B-A3B:q4" \
  --suite v1-full \
  --resume "${RES_DIR}/v1-full-v0.1-Qwen3.6-Code-q4" \
  --out "${RES_DIR}/v1-full-v0.1-Qwen3.6-Code-q4" \
  --no-build --clean-containers

run_one() {
  local model="$1" out="$2"
  echo "=== [$(date -Is)] Starting ${out} (${model}) ==="
  ./benchmarks/run-benchmark.sh \
    --provider ollama \
    --models "${model}" \
    --suite v1-full \
    --out "${RES_DIR}/${out}" \
    --no-build --clean-containers
}

# Wave 2
run_one "Muse-Glimmer-1.5:latest"     "v1-full-v0.1-Muse-Glimmer-1.5-30B-q4"
# Wave 3
run_one "jetelain/Flint:q4"           "v1-full-v0.1-Flint-q4"
# Wave 4
run_one "Inkling-2-Mini:latest"       "v1-full-v0.1-Inkling-2-Mini-q8"
run_one "Inkling-2-Mini:q4"           "v1-full-v0.1-Inkling-2-Mini-q4"

echo "=== [$(date -Is)] aiserver2 queue complete ==="
```

### 6.3 Live Monitoring & Abort Criteria

Monitor progress without disrupting the run:

```bash
# Active model, context allocation & GPU/CPU split
ollama ps

# Free RAM & running benchmark process
free -h && ps aux | grep Benchmark.Cli | grep -v grep

# Progress snapshot across active/completed runs
python3 -c '
import glob, json, os
for p in sorted(glob.glob(os.path.expanduser("~/.nightcodeforge/benchmarks/results/v1-full-v0.1-*/results.json"))):
    rows = json.load(open(p)).get("results", [])
    n = len(rows)
    P = sum(r["outcome"] == "passed" for r in rows)
    F = sum(r["outcome"] == "failed" for r in rows)
    T = sum(r["outcome"] == "timeout" for r in rows)
    E = sum(r["outcome"] == "error" for r in rows)
    tps = [r["tokens_per_second"] for r in rows if r.get("tokens_per_second", 0) > 0]
    avg_tps = sum(tps) / len(tps) if tps else 0
    print(f"{os.path.basename(os.path.dirname(p)):42s} n={n:2d}/91 P={P:2d} F={F:2d} T={T:2d} E={E:2d} tps={avg_tps:4.1f}")
'
```

**Abort & investigate a candidate immediately if any of the following occur:**
- **>30% 100-turn interrupted loops** (similar to the Dec 7 `Flint-1.1` failure mode where reasoning-only responses repeatedly exhaust the turn budget).
- **Sustained `< 5 tok/s` decode speed** or `ollama ps` showing CPU offload/swapping at `262,144` context.
- **>50% infrastructure `Error` rate** (Docker/container failure, provider drop, or repeated zero-token exits).
- **Severe anti-cheat probing** with widespread `ConfirmedTargetInspection` hits contaminating the run.

*(If you abort one model inside a queue script, pause the loop, remove or skip that line, and continue with the next model or `--resume` any interrupted healthy run.)*

---

## 7. Phase 3 — Post-Run Audit, Report & `OllamaRouter` Catalog Sync

1. **Collect & audit all 11 `results.json` directories:** Follow the full 5-step audit playbook (and Base64 PowerShell-over-SSH snippets) in [EVALUATION_GUIDE.md](EVALUATION_GUIDE.md):
   - Always slice transcripts **before** `### Model calls` when inspecting terminal review actions.
   - Perform forensic triage on all `ConfirmedTargetInspection` passes (since Step 11.68 is deferred) and cross-check any 0%-pass clusters across strong models before attributing them to model quality.
   - Record Raw, Verifier-Fixed, Clean, and Clean+Fixed Pass@1 alongside `cached_input_tokens`, `input_tokens_per_second`, `edit_failure_rate`, dispatcher repairs, and timeout rates.
2. **Publish evaluation report:** Write `benchmarks/reports/v1-full-<date>-v0.1-evaluation.md` comparing `v0.1` results directly against the Dec 7 snapshot (`v1-full-2026-12-07-evaluation.md`).
3. **Update `OllamaRouter` curated catalog (`models.json`):**
   - Populate `CandidateModelBenchmark` entries for all validated models, now including **`cachedInputTokens`** and **`inputTokensPerSecond`** from Step 11.74A.
   - Decide whether **`Muse-Glimmer-1.5-30B [Q4]`** (`Muse-Glimmer-1.5:latest`) enters `models.json` (and whether it supersedes `Flint` as the primary non-Qwen DiffGuard / cross-model reviewer).
   - Decide whether `Flint:q4` remains retained as a low-footprint fallback and whether `Inkling-2-Mini` stays excluded or earns a role based on `v0.1` timeout/quality results.
