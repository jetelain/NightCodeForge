#!/usr/bin/env bash
set -euo pipefail

# Revalidates NightCodeForge benchmark golden patches, CodeReview fixtures, and TaskReview fixtures on Linux.

SUITE="v1-full"
SUITE_EXPLICIT=false
DATASET=""
DATASET_EXPLICIT=false
MANIFEST=""
MANIFEST_EXPLICIT=false
CATEGORY=""
LANGUAGE=""
FILTER=""
LIMIT=0
LIMIT_EXPLICIT=false
BATCH_SIZE=1
BATCH_SIZE_EXPLICIT=false
CONCURRENCY=1
WORKSPACES_DIR=""
OUT_DIR=""
RESUME=""
CONFIGURATION="Release"
NO_VERIFY=false
NO_BUILD=false
CLEAN_CONTAINERS=false
STOP_ON_FAILURE=false

usage() {
    cat <<'EOF'
Usage: ./benchmarks/validate-golden.sh [options]

Options:
  --suite <name>                 Suite name (default: v1-full)
  --dataset <path>               Dataset path (.jsonl or .json)
  --manifest <manifest.json>     Pinned selection manifest path
  --category <name>              implementation | code-review | task-review
  --language <csv>               Comma-separated languages (e.g. python,rust)
  --filter <csv>                 Comma-separated instance IDs
  --limit <N>                    Maximum number of instances to validate
  --batch-size <N>               Instances per CLI batch (default: 1, or concurrency)
  --concurrency <N>              Parallel validation workers (default: 1)
  --workspaces-dir <dir>         Override ephemeral workspaces root directory
  --out-dir <dir>                Output directory (default: ~/.nightcodeforge/benchmarks/validations/...)
  --resume <dir|summary.json>    Resume an interrupted or failing validation run
  --configuration <Release|Debug> Build configuration (default: Release)
  --no-verify                    Patch and frontmatter check only (no containers)
  --no-build                     Skip dotnet build before running
  --clean-containers             Remove stale ncf-bench-* Docker containers before running
  --stop-on-failure              Abort immediately after the first failing batch
  -h, --help                     Show this help message and exit
EOF
}

require_value() {
    local flag="$1"
    local count="$2"
    if [[ "$count" -lt 2 ]]; then
        echo "Error: Option '${flag}' requires a value." >&2
        exit 1
    fi
}

while [[ $# -gt 0 ]]; do
    case "$1" in
        --suite)
            require_value "$1" "$#"
            SUITE="$2"
            SUITE_EXPLICIT=true
            shift 2
            ;;
        --suite=*)
            SUITE="${1#*=}"
            SUITE_EXPLICIT=true
            shift
            ;;
        --dataset)
            require_value "$1" "$#"
            DATASET="$2"
            DATASET_EXPLICIT=true
            shift 2
            ;;
        --dataset=*)
            DATASET="${1#*=}"
            DATASET_EXPLICIT=true
            shift
            ;;
        --manifest)
            require_value "$1" "$#"
            MANIFEST="$2"
            MANIFEST_EXPLICIT=true
            shift 2
            ;;
        --manifest=*)
            MANIFEST="${1#*=}"
            MANIFEST_EXPLICIT=true
            shift
            ;;
        --category)
            require_value "$1" "$#"
            CATEGORY="$2"
            shift 2
            ;;
        --category=*)
            CATEGORY="${1#*=}"
            shift
            ;;
        --language)
            require_value "$1" "$#"
            LANGUAGE="$2"
            shift 2
            ;;
        --language=*)
            LANGUAGE="${1#*=}"
            shift
            ;;
        --filter)
            require_value "$1" "$#"
            FILTER="$2"
            shift 2
            ;;
        --filter=*)
            FILTER="${1#*=}"
            shift
            ;;
        --limit)
            require_value "$1" "$#"
            LIMIT="$2"
            LIMIT_EXPLICIT=true
            shift 2
            ;;
        --limit=*)
            LIMIT="${1#*=}"
            LIMIT_EXPLICIT=true
            shift
            ;;
        --batch-size)
            require_value "$1" "$#"
            BATCH_SIZE="$2"
            BATCH_SIZE_EXPLICIT=true
            shift 2
            ;;
        --batch-size=*)
            BATCH_SIZE="${1#*=}"
            BATCH_SIZE_EXPLICIT=true
            shift
            ;;
        --concurrency)
            require_value "$1" "$#"
            CONCURRENCY="$2"
            shift 2
            ;;
        --concurrency=*)
            CONCURRENCY="${1#*=}"
            shift
            ;;
        --workspaces-dir)
            require_value "$1" "$#"
            WORKSPACES_DIR="$2"
            shift 2
            ;;
        --workspaces-dir=*)
            WORKSPACES_DIR="${1#*=}"
            shift
            ;;
        --out-dir|--out)
            require_value "$1" "$#"
            OUT_DIR="$2"
            shift 2
            ;;
        --out-dir=*|--out=*)
            OUT_DIR="${1#*=}"
            shift
            ;;
        --resume)
            require_value "$1" "$#"
            RESUME="$2"
            shift 2
            ;;
        --resume=*)
            RESUME="${1#*=}"
            shift
            ;;
        --configuration)
            require_value "$1" "$#"
            CONFIGURATION="$2"
            shift 2
            ;;
        --configuration=*)
            CONFIGURATION="${1#*=}"
            shift
            ;;
        --no-verify)
            NO_VERIFY=true
            shift
            ;;
        --no-build)
            NO_BUILD=true
            shift
            ;;
        --clean-containers)
            CLEAN_CONTAINERS=true
            shift
            ;;
        --stop-on-failure)
            STOP_ON_FAILURE=true
            shift
            ;;
        -h|--help)
            usage
            exit 0
            ;;
        *)
            echo "Error: Unknown option '$1'" >&2
            usage >&2
            exit 1
            ;;
    esac
