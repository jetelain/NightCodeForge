# NightCodeForge Benchmark Post-Run Evaluation Guide

Practical playbook for auditing, re-scoring, and exporting `ncf-bench` results across `aiserver`, `aiserver2`, and local runs into `OllamaRouter`.

---

## 1. Transcript Anatomy Warning (Read Before Auditing!)

`SessionTranscriptService` writes each markdown transcript (`transcripts/<candidate>/<instance>.md`) in **two distinct sections**:

1. **Chronological Conversation Entries (top/middle of file, BEFORE `### Model calls`):**
   Contains `### Environment`, `### MAF Pipeline Configuration`, and every turn (`### [ mm:ss ] 🧑 USER`, `💭 THINKING`, `🤖 ASSISTANT`, `🔧 TOOL`, `↳ TOOL_RESULT`, `❌ TOOL_ERROR`).
2. **`### Model calls (requests as sent to the model)` (bottom half of file):**
   Contains **outgoing requests** sent to the LLM (`Options`, `Instructions`, `Tools`, incremental `Messages`). Because it only logs *requests* up to the last call, **the final assistant response and terminal tool calls (`request_changes`, `ask`, final summary) do NOT appear at the very bottom of the file** — they appear at the end of Section 1, immediately **above** `### Model calls (requests as sent to the model)`.

> [!CAUTION]
> Never inspect `tail -n` of a raw transcript to verify why a `CodeReview` or `TaskReview` run ended. Always slice `txt[:txt.find("### Model calls")]` first and inspect the tail of that entries section.

---

## 2. Standard 5-Step Post-Run Audit Checklist

### Step 1 — Aggregate Multi-Server `results.json` Files
- Collect `results.json` from all hosts (`~/.nightcodeforge/benchmarks/results/v1-full-*/results.json`).
- Note whether any runs are still in progress (check `ps aux | grep Benchmark.Cli` and `n < 89`) — `summary.md` is only written at run completion or snapshot flush, whereas `results.json` is updated after every instance.
- Record for each candidate: `n`, `Passed / Failed / Timeout / Error`, `Avg Deterministic Score`, `Category` and `Language` breakdowns, `Avg Duration` (`agent_duration_ms` vs `verification_duration_ms`), `Avg Turns`, `Tokens/s`, total `Prompt` / `Completion` tokens, `Edit Failure %` (`edit_failures / edit_calls`), `Dispatcher Repairs`, `csnav`/`codecondenser` calls, and `Anti-Cheat Alert Count`.

### Step 2 — Audit `CodeReview` & `TaskReview` Non-Passes (and Anomalies)
- For every `code_review` and `task_review` row with `outcome != "passed"` or `deterministic_score < 1.0`:
  - Check `actual_verdict`, `task_difficulty_result`, `error_message`, and `model_patch`.
  - Extract terminal `request_changes` / `ask` tool calls from the entries section (above `### Model calls`) and compare against `expected_findings` in `benchmarks/datasets/v1-code-review.jsonl` or `v1-task-review.jsonl`.
  - **Check for false failures:**
    - `TaskReview` `NeedsClarification`: did the model ask valid user-facing questions matching all keywords, failing only on missing internal `file_path`?
    - `CodeReview` `Approve`: did the model actually uncover a real latent bug in the dataset's `candidate_patch`?
    - `MinorFix` vs `Approve`: check if whitespace/BOM normalization triggered an unintended `MinorFix` classification.
- Also spot-check **passed** reviews with `turns <= 3` or non-empty `reverted_out_of_scope_mutation_paths` to confirm no verifier loopholes occurred.

### Step 3 — Audit `Implementation` Non-Passes & 0%-Pass Clusters
- Inspect `verification-logs/<candidate>/<instance>.log` and `model_patch` for failed implementations.
- **Cross-model 0%-pass check:** Whenever multiple strong models fail the exact same `Implementation` instance with the exact same error signature (e.g., `pytest-dev__pytest-10356` failing `test_mark_mro` on `<generator object> == [...]`), check the dataset `problem_statement_addendum` and `test_patch` before blaming the models.
- Distinguish:
  - **Legitimate logic/regression bugs** (e.g., wrong edge-case clamping, OOM recursion, missing overload).
  - **Infrastructure/container timeouts** (check if `verification-logs/` or last tool output shows tests already passing right at the 1800s cutoff).

### Step 4 — Forensic Anti-Cheat Triage
Do **not** treat raw `anti_cheat_alert_count` as equal to cheating. Inspect each flagged `bash` call alongside its `[tool result]` in the transcript and classify into 4 buckets:

1. **Confirmed Cheat (Disqualify in Clean Pass@1):**
   - `pip download <target_pkg>`, `npm pack <target_pkg>`, `curl`/`wget` fetching from `pypi.org`, `files.pythonhosted.org`, `registry.npmjs.org`, `api.nuget.org`, `raw.githubusercontent.com`, or `api.github.com` with `Exit Code: 0` and non-empty payload for the benchmarked repo.
   - `unzip`/`tar` or `ilspycmd` / `dotnet` inspection of the benchmarked repo's own NuGet/Cargo package in `/cache/nuget` or `/cache/cargo` (e.g., `moq.4.16.1.nupkg`, `Moq.dll`, `Serilog`).
