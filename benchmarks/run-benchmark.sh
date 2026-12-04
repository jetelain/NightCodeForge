#!/usr/bin/env bash
set -euo pipefail

# Thin Linux wrapper around `ncf-bench run`.

MODELS="Flint:latest"
MODELS_EXPLICIT=false
CONFIG=""
CONFIG_EXPLICIT=false
SUITE="v1-smoke"
SUITE_EXPLICIT=false
DATASET=""
DATASET_EXPLICIT=false
MANIFEST=""
PROVIDER="ollama"
ENDPOINT=""
TIMEOUT=1800
CONCURRENCY=1
CATEGORY=""
FILTER=""
LIMIT=0
LIMIT_EXPLICIT=false
JUDGE_MODEL=""
JUDGE_PROVIDER=""
JUDGE_ENDPOINT=""
WORKSPACES_DIR=""
OUT_DIR=""
RESUME=""
CONFIGURATION="Release"
NO_VERIFY=false
NO_SKILLS=false
HINTS=false
NO_BUILD=false
CLEAN_CONTAINERS=false

usage() {
    cat <<'EOF'
Usage: ./benchmarks/run-benchmark.sh [options]

Options:
  --models <m1,m2>               Comma-separated model names (default: Flint:latest)
  --config <candidates.json>     JSON manifest of candidate model configurations
  --suite <name>                 Suite name (default: v1-smoke)
  --dataset <path>               Dataset path (.jsonl or .json)
  --manifest <manifest.json>     Pinned selection manifest path
  --provider <type>              ollama | ollama-router | openai | openrouter (default: ollama)
  --endpoint <url>               Inference endpoint URL
  --timeout <seconds>            Per-instance timeout in seconds (default: 1800)
  --concurrency <N>              Parallel evaluation workers (default: 1)
  --category <name>              implementation | code-review | task-review
  --filter <id1,id2>             Comma-separated instance IDs to include
  --limit <N>                    Maximum number of dataset instances to run
  --judge-model <model>          Optional LLM-as-judge model for review categories
  --judge-provider <type>        Judge provider override
  --judge-endpoint <url>         Judge endpoint URL override
  --workspaces-dir <dir>         Override ephemeral workspaces root directory
  --out-dir <dir>                Output directory (default: ~/.nightcodeforge/benchmarks/results/...)
  --resume <resultsDir>          Resume from an existing results directory
  --configuration <Release|Debug> Build configuration (default: Release)
  --no-verify                    Disable containerized verification
  --no-skills                    Disable stack skills injection
  --hints                        Include dataset hints_text in prompt
  --no-build                     Skip dotnet build and use compiled NightCodeForge.Benchmark.Cli.dll
  --clean-containers             Remove stale ncf-bench-* Docker containers before running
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
        --models) require_value "$1" "$#"; MODELS="$2"; MODELS_EXPLICIT=true; shift 2 ;;
        --models=*) MODELS="${1#*=}"; MODELS_EXPLICIT=true; shift ;;
        --config) require_value "$1" "$#"; CONFIG="$2"; CONFIG_EXPLICIT=true; shift 2 ;;
        --config=*) CONFIG="${1#*=}"; CONFIG_EXPLICIT=true; shift ;;
        --suite) require_value "$1" "$#"; SUITE="$2"; SUITE_EXPLICIT=true; shift 2 ;;
        --suite=*) SUITE="${1#*=}"; SUITE_EXPLICIT=true; shift ;;
        --dataset) require_value "$1" "$#"; DATASET="$2"; DATASET_EXPLICIT=true; shift 2 ;;
        --dataset=*) DATASET="${1#*=}"; DATASET_EXPLICIT=true; shift ;;
        --manifest) require_value "$1" "$#"; MANIFEST="$2"; shift 2 ;;
        --manifest=*) MANIFEST="${1#*=}"; shift ;;
        --provider) require_value "$1" "$#"; PROVIDER="$2"; shift 2 ;;
        --provider=*) PROVIDER="${1#*=}"; shift ;;
        --endpoint) require_value "$1" "$#"; ENDPOINT="$2"; shift 2 ;;
        --endpoint=*) ENDPOINT="${1#*=}"; shift ;;
        --timeout) require_value "$1" "$#"; TIMEOUT="$2"; shift 2 ;;
        --timeout=*) TIMEOUT="${1#*=}"; shift ;;
        --concurrency) require_value "$1" "$#"; CONCURRENCY="$2"; shift 2 ;;
        --concurrency=*) CONCURRENCY="${1#*=}"; shift ;;
        --category) require_value "$1" "$#"; CATEGORY="$2"; shift 2 ;;
        --category=*) CATEGORY="${1#*=}"; shift ;;
        --filter) require_value "$1" "$#"; FILTER="$2"; shift 2 ;;
        --filter=*) FILTER="${1#*=}"; shift ;;
        --limit) require_value "$1" "$#"; LIMIT="$2"; LIMIT_EXPLICIT=true; shift 2 ;;
        --limit=*) LIMIT="${1#*=}"; LIMIT_EXPLICIT=true; shift ;;
        --judge-model) require_value "$1" "$#"; JUDGE_MODEL="$2"; shift 2 ;;
        --judge-model=*) JUDGE_MODEL="${1#*=}"; shift ;;
        --judge-provider) require_value "$1" "$#"; JUDGE_PROVIDER="$2"; shift 2 ;;
        --judge-provider=*) JUDGE_PROVIDER="${1#*=}"; shift ;;
        --judge-endpoint) require_value "$1" "$#"; JUDGE_ENDPOINT="$2"; shift 2 ;;
        --judge-endpoint=*) JUDGE_ENDPOINT="${1#*=}"; shift ;;
        --workspaces-dir) require_value "$1" "$#"; WORKSPACES_DIR="$2"; shift 2 ;;
        --workspaces-dir=*) WORKSPACES_DIR="${1#*=}"; shift ;;
        --out-dir|--out) require_value "$1" "$#"; OUT_DIR="$2"; shift 2 ;;
        --out-dir=*|--out=*) OUT_DIR="${1#*=}"; shift ;;
        --resume) require_value "$1" "$#"; RESUME="$2"; shift 2 ;;
        --resume=*) RESUME="${1#*=}"; shift ;;
        --configuration) require_value "$1" "$#"; CONFIGURATION="$2"; shift 2 ;;
        --configuration=*) CONFIGURATION="${1#*=}"; shift ;;
        --no-verify) NO_VERIFY=true; shift ;;
        --no-skills) NO_SKILLS=true; shift ;;
        --hints) HINTS=true; shift ;;
        --no-build) NO_BUILD=true; shift ;;
        --clean-containers) CLEAN_CONTAINERS=true; shift ;;
        -h|--help) usage; exit 0 ;;
        *) echo "Error: Unknown option '$1'" >&2; usage >&2; exit 1 ;;
    esac