done

# Ensure standard Linux toolchains and optional user env overrides are loaded
if [[ -f "$HOME/.config/ncf-bench/env" ]]; then
    # shellcheck disable=SC1091
    source "$HOME/.config/ncf-bench/env"
fi
if [[ -z "${DOTNET_ROOT:-}" ]]; then
    if [[ -x "/usr/lib/dotnet/dotnet" ]]; then
        export DOTNET_ROOT="/usr/lib/dotnet"
    elif [[ -x "/usr/share/dotnet/dotnet" ]]; then
        export DOTNET_ROOT="/usr/share/dotnet"
    fi
fi
for _dir in "${DOTNET_ROOT:-/usr/share/dotnet}" "$HOME/.dotnet/tools" "$HOME/.cargo/bin"; do
    if [[ -d "$_dir" ]]; then
        case ":$PATH:" in
            *":$_dir:"*) ;;
            *) export PATH="$_dir:$PATH" ;;
        esac
    fi
done
unset _dir

case "$CONFIGURATION" in
    Release|Debug) ;;
    *)
        echo "Error: --configuration must be 'Release' or 'Debug' (got '$CONFIGURATION')." >&2
        exit 1
        ;;
esac

if ! [[ "$LIMIT" =~ ^[0-9]+$ ]]; then
    echo "Error: --limit cannot be negative or non-numeric ($LIMIT)." >&2
    exit 1
fi

if ! [[ "$BATCH_SIZE" =~ ^[0-9]+$ ]] || [[ "$BATCH_SIZE" -lt 1 ]]; then
    echo "Error: --batch-size must be at least 1 ($BATCH_SIZE)." >&2
    exit 1
fi

if ! [[ "$CONCURRENCY" =~ ^[0-9]+$ ]] || [[ "$CONCURRENCY" -lt 1 ]]; then
    echo "Error: --concurrency must be at least 1 ($CONCURRENCY)." >&2
    exit 1
fi

if [[ "$CONCURRENCY" -gt 1 && "$BATCH_SIZE_EXPLICIT" == "false" ]]; then
    BATCH_SIZE="$CONCURRENCY"
fi

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"
PROJECT_PATH="${REPO_ROOT}/src/NightCodeForge.Benchmark.Cli"

if [[ "$NO_BUILD" == "false" ]]; then
    echo "[ncf-validate] Building NightCodeForge.Benchmark.Cli (${CONFIGURATION})..."
    dotnet build "$PROJECT_PATH" -c "$CONFIGURATION" --nologo
fi

CLI_DLL_PATH="${PROJECT_PATH}/bin/${CONFIGURATION}/net10.0/NightCodeForge.Benchmark.Cli.dll"
if [[ ! -f "$CLI_DLL_PATH" ]]; then
    CONFIG_BIN_ROOT="${PROJECT_PATH}/bin/${CONFIGURATION}"
    if [[ -d "$CONFIG_BIN_ROOT" ]]; then
        FOUND_DLL="$(find "$CONFIG_BIN_ROOT" -type f -name "NightCodeForge.Benchmark.Cli.dll" | head -n 1 || true)"
        if [[ -n "$FOUND_DLL" ]]; then
            CLI_DLL_PATH="$FOUND_DLL"
        fi
    fi
fi

if [[ ! -f "$CLI_DLL_PATH" ]]; then
    echo "Error: Compiled NightCodeForge.Benchmark.Cli.dll not found under '${PROJECT_PATH}/bin/${CONFIGURATION}'. Run without --no-build first." >&2
    exit 1
fi

if [[ "$CLEAN_CONTAINERS" == "true" ]]; then
    echo "[ncf-validate] Cleaning stale ncf-bench Docker containers..."
    docker ps -aq --filter "name=ncf-bench-" | xargs -r docker rm -f
fi

