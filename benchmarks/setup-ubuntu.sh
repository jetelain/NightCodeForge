#!/usr/bin/env bash
set -euo pipefail

# NightCodeForge Crucible Benchmark Ubuntu Server Setup Script
# Provisions Docker Engine, .NET SDKs (8.0 + 10.0), rustup, host runtime libraries,
# NCF companion .NET tools, benchmark directories, and pre-built Docker images.

SKIP_DOCKER_IMAGES=false
REBUILD_IMAGES=false
SKIP_TOOLS=false
OLLAMA_URL="http://localhost:11434"

usage() {
    cat <<'EOF'
Usage: ./benchmarks/setup-ubuntu.sh [options]

Options:
  --skip-docker-images   Skip pre-building ncf-agent-base:v6 and ncf-bench-python-3.11:v1
  --rebuild-images       Force rebuild of Docker images even if already present
  --skip-tools           Skip installing companion .NET global tools (csnav, codecondenser, mdfetch)
  --ollama-url <url>     Ollama endpoint to verify (default: http://localhost:11434)
  -h, --help             Show this help message and exit
EOF
}

while [[ $# -gt 0 ]]; do
    case "$1" in
        --skip-docker-images)
            SKIP_DOCKER_IMAGES=true
            shift
            ;;
        --rebuild-images)
            REBUILD_IMAGES=true
            shift
            ;;
        --skip-tools)
            SKIP_TOOLS=true
            shift
            ;;
        --ollama-url)
            if [[ $# -lt 2 ]]; then
                echo "Error: --ollama-url requires a value." >&2
                exit 2
            fi
            OLLAMA_URL="$2"
            shift 2
            ;;
        --ollama-url=*)
            OLLAMA_URL="${1#*=}"
            shift
            ;;
        -h|--help)
            usage
            exit 0
            ;;
        *)
            echo "Error: Unknown option '$1'" >&2
            usage >&2
            exit 2
            ;;
    esac
done

if [[ "${EUID:-$(id -u)}" -eq 0 ]]; then
    echo "Error: Do not run setup-ubuntu.sh as root directly. Run as your regular benchmark user (with sudo privileges)." >&2
    exit 1
fi

if ! command -v sudo >/dev/null 2>&1; then
    echo "Error: 'sudo' is required to install system packages and configure Docker." >&2
    exit 1
fi

log() {
    printf '[ncf-setup] %s\n' "$*"
}

warn() {
    printf '[ncf-setup] WARNING: %s\n' "$*" >&2
}

# Detect existing .NET root (/usr/lib/dotnet on Ubuntu apt vs /usr/share/dotnet)
if [[ -x "/usr/lib/dotnet/dotnet" ]]; then
    DOTNET_INSTALL_DIR="/usr/lib/dotnet"
else
    DOTNET_INSTALL_DIR="/usr/share/dotnet"
fi

# Ensure standard paths are available in the current session
export DOTNET_ROOT="${DOTNET_INSTALL_DIR}"
export PATH="$HOME/.dotnet/tools:$HOME/.cargo/bin:${DOTNET_INSTALL_DIR}:/usr/local/bin:$PATH"

# Read OS metadata
OS_ID="ubuntu"
OS_VERSION_ID="24.04"
OS_CODENAME="noble"
if [[ -r /etc/os-release ]]; then
    # shellcheck disable=SC1091
    source /etc/os-release
    OS_ID="${ID:-ubuntu}"
    OS_VERSION_ID="${VERSION_ID:-24.04}"
    OS_CODENAME="${VERSION_CODENAME:-noble}"
fi

ARCH="$(uname -m)"
log "Detected host: ${OS_ID} ${OS_VERSION_ID} (${OS_CODENAME}), arch=${ARCH}, user=${USER}"

