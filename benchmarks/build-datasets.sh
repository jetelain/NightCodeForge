#!/usr/bin/env bash
set -euo pipefail

# Downloads (and caches) upstream HuggingFace benchmark datasets and builds
# materialized NightCodeForge JSONL suites (v1-smoke.jsonl / v1-full.jsonl)
# directly on an Ubuntu/Linux server.

SUITE="all"
RAW_DIR="$HOME/.nightcodeforge/benchmarks/raw"
OUT_DIR="$HOME/.nightcodeforge/benchmarks/datasets"
REFRESH_RAW=false
NO_DOWNLOAD=false
CONFIGURATION="Release"
NO_BUILD=false

SWE_SHARP_URL="https://huggingface.co/datasets/microsoft/SWE-Sharp-Bench/resolve/main/swe-sharp-bench.csv"
SWEBENCH_MULTILINGUAL_URL="https://huggingface.co/datasets/SWE-bench/SWE-bench_Multilingual/resolve/main/data/test-00000-of-00001.parquet"
SWEBENCH_VERIFIED_URL="https://huggingface.co/datasets/princeton-nlp/SWE-bench_Verified/resolve/main/data/test-00000-of-00001.parquet"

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
        --suite)
            require_value "$1" "$#"
            SUITE="$2"
            shift 2
            ;;
        --suite=*)
            SUITE="${1#*=}"
            shift
            ;;
        --raw-dir)
            require_value "$1" "$#"
            RAW_DIR="$2"
            shift 2
            ;;
        --raw-dir=*)
            RAW_DIR="${1#*=}"
            shift
            ;;
        --out-dir)
            require_value "$1" "$#"
            OUT_DIR="$2"
            shift 2
            ;;
        --out-dir=*)
            OUT_DIR="${1#*=}"
            shift
            ;;
        --refresh-raw)
            REFRESH_RAW=true
            shift
            ;;
        --no-download)
            NO_DOWNLOAD=true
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
        --no-build)
            NO_BUILD=true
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

if [[ "$REFRESH_RAW" == "true" && "$NO_DOWNLOAD" == "true" ]]; then
    echo "Error: --refresh-raw and --no-download are mutually exclusive." >&2
    exit 1
fi

case "$CONFIGURATION" in
    Release|Debug) ;;
    *)
        echo "Error: --configuration must be 'Release' or 'Debug' (got '$CONFIGURATION')." >&2
        exit 1
        ;;
esac

TARGET_SUITES=()
case "$SUITE" in
    all)
        TARGET_SUITES=("v1-smoke" "v1-full")
        ;;
    v1-smoke|v1-full)
        TARGET_SUITES=("$SUITE")
        ;;
    *)
        echo "Error: --suite must be 'v1-smoke', 'v1-full', or 'all' (got '$SUITE')." >&2
        exit 1
        ;;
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

log() {
    printf '[ncf-datasets] %s\n' "$*"
}

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"
PROJECT_PATH="${REPO_ROOT}/src/NightCodeForge.Benchmark.Cli"
MANIFEST_DIR="${REPO_ROOT}/benchmarks/datasets"
PARQUET_VENV="$HOME/.nightcodeforge/benchmarks/.dataset-tools-venv"

for _suite in "${TARGET_SUITES[@]}"; do
    if [[ ! -f "${MANIFEST_DIR}/${_suite}.manifest.json" ]]; then
        echo "Error: Manifest not found: ${MANIFEST_DIR}/${_suite}.manifest.json" >&2
        exit 1
    fi
done
unset _suite

if [[ "$NO_BUILD" == "false" ]]; then
    log "Building NightCodeForge.Benchmark.Cli (${CONFIGURATION})..."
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

mkdir -p "$RAW_DIR" "$OUT_DIR"

