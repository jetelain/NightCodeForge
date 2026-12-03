#!/usr/bin/env bash
set -euo pipefail

# Launches a NightCodeForge Crucible benchmark run against one or more models on Linux.

MODELS="Flint:latest"
MODELS_EXPLICIT=false
CONFIG=""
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
  --no-build                     Pass --no-build to dotnet run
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
        --models)
            require_value "$1" "$#"
            MODELS="$2"
            MODELS_EXPLICIT=true
            shift 2
            ;;
        --models=*)
            MODELS="${1#*=}"
            MODELS_EXPLICIT=true
            shift
            ;;
        --config)
            require_value "$1" "$#"
            CONFIG="$2"
            shift 2
            ;;
        --config=*)
            CONFIG="${1#*=}"
            shift
            ;;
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
            shift 2
            ;;
        --manifest=*)
            MANIFEST="${1#*=}"
            shift
            ;;
        --provider)
            require_value "$1" "$#"
            PROVIDER="$2"
            shift 2
            ;;
        --provider=*)
            PROVIDER="${1#*=}"
            shift
            ;;
        --endpoint)
            require_value "$1" "$#"
            ENDPOINT="$2"
            shift 2
            ;;
        --endpoint=*)
            ENDPOINT="${1#*=}"
            shift
            ;;
        --timeout)
            require_value "$1" "$#"
            TIMEOUT="$2"
            shift 2
            ;;
        --timeout=*)
            TIMEOUT="${1#*=}"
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
        --category)
            require_value "$1" "$#"
            CATEGORY="$2"
            shift 2
            ;;
        --category=*)
            CATEGORY="${1#*=}"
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
        --judge-model)
            require_value "$1" "$#"
            JUDGE_MODEL="$2"
            shift 2
            ;;
        --judge-model=*)
            JUDGE_MODEL="${1#*=}"
            shift
            ;;
        --judge-provider)
            require_value "$1" "$#"
            JUDGE_PROVIDER="$2"
            shift 2
            ;;
        --judge-provider=*)
            JUDGE_PROVIDER="${1#*=}"
            shift
            ;;
        --judge-endpoint)
            require_value "$1" "$#"
            JUDGE_ENDPOINT="$2"
            shift 2
            ;;
        --judge-endpoint=*)
            JUDGE_ENDPOINT="${1#*=}"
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
        --no-skills)
            NO_SKILLS=true
            shift
            ;;
        --hints)
            HINTS=true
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

trim_ws() {
    local s="$1"
    s="${s#"${s%%[![:space:]]*}"}"
    s="${s%"${s##*[![:space:]]}"}"
    printf '%s' "$s"
}

is_openrouter_endpoint() {
    local url
    url="$(trim_ws "$1")"
    [[ -z "$url" ]] && return 1
    python3 - "$url" <<'PYEOF'
import sys
from urllib.parse import urlparse

u = urlparse(sys.argv[1])
if u.scheme.lower() not in ("http", "https") or not u.hostname:
    sys.exit(1)
host = u.hostname.lower()
if host == "openrouter.ai" or host.endswith(".openrouter.ai"):
    sys.exit(0)
sys.exit(1)
PYEOF
}

format_safe_slug() {
    local raw_text="$1"
    local max_len="${2:-48}"
    python3 - "$raw_text" "$max_len" <<'PYEOF'
import re
import sys

raw = sys.argv[1]
max_len = int(sys.argv[2])
slug = re.sub(r'[^A-Za-z0-9._-]+', '-', raw).strip('-.')
if not slug or re.fullmatch(r'\.+', slug):
    print("model")
    sys.exit(0)
if len(slug) > max_len:
    slug = slug[:max_len].rstrip('-.')
if not slug or re.fullmatch(r'\.+', slug):
    print("model")
    sys.exit(0)
print(slug)
PYEOF
}

resolve_normalized_provider() {
    local name
    name="$(trim_ws "$1" | tr '[:upper:]' '[:lower:]')"
    case "$name" in
        ollama) echo "ollama" ;;
        ollama-router|ollamarouter) echo "ollama-router" ;;
        openai|openai-compatible|openaicompatible|openrouter) echo "openai-compatible" ;;
        *) echo "" ;;
    esac
}