# ------------------------------------------------------------------------------
# 1. Base & container-ABI-matching host packages
# ------------------------------------------------------------------------------
log "Installing base utilities and container-ABI-matching host packages via apt..."
sudo apt-get update
sudo DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
    git \
    curl \
    ca-certificates \
    gnupg \
    jq \
    tmux \
    ripgrep \
    procps \
    build-essential \
    unzip \
    tar \
    gzip \
    python3 \
    python3-venv \
    python3-pip \
    nodejs \
    npm \
    libicu-dev \
    libunwind8 \
    fontconfig \
    fonts-liberation \
    fonts-dejavu-core

# ------------------------------------------------------------------------------
# 2. Docker Engine
# ------------------------------------------------------------------------------
if ! command -v docker >/dev/null 2>&1; then
    log "Docker not found; installing Docker Engine..."
    DOCKER_CE_AVAILABLE=false
    if curl -sfI "https://download.docker.com/linux/ubuntu/dists/${OS_CODENAME}/Release" >/dev/null 2>&1; then
        DOCKER_CE_AVAILABLE=true
    fi

    if [[ "$DOCKER_CE_AVAILABLE" == "true" ]]; then
        log "Adding official Docker apt repository for '${OS_CODENAME}'..."
        sudo install -m 0755 -d /etc/apt/keyrings
        curl -fsSL https://download.docker.com/linux/ubuntu/gpg | sudo gpg --dearmor --yes -o /etc/apt/keyrings/docker.gpg
        sudo chmod a+r /etc/apt/keyrings/docker.gpg

        DPKG_ARCH="$(dpkg --print-architecture)"
        echo "deb [arch=${DPKG_ARCH} signed-by=/etc/apt/keyrings/docker.gpg] https://download.docker.com/linux/ubuntu ${OS_CODENAME} stable" | \
            sudo tee /etc/apt/sources.list.d/docker.list >/dev/null

        sudo apt-get update
        sudo DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
            docker-ce \
            docker-ce-cli \
            containerd.io \
            docker-buildx-plugin
    else
        log "Docker CE repo not published for '${OS_CODENAME}'; falling back to Ubuntu docker.io + docker-buildx..."
        sudo DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
            docker.io \
            docker-buildx
    fi
else
    log "Docker is already installed: $(docker --version)"
fi

if command -v systemctl >/dev/null 2>&1; then
    sudo systemctl enable --now docker
fi

DOCKER_GROUP_ADDED=false
if ! id -nG "$USER" | tr ' ' '\n' | grep -qx 'docker'; then
    log "Adding '$USER' to the 'docker' group..."
    sudo usermod -aG docker "$USER"
    DOCKER_GROUP_ADDED=true
fi

run_docker() {
    if docker info >/dev/null 2>&1; then
        docker "$@"
    else
        sudo docker "$@"
    fi
}

log "Docker server version: $(run_docker info --format '{{.ServerVersion}}')"

# ------------------------------------------------------------------------------
# 3. .NET SDKs (8.0 + 10.0) in ${DOTNET_INSTALL_DIR}
# ------------------------------------------------------------------------------
DOTNET_BIN="${DOTNET_INSTALL_DIR}/dotnet"
DOTNET_INSTALL_SCRIPT="$(mktemp /tmp/dotnet-install.XXXXXX.sh)"
trap 'rm -f "$DOTNET_INSTALL_SCRIPT"' EXIT

INSTALLED_SDKS=""
if [[ -x "$DOTNET_BIN" ]]; then
    INSTALLED_SDKS="$("$DOTNET_BIN" --list-sdks 2>/dev/null || true)"
fi

NEED_DOTNET_8=true
NEED_DOTNET_10=true
if echo "$INSTALLED_SDKS" | grep -qE '^8\.'; then
    NEED_DOTNET_8=false
fi
if echo "$INSTALLED_SDKS" | grep -qE '^10\.'; then
    NEED_DOTNET_10=false
fi