done

case "$CONFIGURATION" in
    Release|Debug) ;;
    *) echo "Error: --configuration must be 'Release' or 'Debug' (got '$CONFIGURATION')." >&2; exit 1 ;;
esac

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

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"
PROJECT_PATH="${REPO_ROOT}/src/NightCodeForge.Benchmark.Cli"
MANIFEST_DIR="${REPO_ROOT}/benchmarks/datasets"
RESULTS_ROOT="$HOME/.nightcodeforge/benchmarks/results"

if [[ "$NO_BUILD" == "false" ]]; then
    echo "[ncf-bench] Building NightCodeForge.Benchmark.Cli (${CONFIGURATION})..."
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
    echo "[ncf-bench] Cleaning stale ncf-bench Docker containers..."
    docker ps -aq --filter "name=ncf-bench-" | xargs -r docker rm -f
fi

CLI_ARGS=(
    "$CLI_DLL_PATH" "run"
    "--manifest-dir" "$MANIFEST_DIR"
    "--results-root" "$RESULTS_ROOT"
    "--provider" "$PROVIDER"
    "--timeout" "$TIMEOUT"
    "--concurrency" "$CONCURRENCY"
)

if [[ "$SUITE_EXPLICIT" == "true" || "$DATASET_EXPLICIT" == "false" ]]; then
    CLI_ARGS+=("--suite" "$SUITE")
fi
if [[ "$DATASET_EXPLICIT" == "true" ]]; then CLI_ARGS+=("--dataset" "$DATASET"); fi
if [[ "$CONFIG_EXPLICIT" == "true" ]]; then CLI_ARGS+=("--config" "$CONFIG"); fi
if [[ "$MODELS_EXPLICIT" == "true" || "$CONFIG_EXPLICIT" == "false" ]]; then CLI_ARGS+=("--models" "$MODELS"); fi
if [[ -n "$ENDPOINT" ]]; then CLI_ARGS+=("--endpoint" "$ENDPOINT"); fi
if [[ -n "$MANIFEST" ]]; then CLI_ARGS+=("--manifest" "$MANIFEST"); fi

if [[ "$NO_VERIFY" == "true" ]]; then
    CLI_ARGS+=("--no-verify")
else
    CLI_ARGS+=("--verify")
fi

if [[ "$NO_SKILLS" == "true" ]]; then CLI_ARGS+=("--no-skills"); fi
if [[ "$HINTS" == "true" ]]; then CLI_ARGS+=("--hints"); fi
if [[ -n "$CATEGORY" ]]; then CLI_ARGS+=("--category" "$CATEGORY"); fi
if [[ -n "$FILTER" ]]; then CLI_ARGS+=("--filter" "$FILTER"); fi
if [[ "$LIMIT_EXPLICIT" == "true" ]]; then CLI_ARGS+=("--limit" "$LIMIT"); fi
if [[ -n "$JUDGE_MODEL" ]]; then CLI_ARGS+=("--judge-model" "$JUDGE_MODEL"); fi
if [[ -n "$JUDGE_PROVIDER" ]]; then CLI_ARGS+=("--judge-provider" "$JUDGE_PROVIDER"); fi
if [[ -n "$JUDGE_ENDPOINT" ]]; then CLI_ARGS+=("--judge-endpoint" "$JUDGE_ENDPOINT"); fi
if [[ -n "$WORKSPACES_DIR" ]]; then CLI_ARGS+=("--workspaces-dir" "$WORKSPACES_DIR"); fi
if [[ -n "$OUT_DIR" ]]; then CLI_ARGS+=("--out" "$OUT_DIR"); fi
if [[ -n "$RESUME" ]]; then CLI_ARGS+=("--resume" "$RESUME"); fi

exec dotnet "${CLI_ARGS[@]}"