resolve_provider_default_endpoint() {
    local name
    name="$(trim_ws "$1" | tr '[:upper:]' '[:lower:]')"
    if [[ "$name" == "openrouter" ]]; then
        echo "https://openrouter.ai/api/v1"
    else
        echo ""
    fi
}

case "$CONFIGURATION" in
    Release|Debug) ;;
    *)
        echo "Error: --configuration must be 'Release' or 'Debug' (got '$CONFIGURATION')." >&2
        exit 1
        ;;
esac

if ! [[ "$TIMEOUT" =~ ^[0-9]+$ ]] || [[ "$TIMEOUT" -le 0 ]]; then
    echo "Error: --timeout must be a positive integer ($TIMEOUT)." >&2
    exit 1
fi

if ! [[ "$CONCURRENCY" =~ ^[0-9]+$ ]] || [[ "$CONCURRENCY" -le 0 ]]; then
    echo "Error: --concurrency must be a positive integer ($CONCURRENCY)." >&2
    exit 1
fi

if [[ "$LIMIT_EXPLICIT" == "true" ]]; then
    if ! [[ "$LIMIT" =~ ^[0-9]+$ ]] || [[ "$LIMIT" -le 0 ]]; then
        echo "Error: --limit must be a positive integer ($LIMIT)." >&2
        exit 1
    fi
fi

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"
PROJECT_PATH="${REPO_ROOT}/src/NightCodeForge.Benchmark.Cli"

CONFIG="$(trim_ws "$CONFIG")"
CONFIG_EXPLICIT=false
if [[ -n "$CONFIG" ]]; then
    CONFIG_EXPLICIT=true
fi

if [[ "$MODELS_EXPLICIT" == "true" && -n "$(trim_ws "$MODELS")" && "$CONFIG_EXPLICIT" == "true" ]]; then
    echo "Error: Options --models and --config are mutually exclusive; specify only one." >&2
    exit 1
fi

MODEL_LIST=()
if [[ "$CONFIG_EXPLICIT" == "true" ]]; then
    if [[ ! -f "$CONFIG" ]]; then
        echo "Error: Benchmark candidate config file not found: $CONFIG" >&2
        exit 1
    fi
else
    IFS=',' read -ra _raw_models <<< "$MODELS"
    for _m in "${_raw_models[@]}"; do
        _trimmed="$(trim_ws "$_m")"
        if [[ -n "$_trimmed" ]]; then
            MODEL_LIST+=("$_trimmed")
        fi
    done
    unset _raw_models _m _trimmed
    if [[ "${#MODEL_LIST[@]}" -eq 0 ]]; then
        echo "Error: Option --models must contain at least one model name when --config is not specified." >&2
        exit 1
    fi
fi

if [[ ( -n "$(trim_ws "$JUDGE_PROVIDER")" || -n "$(trim_ws "$JUDGE_ENDPOINT")" ) && -z "$(trim_ws "$JUDGE_MODEL")" ]]; then
    echo "Error: --judge-provider and --judge-endpoint require --judge-model." >&2
    exit 1
fi

MAIN_PROVIDER_TYPE="$(resolve_normalized_provider "$PROVIDER")"
MAIN_PROVIDER_DEFAULT="$(resolve_provider_default_endpoint "$PROVIDER")"
if [[ -n "$(trim_ws "$ENDPOINT")" ]]; then
    EFFECTIVE_MAIN_ENDPOINT="$(trim_ws "$ENDPOINT")"
else
    EFFECTIVE_MAIN_ENDPOINT="$MAIN_PROVIDER_DEFAULT"
fi

MAIN_NEEDS_OPENROUTER_KEY=false
if [[ "$MAIN_PROVIDER_TYPE" == "openai-compatible" ]] && is_openrouter_endpoint "$EFFECTIVE_MAIN_ENDPOINT"; then
    MAIN_NEEDS_OPENROUTER_KEY=true
fi