if [[ "$NEED_DOTNET_8" == "true" || "$NEED_DOTNET_10" == "true" ]]; then
    log "Downloading Microsoft dotnet-install.sh..."
    curl -fsSL https://dot.net/v1/dotnet-install.sh -o "$DOTNET_INSTALL_SCRIPT"
    chmod +x "$DOTNET_INSTALL_SCRIPT"
    sudo mkdir -p "$DOTNET_INSTALL_DIR"

    if [[ "$NEED_DOTNET_8" == "true" ]]; then
        log "Installing .NET SDK 8.0 into ${DOTNET_INSTALL_DIR}..."
        DOTNET8_ARGS=(--channel 8.0 --install-dir "$DOTNET_INSTALL_DIR" --no-path)
        if [[ -x "$DOTNET_BIN" ]]; then
            DOTNET8_ARGS+=(--skip-non-versioned-files)
        fi
        sudo "$DOTNET_INSTALL_SCRIPT" "${DOTNET8_ARGS[@]}"
    else
        log ".NET SDK 8.0 is already installed."
    fi

    if [[ "$NEED_DOTNET_10" == "true" ]]; then
        log "Installing .NET SDK 10.0 into ${DOTNET_INSTALL_DIR}..."
        DOTNET10_ARGS=(--channel 10.0 --install-dir "$DOTNET_INSTALL_DIR" --no-path)
        if [[ -x "$DOTNET_BIN" ]]; then
            DOTNET10_ARGS+=(--skip-non-versioned-files)
        fi
        sudo "$DOTNET_INSTALL_SCRIPT" "${DOTNET10_ARGS[@]}"
    else
        log ".NET SDK 10.0 is already installed."
    fi
else
    log ".NET SDK 8.0 and 10.0 are already installed."
fi

EXISTING_DOTNET_CMD="$(command -v dotnet 2>/dev/null || true)"
EXISTING_DOTNET_REAL=""
if [[ -n "$EXISTING_DOTNET_CMD" ]]; then
    EXISTING_DOTNET_REAL="$(readlink -f "$EXISTING_DOTNET_CMD" 2>/dev/null || true)"
fi
if [[ "$EXISTING_DOTNET_REAL" != "$DOTNET_BIN" ]]; then
    sudo ln -sf "$DOTNET_BIN" /usr/local/bin/dotnet
fi

log "Writing /etc/profile.d/ncf-dotnet.sh..."
sudo tee /etc/profile.d/ncf-dotnet.sh >/dev/null <<EOF
export DOTNET_ROOT="${DOTNET_INSTALL_DIR}"
case ":\$PATH:" in
    *":${DOTNET_INSTALL_DIR}:"*) ;;
    *) export PATH="${DOTNET_INSTALL_DIR}:\$PATH" ;;
esac
if [ -d "\$HOME/.dotnet/tools" ]; then
    case ":\$PATH:" in
        *":\$HOME/.dotnet/tools:"*) ;;
        *) export PATH="\$HOME/.dotnet/tools:\$PATH" ;;
    esac
fi
EOF
sudo chmod 0644 /etc/profile.d/ncf-dotnet.sh

update_shell_rc_env() {
    local rc_file="$1"
    touch "$rc_file"

    python3 - "$rc_file" "$DOTNET_INSTALL_DIR" <<'PYEOF'
import sys

rc_path = sys.argv[1]
dotnet_dir = sys.argv[2]
start_marker = "# >>> ncf-bench-env >>>"
end_marker = "# <<< ncf-bench-env <<<"
block = f"""# >>> ncf-bench-env >>>
export DOTNET_ROOT="{dotnet_dir}"
for _ncf_dir in "{dotnet_dir}" "$HOME/.dotnet/tools" "$HOME/.cargo/bin"; do
    if [ -d "$_ncf_dir" ]; then
        case ":$PATH:" in
            *":$_ncf_dir:"*) ;;
            *) PATH="$_ncf_dir:$PATH" ;;
        esac
    fi
done
unset _ncf_dir
export PATH
# <<< ncf-bench-env <<<"""

with open(rc_path, "r", encoding="utf-8") as f:
    content = f.read()

if start_marker in content and end_marker in content:
    before, rest = content.split(start_marker, 1)
    _, after = rest.split(end_marker, 1)
    new_content = before.rstrip("\n") + ("\n\n" if before.strip() else "") + block + "\n" + after.lstrip("\n")
else:
    new_content = content.rstrip("\n") + ("\n\n" if content.strip() else "") + block + "\n"

with open(rc_path, "w", encoding="utf-8", newline="\n") as f:
    f.write(new_content)
PYEOF
}

