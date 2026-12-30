# 1. Install & First-Run Setup

This guide gets NightCodeForge installed, connected to an AI provider, and running on your machine.

## System Requirements

| Requirement | Windows | Linux |
| :--- | :--- | :--- |
| **OS** | Windows 10/11 with **WSL2** | Modern Linux distribution (Ubuntu/Debian recommended) |
| **Container Runtime** | Docker Engine or Podman (`podman-docker`) **inside WSL2** (Docker Desktop is not supported) | Docker or Podman |
| **Version Control** | Git | Git |
| **AI Backend** | Local GPU (recommended for Ollama/OllamaRouter), OpenAI-compatible API key, **or** Google AI subscription (Antigravity CLI) | Same |

> [!IMPORTANT]
> **No Docker Desktop on Windows:** NightCodeForge requires native **Docker Engine** or **Podman (`podman-docker`)** running inside **WSL2**. Docker Desktop is not supported.

> [!TIP]
> You do not need a dedicated GPU to try NightCodeForge. You can start with any OpenAI-compatible cloud endpoint (such as OpenRouter, OpenAI, or DeepSeek) or connect an Antigravity CLI subscription (`agy acp`), and add local Ollama hardware later.

## Recommended: Native AOT Installer (`NightCodeForge.Installer`)

End-user installation is handled by the standalone **Native AOT desktop installer** (`NightCodeForge.Installer`), which runs in pure software rendering with zero GPU VRAM overhead.

Download the release binary for your platform (`win-x64` or `linux-x64`) and launch it. The **OOBE Setup Wizard** walks you through 5 steps:

1. **Welcome** — Reviews installation mode and target directories.
2. **Provisioning** — Checks prerequisites (Git, Docker/WSL2, .NET SDK, and companion tools) and helps provision missing pieces.
3. **Software** — Installs the NightCodeForge Web host, `NightCodeForge.Launcher` supervisor, and the `ncf` CLI tool (plus packaged skills).
4. **AI Fleet** — Configures your primary LLM provider (see below).
5. **Ready** — Launches the service and hands you the local Web UI URL.

### Choosing an LLM Provider in Step 4

- **Ollama / OllamaRouter (Local-First):**
  Inspects your GPU/VRAM, benchmarks candidate models directly on your hardware, and automatically recommends and configures models per role. With [OllamaRouter](https://github.com/jetelain/OllamaRouter), you can combine a workstation GPU, a LAN GPU server, and optional **Cloud Overflow**.
- **OpenAI-Compatible Endpoints (Cloud or LAN):**
  Connect to **OpenRouter**, **vLLM**, **LM Studio**, **DeepSeek**, or **OpenAI**. API keys are stored securely in your OS keyring via `Pmad.KeySharp`—never in plaintext configuration files.
- **Google AI Subscription via Antigravity CLI (`agy acp`):**
  Uses the Agent Client Protocol (ACP) to drive Antigravity directly inside NightCodeForge.

### Local AI (Ollama / OllamaRouter) Hardware Requirements

If you want to run NightCodeForge fully locally with **Ollama / OllamaRouter**, size your hardware around the two top performers from the **Crucible v0.1** benchmark (91 tasks at full 256k context):

- **Top Dense Performer — `Muse-Glimmer-1.5`** *(29.6B dense VLM; VRAM-only, no CPU offload; Expert roles)*:
  - `jetelain/Muse-Glimmer-1.5:i3` (~16 GB weights, ~19.5–21.1 GiB at 128k–256k context) — requires a **24 GB+ VRAM GPU** (`87.9%` Clean, top 24 GB Expert pick).
  - `jetelain/Muse-Glimmer-1.5:q4` (~19 GB weights) — requires a **32 GB+ VRAM GPU** or **64–96 GB unified memory** (`90.1%` Clean, `#1` overall).
- **Top MoE Performer — `Qwen4-35B-A3B`** *(56.4B total / 3B active MoE; CPU offload & SSD engram mmap supported; covers all 5 roles)*:
  - `jetelain/Qwen4-35B-A3B:q4` (~37 GB weights, `86.8%` Clean, `~50.9 tok/s`) — runs zero-offload on **48 GB+ VRAM or 64–96 GB unified memory**, or with CPU offload on a **16 GB GPU** (down to **8–16 GB GPU + 64 GB system RAM**).

| Hardware Tier | Recommended Models | Notes |
| :--- | :--- | :--- |
| **64–96 GB Unified Memory** | `Muse-Glimmer-1.5:q4` + `Qwen4-35B-A3B:q4` | `Muse-Glimmer` handles Expert roles; `Qwen4` runs all 5 roles with zero offload. |
| **24–32 GB Dedicated GPU** | `Muse-Glimmer-1.5:i3` (24 GB) / `:q4` (32 GB) + `Qwen4-35B-A3B:q4` | Dense model fits fully in VRAM; `Qwen4:q4` uses partial CPU offload for fast all-5-role coverage. |
| **16 GB Dedicated GPU** | `Qwen4-35B-A3B:q4` *(CPU offload)* | Best overall pick. For 100% VRAM without offload, use `Qwen3.8-27B:iq3` (~12 GB, `72.5%` Clean). |
| **8–16 GB GPU + 64 GB RAM** | `Qwen4-35B-A3B:q4` *(CPU offload / SSD engram mmap)* | Covers all 5 roles cleanly without hitting dense VRAM walls. |

See [Models & Benchmarks](../website/models.html#hardware) for full Crucible v0.1 leaderboard metrics and hardware sizing details.

## Starting & Opening NightCodeForge

Once installed, manage the local host from any terminal with the `ncf` CLI:

```bash
# Check host health, listening URL, PID, and launcher state
ncf server status

# Start detached in the background and wait until ready
ncf server start

# Auto-start if needed and open the Web UI in your browser
ncf web
```

If you run `ncf web` from inside a registered Git repository, it automatically opens that workspace's route (for example, `ncf web review` jumps straight to that repo's Review Room).

## Maintenance Hub, Forge Doctor & Upgrades

Re-open the installer UI anytime to inspect your installation, run **Forge Doctor** diagnostics, or upgrade components:

```bash
# Open the Installer Maintenance Hub GUI
ncf installer

# Run an in-place upgrade
ncf upgrade

# Upgrade both NightCodeForge and OllamaRouter together
ncf upgrade --include-ollamarouter

# Offline / air-gapped upgrade from a local bundle directory
ncf upgrade --air-gapped --bundle ./path/to/bundle
```

## Note for Contributors Building from Source

Contributors developing NightCodeForge itself can stage local binaries from the repository root instead of using a release installer:

```powershell
# Build and install the ncf CLI tool (add -InstallSkills to install global skills too)
.\install-cli.ps1 -InstallSkills

# Publish and install the Web application locally
.\publish.ps1
```

---

**Previous:** [User Guide Home](README.md) · **Next:** [2. Prepare & Onboard a Repository →](02-prepare-repository.md)