JUDGE_NEEDS_OPENROUTER_KEY=false
if [[ -n "$(trim_ws "$JUDGE_MODEL")" ]]; then
    if [[ -n "$(trim_ws "$JUDGE_PROVIDER")" ]]; then
        EFFECTIVE_JUDGE_PROVIDER_TYPE="$(resolve_normalized_provider "$JUDGE_PROVIDER")"
        JUDGE_PROVIDER_DEFAULT="$(resolve_provider_default_endpoint "$JUDGE_PROVIDER")"
    else
        EFFECTIVE_JUDGE_PROVIDER_TYPE="$MAIN_PROVIDER_TYPE"
        JUDGE_PROVIDER_DEFAULT="$MAIN_PROVIDER_DEFAULT"
    fi

    if [[ -n "$(trim_ws "$JUDGE_ENDPOINT")" ]]; then
        EFFECTIVE_JUDGE_ENDPOINT="$(trim_ws "$JUDGE_ENDPOINT")"
    elif [[ -z "$(trim_ws "$JUDGE_PROVIDER")" ]]; then
        EFFECTIVE_JUDGE_ENDPOINT="$EFFECTIVE_MAIN_ENDPOINT"
    elif [[ "$EFFECTIVE_JUDGE_PROVIDER_TYPE" == "$MAIN_PROVIDER_TYPE" && "${JUDGE_PROVIDER_DEFAULT,,}" == "${MAIN_PROVIDER_DEFAULT,,}" ]]; then
        EFFECTIVE_JUDGE_ENDPOINT="$EFFECTIVE_MAIN_ENDPOINT"
    else
        EFFECTIVE_JUDGE_ENDPOINT="$JUDGE_PROVIDER_DEFAULT"
    fi

    if [[ "$EFFECTIVE_JUDGE_PROVIDER_TYPE" == "openai-compatible" ]] && is_openrouter_endpoint "$EFFECTIVE_JUDGE_ENDPOINT"; then
        JUDGE_NEEDS_OPENROUTER_KEY=true
    fi
fi

if [[ "$MAIN_NEEDS_OPENROUTER_KEY" == "true" || "$JUDGE_NEEDS_OPENROUTER_KEY" == "true" ]]; then
    if [[ -z "$(trim_ws "${NCF_BENCHMARK_API_KEY:-}")" && \
          -z "$(trim_ws "${OPENROUTER_API_KEY:-}")" && \
          -z "$(trim_ws "${OPENAI_API_KEY:-}")" ]]; then
        echo "Error: OpenRouter API key not found. Export OPENROUTER_API_KEY (or NCF_BENCHMARK_API_KEY / OPENAI_API_KEY) before running against OpenRouter." >&2
        exit 1
    fi
fi

if [[ -z "$(trim_ws "$DATASET")" ]]; then
    DATASET="$HOME/.nightcodeforge/benchmarks/datasets/${SUITE}.jsonl"
fi

if [[ ! -f "$DATASET" ]]; then
    echo "Error: Benchmark dataset not found: $DATASET" >&2
    exit 1
fi

if [[ -z "$(trim_ws "$MANIFEST")" ]]; then
    if [[ "$DATASET_EXPLICIT" == "true" && "$SUITE_EXPLICIT" == "false" ]]; then
        _ds_base="$(basename "$DATASET")"
        MANIFEST_SUITE="${_ds_base%.*}"
        unset _ds_base
    else
        MANIFEST_SUITE="$SUITE"
    fi
    if [[ -n "$(trim_ws "$MANIFEST_SUITE")" ]]; then
        REPO_MANIFEST="${REPO_ROOT}/benchmarks/datasets/${MANIFEST_SUITE}.manifest.json"
        if [[ -f "$REPO_MANIFEST" ]]; then
            MANIFEST="$REPO_MANIFEST"
        fi
    fi
elif [[ ! -f "$MANIFEST" ]]; then
    echo "Error: Benchmark manifest not found: $MANIFEST" >&2
    exit 1
fi

RESUME="$(trim_ws "$RESUME")"
if [[ -n "$RESUME" ]]; then
    if [[ ! -d "$RESUME" ]]; then
        echo "Error: Benchmark resume directory not found: $RESUME" >&2
        exit 1
    fi
    RESUME="$(cd "$RESUME" && pwd)"
    if [[ ! -f "${RESUME}/results.json" ]]; then
        echo "Error: Benchmark resume directory does not contain results.json: $RESUME" >&2
        exit 1
    fi
    if [[ -z "$(trim_ws "$OUT_DIR")" ]]; then
        OUT_DIR="$RESUME"
    fi
fi