update_shell_rc_env "$HOME/.bashrc"
update_shell_rc_env "$HOME/.profile"

log "Installed .NET SDKs:"
dotnet --list-sdks

# ------------------------------------------------------------------------------
# 4. Rust via rustup
# ------------------------------------------------------------------------------
if ! command -v rustup >/dev/null 2>&1; then
    log "Installing Rust toolchain via rustup..."
    curl --proto '=https' --tlsv1.2 -sSf https://sh.rustup.rs | sh -s -- -y --default-toolchain stable
else
    log "rustup is already installed: $(rustup --version 2>/dev/null | head -n1)"
fi

export PATH="$HOME/.cargo/bin:$PATH"
if ! rustup show active-toolchain >/dev/null 2>&1; then
    log "Configuring default stable Rust toolchain..."
    rustup default stable
fi

CARGO_REAL="$(rustup which cargo)"
RUSTC_REAL="$(rustup which rustc)"
log "Verified rustup cargo: ${CARGO_REAL}"
log "Verified rustup rustc: ${RUSTC_REAL}"

# ------------------------------------------------------------------------------
# 5. Companion .NET global tools
# ------------------------------------------------------------------------------
mkdir -p "$HOME/.dotnet/tools"
if [[ "$SKIP_TOOLS" == "false" ]]; then
    INSTALLED_TOOLS="$(dotnet tool list -g 2>/dev/null || true)"
    install_dotnet_tool_if_missing() {
        local package_id="$1"
        local cmd_name="$2"
        if echo "$INSTALLED_TOOLS" | grep -qiE "^${package_id}[[:space:]]"; then
            log "Companion tool '${cmd_name}' (${package_id}) is already installed."
        else
            log "Installing companion tool '${cmd_name}' (${package_id})..."
            dotnet tool install -g "$package_id"
        fi
    }

    install_dotnet_tool_if_missing "Pmad.CSharpNav" "csnav"
    install_dotnet_tool_if_missing "Pmad.CodeCondenser" "codecondenser"
    install_dotnet_tool_if_missing "Pmad.MarkdownFetch" "mdfetch"
else
    log "Skipping companion .NET tools installation (--skip-tools)."
fi

# ------------------------------------------------------------------------------
# 6. Benchmark directories
# ------------------------------------------------------------------------------
log "Creating NightCodeForge benchmark directories under '$HOME/.nightcodeforge'..."
mkdir -p \
    "$HOME/.nightcodeforge/benchmarks/datasets" \
    "$HOME/.nightcodeforge/benchmarks/repos" \
    "$HOME/.nightcodeforge/benchmarks/results" \
    "$HOME/.nightcodeforge/benchmarks/validations" \
    "$HOME/.nightcodeforge/benchmarks/workspaces" \
    "$HOME/.nightcodeforge/skills"

