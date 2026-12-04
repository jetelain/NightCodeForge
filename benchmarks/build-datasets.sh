#!/usr/bin/env bash
set -euo pipefail

# Thin Linux wrapper around `ncf-bench dataset build`.

SUITE="all"
RAW_DIR=""
OUT_DIR=""
REFRESH_RAW=false
NO_DOWNLOAD=false
CONFIGURATION="Release"
NO_BUILD=false

usage() {
    cat <<'EOF'
Usage: ./benchmarks/build-datasets.sh [options]

Options:
  --suite <v1-smoke|v1-full|all>  Suite(s) to materialize (default: all)
  --raw-dir <dir>                 Cache directory for downloaded/converted raw datasets
                                  (default: ~/.nightcodeforge/benchmarks/raw)
  --out-dir <dir>                 Output directory for materialized suite JSONLs
                                  (default: ~/.nightcodeforge/benchmarks/datasets)
  --refresh-raw                   Force re-download and reconversion of raw upstream datasets
  --no-download                   Offline mode; fail if cached raw JSONL files are missing
  --configuration <Release|Debug> Build configuration (default: Release)
  --no-build                      Skip dotnet build and use compiled NightCodeForge.Benchmark.Cli.dll
  -h, --help                      Show this help message and exit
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
        --suite) require_value "$1" "$#"; SUITE="$2"; shift 2 ;;
        --suite=*) SUITE="${1#*=}"; shift ;;
        --raw-dir) require_value "$1" "$#"; RAW_DIR="$2"; shift 2 ;;
        --raw-dir=*) RAW_DIR="${1#*=}"; shift ;;
        --out-dir|--out) require_value "$1" "$#"; OUT_DIR="$2"; shift 2 ;;
        --out-dir=*|--out=*) OUT_DIR="${1#*=}"; shift ;;
        --refresh-raw) REFRESH_RAW=true; shift ;;
        --no-download) NO_DOWNLOAD=true; shift ;;
        --configuration) require_value "$1" "$#"; CONFIGURATION="$2"; shift 2 ;;
        --configuration=*) CONFIGURATION="${1#*=}"; shift ;;
        --no-build) NO_BUILD=true; shift ;;
        -h|--help) usage; exit 0 ;;
        *) echo "Error: Unknown option '$1'" >&2; usage >&2; exit 1 ;;
    esac
done

case "$CONFIGURATION" in
    Release|Debug) ;;
    *) echo "Error: --configuration must be 'Release' or 'Debug' (got '$CONFIGURATION')." >&2; exit 1 ;;
esac

if [[ "$REFRESH_RAW" == "true" && "$NO_DOWNLOAD" == "true" ]]; then
    echo "Error: --refresh-raw and --no-download are mutually exclusive." >&2
    exit 1
fi

case "$SUITE" in
    all|v1-smoke|v1-full) ;;
    *) echo "Error: --suite must be 'v1-smoke', 'v1-full', or 'all' (got '$SUITE')." >&2; exit 1 ;;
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

if [[ "$NO_BUILD" == "false" ]]; then
    printf '[ncf-datasets] Building NightCodeForge.Benchmark.Cli (%s)...\n' "$CONFIGURATION"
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

CLI_ARGS=("$CLI_DLL_PATH" "dataset" "build" "--suite" "$SUITE" "--manifest-dir" "$MANIFEST_DIR")
if [[ -n "$RAW_DIR" ]]; then CLI_ARGS+=("--raw-dir" "$RAW_DIR"); fi
if [[ -n "$OUT_DIR" ]]; then CLI_ARGS+=("--out-dir" "$OUT_DIR"); fi
if [[ "$REFRESH_RAW" == "true" ]]; then CLI_ARGS+=("--refresh-raw"); fi
if [[ "$NO_DOWNLOAD" == "true" ]]; then CLI_ARGS+=("--no-download"); fi

exec dotnet "${CLI_ARGS[@]}"