if [[ -z "$(trim_ws "$OUT_DIR")" ]]; then
    if [[ "$CONFIG_EXPLICIT" == "true" ]]; then
        _cfg_base="$(basename "$CONFIG")"
        _cfg_stem="${_cfg_base%.*}"
        _cfg_stem="${_cfg_stem%.candidates}"
        SAFE_MODEL="$(format_safe_slug "$_cfg_stem" 48)"
        unset _cfg_base _cfg_stem
    else
        if [[ "${#MODEL_LIST[@]}" -gt 1 ]]; then
            _first_slug="$(format_safe_slug "${MODEL_LIST[0]}" 38)"
            SAFE_MODEL="$(format_safe_slug "${_first_slug}-plus$((${#MODEL_LIST[@]} - 1))" 48)"
            unset _first_slug
        else
            SAFE_MODEL="$(format_safe_slug "${MODEL_LIST[0]}" 48)"
        fi
    fi
    TIMESTAMP="$(date +"%Y%m%d-%H%M%S")"
    OUT_DIR="$HOME/.nightcodeforge/benchmarks/results/${SUITE}-${SAFE_MODEL}-${TIMESTAMP}"
fi

if [[ "$CLEAN_CONTAINERS" == "true" ]]; then
    echo "[ncf-bench] Cleaning stale ncf-bench Docker containers..."
    docker ps -aq --filter "name=ncf-bench-" | xargs -r docker rm -f
fi

DOTNET_ARGS=("run")
if [[ "$NO_BUILD" == "true" ]]; then
    DOTNET_ARGS+=("--no-build")
fi

DOTNET_ARGS+=(
    "--project" "$PROJECT_PATH"
    "-c" "$CONFIGURATION"
    "--" "run"
    "--dataset" "$DATASET"
    "--suite" "$SUITE"
    "--provider" "$PROVIDER"
    "--timeout" "$TIMEOUT"
    "--concurrency" "$CONCURRENCY"
    "--out" "$OUT_DIR"
)

if [[ -n "$(trim_ws "$ENDPOINT")" ]]; then
    DOTNET_ARGS+=("--endpoint" "$ENDPOINT")
fi

if [[ "$CONFIG_EXPLICIT" == "true" ]]; then
    DOTNET_ARGS+=("--config" "$CONFIG")
else
    DOTNET_ARGS+=("--models" "$MODELS")
fi

if [[ -n "$(trim_ws "$MANIFEST")" ]]; then
    DOTNET_ARGS+=("--manifest" "$MANIFEST")
fi

if [[ "$NO_VERIFY" == "false" ]]; then
    DOTNET_ARGS+=("--verify")
else
    DOTNET_ARGS+=("--no-verify")
fi

if [[ "$NO_SKILLS" == "true" ]]; then
    DOTNET_ARGS+=("--no-skills")
fi

if [[ "$HINTS" == "true" ]]; then
    DOTNET_ARGS+=("--hints")
fi

if [[ -n "$(trim_ws "$CATEGORY")" ]]; then
    DOTNET_ARGS+=("--category" "$CATEGORY")
fi

if [[ -n "$(trim_ws "$FILTER")" ]]; then
    DOTNET_ARGS+=("--filter" "$FILTER")
fi

if [[ "$LIMIT_EXPLICIT" == "true" ]]; then
    DOTNET_ARGS+=("--limit" "$LIMIT")
fi

if [[ -n "$(trim_ws "$JUDGE_MODEL")" ]]; then
    DOTNET_ARGS+=("--judge-model" "$JUDGE_MODEL")
fi

if [[ -n "$(trim_ws "$JUDGE_PROVIDER")" ]]; then
    DOTNET_ARGS+=("--judge-provider" "$JUDGE_PROVIDER")
fi

if [[ -n "$(trim_ws "$JUDGE_ENDPOINT")" ]]; then
    DOTNET_ARGS+=("--judge-endpoint" "$JUDGE_ENDPOINT")
fi

if [[ -n "$(trim_ws "$WORKSPACES_DIR")" ]]; then
    DOTNET_ARGS+=("--workspaces-dir" "$WORKSPACES_DIR")
fi

if [[ -n "$RESUME" ]]; then
    DOTNET_ARGS+=("--resume" "$RESUME")
fi

echo "OUT_DIR=${OUT_DIR}"
exec dotnet "${DOTNET_ARGS[@]}"