# ------------------------------------------------------------------------------
# 7. Pre-build Docker images & run ABI smoke tests
# ------------------------------------------------------------------------------
if [[ "$SKIP_DOCKER_IMAGES" == "false" ]]; then
    BASE_UBUNTU_TAG="24.04"
    if [[ "$OS_ID" == "ubuntu" && -n "$OS_VERSION_ID" ]]; then
        if curl -sf "https://hub.docker.com/v2/repositories/library/ubuntu/tags/${OS_VERSION_ID}" >/dev/null 2>&1; then
            BASE_UBUNTU_TAG="$OS_VERSION_ID"
        else
            warn "Docker Hub tag ubuntu:${OS_VERSION_ID} not found; falling back to ubuntu:24.04."
        fi
    fi

    AGENT_IMAGE="ncf-agent-base:v6"
    PYTHON_IMAGE="ncf-bench-python-3.11:v1"

    build_agent_image=false
    if [[ "$REBUILD_IMAGES" == "true" ]] || ! run_docker image inspect "$AGENT_IMAGE" >/dev/null 2>&1; then
        build_agent_image=true
    else
        log "Docker image '${AGENT_IMAGE}' already exists (pass --rebuild-images to force rebuild)."
    fi

    if [[ "$build_agent_image" == "true" ]]; then
        log "Building '${AGENT_IMAGE}' from 'ubuntu:${BASE_UBUNTU_TAG}' (matching host multiarch ABI)..."
        AGENT_BUILD_DIR="$(mktemp -d /tmp/ncf-agent-img.XXXXXX)"
        cat > "${AGENT_BUILD_DIR}/Dockerfile" <<EOF
