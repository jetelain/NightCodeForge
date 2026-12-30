# 🔒 Step 12.43: Secure Web UI Access, OTP Pairing & Scoped Session Authentication

> **Feature Implementation Step (`v0.2` Security — Web UI Cookie Auth, OTP Pairing & Scope Isolation)**
> *Parent Plan:* [Features & Integrations Roadmap](README.md)
> *Prerequisite Steps:* [Step 12.16A: Tailscale Serve & Forwarded Headers](../archive/phase-12/STEP_12_16A_TAILSCALE_SERVE_SERVICE_AND_FORWARDED_HEADERS.md), [Step 12.16B: Tailscale Settings UI](../archive/phase-12/STEP_12_16B_TAILSCALE_SETTINGS_UI_AND_LIVE_STATUS.md), [Step 12.37: Companion API Key Store](../archive/phase-12/STEP_12_37_COMPANION_API_KEY_STORE_AND_ASSAY_HANDOFF_ENDPOINTS.md)
> *Related Steps:* [Step 12.68A: Local Control-Plane API (`/api/v1/*`) & Read-Only Forensics CLI](STEP_12_68A_LOCAL_CONTROL_PLANE_API_AND_READ_ONLY_FORENSICS_CLI.md), [Step 12.52C: Direct Tailscale P2P Handoff & `Pmad.LocalApi` OTP Peering](STEP_12_52C_HANDOFF_P2P_TAILSCALE_STREAMING_AND_LOCALAPI_PAIRING.md)
> *Source Policy:* [AGENTS.md](../../AGENTS.md)
> *Project Target:* `src/NightCodeForge.Core`, `src/NightCodeForge.Infrastructure`, `src/NightCodeForge.Web`, `src/NightCodeForge.Installer`, `src/NightCodeForge.Cli`, `tests/NightCodeForge.Infrastructure.Tests`, `tests/NightCodeForge.Web.Tests` | *Status:* Planned (`v0.2` Security) | *Target Framework:* .NET 10 (C# 13)

> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Executive Objective

Ensure that only the authorized developer can access the NightCodeForge Web UI (`NightCodeForge.Web`), Blazor Interactive Server circuits, SignalR hubs (`/hubs/orchestrator`), Hangfire dashboard (`/hangfire`), and management endpoints—especially when the dashboard is exposed on a LAN interface or published over Tailscale Serve ([Step 12.16A](../archive/phase-12/STEP_12_16A_TAILSCALE_SERVE_SERVICE_AND_FORWARDED_HEADERS.md) / [Step 12.16B](../archive/phase-12/STEP_12_16B_TAILSCALE_SETTINGS_UI_AND_LIVE_STATUS.md))—by integrating the scoped authentication, one-time password (OTP) pairing, and encrypted cookie session primitives from **`Pmad.LocalApi.Security`**, **`Pmad.LocalApi.AspNetCore`**, and **`Pmad.LocalApi.Client`**:

1. **Dual-Scheme Scope Isolation via Native ASP.NET Core Authorization (`webui` vs `api*` vs `handoff`):**
   - Preserve the auto-generated machine companion key (`<ContentRoot>/config/default-key.dat` from [Step 12.37](../archive/phase-12/STEP_12_37_COMPANION_API_KEY_STORE_AND_ASSAY_HANDOFF_ENDPOINTS.md)) with default `["api"]` scope (`ApiKeyScopes.Api`) for `/api/companion/*` tools (`NightCodeAssay`, `ncf` CLI) and full local operator access to `/api/v1/*`.
   - Browser sessions use dedicated `["webui"]`-scoped user keys (`ApiKeyScopes.WebUi`) stored solely as salted SHA-256 hashes in `<ContentRoot>/config/api-keys.json` (format v3) and transported inside an ASP.NET Core DataProtection-encrypted `HttpOnly` cookie (`LocalApiCookie`).
   - `LocalApiKey` authenticates valid API keys and emits `LocalApiClaimTypes.Scope` claims onto `HttpContext.User`; **native ASP.NET Core authorization policies** enforce exact scopes per route group (`/api/companion/*`, `/api/v1/*`, `/api/handoff/*`) — retiring the custom `CompanionApiKeyEndpointFilter` cleanly per [`AGENTS.md`](../../AGENTS.md).
   - `default-key.dat` (`api` scope) is rejected by `LocalApiCookie`, and browser cookie keys (`webui` scope) are rejected by `/api/*` API-key policies.
2. **Zero-Friction Local & Companion OTP Pairing (`IOneTimePasswordStore` $\rightarrow$ `/auth/otp`):**
   - Same-user local tools (`NightCodeForge.Installer` Maintenance Hub, `ncf` CLI, `NightCodeAssay`) authenticate with `default-key.dat` against `POST /api/companion/auth/otp` to mint a short-lived, single-use OTP (`InMemoryOneTimePasswordStore`) and open `/auth/otp?otp=<token>&returnUrl=...` in the browser.
   - `MapLocalApiOtpExchange` atomically exchanges the OTP for a context-bound `webui` API key (`OneTimePasswordKeyBinding.All` pinning `NetworkType`, `Protocol`, and coarse `UserAgentFamily`) and sets the DataProtection-encrypted cookie with `Cache-Control: no-store, no-cache` and `Referrer-Policy: no-referrer`.
3. **Mobile & Tailscale QR Pairing (`TailscaleSettingsCard.razor`):**
   - Upgrade the Tailscale settings card ([Step 12.16B](../archive/phase-12/STEP_12_16B_TAILSCALE_SETTINGS_UI_AND_LIVE_STATUS.md)) to generate short-lived (2-minute), single-use Tailscale-scoped pairing QR codes (`https://<magicdns>/auth/otp?otp=<token>`) whose minted 30-day session cookie is pinned to `ApiKeyNetworkType.Tailscale`, `https`, and the scanning mobile browser's `UserAgentFamily`.
4. **Pre-Expiry Automatic Cookie Key Rotation:**
   - `LocalApiCookieAuthenticationHandler` transparently replaces expiring `webui` user keys within `AutoRenewBeforeExpiry` (e.g. 12 hours before expiry) while keeping the superseded key valid for a short `RenewalGracePeriod` (30 seconds) so concurrent Blazor Server, SignalR, and static/API requests do not fail mid-flight.
5. **Air-Gapped `/login`, Optional Owner Passphrase, & Session Management:**
   - Self-contained `/login` page (zero external identity provider or CDN dependencies) supporting one-time pairing tokens, `webui` API keys, or an optional owner passphrase stored via `Pmad.KeySharp` (or PBKDF2-SHA512 fallback), alongside HTTP sign-out (`POST /auth/logout` revoking the backing key in `api-keys.json`) and an active sessions view in `/settings`.

---

## 2. Technical Specifications

### 2.1 Package References, DI Registration & Data Protection Key Ring (`NightCodeForge.Infrastructure` & `NightCodeForge.Web`)

1. **Package Additions (`0.1.1`):**
   - `Pmad.LocalApi.Security` (`0.1.1`, format v3 + `IOneTimePasswordStore`) is **already** referenced in [`NightCodeForge.Infrastructure.csproj`](../../src/NightCodeForge.Infrastructure/NightCodeForge.Infrastructure.csproj) and [`NightCodeForge.Web.csproj`](../../src/NightCodeForge.Web/NightCodeForge.Web.csproj).
   - Add `<PackageReference Include="Pmad.LocalApi.AspNetCore" Version="0.1.1" />` to [`NightCodeForge.Web.csproj`](../../src/NightCodeForge.Web/NightCodeForge.Web.csproj).
   - Add `<PackageReference Include="Pmad.LocalApi.Security" Version="0.1.1" />` and `<PackageReference Include="Pmad.LocalApi.Client" Version="0.1.1" />` (both `IsAotCompatible = true`) to [`NightCodeForge.Installer.csproj`](../../src/NightCodeForge.Installer/NightCodeForge.Installer.csproj) and [`NightCodeForge.Cli.csproj`](../../src/NightCodeForge.Cli/NightCodeForge.Cli.csproj) so Native AOT desktop/CLI tools can unwrap `default-key.dat` via `DefaultKeyReader` and call `POST /api/companion/auth/otp`.

2. **Unified DI Registration (`ServiceCollectionExtensions` & `Program.cs`):**
   - **Critical Registration Order:** Because both `AddLocalApiSecurity(...)` and `AddNightCodeForgeCoreAndInfrastructure(...)` call `TryAddSingleton<IApiKeyStore>`, invoke `AddLocalApiSecurity(...)` **before** `AddNightCodeForgeCoreAndInfrastructure(...)` (or consolidate `IApiKeyStore` registration into one call) so `security.DefaultKeyScopes` / `security.DefaultKeyConstraints` are not silently shadowed by the existing 4-arg registration in [`ServiceCollectionExtensions.cs`](../../src/NightCodeForge.Infrastructure/ServiceCollectionExtensions.cs):
     ```csharp
     var configDirectory = Path.Combine(
         builder.Environment.ContentRootPath,
         HostConfigurationSources.UserConfigDirectoryName);

     builder.Services.AddDataProtection()
         .SetApplicationName("NightCodeForge")
         .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(configDirectory, "dataprotection-keys")));

     builder.Services.AddLocalApiSecurity(
         configDirectory,
         security =>
         {
             security.DefaultKeyScopes = [ApiKeyScopes.Api];
             security.MaxActiveOtpTokens = 256;
         },
         cookie =>
         {
             cookie.CookieName = ".NightCodeForge.Auth";
             cookie.DataProtectionPurpose = "NightCodeForge.WebUi.AuthCookie.v1";
             cookie.RequiredScope = ApiKeyScopes.WebUi;
             cookie.SameSite = SameSiteMode.Lax;
             cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
             cookie.AutoRenewBeforeExpiry = TimeSpan.FromHours(12);
             cookie.RenewalGracePeriod = TimeSpan.FromSeconds(30);
         });
     ```
   - On Windows, protect the Data Protection key ring at rest with `.ProtectKeysWithDpapi(protectToLocalMachine: false)` (`DataProtectionScope.CurrentUser`); on Unix, enforce `0700`/`0600` owner-only permissions on `config/dataprotection-keys`.
   - Update [`.gitignore`](../../.gitignore) under `# User-owned configuration layer (local overrides)` to ignore `config/dataprotection-keys/` and `**/config/dataprotection-keys/` alongside `config/default-key.dat` and `config/api-keys.json`.
   - Persisting the Data Protection key ring under `<ContentRoot>/config/dataprotection-keys` ensures active browser sessions survive host restarts and `NightCodeForge.Launcher` supervisor restarts.

3. **Authentication & Native Policy-Based Authorization Registration ([`Program.cs`](../../src/NightCodeForge.Web/Program.cs)):**
   ```csharp
   builder.Services.AddAuthentication(LocalApiAuthenticationDefaults.CookieScheme)
       .AddLocalApiCookie(options =>
       {
           options.LoginPath = "/login";
       })
       .AddLocalApiKey(options =>
       {
           // Leave RequiredScope unset so least-privilege keys (api:read, api:tasks,
           // api:admin, handoff) authenticate and emit scope claims; ASP.NET Core
           // authorization policies enforce exact scopes per route group.
           options.RequiredScope = null;
       });

   builder.Services.AddAuthorizationBuilder()
       // Define named policies pinned to LocalApiAuthenticationDefaults.ApiKeyScheme:
       // - Companion: requires ApiKeyScopes.Api (/api/companion/*)
       // - ControlPlanePolicies.Read / Tasks / Admin: ApiKeyScopes.Api OR api:read / api:tasks / api:admin (Step 12.68A)
       // - Handoff (Step 12.52C): requires dedicated "handoff" scope only
       ;
   builder.Services.AddCascadingAuthenticationState();
   ```
   - Register a native `IAuthorizationMiddlewareResultHandler` **scoped strictly to `/api/*`** (shared with [Step 12.68A](STEP_12_68A_LOCAL_CONTROL_PLANE_API_AND_READ_ONLY_FORENSICS_CLI.md)) so `/api/*` authentication challenges (`401 Unauthorized` with `WWW-Authenticate: Bearer`) and authorization failures (`403 Forbidden`) always return the JSON error envelope, while Web UI routes keep standard `/login` redirects.
   - If [Step 12.68A](STEP_12_68A_LOCAL_CONTROL_PLANE_API_AND_READ_ONLY_FORENSICS_CLI.md) has already wired `UseAuthentication()` / `UseAuthorization()`, `AddLocalApiKey`, and `IAuthorizationMiddlewareResultHandler`, this step layers `AddLocalApiCookie` and Web UI authorization directly onto the exact same pipeline.
   - Register a lightweight periodic background cleanup (hosted service or Hangfire recurring maintenance job) calling `IApiKeyStore.PruneExpiredUserKeysAsync()` and `IOneTimePasswordStore.PruneExpired()` so expired session hashes and expired grace-period predecessors are purged from `<ContentRoot>/config/api-keys.json` and memory.

---

### 2.2 HTTP Middleware Pipeline Order & Forwarded Headers (`Program.cs`)

The middleware ordering in [`Program.cs`](../../src/NightCodeForge.Web/Program.cs) is security-critical because `LocalApiCookieAuthenticationHandler`, `LocalApiKeyAuthenticationHandler`, and `MapLocalApiOtpExchange` evaluate `HttpContext.GetApiKeyRequestContext()` (IP network classification + scheme + `User-Agent` family) during request processing:

1. `app.UseForwardedHeaders();` **MUST run before** `app.UseAuthentication()` and `app.UseAuthorization()` so [`ForwardedHeadersConfiguration.ApplyLoopbackTrust`](../../src/NightCodeForge.Web/Tailscale/ForwardedHeadersConfiguration.cs) resolves `X-Forwarded-For` and `X-Forwarded-Proto` from the local `tailscale serve` daemon (loopback proxy only). This allows `NetworkTypeClassifier.Classify(remoteIp)` to distinguish `ApiKeyNetworkType.Tailscale` (`100.64.0.0/10` / `fd7a:115c:a1e0::/48`) and `https` from direct `ApiKeyNetworkType.Local` (`127.0.0.1` / `::1`) traffic while blocking header spoofing from non-loopback peers.
2. Disable `IStatusCodePagesFeature` for `/api/*` requests so neither `app.UseStatusCodePagesWithReExecute(...)` nor `app.UseExceptionHandler("/Error", ...)` rewrites `/api/*` JSON `401`/`403`/`404`/`405`/`500` responses into HTML, and `app.UseHttpsRedirection()` must not strip `tailscale serve` loopback HTTP requests (note: Tailscale Serve terminates TLS and forwards HTTP to loopback; configure `UseHttpsRedirection` or bypass as appropriate for local HTTP loopback).
3. `app.UseAuthentication();` followed by `app.UseAuthorization();`, followed by `app.UseAntiforgery();`.
4. Map authentication and application endpoints:
   - `app.MapLocalApiOtpExchange("/auth/otp", o => { o.FailureRedirectPath = "/login?error=invalid_otp"; });`
   - `POST /auth/login` and `POST /auth/logout` HTTP auth endpoints (Section 2.5).
   - `app.MapHub<OrchestratorHub>("/hubs/orchestrator")` (Section 2.4).
   - `app.MapCompanionEndpoints()` (Section 2.3).
   - `app.MapHandoffEndpoints()` (existing `/api/handoff/*` endpoints, Section 2.4.4).
   - `/api/v1/*` control-plane endpoints ([Step 12.68A](STEP_12_68A_LOCAL_CONTROL_PLANE_API_AND_READ_ONLY_FORENSICS_CLI.md)).
   - `app.UseHangfireDashboard("/hangfire", ...)` (Section 2.4).
   - `app.MapRazorComponents<App>().AddInteractiveServerRenderMode();`
5. **Non-Workspace Route Registration ([`WorkspaceUrlHelper.cs`](../../src/NightCodeForge.Web/Services/WorkspaceUrlHelper.cs)):**
   - Add `"login"` and `"auth"` to `WorkspaceUrlHelper.NonWorkspaceRootSegments` so `/login` and `/auth/*` are never rewritten under `/w/{workspaceId}/...`.

---

### 2.3 Companion API Scope Enforcement & OTP Issuance Endpoint (`/api/companion/*`)

1. **Retire `CompanionApiKeyEndpointFilter` in Favor of Native ASP.NET Core Authorization:**
   - Per the Clean Break policy in [`AGENTS.md`](../../AGENTS.md), remove the custom [`CompanionApiKeyEndpointFilter.cs`](../../src/NightCodeForge.Web/Endpoints/CompanionApiKeyEndpointFilter.cs) and protect `/api/companion/*` (including `POST /api/companion/auth/otp`) declaratively using `.RequireAuthorization(...)` with the `LocalApiKey`-pinned `ApiKeyScopes.Api` policy.
   - `LocalApiKeyAuthenticationHandler` rejects duplicate `Authorization` / `X-Api-Key` headers and enforces request context constraints; the native `IAuthorizationMiddlewareResultHandler` emits JSON `401`/`403` responses (never HTML).
   - Ensures `webui`-scoped browser cookies/keys and narrower `api:read` / `handoff`-only keys cannot invoke companion endpoints, while `default-key.dat` (`api` scope) and named `api` keys continue working identically for `NightCodeAssay` and `ncf` CLI.

2. **OTP Issuance Endpoint (`POST /api/companion/auth/otp` in [`CompanionEndpoints.cs`](../../src/NightCodeForge.Web/Endpoints/CompanionEndpoints.cs)):**
   - Protected by the same declarative `ApiKeyScopes.Api` authorization policy as `/api/companion/config` and `/api/companion/workspaces`.
   - Allows local same-user tools (`NightCodeForge.Installer`, `ncf` CLI, `NightCodeAssay`) to mint a single-use browser pairing token without storing or copying raw `webui` keys:
     - **Request JSON (all fields optional):**
       ```json
       {
         "returnUrl": "/",
         "allowedNetworks": ["local"],
         "keyValidForHours": 168,
         "keyNamePrefix": "local-ui"
       }
       ```
       - `returnUrl`: validated local path (defaults to `"/"`).
       - `allowedNetworks`: defaults to `ApiKeyNetworkType.Local` (`["local"]`); optionally allows `local`, `lan`, `tailscale`.
       - `keyValidForHours`: positive integer lifetime for the minted `webui` session key (defaults to `168` hours / 7 days; capped to e.g. `720` hours / 30 days).
       - `keyNamePrefix`: optional sanitized key prefix (defaults to `"companion-ui"`).
     - **Behavior:** Calls `IOneTimePasswordStore.Issue(...)` with:
       - `Scopes = [ApiKeyScopes.WebUi]`
       - `OtpValidFor = TimeSpan.FromMinutes(2)`
       - `KeyValidFor = TimeSpan.FromHours(keyValidForHours)`
       - `OtpConstraints = new ApiKeyConstraints(AllowedNetworks: parsedNetworks)`
       - `BindKeyToRedeemContext = OneTimePasswordKeyBinding.All`
     - **Response (`201 Created`):**
       ```json
       {
         "id": "a1b2c3d4e5f6",
         "token": "<43-char-otp-token>",
         "expiresAt": "2026-12-05T21:07:54.0000000+00:00",
         "exchangePath": "/auth/otp?otp=<url-encoded-token>&returnUrl=%2F"
       }
       ```

3. **Companion Desktop & CLI Browser Launch Flows:**
   - **`NightCodeForge.Installer` (`MaintenanceHubViewModel.OpenWebUiAsync` in [`MaintenanceHubViewModel.cs`](../../src/NightCodeForge.Installer/ViewModels/MaintenanceHubViewModel.cs)):**
     - Locate `<InstallDirectory>/config/default-key.dat` via `DefaultKeyReader`, call `POST /api/companion/auth/otp` (using `LocalApiKeyDelegatingHandler` or `Authorization: Bearer <key>`), and launch `<WebUrl><exchangePath>` in the user's browser so clicking **Open Web UI** signs the developer in automatically. Fall back to `<WebUrl>` if the API call fails or `default-key.dat` is absent.
   - **`NightCodeForge.Cli` (`ncf`):**
     - Integrate OTP pairing into the existing `ncf web` launcher (`open` / `ui` aliases from [Step 12.66](../archive/phase-12/STEP_12_66_CLI_SERVER_CONTROL_AND_WEB_LAUNCHER.md)) and add `ncf auth otp` using `DefaultKeyReader` + `POST /api/companion/auth/otp` to open an authenticated browser tab on localhost or print a 2-minute `/auth/otp?otp=...` URL for headless/SSH port-forwarding workflows.
   - **`NightCodeAssay` Deep-Links ([Step 12.37](../archive/phase-12/STEP_12_37_COMPANION_API_KEY_STORE_AND_ASSAY_HANDOFF_ENDPOINTS.md)):**
     - After `POST /api/companion/workspaces/{id}/triage` or `/ideation` returns `triageUrl` / `ideationUrl`, `NightCodeAssay` can request a one-time OTP with `returnUrl = triageUrl` and launch `/auth/otp?otp=<token>&returnUrl=...` so the user lands directly on the pre-populated Triage or Ideation page already authenticated.

---

### 2.4 Blazor Interactive Server, SignalR (`OrchestratorHub`) & Hangfire Dashboard Authorization

1. **Blazor Routing & Static Assets ([`Routes.razor`](../../src/NightCodeForge.Web/Components/Routes.razor) & [`App.razor`](../../src/NightCodeForge.Web/Components/App.razor)):**
   - Update [`Routes.razor`](../../src/NightCodeForge.Web/Components/Routes.razor) to use `<AuthorizeRouteView>` with a `<NotAuthorized>` component redirecting unauthenticated users to `/login?returnUrl=...` (preserving the requested relative path).
   - Keep `/login`, `/Error`, `/not-found`, and PWA/static assets (`MapStaticAssets()`, `manifest.webmanifest`, `service-worker.js`, local fonts, CSS, JS, and icons) publicly accessible (`[AllowAnonymous]`) so the login page and PWA manifest work without prior authentication and remain 100% air-gapped.
   - Protect all application Razor pages (`/`, `/w/...`, `/settings`, `/backlog`, `/review`, `/inspector`, `/ideation`, `/monitoring`, `/transcripts`, `/diagnostics`, `/triage`, `/memory`, `/files`) via `@attribute [Authorize]` (or a global default/fallback authorization policy on interactive endpoints excluding anonymous routes).

2. **SignalR Hub Authorization & In-Process Blazor Circuit Connection:**
   - Protect [`OrchestratorHub`](../../src/NightCodeForge.Infrastructure/Hubs/OrchestratorHub.cs) (and `app.MapHub<OrchestratorHub>("/hubs/orchestrator")`) with a native named `OrchestratorHub` authorization policy checking **both** `LocalApiClaimTypes.AuthMethod` and `LocalApiClaimTypes.Scope` (`"cookie"` + `ApiKeyScopes.WebUi` **OR** `"apikey"` + `ApiKeyScopes.Api`) — so raw `webui` keys sent via `Authorization: Bearer` cannot bypass cookie constraints, and `api:read` / `api:tasks` / `handoff` keys cannot eavesdrop on live streams:
     - External browser/SignalR clients (e.g., direct WebSocket or `/_blazor` circuits) authenticate via the `LocalApiCookie` scheme (`webui` scope + context constraints).
     - Unauthenticated WebSocket/HTTP connections to `/hubs/orchestrator` receive `401 Unauthorized` (with `LocalApiCookie` suppressing redirect on WebSockets/non-navigate `Sec-Fetch-Mode` and `LocalApiKey` emitting `WWW-Authenticate: Bearer`).
   - Update [`OrchestratorHubClientConnection.cs`](../../src/NightCodeForge.Web/Services/OrchestratorHubClientConnection.cs) (currently calling `_navigationManager.ToAbsoluteUri("/hubs/orchestrator")`, which would hairpin out over Tailscale Serve and send `default-key.dat` off-loopback) to resolve the **local loopback Kestrel address** (e.g., from `IServerAddressesFeature` normalized to `127.0.0.1:<port>`), inject `IApiKeyStore`, and supply the current default key via `AccessTokenProvider`:
     ```csharp
     _hubConnection = new HubConnectionBuilder()
         .WithUrl(hubUri, options =>
         {
             options.AccessTokenProvider = () => Task.FromResult<string?>(_apiKeyStore.GetDefaultKey());
         })
         .WithAutomaticReconnect(...)
         .Build();
     ```
     Because `AccessTokenProvider` is invoked on each connect/reconnect attempt, in-process Blazor circuits remain authenticated with `LocalApiKey` even if `default-key.dat` rotates.

3. **Hangfire Dashboard (`/hangfire`) Authorization ([`HangfireLocalRequestsOnlyAuthorizationFilter.cs`](../../src/NightCodeForge.Web/Services/HangfireLocalRequestsOnlyAuthorizationFilter.cs)):**
   - Keep `/hangfire` **strictly loopback-only** (`IPAddress.IsLoopback` / `ApiKeyNetworkType.Local`, matching the `README.md` trust boundary—never allowing forwarded Tailscale `100.x.y.z` traffic) **and** require an authenticated `LocalApiCookie` `HttpContext.User` carrying `LocalApiClaimTypes.Scope == ApiKeyScopes.WebUi`, preventing unauthenticated local processes or CSRF probes on `127.0.0.1` from triggering or inspecting background jobs.

4. **Existing Handoff Endpoints (`/api/handoff/*` in [`HandoffEndpoints.cs`](../../src/NightCodeForge.Web/Endpoints/HandoffEndpoints.cs)):**
   - Explicitly annotate each existing endpoint so neither a `FallbackPolicy` nor [Step 12.52C](STEP_12_52C_HANDOFF_P2P_TAILSCALE_STREAMING_AND_LOCALAPI_PAIRING.md)'s P2P `handoff` policy breaks them:
     - `GET /api/handoff/bundles/{bundleId:guid}` — require authenticated `LocalApiCookie` (`ApiKeyScopes.WebUi`) so LAN/Tailscale callers cannot download `.ncf-handoff` archives anonymously.
     - `GET /api/handoff/health` — explicitly `.AllowAnonymous()` (read-only liveness/`bootId` probe polled by `ncf server status|start`, Installer, and browser restart polling).
     - `POST /api/handoff/shutdown` — explicitly `.AllowAnonymous()` while preserving its existing `IsAllowedShutdownRequest` loopback + no-`Origin` + `Sec-Fetch-Site: none` guard (keeping `ncf server stop` and Installer shutdown working cleanly without requiring `default-key.dat`).

---

### 2.5 Self-Contained `/login`, HTTP Auth Endpoints, Owner Passphrase & Mobile Tailscale Pairing UI

1. **HTTP Sign-In & Sign-Out Endpoints (Required for Cookie Mutation):**
   - Because ASP.NET Core response headers (`Set-Cookie`) cannot be modified inside an active Blazor Interactive Server SignalR circuit (`Response.HasStarted == true`), cookie issuance and revocation must run over standard HTTP requests:
     - `GET /auth/otp` — Mapped via `app.MapLocalApiOtpExchange("/auth/otp", ...)`; handles OTP validation, cookie encryption, `Cache-Control: no-store, no-cache`, `Referrer-Policy: no-referrer`, and safe local redirect.
     - `POST /auth/login` — Antiforgery-protected HTTP form endpoint (`AllowAnonymous`, rate-limited per IP against brute-force guessing):
       - **Mode A — Pairing Token (OTP):** Calls `ILocalApiWebUiSessionService.ExchangeOtpForCookieAsync(httpContext, token)`.
       - **Mode B — Scoped `webui` API Key:** Calls `IApiKeyStore.ValidateKeyDetailed(key, ApiKeyScopes.WebUi, httpContext.GetApiKeyRequestContext())` and, on success, `ILocalApiWebUiSessionService.SignInWithKey(httpContext, key, validation.KeyInfo.ExpiresAt)`.
       - **Mode C — Optional Owner Passphrase (if configured):** Verifies the submitted passphrase in constant time against an OS-keyring secret (`Pmad.KeySharp`) or a persisted salted PBKDF2-SHA512 verifier in `<ContentRoot>/config/`, then mints a fresh context-bound `webui` key (`IApiKeyStore.CreateUserKeyAsync("web-passphrase-...", new ApiKeyCreateOptions { Scopes = [ApiKeyScopes.WebUi], ValidFor = TimeSpan.FromDays(7), Constraints = contextBoundConstraints })`) and calls `SignInWithKey`.
       - Redirects to validated local `returnUrl` on success, or back to `/login?error=...&returnUrl=...` on failure.
     - `POST /auth/logout` — Antiforgery-protected HTTP POST endpoint (`[Authorize(AuthenticationSchemes = LocalApiAuthenticationDefaults.CookieScheme)]`):
       - Calls `await sessionService.SignOutAsync(httpContext, revokeKey: true)` to clear the `.NightCodeForge.Auth` cookie **and** delete the backing `webui` key from `api-keys.json` (while preserving `default-key.dat` and other sessions), then redirects to `/login`.

2. **Air-Gapped `/login` Page (`src/NightCodeForge.Web/Components/Pages/Login.razor` + `.razor.css`):**
   - Uses static SSR HTTP form submission (`method="post" action="/auth/login"`) with `<AntiforgeryToken />` so sign-in sets the encrypted cookie cleanly without requiring an authenticated SignalR circuit.
   - Zero external CDNs, inline `<style>`, or static inline `style="..."` attributes (compliant with NightCodeForge's 3-layer CSS rules and `CssArchitectureGuardrailTests` in [`AGENTS.md`](../../AGENTS.md)).
   - Displays clear local onboarding instructions (`ncf open`, NightCodeForge Maintenance Hub **Open Web UI** button, or Tailscale pairing QR scan) alongside the pairing-token / passphrase form.

3. **Mobile Tailscale Pairing QR & Session Management in `/settings` and `MainLayout.razor`:**
   - **Tailscale Mobile Pairing QR ([`TailscaleSettingsCard.razor`](../../src/NightCodeForge.Web/Components/Settings/TailscaleSettingsCard.razor)):**
     - Keep the read-only MagicDNS URL QR code for reference, and add a **"📱 Generate Mobile Pairing QR (2 min)"** action (delegating business logic to a dedicated Web UI service per [`AGENTS.md`](../../AGENTS.md)) when Tailscale Serve is active (`MagicDnsUrl` available):
       - Issues a single-use OTP via `IOneTimePasswordStore.Issue`:
         ```csharp
         new OneTimePasswordIssueOptions
         {
             Scopes = [ApiKeyScopes.WebUi],
             OtpValidFor = TimeSpan.FromMinutes(2),
             KeyValidFor = TimeSpan.FromDays(30),
             KeyNamePrefix = "tailscale-mobile",
             OtpConstraints = new ApiKeyConstraints(
                 AllowedNetworks: ApiKeyNetworkType.Tailscale | ApiKeyNetworkType.Local,
                 Protocol: "https"),
             BindKeyToRedeemContext = OneTimePasswordKeyBinding.All
         }
         ```
       - Renders an inline SVG QR code ([`QrCodeSvgGenerator`](../../src/NightCodeForge.Web/Tailscale/QrCodeSvgGenerator.cs)) encoding `{MagicDnsUrl}/auth/otp?otp={Uri.EscapeDataString(issued.Token)}` with a live 2-minute countdown and a **Revoke Pending Pairing** button (`IOneTimePasswordStore.Revoke(issued.Id)`).
       - Note: The OTP token itself is never logged and never persisted to disk; scanning the QR code on the phone immediately exchanges the OTP for an encrypted 30-day auto-renewing cookie bound to `Tailscale` + `https` + the phone browser's `UserAgentFamily`.
   - **Active Sessions, Scoped API Keys & Owner Passphrase Card (`Settings.razor`):**
     - Add an **Access & Active Sessions** card/section under Global Settings (backed by a dedicated service, keeping `.razor` strictly presentational) displaying:
       - Active user keys from `IApiKeyStore.GetUserKeys()` (`Name`, `CreatedAt`, `ExpiresAt`, `Scopes`, `Constraints.AllowedNetworks`, `Constraints.Protocol`, `Constraints.UserAgentFamily` — never hashes or raw keys) with per-session **Revoke** (`DeleteUserKeyAsync`) and **Prune Expired** (`PruneExpiredUserKeysAsync`), plus creating named API keys with fine-grained scopes (`api`, `api:read`, `api:tasks`, `api:admin`) for least-privilege CLI/automation integrations ([Step 12.68A](STEP_12_68A_LOCAL_CONTROL_PLANE_API_AND_READ_ONLY_FORENSICS_CLI.md)).
       - Optional owner passphrase configuration (set/clear passphrase stored via `Pmad.KeySharp` or PBKDF2-SHA512 verifier) for environments where CLI/QR pairing is unavailable.
       - Pending pairing OTPs from `IOneTimePasswordStore.GetPending()` with **Revoke** (`Revoke(id)`).
   - **Sign-Out Action ([`MainLayout.razor`](../../src/NightCodeForge.Web/Components/Layout/MainLayout.razor)):**
     - Add a compact sign-out form (`<form method="post" action="/auth/logout"><AntiforgeryToken />...</form>`) in the header/navigation shell when the user is authenticated (hidden in Frozen Showcase Mode or unauthenticated loopback bypass).

---

### 2.6 Frozen Showcase Mode (`--showcase`) & Explicit Loopback Bypass Guardrails

1. **Frozen Showcase Host Mode (`--showcase` in [`Program.cs`](../../src/NightCodeForge.Web/Program.cs)):**
   - Showcase captures (`NightCodeForge.Showcase.Cli` and Playwright screenshot pipelines) run isolated against snapshot overlays and intentionally skip `<ContentRoot>/config/default-key.dat`.
   - When `showcaseOverlayProvider.IsShowcaseEnabled` is `true`, register an explicit Showcase loopback authentication handler (authenticating loopback requests as a read-only `showcase` principal with `ApiKeyScopes.WebUi`) without creating `default-key.dat` or `api-keys.json`.

2. **Optional Explicit Loopback Bypass (`Security:AllowUnauthenticatedLoopback` in [`SecurityOptions.cs`](../../src/NightCodeForge.Core/Security/SecurityOptions.cs)):**
   - Default value is **`false`** (authentication required everywhere, including `localhost`, unless explicitly opted in).
   - When `Security:AllowUnauthenticatedLoopback` is explicitly `true`, a request may be auto-authenticated with a synthetic local `webui` principal **only if ALL** of the following hold:
     1. `NetworkTypeClassifier.Classify(httpContext.Connection.RemoteIpAddress) == ApiKeyNetworkType.Local` (and not forwarded from a non-loopback proxy),
     2. `TailscaleOptions.AutoServe` is `false` and live `TailscaleServeService` is not active,
     3. Kestrel is bound exclusively to loopback addresses (never `0.0.0.0`, `*`, `[::]`, or LAN IPs).
   - Whenever Tailscale Serve or non-loopback bindings are enabled, loopback bypass automatically refuses to activate and logs a clear security warning.

---

## 3. Implementation Checklist & Deliverables

- [ ] Add `Pmad.LocalApi.AspNetCore` (`0.1.1`) to [`NightCodeForge.Web.csproj`](../../src/NightCodeForge.Web/NightCodeForge.Web.csproj) and `Pmad.LocalApi.Security` / `Pmad.LocalApi.Client` (`0.1.1`) to `NightCodeForge.Installer.csproj` and `NightCodeForge.Cli.csproj` (`Pmad.LocalApi.Security 0.1.1` is already installed in `Infrastructure` and `Web`).
- [ ] Configure persistent Data Protection keys (`<ContentRoot>/config/dataprotection-keys`), call `AddLocalApiSecurity(...)` **before** `AddNightCodeForgeCoreAndInfrastructure(...)` (preventing `TryAddSingleton` shadowing of `DefaultKeyScopes`), register `AddLocalApiCookie(...)`, `AddLocalApiKey(o => o.RequiredScope = null)`, `AddAuthorizationBuilder()` declarative policies (`Companion`, shared `ControlPlanePolicies` from `12.68A`, `OrchestratorHub`), `/api/*`-scoped `IAuthorizationMiddlewareResultHandler` JSON `401`/`403` handling, `AddCascadingAuthenticationState()`, and periodic `PruneExpiredUserKeysAsync()` / `PruneExpired()` cleanup; ignore `config/dataprotection-keys/` in [`.gitignore`](../../.gitignore).
- [ ] Ensure `app.UseForwardedHeaders()` runs before `UseAuthentication()` / `UseAuthorization()` in [`Program.cs`](../../src/NightCodeForge.Web/Program.cs), disable `IStatusCodePagesFeature` for `/api/*`, map `MapLocalApiOtpExchange("/auth/otp", ...)`, `MapHandoffEndpoints()`, and `/api/v1/*`, and add `"login"` and `"auth"` to `WorkspaceUrlHelper.NonWorkspaceRootSegments` in [`WorkspaceUrlHelper.cs`](../../src/NightCodeForge.Web/Services/WorkspaceUrlHelper.cs).
- [ ] Retire [`CompanionApiKeyEndpointFilter.cs`](../../src/NightCodeForge.Web/Endpoints/CompanionApiKeyEndpointFilter.cs) and protect `/api/companion/*` (including new `POST /api/companion/auth/otp` in [`CompanionEndpoints.cs`](../../src/NightCodeForge.Web/Endpoints/CompanionEndpoints.cs)) declaratively with `.RequireAuthorization(...)` using the `LocalApiKey`-pinned `ApiKeyScopes.Api` policy.
- [ ] Update [`OrchestratorHub.cs`](../../src/NightCodeForge.Infrastructure/Hubs/OrchestratorHub.cs) with the named `OrchestratorHub` policy (`AuthMethod == "cookie" && Scope == "webui"` OR `AuthMethod == "apikey" && Scope == "api"`), [`OrchestratorHubClientConnection.cs`](../../src/NightCodeForge.Web/Services/OrchestratorHubClientConnection.cs) (resolve local loopback Kestrel address instead of `_navigationManager.ToAbsoluteUri`, inject `IApiKeyStore`, supply `AccessTokenProvider`), [`HandoffEndpoints.cs`](../../src/NightCodeForge.Web/Endpoints/HandoffEndpoints.cs) (cookie-protect bundle download; explicitly `.AllowAnonymous()` on health/shutdown), [`Routes.razor`](../../src/NightCodeForge.Web/Components/Routes.razor) (`<AuthorizeRouteView>`), and [`HangfireLocalRequestsOnlyAuthorizationFilter.cs`](../../src/NightCodeForge.Web/Services/HangfireLocalRequestsOnlyAuthorizationFilter.cs) (strictly loopback-only + authenticated `webui` cookie).
- [ ] Implement HTTP `POST /auth/login` (OTP, `webui` API key, and optional owner passphrase via `Pmad.KeySharp` / PBKDF2-SHA512 with IP rate limiting), `POST /auth/logout` (`SignOutAsync(..., revokeKey: true)`), air-gapped `Login.razor` (+ `.razor.css`), and `MainLayout.razor` sign-out action.
- [ ] Upgrade [`TailscaleSettingsCard.razor`](../../src/NightCodeForge.Web/Components/Settings/TailscaleSettingsCard.razor) with single-use 2-minute Tailscale mobile pairing QR generation (`OneTimePasswordKeyBinding.All`) and add an **Access & Active Sessions** card in [`Settings.razor`](../../src/NightCodeForge.Web/Components/Pages/Settings.razor).
- [ ] Update [`MaintenanceHubViewModel.cs`](../../src/NightCodeForge.Installer/ViewModels/MaintenanceHubViewModel.cs) (`OpenWebUiAsync`) and `NightCodeForge.Cli` (`ncf web` / `ncf auth otp`) to mint an OTP via `POST /api/companion/auth/otp` and open `/auth/otp?otp=...`.
- [ ] Implement Showcase-mode loopback auth isolation and `Security:AllowUnauthenticatedLoopback` safety guardrails in [`SecurityOptions.cs`](../../src/NightCodeForge.Core/Security/SecurityOptions.cs) and [`Program.cs`](../../src/NightCodeForge.Web/Program.cs).
- [ ] Add unit, integration, and Playwright E2E tests covering:
  - Unauthenticated `/` and protected Razor routes redirecting to `/login?returnUrl=...` (and `/_blazor` / `/hubs/orchestrator` returning `401` instead of redirecting).
  - `/api/companion/*` accepting `default-key.dat` (`api` scope), returning `401` JSON for missing/invalid/duplicate-header keys and `webui`-scoped **cookies** (without an API-key header), returning `403 Forbidden` JSON for any valid API key with a non-matching scope (including `webui` API keys, `api:read`, `api:tasks`, or `handoff`), and `LocalApiCookie` rejecting `default-key.dat`.
  - `POST /api/companion/auth/otp` $\rightarrow$ `GET /auth/otp` single-use exchange, `Cache-Control: no-store` + `Referrer-Policy: no-referrer`, context pinning (`NetworkType`, `Protocol`, `UserAgentFamily`), automatic pre-expiry renewal with 30s grace period, and `POST /auth/logout` revoking the session key.
  - Tailscale forwarded-header classification (`Tailscale` + `https` vs `Local`) and automatic disabling of `AllowUnauthenticatedLoopback` whenever Tailscale Serve or non-loopback bindings are active.
  - Full test suite passes (`dotnet test --filter "Category!=Acceptance&Category!=E2E"` and Playwright E2E login/pairing flow).