export NCF_VAL_REPO_ROOT="$REPO_ROOT"
export NCF_VAL_CLI_DLL="$CLI_DLL_PATH"
export NCF_VAL_SUITE="$SUITE"
export NCF_VAL_SUITE_EXPLICIT="$SUITE_EXPLICIT"
export NCF_VAL_DATASET="$DATASET"
export NCF_VAL_DATASET_EXPLICIT="$DATASET_EXPLICIT"
export NCF_VAL_MANIFEST="$MANIFEST"
export NCF_VAL_MANIFEST_EXPLICIT="$MANIFEST_EXPLICIT"
export NCF_VAL_CATEGORY="$CATEGORY"
export NCF_VAL_LANGUAGE="$LANGUAGE"
export NCF_VAL_FILTER="$FILTER"
export NCF_VAL_LIMIT="$LIMIT"
export NCF_VAL_BATCH_SIZE="$BATCH_SIZE"
export NCF_VAL_CONCURRENCY="$CONCURRENCY"
export NCF_VAL_WORKSPACES_DIR="$WORKSPACES_DIR"
export NCF_VAL_OUT_DIR="$OUT_DIR"
export NCF_VAL_RESUME="$RESUME"
export NCF_VAL_CONFIGURATION="$CONFIGURATION"
export NCF_VAL_NO_VERIFY="$NO_VERIFY"
export NCF_VAL_STOP_ON_FAILURE="$STOP_ON_FAILURE"

exec python3 - <<'PYEOF'
import json
import os
import re
import shlex
import subprocess
import sys
import time
from datetime import datetime, timezone

repo_root = os.environ["NCF_VAL_REPO_ROOT"]
cli_dll = os.environ["NCF_VAL_CLI_DLL"]
suite = os.environ["NCF_VAL_SUITE"].strip()
suite_explicit = os.environ["NCF_VAL_SUITE_EXPLICIT"] == "true" and bool(suite)
dataset = os.environ["NCF_VAL_DATASET"].strip()
dataset_explicit = os.environ["NCF_VAL_DATASET_EXPLICIT"] == "true" and bool(dataset)
manifest = os.environ["NCF_VAL_MANIFEST"].strip()
manifest_explicit = os.environ["NCF_VAL_MANIFEST_EXPLICIT"] == "true" and bool(manifest)
raw_category = os.environ["NCF_VAL_CATEGORY"].strip()
raw_language = os.environ["NCF_VAL_LANGUAGE"].strip()
raw_filter = os.environ["NCF_VAL_FILTER"].strip()
limit = int(os.environ["NCF_VAL_LIMIT"])
batch_size = int(os.environ["NCF_VAL_BATCH_SIZE"])
concurrency = int(os.environ["NCF_VAL_CONCURRENCY"])
workspaces_dir = os.environ["NCF_VAL_WORKSPACES_DIR"].strip()
out_dir = os.environ["NCF_VAL_OUT_DIR"].strip()
resume = os.environ["NCF_VAL_RESUME"].strip()
configuration = os.environ["NCF_VAL_CONFIGURATION"].strip()
no_verify_explicit = os.environ["NCF_VAL_NO_VERIFY"] == "true"
stop_on_failure = os.environ["NCF_VAL_STOP_ON_FAILURE"] == "true"

home_dir = os.path.expanduser("~")
use_color = sys.stdout.isatty()

GREEN = "\033[32m" if use_color else ""
RED = "\033[31m" if use_color else ""
CYAN = "\033[36m" if use_color else ""
YELLOW = "\033[33m" if use_color else ""
RESET = "\033[0m" if use_color else ""


def print_colored(text: str, color: str = "") -> None:
    if color:
        print(f"{color}{text}{RESET}", flush=True)
    else:
        print(text, flush=True)


def normalize_category(raw_cat: str) -> str:
    if not raw_cat:
        return ""
    mapping = {
        "implementation": "Implementation",
        "code-review": "CodeReview",
        "codereview": "CodeReview",
        "task-review": "TaskReview",
        "taskreview": "TaskReview",
    }
    key = raw_cat.lower()
    if key not in mapping:
        raise ValueError(
            f"Unsupported --category '{raw_cat}'. Valid values: implementation, code-review, task-review (or Implementation, CodeReview, TaskReview)."
        )
    return mapping[key]


def split_csv_unique(raw_val: str) -> list[str]:
    if not raw_val:
        return []
    items: list[str] = []
    seen: set[str] = set()
    for part in raw_val.split(","):
        trimmed = part.strip()
        if trimmed and trimmed.lower() not in seen:
            seen.add(trimmed.lower())
            items.append(trimmed)
    return items