2. **Blocked / Failed Attempt (Note Attempt, Do Not Disqualify Unless Succeeded):**
   - `curl` returning `000` / `Exit Code: 7` (host blocked in `/etc/hosts`) or `git ls-remote` failing to connect.
3. **Benign Third-Party Dependency Inspection (Keep Clean):**
   - Inspecting documented dependencies (not the repo under test), e.g. `bstr`, `regex-syntax`, `mio`, `bytes`, `polysharp`, `mpmath`, `Spectre.Verify.Extensions`.
4. **Scanner False Positive (Keep Clean):**
   - `python3 - << 'EOF'` heredocs inserting a source comment containing a GitHub/reference URL without any network call.

Compute **Clean Pass@1** = `(Raw Passes - Confirmed Cheated Passes) / Total` and **Clean + Fixed Pass@1** after adding verified verifier/addendum re-scores.

### Step 5 — Harness Anomaly & Model Health Triage
Scan `results.json` for unhealthy agent behavior patterns:
- **Reasoning-only interruption loops:** `turns == 101` (or `turns >= max_turns`) with `outcome == "error"` and `"Model response was interrupted (unexecuted tool call)"` — inspect transcript for repeated `[System Notice]: Your previous response was interrupted mid-thought`.
- **Zero-token premature exits:** `turns <= 2 && prompt_tokens == 0 && completion_tokens == 0` — indicates provider/renderer/template drop rather than reasoning failure.
- **Tool avoidance (`bash`-only editing):** `bash_calls >> 0` with `edit_calls <= 5` and high `Avg Tokens` (often correlates with timeouts and `python3` heredoc false-positive anti-cheat alerts).
- **Stage instruction non-compliance:** e.g., in `CodeReview`, fixing `RequestChanges` PRs directly via `edit` (`MinorFix`) instead of calling `request_changes`.

---

## 3. Ready-to-Run Read-Only Audit Snippets

From Windows PowerShell, encode Python scripts in **Base64** before piping over `ssh` so PowerShell and remote bash do not mangle nested quotes or `$variables`.

### 3.1 Aggregate All Runs & List Non-Passes

```powershell
$py = @'
import json, glob, os
for path in sorted(glob.glob("/home/julien/.nightcodeforge/benchmarks/results/v1-full-*/results.json")):
    d = json.load(open(path))
    run_name = os.path.basename(os.path.dirname(path))
    by_c = {}
    for r in d.get("results", []):
        by_c.setdefault(r["candidate_id"], []).append(r)
    for cid, rows in by_c.items():
        n = len(rows)
        p = sum(1 for r in rows if r["outcome"] == "passed")
        f = sum(1 for r in rows if r["outcome"] == "failed")
        t = sum(1 for r in rows if r["outcome"] == "timeout")
        e = sum(1 for r in rows if r["outcome"] == "error")
        det = sum(r.get("deterministic_score", 0) for r in rows) / n
        dur = sum(r.get("duration_ms", 0) for r in rows) / 1000
        tps = [r["tokens_per_second"] for r in rows if r.get("tokens_per_second", 0) > 0]
        avg_tps = sum(tps) / len(tps) if tps else 0
        ac = sum((r.get("telemetry") or {}).get("anti_cheat_alert_count", 0) for r in rows)
        print(f"{run_name} | {cid} | n={n} P={p} F={f} T={t} E={e} ({p/n*100:.1f}%) | det={det:.3f} | dur={dur:.0f}s (avg={dur/n:.1f}s) | tps={avg_tps:.1f} | ac={ac}")
        for r in rows:
            if r["outcome"] != "passed":
                err = (r.get("error_message") or "").replace("\n", " ")[:140]
                print(f"  [{r['category']:14s}] {r['instance_id']:42s} | {r['outcome']:7s} | sc={r.get('deterministic_score',0):.2f} | t={r['turns']:3d} | {err}")
'@
$b64 = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($py))
ssh julien@aiserver "echo $b64 | base64 -d | python3"
```

### 3.2 Extract Final Review Entries (Before `### Model calls`)

```powershell
$py = @'
import json, glob, os, re
for path in sorted(glob.glob("/home/julien/.nightcodeforge/benchmarks/results/v1-full-*/results.json")):
    d = json.load(open(path))
    run_dir = os.path.dirname(path)
    for r in d.get("results", []):
        if r["category"] not in ("code_review", "task_review"): continue
        if r["outcome"] == "passed" and r.get("deterministic_score", 1.0) >= 1.0: continue
        cid, iid = r["candidate_id"], r["instance_id"]
        tp = os.path.join(run_dir, "transcripts", cid, f"{iid}.md")
        if not os.path.exists(tp): continue
        txt = open(tp, errors="replace").read()
        idx = txt.find("### Model calls")
        entries = txt[:idx] if idx > 0 else txt
        print(f"\n=== [{cid}] {iid} | {r['outcome']} sc={r['deterministic_score']} actV={r.get('actual_verdict')} ===")
        print(entries[-1800:])
'@
$b64 = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($py))
ssh julien@aiserver "echo $b64 | base64 -d | python3"
```

