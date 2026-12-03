#!/usr/bin/env bash
set -euo pipefail

# Updates NightCodeForge on an Ubuntu benchmark server:
#   1. git pull --ff-only
#   2. Build NightCodeForge.Benchmark.Cli
#   3. Rebuild materialized datasets when manifests/crafted files changed (or --rebuild-datasets)
#   4. Refresh Docker base images when missing, >= 25 days old, or --rebuild-images
#   5. Optionally run v1-smoke golden validation (--validate-smoke)

REBUILD_DATASETS=false
REFRESH_RAW=false
REBUILD_IMAGES=false
SUITE="all"
VALIDATE_SMOKE=false
CONFIGURATION="Release"

usage() {
    cat <<'EOF'
Usage: ./benchmarks/update-server.sh [options]

Options:
  --rebuild-datasets              Always rebuild materialized datasets via build-datasets.sh
  --refresh-raw                   Re-download upstream raw datasets (implies --rebuild-datasets)
  --rebuild-images                Force rebuild of ncf-agent-base:v6 and ncf-bench-python-3.11:v1
  --suite <v1-smoke|v1-full|all>  Suite(s) passed to build-datasets.sh (default: all)
  --validate-smoke                Run ./benchmarks/validate-golden.sh --suite v1-smoke --no-verify after updating
  --configuration <Release|Debug> Build configuration (default: Release)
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
        --rebuild-datasets)
            REBUILD_DATASETS=true
            shift
            ;;
        --refresh-raw)
            REFRESH_RAW=true
            REBUILD_DATASETS=true
            shift
            ;;
        --rebuild-images)
            REBUILD_IMAGES=true
            shift
            ;;
        --suite)
            require_value "$1" "$#"
            SUITE="$2"
            shift 2
            ;;
        --suite=*)
            SUITE="${1#*=}"
            shift
            ;;
        --validate-smoke)
            VALIDATE_SMOKE=true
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

case "$CONFIGURATION" in
    Release|Debug) ;;
    *)
        echo "Error: --configuration must be 'Release' or 'Debug' (got '$CONFIGURATION')." >&2
        exit 1
        ;;
esac

case "$SUITE" in
    all|v1-smoke|v1-full) ;;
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
    printf '[ncf-update] %s\n' "$*"
}

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"
PROJECT_PATH="${REPO_ROOT}/src/NightCodeForge.Benchmark.Cli"
DATASETS_OUT_DIR="$HOME/.nightcodeforge/benchmarks/datasets"

BEFORE_SHA="$(git -C "$REPO_ROOT" rev-parse HEAD)"
log "Current commit: ${BEFORE_SHA:0:8}"

log "Pulling latest changes (git pull --ff-only)..."
git -C "$REPO_ROOT" pull --ff-only
AFTER_SHA="$(git -C "$REPO_ROOT" rev-parse HEAD)"