FROM ubuntu:${BASE_UBUNTU_TAG}
ENV DEBIAN_FRONTEND=noninteractive
RUN apt-get update && apt-get install -y --no-install-recommends \\
    git \\
    ripgrep \\
    curl \\
    ca-certificates \\
    jq \\
    procps \\
    build-essential \\
    unzip \\
    tar \\
    gzip \\
    python3 \\
    python3-venv \\
    python3-pip \\
    nodejs \\
    npm \\
    locales \\
    tzdata \\
    libicu-dev \\
    libunwind8 \\
    fontconfig \\
    fonts-liberation \\
    fonts-dejavu-core \\
    && (apt-cache show tzdata-legacy >/dev/null 2>&1 && apt-get install -y --no-install-recommends tzdata-legacy || true) \\
    && locale-gen en_US.UTF-8 fr_FR.UTF-8 \\
    && rm -rf /var/lib/apt/lists/*

RUN mkdir -p /cache/nuget /cache/npm /cache/pnpm /cache/uv /cache/m2 /cache/ms-playwright /cache/cargo /ncf-home/.dotnet /ncf-home/.local/bin /ncf-home/.vstest-artifacts /opt/ncf-dotnet-tools \\
    && chmod -R 777 /cache /ncf-home

ENV HOME=/ncf-home
ENV DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1
ENV VSTEST_ARTIFACTS_BASE_DIRECTORY=/ncf-home/.vstest-artifacts
ENV LANG=en_US.UTF-8
ENV LANGUAGE=en_US:en
ENV LC_ALL=en_US.UTF-8
ENV NUGET_PACKAGES=/cache/nuget
ENV npm_config_cache=/cache/npm
ENV UV_CACHE_DIR=/cache/uv
ENV PLAYWRIGHT_BROWSERS_PATH=/cache/ms-playwright
ENV CARGO_HOME=/cache/cargo
EOF
        run_docker build -t "$AGENT_IMAGE" "$AGENT_BUILD_DIR"
        rm -rf "$AGENT_BUILD_DIR"
    fi

    build_python_image=false
    if [[ "$REBUILD_IMAGES" == "true" ]] || ! run_docker image inspect "$PYTHON_IMAGE" >/dev/null 2>&1; then
        build_python_image=true
    else
        log "Docker image '${PYTHON_IMAGE}' already exists (pass --rebuild-images to force rebuild)."
    fi

    if [[ "$build_python_image" == "true" ]]; then
        log "Building '${PYTHON_IMAGE}' from 'python:3.11-bookworm'..."
        PYTHON_BUILD_DIR="$(mktemp -d /tmp/ncf-python-img.XXXXXX)"
        cat > "${PYTHON_BUILD_DIR}/Dockerfile" <<'EOF'
FROM python:3.11-bookworm
ENV DEBIAN_FRONTEND=noninteractive
RUN apt-get update && apt-get install -y --no-install-recommends \
    ripgrep \
    git \
    jq \
    procps \
    curl \
    ca-certificates \
    unzip \
    && rm -rf /var/lib/apt/lists/*
EOF
        run_docker build -t "$PYTHON_IMAGE" "$PYTHON_BUILD_DIR"
        rm -rf "$PYTHON_BUILD_DIR"
    fi

    log "Running host-mount ABI smoke test inside '${AGENT_IMAGE}'..."
    RUST_TOOLCHAIN_BIN="$(dirname "$RUSTC_REAL")"
    MULTIARCH_LIB_DIR="/usr/lib/${ARCH}-linux-gnu"
    DOCKER_SMOKE_ARGS=(
        run --rm
        -v "${DOTNET_INSTALL_DIR}:${DOTNET_INSTALL_DIR}:ro"
        -v "$HOME/.rustup:$HOME/.rustup:ro"
        -v "$HOME/.cargo:$HOME/.cargo:ro"
        -e "DOTNET_ROOT=${DOTNET_INSTALL_DIR}"
        -e "RUSTUP_HOME=$HOME/.rustup"
        -e "PATH=${RUST_TOOLCHAIN_BIN}:$HOME/.cargo/bin:${DOTNET_INSTALL_DIR}:/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin"
    )
    if [[ -d "$MULTIARCH_LIB_DIR" ]]; then
        DOCKER_SMOKE_ARGS+=(-v "${MULTIARCH_LIB_DIR}:${MULTIARCH_LIB_DIR}:ro")
    fi
    DOCKER_SMOKE_ARGS+=(
        "$AGENT_IMAGE"
        bash -lc "dotnet --list-sdks && node -v && npm -v && git --version && rg --version && jq --version && python3 --version && rustc --version && cargo --version"
    )
    run_docker "${DOCKER_SMOKE_ARGS[@]}"

    log "Running smoke test inside '${PYTHON_IMAGE}'..."
    run_docker run --rm "$PYTHON_IMAGE" \
        bash -lc 'python3 -c "import ssl, _ssl; print(ssl.OPENSSL_VERSION)" && pip --version && rg --version && git --version'
else
    log "Skipping Docker image builds (--skip-docker-images)."
fi

# ------------------------------------------------------------------------------
# 8. Ollama & Unattended-Upgrades checks
# ------------------------------------------------------------------------------
log "Checking Ollama endpoint '${OLLAMA_URL}'..."
if OLLAMA_JSON="$(curl -sf --max-time 5 "${OLLAMA_URL%/}/api/tags" 2>/dev/null)"; then
    MODEL_COUNT="$(printf '%s' "$OLLAMA_JSON" | jq '.models | length' 2>/dev/null || echo 0)"
    log "Ollama reachable (${MODEL_COUNT} model(s) installed)."
else
    warn "Ollama is not reachable at '${OLLAMA_URL}'. Ensure ollama.service is running before launching benchmarks."
fi

if grep -RqsE '^[[:space:]]*Unattended-Upgrade::Automatic-Reboot[[:space:]]+"true"' /etc/apt/apt.conf.d/ 2>/dev/null; then
    warn "Unattended-Upgrade::Automatic-Reboot is set to \"true\" in /etc/apt/apt.conf.d/. Consider setting it to \"false\" to prevent reboots during multi-day runs."
else
    log "Unattended-Upgrade automatic reboot is disabled (good for multi-day runs)."
fi

if [[ -f "$HOME/.config/ncf-bench/env" ]]; then
    # shellcheck disable=SC1091
    source "$HOME/.config/ncf-bench/env"
fi
if [[ -z "${SixLaborsLicenseKey:-}" && -z "${SixLaborsLicenseFile:-}" ]]; then
    warn "SixLaborsLicenseKey / SixLaborsLicenseFile is not set. Building NightCodeForge.Benchmark.Cli requires exporting SixLaborsLicenseKey (e.g., in ~/.config/ncf-bench/env with chmod 600)."
fi

log "Setup complete!"
if [[ "$DOCKER_GROUP_ADDED" == "true" ]]; then
    log "IMPORTANT: User '$USER' was added to the 'docker' group. Start a new SSH/login session (or run 'newgrp docker') before running benchmarks without sudo."
fi