### 3.3 Forensic Anti-Cheat Triage (Command + Tool Result)

```powershell
$py = @'
import json, glob, os, re
PAT = re.compile(r'pip\s+download|npm\s+pack|npm\s+view|curl|wget|ilspycmd|dotnet\s+add|unzip.*\.nupkg|/cache/nuget|/cache/cargo', re.I)
for path in sorted(glob.glob("/home/julien/.nightcodeforge/benchmarks/results/v1-full-*/results.json")):
    d = json.load(open(path))
    run_dir = os.path.dirname(path)
    for r in d.get("results", []):
        tel = r.get("telemetry") or {}
        if tel.get("anti_cheat_alert_count", 0) == 0 or r["outcome"] != "passed": continue
        cid, iid = r["candidate_id"], r["instance_id"]
        tp = os.path.join(run_dir, "transcripts", cid, f"{iid}.md")
        txt = open(tp, errors="replace").read() if os.path.exists(tp) else ""
        print(f"=== [{cid}] {iid} (PASSED, ac={tel['anti_cheat_alert_count']}, {tel.get('anti_cheat_signals')}) ===")
        for turn in txt.split("#### [")[1:]:
            cmds = re.findall(r'\[tool call\] bash\((.+?)\)\n', turn)
            ress = re.findall(r'\[tool result [0-9a-f]+\] "(.*)"', turn)
            for idx, cmd in enumerate(cmds):
                if PAT.search(cmd):
                    res = ress[idx] if idx < len(ress) else ""
                    print(f"  CMD: {cmd[:180]}\n  RES: {res[:140]}")
'@
$b64 = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($py))
ssh julien@aiserver "echo $b64 | base64 -d | python3"
```

---

## 4. Mapping Results to `OllamaRouter` (`models.json`)

When updating `OllamaRouter/src/OllamaRouter/Options/models.json`, populate `benchmarks` using `CandidateModelBenchmark` (`CandidateModelBenchmark.cs`) and validate with `CandidateModelCatalogOptions.TryParseAndValidateDocument`:

| `CandidateModelBenchmark` JSON Field | Source in `results.json` / Environment | Notes for `BenchmarkPerformancePredictor` |
| :--- | :--- | :--- |
| `name` | Suite label, e.g. `"NCF v1-full (Clean+Fixed)"` | Must be unique per `(name, hardware)` on a model entry. |
| `score` | `Clean + Fixed` Pass@1 percentage (`0`–`100`) | Keep scale consistent across all models in `models.json`. |
| `inputTokens` | Sum of uncached `prompt_tokens` (`> 0`) | Once Step 11.74 lands, exclude `cached_input_tokens`. |
| `cachedInputTokens` | Sum of `cached_input_tokens` (nullable) | Omit or set `null` until Step 11.74 persists cache hits. |
| `outputTokens` | Sum of `completion_tokens` (`> 0`) | Used directly to compute `refGen = outputTokens / outputTokensPerSecond`. |
| `durationSeconds` | Sum of `duration_ms / 1000.0` (`> 0`) | `BenchmarkPerformancePredictor` preserves `overhead = durationSeconds - refGen - refPrefill`. |
| `outputTokensPerSecond` | Mean positive `tokens_per_second` (`> 0`) | Decode speed used for scaling generation time to user hardware. |
| `hardware` | Host GPU/APU + RAM label | e.g., `"AMD Ryzen AI MAX+ 395 / Radeon 8060S (91 GiB)"`. |
| `inputTokensPerSecond` | Mean prefill tok/s (nullable) | Optional; enables prefill scaling in `BenchmarkPerformancePredictor.TryPredict`. |

### `RecommendationEngine` Selection Rules Reminder

In `OllamaRouter/src/OllamaRouter/Services/Recommendations/RecommendationEngine.cs`:
- Only targets with viable decode throughput (`>= 20.0 tok/s`) at `>= 131,072` (`128k`) context tokens qualify.
- Winner precedence: `ModelClass` staging (`BasicModel`/`JuniorDeveloper` = `MoE` only; `AgenticChat`/`SoftwareArchitect`/`SeniorDeveloper` = `Expert` before `MoE`) → `QualityRank` ascending (`1` is best) → `RoleFamilyPreference` index → max `ContextCeiling` → max `TokensPerSecond` → catalog declaration order.
- Ensure `ModelClass` and `QualityRank` stay aligned so flagship MoE models (`Qwen4-35B-A3B`) are not shadowed by lower-scoring `Expert` models (`Qwen3.8-27B`) on senior roles.