# Ensure benchmark shell scripts remain executable even when committed from Windows (100644)
chmod +x "$SCRIPT_DIR"/*.sh 2>/dev/null || true

if [[ "$BEFORE_SHA" == "$AFTER_SHA" ]]; then
    log "Repository already up to date (${AFTER_SHA:0:8})."
else
    log "Updated repository: ${BEFORE_SHA:0:8} -> ${AFTER_SHA:0:8}"
fi

log "Building NightCodeForge.Benchmark.Cli (${CONFIGURATION})..."
dotnet build "$PROJECT_PATH" -c "$CONFIGURATION" --nologo

DATASET_STATUS="skipped (up to date)"
SHOULD_REBUILD_DATASETS="$REBUILD_DATASETS"
REBUILD_REASON="requested"

if [[ "$SHOULD_REBUILD_DATASETS" == "false" ]]; then
    if [[ ! -s "${DATASETS_OUT_DIR}/v1-smoke.jsonl" || ! -s "${DATASETS_OUT_DIR}/v1-full.jsonl" ]]; then
        SHOULD_REBUILD_DATASETS=true
        REBUILD_REASON="missing materialized dataset(s)"
    elif [[ "$BEFORE_SHA" != "$AFTER_SHA" ]]; then
        if git -C "$REPO_ROOT" diff --name-only "$BEFORE_SHA" "$AFTER_SHA" -- benchmarks/datasets/ | grep -qE '\.(json|jsonl)$'; then
            SHOULD_REBUILD_DATASETS=true
            REBUILD_REASON="benchmarks/datasets/ changed between ${BEFORE_SHA:0:8} and ${AFTER_SHA:0:8}"
        fi
    fi
fi

if [[ "$SHOULD_REBUILD_DATASETS" == "true" ]]; then
    log "Rebuilding datasets (${REBUILD_REASON})..."
    BUILD_DS_ARGS=(--suite "$SUITE" --configuration "$CONFIGURATION" --no-build)
    if [[ "$REFRESH_RAW" == "true" ]]; then
        BUILD_DS_ARGS+=(--refresh-raw)
    fi
    "$SCRIPT_DIR/build-datasets.sh" "${BUILD_DS_ARGS[@]}"
    DATASET_STATUS="rebuilt (${REBUILD_REASON})"
else
    log "No manifest/crafted dataset changes detected; skipping dataset rebuild."
fi

IMAGE_STATUS="ok"
SHOULD_REBUILD_IMAGES="$REBUILD_IMAGES"
IMAGE_REASON="requested (--rebuild-images)"

if [[ "$SHOULD_REBUILD_IMAGES" == "false" ]]; then
    CREATED_AT="$(docker image inspect -f '{{.Created}}' ncf-agent-base:v6 2>/dev/null || true)"
    if [[ -z "$CREATED_AT" ]]; then
        SHOULD_REBUILD_IMAGES=true
        IMAGE_REASON="ncf-agent-base:v6 is missing"
    else
        IMAGE_AGE_DAYS="$(python3 - "$CREATED_AT" <<'PYEOF'
import re
import sys
from datetime import datetime, timezone

raw = sys.argv[1].strip()
if raw.endswith("Z"):
    raw = raw[:-1] + "+00:00"
raw = re.sub(r"(\.\d{6})\d+", r"\1", raw)
try:
    dt = datetime.fromisoformat(raw)
    if dt.tzinfo is None:
        dt = dt.replace(tzinfo=timezone.utc)
    age = (datetime.now(timezone.utc) - dt.astimezone(timezone.utc)).total_seconds() / 86400.0
    print(f"{age:.1f}")
except Exception:
    print("999.0")
PYEOF
)"
        IS_STALE="$(python3 - "$IMAGE_AGE_DAYS" <<'PYEOF'
import sys
print("true" if float(sys.argv[1]) >= 25.0 else "false")
PYEOF
)"
        if [[ "$IS_STALE" == "true" ]]; then
            SHOULD_REBUILD_IMAGES=true
            IMAGE_REASON="ncf-agent-base:v6 age is ${IMAGE_AGE_DAYS}d (>= 25d threshold)"
        else
            IMAGE_STATUS="ok (age ${IMAGE_AGE_DAYS}d < 25d)"
        fi
    fi
fi

if [[ "$SHOULD_REBUILD_IMAGES" == "true" ]]; then
    log "Refreshing Docker images (${IMAGE_REASON})..."
    "$SCRIPT_DIR/setup-ubuntu.sh" --rebuild-images --skip-tools
    IMAGE_STATUS="rebuilt (${IMAGE_REASON})"
else
    log "Docker base image is fresh: ${IMAGE_STATUS}."
fi

SMOKE_STATUS="skipped"
if [[ "$VALIDATE_SMOKE" == "true" ]]; then
    log "Running v1-smoke golden validation (--no-verify)..."
    "$SCRIPT_DIR/validate-golden.sh" --suite v1-smoke --no-verify --no-build --configuration "$CONFIGURATION"
    SMOKE_STATUS="passed"
fi

log "Update summary:"
log "  Commit:   ${BEFORE_SHA:0:8} -> ${AFTER_SHA:0:8}"
log "  Datasets: ${DATASET_STATUS}"
log "  Images:   ${IMAGE_STATUS}"
log "  Smoke:    ${SMOKE_STATUS}"