list_manifest_sources() {
    local manifest_file="$1"
    jq -r '
        [.entries[] | select((.category // "Implementation") == "Implementation") | (.source // empty)]
        | unique
        | .[]
    ' "$manifest_file"
}

ensure_parquet_venv() {
    if [[ -x "${PARQUET_VENV}/bin/python" ]] && "${PARQUET_VENV}/bin/python" -c "import pyarrow.parquet" >/dev/null 2>&1; then
        return 0
    fi

    log "Creating Python Parquet helper venv at '${PARQUET_VENV}' (installing pyarrow)..."
    rm -rf "$PARQUET_VENV"
    python3 -m venv "$PARQUET_VENV"
    "${PARQUET_VENV}/bin/pip" install --quiet --upgrade pip
    "${PARQUET_VENV}/bin/pip" install --quiet pyarrow
}

download_file_atomic() {
    local url="$1"
    local dest="$2"
    local tmp="${dest}.tmp.$$"
    log "Downloading ${url}..."
    rm -f "$tmp"
    curl -fSL --retry 3 --retry-delay 2 "$url" -o "$tmp"
    mv -f "$tmp" "$dest"
}

convert_csv_to_jsonl() {
    local csv_path="$1"
    local jsonl_path="$2"
    local tmp="${jsonl_path}.tmp.$$"
    rm -f "$tmp"
    python3 - "$csv_path" "$tmp" <<'PYEOF'
import csv
import json
import sys

csv.field_size_limit(sys.maxsize)
csv_path, out_path = sys.argv[1], sys.argv[2]
count = 0
with open(csv_path, "r", encoding="utf-8-sig", newline="") as fin, \
     open(out_path, "w", encoding="utf-8", newline="\n") as fout:
    reader = csv.DictReader(fin)
    for row in reader:
        fout.write(json.dumps(row, ensure_ascii=False) + "\n")
        count += 1
print(f"Converted {count} rows from CSV -> {out_path}")
PYEOF
    mv -f "$tmp" "$jsonl_path"
}

convert_parquet_to_jsonl() {
    local parquet_path="$1"
    local jsonl_path="$2"
    local tmp="${jsonl_path}.tmp.$$"
    ensure_parquet_venv
    rm -f "$tmp"
    "${PARQUET_VENV}/bin/python" - "$parquet_path" "$tmp" <<'PYEOF'
import json
import sys
import pyarrow.parquet as pq

parquet_path, out_path = sys.argv[1], sys.argv[2]
table = pq.read_table(parquet_path)
rows = table.to_pylist()
with open(out_path, "w", encoding="utf-8", newline="\n") as fout:
    for row in rows:
        fout.write(json.dumps(row, ensure_ascii=False, default=str) + "\n")
print(f"Converted {len(rows)} rows from Parquet -> {out_path}")
PYEOF
    mv -f "$tmp" "$jsonl_path"
}

ensure_raw_jsonl() {
    local source_name="$1"
    local raw_jsonl="${RAW_DIR}/${source_name}.jsonl"

    if [[ -s "$raw_jsonl" && "$REFRESH_RAW" == "false" ]]; then
        log "Using cached raw dataset '${raw_jsonl}'."
        return 0
    fi

    if [[ "$NO_DOWNLOAD" == "true" ]]; then
        echo "Error: Cached raw dataset missing and --no-download specified: ${raw_jsonl}" >&2
        exit 1
    fi

    case "$source_name" in
        swe-sharp-bench)
            local raw_csv="${RAW_DIR}/swe-sharp-bench.csv"
            if [[ ! -s "$raw_csv" || "$REFRESH_RAW" == "true" ]]; then
                download_file_atomic "$SWE_SHARP_URL" "$raw_csv"
            fi
            log "Converting '${raw_csv}' -> '${raw_jsonl}'..."
            convert_csv_to_jsonl "$raw_csv" "$raw_jsonl"
            ;;
        swebench-multilingual)
            local raw_parquet="${RAW_DIR}/swebench-multilingual.parquet"
            if [[ ! -s "$raw_parquet" || "$REFRESH_RAW" == "true" ]]; then
                download_file_atomic "$SWEBENCH_MULTILINGUAL_URL" "$raw_parquet"
            fi
            log "Converting '${raw_parquet}' -> '${raw_jsonl}'..."
            convert_parquet_to_jsonl "$raw_parquet" "$raw_jsonl"
            ;;
        swebench-verified)
            local raw_parquet="${RAW_DIR}/swebench-verified.parquet"
            if [[ ! -s "$raw_parquet" || "$REFRESH_RAW" == "true" ]]; then
                download_file_atomic "$SWEBENCH_VERIFIED_URL" "$raw_parquet"
            fi
            log "Converting '${raw_parquet}' -> '${raw_jsonl}'..."
            convert_parquet_to_jsonl "$raw_parquet" "$raw_jsonl"
            ;;
        *)
            echo "Error: No automatic upstream download configured for dataset source '${source_name}'. Place '${raw_jsonl}' manually or use --no-download after providing it." >&2
            exit 1
            ;;
    esac
}

split_suffix_for_source() {
    case "$1" in
        swe-sharp-bench) echo "csharp" ;;
        swebench-multilingual) echo "multilingual" ;;
        swebench-verified) echo "python" ;;
        *) echo "$1" ;;
    esac
}

# Collect all unique external sources needed across target suites
NEEDED_SOURCES=()
for _suite in "${TARGET_SUITES[@]}"; do
    _manifest="${MANIFEST_DIR}/${_suite}.manifest.json"
    while IFS= read -r _src; do
        [[ -z "$_src" ]] && continue
        _already=false
        for _existing in "${NEEDED_SOURCES[@]:-}"; do
            if [[ "$_existing" == "$_src" ]]; then
                _already=true
                break
            fi
        done
        if [[ "$_already" == "false" ]]; then
            NEEDED_SOURCES+=("$_src")
        fi
    done < <(list_manifest_sources "$_manifest")
done
unset _suite _manifest _src _already _existing

for _src in "${NEEDED_SOURCES[@]}"; do
    ensure_raw_jsonl "$_src"
done
unset _src

BUILT_FILES=()
for _suite in "${TARGET_SUITES[@]}"; do
    _manifest="${MANIFEST_DIR}/${_suite}.manifest.json"
    _merge_inputs=()

    while IFS= read -r _src; do
        [[ -z "$_src" ]] && continue
        _suffix="$(split_suffix_for_source "$_src")"
        _split_out="${OUT_DIR}/${_suite}-${_suffix}.jsonl"
        log "Importing '${_src}' for '${_suite}' -> '${_split_out}'..."
        dotnet "$CLI_DLL_PATH" dataset import \
            --source "$_src" \
            --input "${RAW_DIR}/${_src}.jsonl" \
            --manifest "$_manifest" \
            --out "$_split_out"
        _merge_inputs+=("--input" "$_split_out")
    done < <(list_manifest_sources "$_manifest")

    _suite_out="${OUT_DIR}/${_suite}.jsonl"
    log "Merging suite '${_suite}' -> '${_suite_out}'..."
    dotnet "$CLI_DLL_PATH" dataset merge \
        --manifest "$_manifest" \
        "${_merge_inputs[@]}" \
        --out "$_suite_out"
    BUILT_FILES+=("$_suite_out")
done
unset _suite _manifest _src _suffix _split_out _merge_inputs _suite_out

log "Materialized datasets:"
for _f in "${BUILT_FILES[@]}"; do
    _lines="$(wc -l < "$_f")"
    log "  ${_f} (${_lines} instances)"
done
unset _f _lines
