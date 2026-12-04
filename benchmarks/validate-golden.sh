#!/usr/bin/env bash
set -euo pipefail

# Thin Linux wrapper around `ncf-bench dataset validate --write-summary`.

SUITE="v1-full"
SUITE_EXPLICIT=false
DATASET=""
DATASET_EXPLICIT=false
MANIFEST=""
CATEGORY=""
LANGUAGE=""
FILTER=""
LIMIT=0
LIMIT_EXPLICIT=false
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
  --concurrency <N>              Parallel validation workers (default: 1)
  --workspaces-dir <dir>         Override ephemeral workspaces root directory
  --out-dir <dir>                Output directory (default: ~/.nightcodeforge/benchmarks/validations/...)
  --resume <dir|summary.json>    Resume an interrupted or failing validation run
  --configuration <Release|Debug> Build configuration (default: Release)
  --no-verify                    Patch and frontmatter check only (no containers)
  --no-build                     Skip dotnet build before running
  --clean-containers             Remove stale ncf-bench-* Docker containers before running
  --stop-on-failure              Abort immediately after the first failing instance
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
        --suite) require_value "$1" "$#"; SUITE="$2"; SUITE_EXPLICIT=true; shift 2 ;;
        --suite=*) SUITE="${1#*=}"; SUITE_EXPLICIT=true; shift ;;
        --dataset) require_value "$1" "$#"; DATASET="$2"; DATASET_EXPLICIT=true; shift 2 ;;
        --dataset=*) DATASET="${1#*=}"; DATASET_EXPLICIT=true; shift ;;
        --manifest) require_value "$1" "$#"; MANIFEST="$2"; shift 2 ;;
        --manifest=*) MANIFEST="${1#*=}"; shift ;;
        --category) require_value "$1" "$#"; CATEGORY="$2"; shift 2 ;;
        --category=*) CATEGORY="${1#*=}"; shift ;;
        --language) require_value "$1" "$#"; LANGUAGE="$2"; shift 2 ;;
        --language=*) LANGUAGE="${1#*=}"; shift ;;
        --filter) require_value "$1" "$#"; FILTER="$2"; shift 2 ;;
        --filter=*) FILTER="${1#*=}"; shift ;;
        --limit) require_value "$1" "$#"; LIMIT="$2"; LIMIT_EXPLICIT=true; shift 2 ;;
        --limit=*) LIMIT="${1#*=}"; LIMIT_EXPLICIT=true; shift ;;
        --concurrency) require_value "$1" "$#"; CONCURRENCY="$2"; shift 2 ;;
        --concurrency=*) CONCURRENCY="${1#*=}"; shift ;;
        --workspaces-dir) require_value "$1" "$#"; WORKSPACES_DIR="$2"; shift 2 ;;
        --workspaces-dir=*) WORKSPACES_DIR="${1#*=}"; shift ;;
        --out-dir|--out) require_value "$1" "$#"; OUT_DIR="$2"; shift 2 ;;
        --out-dir=*|--out=*) OUT_DIR="${1#*=}"; shift ;;
        --resume) require_value "$1" "$#"; RESUME="$2"; shift 2 ;;
        --resume=*) RESUME="${1#*=}"; shift ;;
        --configuration) require_value "$1" "$#"; CONFIGURATION="$2"; shift 2 ;;
        --configuration=*) CONFIGURATION="${1#*=}"; shift ;;
        --no-verify) NO_VERIFY=true; shift ;;
        --no-build) NO_BUILD=true; shift ;;
        --clean-containers) CLEAN_CONTAINERS=true; shift ;;
        --stop-on-failure) STOP_ON_FAILURE=true; shift ;;
        -h|--help) usage; exit 0 ;;
        *) echo "Error: Unknown option '$1'" >&2; usage >&2; exit 1 ;;
    esac
done

case "$CONFIGURATION" in
    Release|Debug) ;;
    *) echo "Error: --configuration must be 'Release' or 'Debug' (got '$CONFIGURATION')." >&2; exit 1 ;;
esac

if [[ "$LIMIT_EXPLICIT" == "true" ]] && ! [[ "$LIMIT" =~ ^[1-9][0-9]*$ ]]; then
    echo "Error: --limit must be a positive integer ($LIMIT)." >&2
    exit 1
fi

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

CLI_ARGS=(
    "$CLI_DLL_PATH" "dataset" "validate"
    "--write-summary"
    "--manifest-dir" "$MANIFEST_DIR"
    "--configuration" "$CONFIGURATION"
    "--rerun-prefix" "./benchmarks/validate-golden.sh"
    "--concurrency" "$CONCURRENCY"
)

if [[ "$SUITE_EXPLICIT" == "true" || ( "$DATASET_EXPLICIT" == "false" && -z "$RESUME" ) ]]; then
    CLI_ARGS+=("--suite" "$SUITE")
fi
if [[ "$DATASET_EXPLICIT" == "true" ]]; then CLI_ARGS+=("--dataset" "$DATASET"); fi
if [[ -n "$MANIFEST" ]]; then CLI_ARGS+=("--manifest" "$MANIFEST"); fi
if [[ -n "$CATEGORY" ]]; then CLI_ARGS+=("--category" "$CATEGORY"); fi
if [[ -n "$LANGUAGE" ]]; then CLI_ARGS+=("--language" "$LANGUAGE"); fi
if [[ -n "$FILTER" ]]; then CLI_ARGS+=("--filter" "$FILTER"); fi
if [[ "$LIMIT_EXPLICIT" == "true" ]]; then CLI_ARGS+=("--limit" "$LIMIT"); fi
if [[ -n "$WORKSPACES_DIR" ]]; then CLI_ARGS+=("--workspaces-dir" "$WORKSPACES_DIR"); fi
if [[ -n "$OUT_DIR" ]]; then CLI_ARGS+=("--out-dir" "$OUT_DIR"); fi
if [[ -n "$RESUME" ]]; then CLI_ARGS+=("--resume" "$RESUME"); fi
if [[ "$NO_VERIFY" == "true" ]]; then CLI_ARGS+=("--no-verify"); fi
if [[ "$STOP_ON_FAILURE" == "true" ]]; then CLI_ARGS+=("--stop-on-failure"); fi

exec dotnet "${CLI_ARGS[@]}"
