# 🌐 Step 12.52C: Direct Tailscale P2P Handoff, Incremental Delta Streaming & `Pmad.LocalApi` OTP Peering

> **Feature Implementation Step — Zero-Step Peer-to-Peer Handoff Over Tailscale**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Related Steps:* [Step 12.52A: Handoff Mode Core & `.ncf-handoff` Bundle Engine](../archive/phase-12/STEP_12_52A_HANDOFF_CORE_MACHINE_BINDINGS_AND_BUNDLE_ENGINE.md) | [Step 12.52B: Handoff Web UI, `ncf handoff` CLI, Taildrop & Atomic Launcher Restart-Swap](../archive/phase-12/STEP_12_52B_HANDOFF_WEB_UI_CLI_TAILDROP_AND_LAUNCHER_SWAP.md) | [Step 12.37: Companion API Key Store & Endpoints](../archive/phase-12/STEP_12_37_COMPANION_API_KEY_STORE_AND_ASSAY_HANDOFF_ENDPOINTS.md) | [Step 12.43: Secure Web UI Access & Authentication](STEP_12_43_SECURE_WEB_UI_ACCESS_AUTHENTICATION.md) | [Step 12.68A: Local Control-Plane API (`/api/v1/*`) & Read-Only Forensics CLI](STEP_12_68A_LOCAL_CONTROL_PLANE_API_AND_READ_ONLY_FORENSICS_CLI.md) | [Step 12.16A: Tailscale Serve Service](../archive/phase-12/STEP_12_16A_TAILSCALE_SERVE_SERVICE_AND_FORWARDED_HEADERS.md)  
> *Source Policy:* [AGENTS.md](../../AGENTS.md)  
> *Project Target:* `src/NightCodeForge.Core`, `src/NightCodeForge.Infrastructure`, `src/NightCodeForge.Web`, `src/NightCodeForge.Cli`, `tests/NightCodeForge.Infrastructure.Tests`, `tests/NightCodeForge.Web.Tests`  
> *Status:* Deferred (`v0.4+`) | *Target Framework:* .NET 10 (C# 13)

> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Executive Objective

[Step 12.52A](../archive/phase-12/STEP_12_52A_HANDOFF_CORE_MACHINE_BINDINGS_AND_BUNDLE_ENGINE.md) and [Step 12.52B](../archive/phase-12/STEP_12_52B_HANDOFF_WEB_UI_CLI_TAILDROP_AND_LAUNCHER_SWAP.md) provide complete Desktop $\leftrightarrow$ Laptop state handoff via portable `.ncf-handoff` bundles and Taildrop. While 100% air-gapped capable, bundles are full snapshots and require exporting on the source machine and importing on the target machine.

Using the already-published `Pmad.LocalApi` packages (`Pmad.LocalApi.Security`, `Pmad.LocalApi.AspNetCore`, `Pmad.LocalApi.Client` `0.1.1+`), this step layers **one-click, incremental, two-phase-commit peer-to-peer (P2P) handoff** directly over the user's Tailscale network—reusing `12.52A`'s packager, applier, machine bindings, Effective Paused State gate, Standby lock, and `12.52B`'s Launcher restart-swap without breaking bundle-based workflows.

---

## 2. Required Behaviors & Constraints

### 2.1 Peer Pairing via `Pmad.LocalApi` OTP & Scoped API Key Exchange
1. **Prerequisite Package Adoption:** Upgrade/integrate `Pmad.LocalApi.Security`, `Pmad.LocalApi.AspNetCore`, and `Pmad.LocalApi.Client` to power OTP-to-API-key pairing and authenticated peer HTTP transport.
2. **Short-Lived Constrained OTP Issuance (Peer A):**
   - When the user initiates **"Pair New Machine"** in `/handoff` (or `ncf handoff pair`), Peer A issues a single-use short-lived One-Time Password via `IOneTimePasswordStore` / `InMemoryOneTimePasswordStore` (`OneTimePasswordIssueOptions`).
   - The OTP MUST be scoped exclusively to a dedicated `handoff` scope (not general Web UI or unrelated companion scopes) and MUST enforce `ApiKeyConstraints` restricting access to private/Tailscale networks (`ApiKeyNetworkType`) and `https` (`Protocol`).
   - Configure `OneTimePasswordKeyBinding.NetworkType | OneTimePasswordKeyBinding.Protocol` so the redeemed API key inherits and pins those transport constraints.
   - Surface the pairing payload (Tailscale peer endpoint URL + one-time code + QR code via [`QrCodeSvgGenerator`](../../src/NightCodeForge.Web/Tailscale/QrCodeSvgGenerator.cs)) with a visible expiration countdown.
3. **OTP Redemption & Key Persistence (Peer B):**
   - Peer B redeems the OTP against Peer A's pairing endpoint over Tailscale HTTPS to mint a dedicated, named, scoped `handoff` API key.
   - Peer A stores only the salted hash in its `IApiKeyStore` (never plaintext); Peer B stores the minted peer API key in its OS keyring via `Pmad.KeySharp` (maintaining `12.52A`'s zero-secret-in-bundle invariant) alongside the paired peer's Tailscale DNS name / node identity.
   - All subsequent `/api/handoff/*` requests use `HttpClient` configured with `Pmad.LocalApi.Client` (`LocalApiKeyDelegatingHandler`) and fail closed on untrusted or unauthenticated callers.
   - **Native ASP.NET Core Authorization Enforcement:** Isolate P2P transfer endpoints under a dedicated subgroup (`/api/handoff/p2p/*` or explicit per-endpoint `.RequireAuthorization(...)`) using the shared native middleware from [Step 12.43](STEP_12_43_SECURE_WEB_UI_ACCESS_AUTHENTICATION.md) / [Step 12.68A](STEP_12_68A_LOCAL_CONTROL_PLANE_API_AND_READ_ONLY_FORENSICS_CLI.md) (no custom endpoint filters). Register a dedicated named policy pinned to `LocalApiAuthenticationDefaults.ApiKeyScheme` requiring `LocalApiClaimTypes.Scope == "handoff"` (explicitly **not** accepting `ApiKeyScopes.Api` / `default-key.dat`, `webui`, or `api:*` keys), with JSON `401`/`403` handled by `IAuthorizationMiddlewareResultHandler`.
   - **Preserve Existing `/api/handoff/*` & OTP Redemption Routes:** Do **not** apply the `handoff`-scope policy across existing `GET /api/handoff/health` (`.AllowAnonymous()`), `POST /api/handoff/shutdown` (`.AllowAnonymous()` + loopback guard), or browser `GET /api/handoff/bundles/{bundleId:guid}` (`LocalApiCookie`). Mark Peer B's **OTP redemption endpoint** explicitly `.AllowAnonymous()` because it executes before Peer B holds a `handoff` API key (authenticated by the single-use Tailscale/HTTPS-constrained OTP).
4. **Peer Management & Revocation:** Users MUST be able to inspect paired peers (device name, last handoff timestamp, key name/expiry) and revoke a peer's `handoff` API key immediately from `/handoff` or `ncf handoff peers`.

### 2.2 Incremental Delta Negotiation (`/api/handoff/*`)
1. **Target Inventory Advertisement:** At handoff start, the receiving peer computes and sends a compact inventory for its local workspaces (`Uid`, known host repo & ext4 `clone` branch/tag commit SHAs, known `TaskAttachment.Sha256` digests, and `memory/` + `docs/` file path + SHA-256 maps).
2. **Delta-Only Payload Generation (Reusing `12.52A`):**
   - Using `12.52A`'s parameterized packager, the source machine builds **incremental Git bundles** (`git bundle create ... --not <known-tips>`) containing only commits missing on the target (falling back to a full bundle only for newly introduced workspaces or empty histories).
   - Skip attachments whose `Sha256` already exists on the target and unchanged `memory/` / `docs/` artifacts.
   - Always stream a fresh WAL-consolidated `VACUUM INTO` `nightcodeforge.db` snapshot and any uncommitted host working-tree patches (`HandoffDirtyTreePolicy`).
3. **Pull or Push Symmetry:** Support initiating handoff from **either** direction (Desktop *"Push to Laptop"* when leaving, or Laptop *"Pull from Desktop"* if you forgot before leaving and Desktop is still reachable on Tailscale).

### 2.3 Two-Phase Commit & Atomic Ownership Transfer
1. **Phase 1 — Prepare:**
   - Source verifies Effective Paused State (`12.52A` Section 3.3) and enters transient `Transferring` state.
   - Source streams delta payloads + manifest + `VACUUM INTO` DB snapshot to Target `/api/handoff/sessions/{id}/prepare`.
   - Target verifies all SHA-256 digests, schema migration compatibility, and `config/machine-bindings.json` readiness (rejecting fail-fast if an incoming workspace has no binding unless interactively mapped beforehand), writes workspace payloads + staging marker `handoff-pending-apply.json`, and returns a signed/authenticated **Prepare ACK**.
2. **Phase 2 — Commit:**
   - Only after receiving Target's Prepare ACK does Source atomically persist `Standby` ownership in `config/handoff-state.json`, tear down `svc:ncf`, and send **Commit** to Target.
   - Upon receiving Commit, Target triggers `ExitCodeRestartRequested` (`12.52B`), swaps `nightcodeforge.db`, wipes Hangfire DB, applies bindings, enters `Active` ownership, and advertises `svc:ncf`.
3. **Deterministic Rollback on Failure:**
   - If network drops, checksum validation fails, binding validation fails, or timeout occurs at any point *before* Phase 2 Commit ACK, Target discards the staging directory without altering live `nightcodeforge.db`, and Source exits `Transferring` back to `Active` (remaining paused) with zero state loss.
   - If Phase 2 Commit acknowledgement is lost after Target already restarted into `Active`, Source remains safely locked in `Standby` (preventing split-brain) or allows manual inspection/reclaim.

---

## 3. Deliverables & Testing Checklist

- [ ] **`Pmad.LocalApi` Pairing & Endpoints (`NightCodeForge.Web`, `NightCodeForge.Infrastructure`):**
  - [ ] Integrate `Pmad.LocalApi.Security`, `Pmad.LocalApi.AspNetCore`, and `Pmad.LocalApi.Client` for `handoff`-scoped OTP issuance (`IOneTimePasswordStore`), network/protocol constraint pinning (`ApiKeyConstraints`, `OneTimePasswordKeyBinding`), and `LocalApiKeyDelegatingHandler` client auth.
  - [ ] Store paired peer API keys in `Pmad.KeySharp` OS keyring and support peer listing and revocation.
  - [ ] Implement `/api/handoff/p2p/*` endpoints for inventory negotiation, incremental delta streaming, Prepare, and Commit protected declaratively with `.RequireAuthorization(...)` using the dedicated `handoff`-only policy (no custom endpoint filters), plus an `.AllowAnonymous()` OTP redemption endpoint authenticated by the constrained single-use OTP, leaving existing `/api/handoff/health`, `/shutdown`, and browser `/bundles/{id}` policies intact.
- [ ] **P2P Orchestration, CLI & UI (`NightCodeForge.Core`, `NightCodeForge.Web`, `NightCodeForge.Cli`):**
  - [ ] Wire push & pull P2P flows into `/handoff` (1-click peer handoff + pairing QR/code modal) and `ncf handoff push <peer>` / `ncf handoff pull <peer>` / `ncf handoff pair` / `ncf handoff peers`.
  - [ ] Enforce 2-phase commit ownership transition and automatic rollback on pre-commit failure.
- [ ] **Automated Testing (`*.Tests`):**
  - [ ] Unit/integration tests for OTP issuance, expiration, single-use redemption, `ApiKeyNetworkType` / HTTPS constraint enforcement, and strict scope isolation (`403 Forbidden` JSON when `default-key.dat` (`api`) or `api:admin` keys call P2P `/api/handoff/*`, and when `handoff` keys call `/api/v1/*` or `/api/companion/*`).
  - [ ] Integration tests verifying incremental Git bundle + attachment delta transfer skips already-present objects and produces identical post-handoff state to a full `.ncf-handoff` bundle.
  - [ ] Fault-injection tests verifying clean rollback (no DB swap on Target, Source returns from `Transferring` to `Active` paused) when network or checksum errors occur before Phase 2 Commit.
  - [ ] Run fast tests during development (`dotnet test --filter "Category!=Acceptance&Category!=E2E"`) and the full test suite on completion per [AGENTS.md](../../AGENTS.md).