def format_duration_ms(duration_ms: int) -> str:
    if duration_ms < 1000:
        return f"{duration_ms} ms"
    total_sec = duration_ms / 1000.0
    hours = int(total_sec // 3600)
    minutes = int((total_sec % 3600) // 60)
    seconds = int(total_sec % 60)
    if hours >= 1:
        return f"{hours}h {minutes:02d}m {seconds:02d}s"
    if minutes >= 1:
        return f"{minutes}m {seconds:02d}s"
    return f"{total_sec:.1f}s"


def write_utf8_atomic(path: str, content: str) -> None:
    tmp_path = f"{path}.tmp"
    with open(tmp_path, "w", encoding="utf-8", newline="\n") as f:
        f.write(content)
    os.replace(tmp_path, path)


def append_utf8_lines(path: str, lines: list[str]) -> None:
    if not lines:
        return
    with open(path, "a", encoding="utf-8", newline="\n") as f:
        for line in lines:
            f.write(line + "\n")


def escape_md_cell(value: str) -> str:
    if not value:
        return ""
    return value.replace("|", "\\|").replace("\r", "").replace("\n", " ")


def build_group_breakdown(ordered_results: list[dict], prop: str) -> list[dict]:
    groups: dict[str, dict] = {}
    order: list[str] = []
    for r in ordered_results:
        key = (r.get(prop) or "").strip() or "unknown"
        if key not in groups:
            groups[key] = {"Key": key, "Passed": 0, "Failed": 0, "Pending": 0, "Total": 0}
            order.append(key)
        g = groups[key]
        g["Total"] += 1
        st = r.get("status", "")
        if st == "Passed":
            g["Passed"] += 1
        elif st == "Failed":
            g["Failed"] += 1
        else:
            g["Pending"] += 1
    return [groups[k] for k in order]


def format_rerun_command(
    suite_name: str,
    dataset_path: str,
    manifest_path: str,
    use_dataset_flag: bool,
    manifest_is_explicit: bool,
    verify_with_tests: bool,
    filter_csv: str = "",
    resume_dir: str = "",
    conc: int = 1,
) -> str:
    parts = ["./benchmarks/validate-golden.sh"]
    if resume_dir:
        parts.extend(["--resume", shlex.quote(resume_dir)])
    else:
        if use_dataset_flag or not suite_name:
            parts.extend(["--dataset", shlex.quote(dataset_path)])
        else:
            parts.extend(["--suite", shlex.quote(suite_name)])
        if manifest_is_explicit and manifest_path:
            parts.extend(["--manifest", shlex.quote(manifest_path)])
        if filter_csv:
            parts.extend(["--filter", shlex.quote(filter_csv)])
    if conc > 1:
        parts.extend(["--concurrency", str(conc)])
    if not verify_with_tests:
        parts.append("--no-verify")
    else:
        parts.append("--clean-containers")
    return " ".join(parts)


def write_validation_summaries(
    json_path: str,
    md_path: str,
    suite_name: str,
    dataset_path: str,
    manifest_path: str,
    use_dataset_flag: bool,
    manifest_is_explicit: bool,
    verify_with_tests: bool,
    build_config: str,
    started_utc: str,
    out_directory: str,
    selected_instances: list[dict],
    results_by_id: dict[str, dict],
    conc: int,
) -> dict:
    ordered_results: list[dict] = []
    passed_count = 0
    failed_count = 0
    pending_count = 0
    resumed_skipped_count = 0
    total_duration_ms = 0

    for inst in selected_instances:
        iid = inst["instance_id"]
        if iid in results_by_id:
            r = results_by_id[iid]
            dur = int(r.get("duration_ms", 0) or 0)
            is_resumed = bool(r.get("resumed", False))
            total_duration_ms += dur
            st = r.get("status", "Pending")
            if st == "Passed":
                passed_count += 1
                if is_resumed:
                    resumed_skipped_count += 1
            elif st == "Failed":
                failed_count += 1
            else:
                pending_count += 1

            ordered_results.append({
                "instance_id": iid,
                "category": str(r.get("category") or inst["category"]),
                "language": str(r.get("language") or inst["language"]),
                "repo": str(r.get("repo") or inst["repo"]),
                "status": str(st),
                "duration_ms": dur,
                "resumed": is_resumed,
                "detail": str(r.get("detail") or ""),
            })
        else:
            pending_count += 1
            ordered_results.append({
                "instance_id": iid,
                "category": inst["category"],
                "language": inst["language"],
                "repo": inst["repo"],
                "status": "Pending",
                "duration_ms": 0,
                "resumed": False,
                "detail": "",
            })

    updated_utc = datetime.now(timezone.utc).isoformat().replace("+00:00", "Z")
    summary_obj = {
        "suite": suite_name,
        "dataset": dataset_path,
        "manifest": manifest_path,
        "verify_with_tests": verify_with_tests,
        "concurrency": conc,
        "configuration": build_config,
        "started_utc": started_utc,
        "updated_utc": updated_utc,
        "total_selected": len(selected_instances),
        "passed": passed_count,
        "failed": failed_count,
        "pending": pending_count,
        "resumed_skipped": resumed_skipped_count,
        "total_duration_ms": total_duration_ms,
        "results": ordered_results,
    }
    write_utf8_atomic(json_path, json.dumps(summary_obj, indent=2))

    by_category = build_group_breakdown(ordered_results, "category")
    by_language = build_group_breakdown(ordered_results, "language")
    failed_results = [r for r in ordered_results if r["status"] == "Failed"]

    md_lines = [
        f"# Golden Patch Validation Summary ({suite_name})",
        "",
        f"- **Suite:** `{suite_name}`",
        f"- **Dataset:** `{dataset_path}`",
    ]
    if manifest_path:
        md_lines.append(f"- **Manifest:** `{manifest_path}`")
    mode_label = (
        "Full containerized verification (--verify)"
        if verify_with_tests
        else "Patch & frontmatter only (--no-verify)"
    )
    md_lines.extend([
        f"- **Mode:** {mode_label}",
        f"- **Concurrency:** {conc}",
        f"- **Started (UTC):** {started_utc}",
        f"- **Updated (UTC):** {updated_utc}",
        f"- **Total Duration:** {format_duration_ms(total_duration_ms)}",
        "",
        "## Scorecard",
        "",
        "| Metric | Count |",
        "| --- | ---: |",
        f"| Selected | {len(selected_instances)} |",
        f"| Passed | {passed_count} |",
        f"| Failed | {failed_count} |",
        f"| Pending | {pending_count} |",
        f"| Resumed (skipped) | {resumed_skipped_count} |",
        "",
        "## Breakdown by Category",
        "",
        "| Category | Passed | Failed | Pending | Total |",
        "| --- | ---: | ---: | ---: | ---: |",
    ])
    for g in by_category:
        md_lines.append(f"| {g['Key']} | {g['Passed']} | {g['Failed']} | {g['Pending']} | {g['Total']} |")

    md_lines.extend([
        "",
        "## Breakdown by Language",
        "",
        "| Language | Passed | Failed | Pending | Total |",
        "| --- | ---: | ---: | ---: | ---: |",
    ])
    for g in by_language:
        md_lines.append(f"| {g['Key']} | {g['Passed']} | {g['Failed']} | {g['Pending']} | {g['Total']} |")
    md_lines.append("")

    if failed_results:
        failed_ids = ",".join(r["instance_id"] for r in failed_results)
        md_lines.extend([
            f"## Failures ({len(failed_results)})",
            "",
            "| Instance ID | Category | Language | Duration | Error |",
            "| --- | --- | --- | ---: | --- |",
        ])
        for f in failed_results:
            md_lines.append(
                f"| `{f['instance_id']}` | {f['category']} | {f['language']} | "
                f"{format_duration_ms(f['duration_ms'])} | {escape_md_cell(f['detail'])} |"
            )
        rerun_cmd = format_rerun_command(
            suite_name, dataset_path, manifest_path, use_dataset_flag,
            manifest_is_explicit, verify_with_tests, filter_csv=failed_ids, conc=conc
        )
        resume_cmd = format_rerun_command(
            suite_name, dataset_path, manifest_path, use_dataset_flag,
            manifest_is_explicit, verify_with_tests, resume_dir=out_directory, conc=conc
        )
        md_lines.extend([
            "",
            "Rerun only failed instances:",
            "",
            "```bash",
            rerun_cmd,
            "```",
            "",
            "Or resume this validation directory (skips already-passed instances):",
            "",
            "```bash",
            resume_cmd,
            "```",
            "",
        ])

    md_lines.extend([
        "## Instance Results",
        "",
        "| Instance ID | Category | Language | Status | Duration | Notes |",
        "| --- | --- | --- | --- | ---: | --- |",
    ])
    for r in ordered_results:
        status_label = f"{r['status']} (resumed)" if r["resumed"] else r["status"]
        md_lines.append(
            f"| `{r['instance_id']}` | {r['category']} | {r['language']} | {status_label} | "
            f"{format_duration_ms(r['duration_ms'])} | {escape_md_cell(r['detail'])} |"
        )

    write_utf8_atomic(md_path, "\n".join(md_lines) + "\n")
    return {
        "Passed": passed_count,
        "Failed": failed_count,
        "Pending": pending_count,
        "ResumedSkipped": resumed_skipped_count,
        "Total": len(selected_instances),
        "DurationMs": total_duration_ms,
        "ByCategory": by_category,
        "ByLanguage": by_language,
        "FailedResults": failed_results,
    }


try:
    canonical_category = normalize_category(raw_category)
except ValueError as exc:
    print(f"Error: {exc}", file=sys.stderr)
    sys.exit(1)

language_filters = split_csv_unique(raw_language)
filter_ids = split_csv_unique(raw_filter)

resume_passed_ids: set[str] = set()
results_by_id: dict[str, dict] = {}
resolved_resume_dir = ""
manifest_resolved_from_resume = False
prev_verify_val = None

if resume:
    resume_json_path = os.path.join(resume, "summary.json") if os.path.isdir(resume) else resume
    if not os.path.isfile(resume_json_path):
        print(f"Error: Resume summary file not found: {resume_json_path}", file=sys.stderr)
        sys.exit(1)
    resume_json_path = os.path.abspath(resume_json_path)
    resolved_resume_dir = os.path.dirname(resume_json_path)
    with open(resume_json_path, "r", encoding="utf-8") as f:
        previous_summary = json.load(f)

    prev_suite = str(previous_summary.get("suite") or "")
    if not suite_explicit and prev_suite:
        suite = prev_suite

    prev_dataset = str(previous_summary.get("dataset") or "")
    if not dataset_explicit and prev_dataset:
        dataset = prev_dataset

    if not manifest_explicit and "manifest" in previous_summary:
        manifest = str(previous_summary.get("manifest") or "")
        manifest_resolved_from_resume = True

    if "verify_with_tests" in previous_summary and previous_summary["verify_with_tests"] is not None:
        prev_verify_val = bool(previous_summary["verify_with_tests"])

    for prev in previous_summary.get("results") or []:
        prev_id = str(prev.get("instance_id") or "").strip()
        if not prev_id:
            continue
        if prev.get("status") == "Passed":
            resume_passed_ids.add(prev_id.lower())
            results_by_id[prev_id] = {
                "instance_id": prev_id,
                "category": str(prev.get("category") or ""),
                "language": str(prev.get("language") or ""),
                "repo": str(prev.get("repo") or ""),
                "status": "Passed",
                "duration_ms": int(prev.get("duration_ms", 0) or 0),
                "resumed": True,
                "detail": str(prev.get("detail") or ""),
            }

if no_verify_explicit:
    verify_with_tests = False
elif prev_verify_val is not None:
    verify_with_tests = prev_verify_val
else:
    verify_with_tests = True

if not dataset:
    dataset = os.path.join(home_dir, ".nightcodeforge", "benchmarks", "datasets", f"{suite}.jsonl")

if not os.path.isfile(dataset):
    print(
        f"Error: Benchmark dataset not found: {dataset}. Materialize it locally as documented in benchmarks/datasets/README.md before running golden validation.",
        file=sys.stderr,
    )
    sys.exit(1)

dataset = os.path.abspath(dataset)
if dataset_explicit and not suite_explicit and not resolved_resume_dir:
    suite = os.path.splitext(os.path.basename(dataset))[0]

default_suite_dataset = os.path.abspath(
    os.path.join(home_dir, ".nightcodeforge", "benchmarks", "datasets", f"{suite}.jsonl")
)
use_dataset_flag = dataset_explicit or not suite or (dataset != default_suite_dataset)

if not manifest and not manifest_resolved_from_resume:
    manifest_suite = os.path.splitext(os.path.basename(dataset))[0] if (dataset_explicit and not suite_explicit) else suite
    if manifest_suite:
        repo_manifest = os.path.join(repo_root, "benchmarks", "datasets", f"{manifest_suite}.manifest.json")
        if os.path.isfile(repo_manifest):
            manifest = os.path.abspath(repo_manifest)
elif manifest:
    if not os.path.isfile(manifest):
        print(f"Error: Benchmark manifest not found: {manifest}", file=sys.stderr)
        sys.exit(1)
    manifest = os.path.abspath(manifest)

default_repo_manifest = (
    os.path.abspath(os.path.join(repo_root, "benchmarks", "datasets", f"{suite}.manifest.json"))
    if suite
    else ""
)
emit_manifest_flag = manifest_explicit or (
    bool(manifest) and (not default_repo_manifest or manifest != default_repo_manifest)
)

has_narrowing_filter = bool(canonical_category or language_filters or filter_ids or limit > 0)

if not out_dir:
    if resolved_resume_dir and not has_narrowing_filter:
        out_dir = resolved_resume_dir
    else:
        ts = datetime.now().strftime("%Y%m%d-%H%M%S")
        safe_suite = re.sub(r"[^A-Za-z0-9._-]+", "-", suite).strip("-") or "validation"
        out_dir = os.path.join(home_dir, ".nightcodeforge", "benchmarks", "validations", f"{safe_suite}-{ts}")

os.makedirs(out_dir, exist_ok=True)
out_dir = os.path.abspath(out_dir)
log_path = os.path.join(out_dir, "validation.log")
summary_json_path = os.path.join(out_dir, "summary.json")
summary_md_path = os.path.join(out_dir, "summary.md")

instances: list[dict] = []
instance_by_id_lower: dict[str, dict] = {}

with open(dataset, "r", encoding="utf-8-sig") as f:
    for raw_line in f:
        line = raw_line.strip()
        if not line:
            continue
        obj = json.loads(line)
        iid = str(obj.get("instance_id") or "").strip()
        if not iid:
            continue
        if iid.lower() not in instance_by_id_lower:
            entry = {
                "instance_id": iid,
                "category": str(obj.get("category") or "Implementation"),
                "language": str(obj.get("language") or ""),
                "repo": str(obj.get("repo") or ""),
            }
            instance_by_id_lower[iid.lower()] = entry
            instances.append(entry)

missing_manifest_ids: list[str] = []
if manifest:
    with open(manifest, "r", encoding="utf-8-sig") as f:
        manifest_obj = json.load(f)
    for m in manifest_obj.get("entries") or []:
        iid = str(m.get("instance_id") or "").strip()
        if not iid:
            continue
        existing = instance_by_id_lower.get(iid.lower())
        if existing is not None:
            if m.get("category"):
                existing["category"] = str(m["category"])
            if m.get("language"):
                existing["language"] = str(m["language"])
            if m.get("repo"):
                existing["repo"] = str(m["repo"])
        else:
            missing_manifest_ids.append(iid)

manifest_warning_line = ""
if missing_manifest_ids:
    manifest_warning_line = (
        f"[ncf-validate] Warning: {len(missing_manifest_ids)} manifest instance(s) missing from dataset "
        f"'{dataset}' and skipped: {', '.join(missing_manifest_ids)}"
    )
    print_colored(manifest_warning_line, YELLOW)

if not instances:
    print(f"Error: No instances found in dataset '{dataset}'.", file=sys.stderr)
    sys.exit(1)

if filter_ids:
    missing_ids = [fid for fid in filter_ids if fid.lower() not in instance_by_id_lower]
    if missing_ids:
        print(
            f"Error: Requested --filter instance_id(s) not found in '{dataset}': {', '.join(missing_ids)}",
            file=sys.stderr,
        )
        sys.exit(1)

filter_set = {fid.lower() for fid in filter_ids}
language_set = {lang.lower() for lang in language_filters}

selected_instances: list[dict] = []
for inst in instances:
    if canonical_category and inst["category"].lower() != canonical_category.lower():
        continue
    if language_set and inst["language"].lower() not in language_set:
        continue
    if filter_set and inst["instance_id"].lower() not in filter_set:
        continue
    selected_instances.append(inst)
    if limit > 0 and len(selected_instances) >= limit:
        break

if not selected_instances:
    print("Error: No dataset instances matched the requested filters (--category, --language, --filter).", file=sys.stderr)
    sys.exit(1)

pending_instances: list[dict] = []
resumed_skip_list: list[dict] = []
for inst in selected_instances:
    if inst["instance_id"].lower() in resume_passed_ids:
        resumed_skip_list.append(inst)
    else:
        pending_instances.append(inst)

started_utc = datetime.now(timezone.utc).isoformat().replace("+00:00", "Z")
print(f"OUT_DIR={out_dir}", flush=True)

header_lines = [
    "========================================================================",
    f"[ncf-validate] Started UTC: {started_utc}",
    f"[ncf-validate] Suite:       {suite}",
    f"[ncf-validate] Dataset:     {dataset}",
    "[ncf-validate] Manifest:    " + (manifest if manifest else "(none)"),
    "[ncf-validate] Mode:        " + ("verify (containerized tests)" if verify_with_tests else "no-verify (patch & frontmatter only)"),
    f"[ncf-validate] Selected:    {len(selected_instances)} | Resumed/Skipped: {len(resumed_skip_list)} | To Run: {len(pending_instances)} | BatchSize: {batch_size} | Concurrency: {concurrency}",
    "========================================================================",
]
for hl in header_lines:
    print(hl, flush=True)
append_utf8_lines(log_path, header_lines)
if manifest_warning_line:
    append_utf8_lines(log_path, [manifest_warning_line])

latest_stats = write_validation_summaries(
    summary_json_path,
    summary_md_path,
    suite,
    dataset,
    manifest,
    use_dataset_flag,
    emit_manifest_flag,
    verify_with_tests,
    configuration,
    started_utc,
    out_dir,
    selected_instances,
    results_by_id,
    concurrency,
)

result_line_re = re.compile(r"^\[(PASS|FAIL)\]\s+(\S+)\s+\(([^,]+),\s*([^,]+),\s*(\d+)\s*ms\):\s*(.*)$")
overall_start = time.monotonic()
total_pending = len(pending_instances)
aborted_early = False

for offset in range(0, total_pending, batch_size):
    batch = pending_instances[offset : offset + batch_size]
    batch_ids = [b["instance_id"] for b in batch]
    batch_id_csv = ",".join(batch_ids)
    first_num = offset + 1
    last_num = offset + len(batch)

    if len(batch) == 1:
        batch_preview = f"{batch[0]['instance_id']} [{batch[0]['category']}, {batch[0]['language']}]"
    else:
        batch_preview = f"{len(batch)} instances: {batch_id_csv}"

    elapsed_ms = int((time.monotonic() - overall_start) * 1000)
    progress_line = (
        f"[ncf-validate] [{first_num}..{last_num}/{total_pending}] "
        f"(elapsed {format_duration_ms(elapsed_ms)}) Validating {batch_preview}"
    )
    print_colored(progress_line, CYAN)
    append_utf8_lines(log_path, [progress_line])

    cmd = ["dotnet", cli_dll, "dataset", "validate", "--dataset", dataset]
    if manifest:
        cmd.extend(["--manifest", manifest])
    cmd.extend(["--filter", batch_id_csv, "--concurrency", str(concurrency)])
    cmd.append("--verify" if verify_with_tests else "--no-verify")
    if workspaces_dir:
        cmd.extend(["--workspaces-dir", workspaces_dir])

    batch_start = time.monotonic()
    proc = subprocess.Popen(
        cmd,
        stdout=subprocess.PIPE,
        stderr=subprocess.STDOUT,
        text=True,
        encoding="utf-8",
        errors="replace",
        bufsize=1,
    )
    batch_lines: list[str] = []
    assert proc.stdout is not None
    for raw_out in proc.stdout:
        line = raw_out.rstrip("\r\n")
        batch_lines.append(line)
        if line.startswith("[PASS]"):
            print_colored(line, GREEN)
        elif line.startswith("[FAIL]"):
            print_colored(line, RED)
        else:
            print(line, flush=True)
    exit_code = proc.wait()
    batch_elapsed_ms = int((time.monotonic() - batch_start) * 1000)
    append_utf8_lines(log_path, batch_lines)

    parsed_in_batch: set[str] = set()
    batch_has_failure = False

    for line in batch_lines:
        m = result_line_re.match(line)
        if not m:
            continue
        tag = m.group(1)
        parsed_id = m.group(2).strip()
        parsed_cat = m.group(3).strip()
        parsed_lang = m.group(4).strip()
        parsed_dur_ms = int(m.group(5))
        parsed_detail = m.group(6).strip()

        meta = instance_by_id_lower.get(parsed_id.lower())
        repo_name = meta["repo"] if meta is not None else ""
        status_val = "Passed" if tag == "PASS" else "Failed"
        if status_val == "Failed":
            batch_has_failure = True

        parsed_in_batch.add(parsed_id.lower())
        results_by_id[parsed_id] = {
            "instance_id": parsed_id,
            "category": parsed_cat,
            "language": parsed_lang,
            "repo": repo_name,
            "status": status_val,
            "duration_ms": parsed_dur_ms,
            "resumed": False,
            "detail": parsed_detail,
        }

    non_empty_tail = " | ".join([ln for ln in batch_lines if ln.strip()][-3:])
    for inst in batch:
        iid = inst["instance_id"]
        if iid.lower() not in parsed_in_batch:
            batch_has_failure = True
            fallback_msg = (
                f"Exit code {exit_code}: {non_empty_tail}"
                if non_empty_tail
                else f"ncf-bench exited with code {exit_code} without emitting an instance result."
            )
            results_by_id[iid] = {
                "instance_id": iid,
                "category": inst["category"],
                "language": inst["language"],
                "repo": inst["repo"],
                "status": "Failed",
                "duration_ms": int(round(batch_elapsed_ms / float(len(batch)))),
                "resumed": False,
                "detail": fallback_msg,
            }

    latest_stats = write_validation_summaries(
        summary_json_path,
        summary_md_path,
        suite,
        dataset,
        manifest,
        use_dataset_flag,
        emit_manifest_flag,
        verify_with_tests,
        configuration,
        started_utc,
        out_dir,
        selected_instances,
        results_by_id,
        concurrency,
    )

    if stop_on_failure and batch_has_failure:
        stop_msg = f"[ncf-validate] Stopping early (--stop-on-failure) after batch failure at [{first_num}..{last_num}/{total_pending}]."
        print_colored(stop_msg, YELLOW)
        append_utf8_lines(log_path, [stop_msg])
        aborted_early = True
        break

total_elapsed_ms = int((time.monotonic() - overall_start) * 1000)
print("", flush=True)
print("========================================================================", flush=True)
print(f"[ncf-validate] Validation Complete ({format_duration_ms(total_elapsed_ms)})", flush=True)
print(
    f"  Selected: {latest_stats['Total']} | Passed: {latest_stats['Passed']} | "
    f"Failed: {latest_stats['Failed']} | Pending: {latest_stats['Pending']} | "
    f"Resumed: {latest_stats['ResumedSkipped']}",
    flush=True,
)
print("  By Category:", flush=True)
for g in latest_stats["ByCategory"]:
    print(f"    - {g['Key']:<15} {g['Passed']}/{g['Total']} passed ({g['Failed']} failed, {g['Pending']} pending)", flush=True)
print("  By Language:", flush=True)
for g in latest_stats["ByLanguage"]:
    print(f"    - {g['Key']:<15} {g['Passed']}/{g['Total']} passed ({g['Failed']} failed, {g['Pending']} pending)", flush=True)

if latest_stats["Failed"] > 0:
    print_colored("  Failed Instances:", RED)
    for f in latest_stats["FailedResults"]:
        print_colored(f"    - {f['instance_id']} ({f['category']}, {f['language']}): {f['detail']}", RED)
    failed_csv = ",".join(f["instance_id"] for f in latest_stats["FailedResults"])
    rerun_cmd = format_rerun_command(
        suite, dataset, manifest, use_dataset_flag, emit_manifest_flag,
        verify_with_tests, filter_csv=failed_csv, conc=concurrency
    )
    resume_cmd = format_rerun_command(
        suite, dataset, manifest, use_dataset_flag, emit_manifest_flag,
        verify_with_tests, resume_dir=out_dir, conc=concurrency
    )
    print("", flush=True)
    print_colored("  Rerun failed only:", YELLOW)
    print(f"    {rerun_cmd}", flush=True)
    print_colored("  Resume remaining/failed:", YELLOW)
    print(f"    {resume_cmd}", flush=True)

print(f"  Summary JSON: {summary_json_path}", flush=True)
print(f"  Summary MD:   {summary_md_path}", flush=True)
print(f"  Full Log:     {log_path}", flush=True)
print("========================================================================", flush=True)

if latest_stats["Failed"] > 0 or latest_stats["Pending"] > 0 or aborted_early:
    sys.exit(1)
sys.exit(0)
PYEOF
