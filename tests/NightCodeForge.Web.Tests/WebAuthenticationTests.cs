using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services;
using NightCodeForge.Infrastructure;
using NightCodeForge.Infrastructure.Hubs;
using NightCodeForge.Web.Auth;
using NightCodeForge.Web.Endpoints;
using NightCodeForge.Web.Services;
using NightCodeForge.Web.Tailscale;
using NightCodeForge.Web.Tests.Fixtures;
using Pmad.LocalApi.AspNetCore;
using Pmad.LocalApi.Security;

namespace NightCodeForge.Web.Tests;

public sealed class WebAuthenticationTests : IDisposable
{
    private readonly string _tempRoot;

    public WebAuthenticationTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"ncf-web-auth-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            try
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort temp cleanup.
            }
        }
    }

    [Fact]
    public void AddNightCodeForgeWebAuth_BeforeCoreAndInfrastructure_PreservesDefaultKeyScopes()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var envMock = new Mock<Microsoft.Extensions.Hosting.IHostEnvironment>();
        envMock.SetupGet(e => e.ContentRootPath).Returns(_tempRoot);
        services.AddSingleton(envMock.Object);

        services.AddNightCodeForgeWebAuth(_tempRoot, isShowcaseMode: false, bootstrapLogger: null);
        services.AddNightCodeForgeCoreAndInfrastructure($"Data Source={Path.Combine(_tempRoot, "test.db")};");

        using var provider = services.BuildServiceProvider();
        var keyStore = provider.GetRequiredService<IApiKeyStore>();
        var defaultKey = keyStore.GetDefaultKey();

        var apiValidation = keyStore.ValidateKeyDetailed(defaultKey, ApiKeyScopes.Api);
        Assert.True(apiValidation.IsValid);
        Assert.True(apiValidation.IsDefaultKey);

        var webUiValidation = keyStore.ValidateKeyDetailed(defaultKey, ApiKeyScopes.WebUi);
        Assert.False(webUiValidation.IsValid);
    }

    [Fact]
    public async Task CompanionEndpoints_EnforceScopeIsolation_DuplicateHeaders_AndCookieRejection()
    {
        await using var host = await CreateAuthHostAsync(isShowcaseMode: false);
        var keyStore = host.Services.GetRequiredService<IApiKeyStore>();
        var defaultKey = keyStore.GetDefaultKey();

        using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = true };
        using var client = new HttpClient(handler) { BaseAddress = new Uri(host.Urls.Single()) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 Chrome/130.0.0.0 Safari/537.36");

        // 1. Default key (api scope) succeeds on /api/companion/config
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/api/companion/config"))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", defaultKey);
            var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }

        // 2. Duplicate Authorization headers -> 401 JSON
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/api/companion/config"))
        {
            req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {defaultKey}");
            req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {defaultKey}");
            var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
            Assert.Equal("application/json", resp.Content.Headers.ContentType?.MediaType);
        }

        // 3. Valid API keys with wrong scopes -> 403 Forbidden JSON
        foreach (var wrongScope in new[] { ApiKeyScopes.WebUi, ControlPlaneScopes.ApiRead, ControlPlaneScopes.ApiTasks, "handoff" })
        {
            var created = await keyStore.CreateUserKeyAsync($"wrong-{wrongScope.Replace(':', '-')}", new ApiKeyCreateOptions
            {
                Scopes = [wrongScope],
                ValidFor = TimeSpan.FromHours(1)
            });
            Assert.True(created.Success);

            using var req = new HttpRequestMessage(HttpMethod.Get, "/api/companion/config");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", created.Created!.Key);
            var resp = await client.SendAsync(req);

            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
            Assert.Equal("application/json", resp.Content.Headers.ContentType?.MediaType);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            Assert.Equal(ApiAuthErrorCodes.Forbidden, doc.RootElement.GetProperty("code").GetString());
        }

        // 4. Exchange OTP for webui cookie, then verify cookie alone gets 401 JSON on /api/companion/config
        var otpResp = await IssueOtpWithKeyAsync(client, defaultKey, "/");
        var exchangeResp = await client.GetAsync(otpResp.ExchangePath);
        Assert.Equal(HttpStatusCode.Redirect, exchangeResp.StatusCode);
        Assert.Contains("no-store", exchangeResp.Headers.CacheControl?.ToString() ?? string.Empty);
        Assert.Contains("no-referrer", exchangeResp.Headers.GetValues("Referrer-Policy"));

        var cookieOnlyResp = await client.GetAsync("/api/companion/config");
        Assert.Equal(HttpStatusCode.Unauthorized, cookieOnlyResp.StatusCode);
        Assert.Equal("application/json", cookieOnlyResp.Content.Headers.ContentType?.MediaType);
        Assert.Contains("Bearer", cookieOnlyResp.Headers.WwwAuthenticate.Select(h => h.Scheme));

        // 5. Protected UI route now succeeds with webui cookie
        var protectedResp = await client.GetAsync("/protected");
        Assert.Equal(HttpStatusCode.OK, protectedResp.StatusCode);
    }

    [Fact]
    public async Task OtpExchange_IsSingleUse_AndUnauthenticatedChallengesRedirectOrReturn401()
    {
        await using var host = await CreateAuthHostAsync(isShowcaseMode: false);
        var keyStore = host.Services.GetRequiredService<IApiKeyStore>();
        var defaultKey = keyStore.GetDefaultKey();

        using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = true };
        using var client = new HttpClient(handler) { BaseAddress = new Uri(host.Urls.Single()) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 Chrome/130.0.0.0 Safari/537.36");

        // Unauthenticated browser route -> 302 /login?returnUrl=...
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/protected"))
        {
            req.Headers.Accept.ParseAdd("text/html");
            var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Redirect, resp.StatusCode);
            Assert.StartsWith("/login?returnUrl=%2Fprotected", resp.Headers.Location?.ToString());
        }

        // Unauthenticated /_blazor and /hubs/orchestrator -> 401 (never 302 /login)
        foreach (var path in new[] { "/_blazor", "/hubs/orchestrator" })
        {
            var resp = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        }

        // Default key sent as Bearer to webui-cookie-only route is rejected
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/protected"))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", defaultKey);
            req.Headers.Accept.ParseAdd("text/html");
            var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Redirect, resp.StatusCode);
        }

        // OTP exchange works once and fails on replay
        var otp = await IssueOtpWithKeyAsync(client, defaultKey, "/protected");
        var firstExchange = await client.GetAsync(otp.ExchangePath);
        Assert.Equal(HttpStatusCode.Redirect, firstExchange.StatusCode);
        Assert.Equal("/protected", firstExchange.Headers.Location?.ToString());

        var secondExchange = await client.GetAsync(otp.ExchangePath);
        Assert.Equal(HttpStatusCode.Redirect, secondExchange.StatusCode);
        Assert.StartsWith("/login?error=invalid_otp", secondExchange.Headers.Location?.ToString());
    }

    [Fact]
    public async Task OtpExchange_ContextPinning_RejectsDifferentUserAgentFamily()
    {
        await using var host = await CreateAuthHostAsync(isShowcaseMode: false);
        var defaultKey = host.Services.GetRequiredService<IApiKeyStore>().GetDefaultKey();

        using var handlerA = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = true };
        using var clientA = new HttpClient(handlerA) { BaseAddress = new Uri(host.Urls.Single()) };
        clientA.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 Chrome/130.0.0.0 Safari/537.36");

        var otp = await IssueOtpWithKeyAsync(clientA, defaultKey, "/protected");
        var exchangeResp = await clientA.GetAsync(otp.ExchangePath);
        Assert.Equal(HttpStatusCode.Redirect, exchangeResp.StatusCode);
        var setCookie = exchangeResp.Headers.GetValues("Set-Cookie").First();

        // Same UA succeeds
        Assert.Equal(HttpStatusCode.OK, (await clientA.GetAsync("/protected")).StatusCode);

        // Different browser family (Firefox vs Chrome) reusing cookie is rejected
        using var handlerB = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
        using var clientB = new HttpClient(handlerB) { BaseAddress = new Uri(host.Urls.Single()) };
        clientB.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 Firefox/131.0");
        var cookiePair = setCookie.Split(';')[0];
        using var stolenReq = new HttpRequestMessage(HttpMethod.Get, "/protected");
        stolenReq.Headers.Add("Cookie", cookiePair);
        stolenReq.Headers.Accept.ParseAdd("text/html");
        var stolenResp = await clientB.SendAsync(stolenReq);
        Assert.Equal(HttpStatusCode.Redirect, stolenResp.StatusCode);
        Assert.StartsWith("/login", stolenResp.Headers.Location?.ToString());
    }

    [Fact]
    public async Task ShowcaseMode_AuthenticatesLoopbackWithoutCreatingKeyFiles()
    {
        await using var host = await CreateAuthHostAsync(isShowcaseMode: true);
        using var client = new HttpClient { BaseAddress = new Uri(host.Urls.Single()) };

        var resp = await client.GetAsync("/protected");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        Assert.False(File.Exists(Path.Combine(_tempRoot, "config", "default-key.dat")));
        Assert.False(File.Exists(Path.Combine(_tempRoot, "config", "api-keys.json")));
        Assert.False(Directory.Exists(Path.Combine(_tempRoot, "config", "dataprotection-keys")));
    }

    [Theory]
    [InlineData("http://127.0.0.1:5270", false, false, true)]
    [InlineData("http://localhost:5270", false, false, true)]
    [InlineData("http://[::1]:5270", false, false, true)]
    [InlineData("http://0.0.0.0:5270", false, false, false)]
    [InlineData("http://*:5270", false, false, false)]
    [InlineData("http://+:5270", false, false, false)]
    [InlineData("http://[::]:5270", false, false, false)]
    [InlineData("http://192.168.1.50:5270", false, false, false)]
    [InlineData("http://127.0.0.1:5270", true, false, false)]
    [InlineData("http://127.0.0.1:5270", false, true, false)]
    public void LoopbackBypassAuthEvaluator_EnforcesAllSafetyGuardrails(
        string binding,
        bool autoServe,
        bool serveActive,
        bool expectedAllowed)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Request.Path = "/";

        var server = TestHubConnectionHelper.CreateStubServer(binding);
        var config = new ConfigurationBuilder().Build();
        var secOpts = new SecurityOptions { AllowUnauthenticatedLoopback = true };
        var tsOpts = new TailscaleOptions { AutoServe = autoServe };

        var decision = LoopbackBypassAuthEvaluator.Evaluate(context, secOpts, tsOpts, serveActive, server, config);
        Assert.Equal(expectedAllowed, decision.Allowed);
    }

    [Fact]
    public void LoopbackBypassAuthEvaluator_RejectsApiPaths_ForwardedHeaders_AndEmptyBindings()
    {
        var server = TestHubConnectionHelper.CreateStubServer("http://127.0.0.1:5270");
        var emptyServer = TestHubConnectionHelper.CreateStubServer();
        var config = new ConfigurationBuilder().Build();
        var secOpts = new SecurityOptions { AllowUnauthenticatedLoopback = true };
        var tsOpts = new TailscaleOptions { AutoServe = false };

        var apiCtx = new DefaultHttpContext();
        apiCtx.Connection.RemoteIpAddress = IPAddress.Loopback;
        apiCtx.Request.Path = "/api/companion/config";
        Assert.False(LoopbackBypassAuthEvaluator.Evaluate(apiCtx, secOpts, tsOpts, false, server, config).Allowed);

        var forwardedCtx = new DefaultHttpContext();
        forwardedCtx.Connection.RemoteIpAddress = IPAddress.Loopback;
        forwardedCtx.Request.Path = "/";
        forwardedCtx.Request.Headers["X-Original-For"] = "100.64.0.10";
        Assert.False(LoopbackBypassAuthEvaluator.Evaluate(forwardedCtx, secOpts, tsOpts, false, server, config).Allowed);

        var normalCtx = new DefaultHttpContext();
        normalCtx.Connection.RemoteIpAddress = IPAddress.Loopback;
        normalCtx.Request.Path = "/";
        Assert.False(LoopbackBypassAuthEvaluator.Evaluate(normalCtx, secOpts, tsOpts, false, emptyServer, config).Allowed);
    }

    [Fact]
    public async Task OwnerPassphraseService_Pbkdf2Fallback_EnforcesMinLengthAndVerifiesInConstantTime()
    {
        var verifierPath = Path.Combine(_tempRoot, "config", "owner-passphrase.json");
        var service = new OwnerPassphraseService(
            verifierPath,
            TimeProvider.System,
            NullLogger<OwnerPassphraseService>.Instance,
            keyringProbe: () => false,
            keyringRead: () => null,
            keyringWrite: _ => { },
            keyringDelete: () => { });

        Assert.False(service.IsConfigured());
        await Assert.ThrowsAsync<ArgumentException>(() => service.SetPassphraseAsync("short", CancellationToken.None));

        await service.SetPassphraseAsync("StrongPassphrase!42", CancellationToken.None);
        Assert.True(service.IsConfigured());
        Assert.Equal(OwnerPassphraseService.BackendPbkdf2File, service.GetStorageBackendDescription());
        Assert.True(service.VerifyPassphrase("StrongPassphrase!42"));
        Assert.False(service.VerifyPassphrase("WrongPassphrase!42"));

        await service.ClearPassphraseAsync(CancellationToken.None);
        Assert.False(service.IsConfigured());
        Assert.False(service.VerifyPassphrase("StrongPassphrase!42"));
    }

    [Fact]
    public async Task OwnerPassphraseService_WhenKeyringWriteFails_ClearsStaleEntryBeforeFallback_AndFailsFastIfDeleteFails()
    {
        var verifierPath = Path.Combine(_tempRoot, "config", "owner-passphrase-fallback.json");
        string? keyringValue = "OldKeyringPass!123";
        var failDelete = false;

        var service = new OwnerPassphraseService(
            verifierPath,
            TimeProvider.System,
            NullLogger<OwnerPassphraseService>.Instance,
            keyringProbe: () => true,
            keyringRead: () => keyringValue,
            keyringWrite: _ => throw new InvalidOperationException("Keyring write failed"),
            keyringDelete: () =>
            {
                if (failDelete) throw new InvalidOperationException("Keyring delete failed");
                keyringValue = null;
            });

        // Write fails, delete succeeds -> falls back to PBKDF2 file, old keyring passphrase is rejected.
        await service.SetPassphraseAsync("NewFallbackPass!456", CancellationToken.None);
        Assert.Null(keyringValue);
        Assert.False(service.VerifyPassphrase("OldKeyringPass!123"));
        Assert.True(service.VerifyPassphrase("NewFallbackPass!456"));
        Assert.Equal(OwnerPassphraseService.BackendPbkdf2File, service.GetStorageBackendDescription());

        // Write fails AND delete fails -> fails fast (never leaves dual inconsistent verifiers).
        keyringValue = "StuckEntry!789";
        failDelete = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SetPassphraseAsync("AnotherPass!999", CancellationToken.None));
    }

    [Fact]
    public void LoginRateLimiter_ThrottlesAfterMaxFailuresAndResetsOnSuccess()
    {
        var timeProvider = new MutableTimeProvider(new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero));
        var limiter = new LoginRateLimiter(timeProvider, maxAttempts: 2, window: TimeSpan.FromMinutes(5));
        Assert.True(limiter.TryAcquire("127.0.0.1"));

        limiter.RecordFailure("127.0.0.1");
        timeProvider.Advance(TimeSpan.FromMinutes(1));
        limiter.RecordFailure("127.0.0.1");

        Assert.False(limiter.TryAcquire("127.0.0.1", out var retryAfter));
        Assert.InRange(retryAfter.TotalSeconds, 239, 241); // 4 minutes remaining until oldest failure expires

        limiter.RecordSuccess("127.0.0.1");
        Assert.True(limiter.TryAcquire("127.0.0.1"));

        // Idle bucket pruning removes expired buckets
        limiter.RecordFailure("10.0.0.1");
        Assert.Equal(1, limiter.ActiveBucketCount);
        timeProvider.Advance(TimeSpan.FromMinutes(6));
        Assert.Equal(1, limiter.PruneIdleBuckets(timeProvider.GetUtcNow()));
        Assert.Equal(0, limiter.ActiveBucketCount);
    }

    [Fact]
    public async Task LoginRateLimiter_ConcurrentRecordFailureAndPrune_NeverDropsActiveFailures()
    {
        var timeProvider = new MutableTimeProvider(new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero));
        const int maxAttempts = 5;
        var limiter = new LoginRateLimiter(timeProvider, maxAttempts: maxAttempts, window: TimeSpan.FromMinutes(5));

        const int keysCount = 64;
        for (var i = 0; i < keysCount; i++)
        {
            limiter.RecordFailure($"stale-{i}");
        }

        // Advance past window so stale buckets are eligible for pruning, while concurrently recording fresh failures.
        timeProvider.Advance(TimeSpan.FromMinutes(6));
        var now = timeProvider.GetUtcNow();

        var pruneTask = Task.Run(() =>
        {
            for (var round = 0; round < 50; round++)
            {
                limiter.PruneIdleBuckets(now);
            }
        });

        var recordTask = Task.Run(() =>
        {
            Parallel.For(0, keysCount, i =>
            {
                var key = $"stale-{i}";
                for (var attempt = 0; attempt < maxAttempts; attempt++)
                {
                    limiter.RecordFailure(key);
                }
            });
        });

        await Task.WhenAll(pruneTask, recordTask);

        for (var i = 0; i < keysCount; i++)
        {
            Assert.False(limiter.TryAcquire($"stale-{i}"));
        }
    }

    [Fact]
    public async Task OwnerPassphraseService_KeyringReadFailure_ReportsUnavailableWithoutFallback_AndRejectsLowIterations()
    {
        var verifierPath = Path.Combine(_tempRoot, "config", "owner-passphrase-low-iter.json");
        var service = new OwnerPassphraseService(
            verifierPath,
            TimeProvider.System,
            NullLogger<OwnerPassphraseService>.Instance,
            keyringProbe: () => true,
            keyringRead: () => throw new InvalidOperationException("keyring temporarily locked"),
            keyringWrite: _ => { },
            keyringDelete: () => { });

        Assert.False(service.IsConfigured());
        Assert.Equal(OwnerPassphraseService.BackendKeyringUnavailable, service.GetStorageBackendDescription());

        // Write a verifier record below MinimumPbkdf2Iterations and ensure it is rejected.
        Directory.CreateDirectory(Path.GetDirectoryName(verifierPath)!);
        var validRecord = OwnerPassphraseService.ComputeRecord("ValidPass!2026", DateTimeOffset.UtcNow);
        var lowIterRecord = validRecord with { Iterations = OwnerPassphraseService.MinimumPbkdf2Iterations - 1 };
        await File.WriteAllTextAsync(verifierPath, JsonSerializer.Serialize(lowIterRecord));

        Assert.True(service.IsConfigured());
        Assert.Equal(OwnerPassphraseService.BackendPbkdf2File, service.GetStorageBackendDescription());
        Assert.False(service.VerifyPassphrase("ValidPass!2026"));
    }

    [Fact]
    public async Task PostLogout_PreservesNamedApiKey_WhileRevokingOtpAndPassphraseSessionKeys()
    {
        await using var host = await CreateAuthHostAsync(isShowcaseMode: false);
        var keyStore = host.Services.GetRequiredService<IApiKeyStore>();
        var defaultKey = keyStore.GetDefaultKey();
        var passphraseService = host.Services.GetRequiredService<IOwnerPassphraseService>();
        await passphraseService.SetPassphraseAsync("OwnerSecret!2026", CancellationToken.None);

        var namedKeyCreated = await keyStore.CreateUserKeyAsync("my-named-webui-key", new ApiKeyCreateOptions
        {
            Scopes = [ApiKeyScopes.WebUi],
            ValidFor = TimeSpan.FromDays(30)
        });
        Assert.True(namedKeyCreated.Success);
        var namedKey = namedKeyCreated.Created!;

        using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = true };
        using var client = new HttpClient(handler) { BaseAddress = new Uri(host.Urls.Single()) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 Chrome/130.0.0.0 Safari/537.36");

        var baseUri = new Uri(host.Urls.Single());

        // 1. Login via ModeApiKey with named key -> logout must clear cookie WITHOUT revoking the named key.
        var loginCsrf = await FetchAntiforgeryTokenAsync(client);
        using (var keyLoginResp = await client.PostAsync(AuthEndpoints.LoginPostPath, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = loginCsrf,
            ["mode"] = AuthEndpoints.ModeApiKey,
            ["apiKey"] = namedKey.Key,
            ["returnUrl"] = "/protected"
        })))
        {
            Assert.Equal(HttpStatusCode.Redirect, keyLoginResp.StatusCode);
            Assert.Equal("/protected", keyLoginResp.Headers.Location?.ToString());

            var modeSetCookie = keyLoginResp.Headers.GetValues("Set-Cookie")
                .Single(v => v.StartsWith($"{AuthEndpoints.SessionModeCookieName}=", StringComparison.Ordinal));
            Assert.Contains("httponly", modeSetCookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("samesite=lax", modeSetCookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("path=/", modeSetCookie, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/protected")).StatusCode);
        Assert.NotNull(handler.CookieContainer.GetCookies(baseUri)[AuthEndpoints.SessionModeCookieName]);

        var logoutCsrf = await FetchAntiforgeryTokenAsync(client);
        using (var logoutResp = await client.PostAsync(AuthEndpoints.LogoutPostPath, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = logoutCsrf
        })))
        {
            Assert.Equal(HttpStatusCode.Redirect, logoutResp.StatusCode);
            Assert.Equal("/login", logoutResp.Headers.Location?.ToString());
            AssertSessionModeCookieCleared(logoutResp);
        }
        Assert.Null(handler.CookieContainer.GetCookies(baseUri)[AuthEndpoints.SessionModeCookieName]);

        // Browser is logged out, but the named API key is still valid and present in the store.
        using (var afterLogoutReq = new HttpRequestMessage(HttpMethod.Get, "/protected"))
        {
            afterLogoutReq.Headers.Accept.ParseAdd("text/html");
            var afterLogoutResp = await client.SendAsync(afterLogoutReq);
            Assert.Equal(HttpStatusCode.Redirect, afterLogoutResp.StatusCode);
            Assert.StartsWith("/login", afterLogoutResp.Headers.Location?.ToString());
        }
        Assert.Contains(keyStore.GetUserKeys(), k => k.Name == namedKey.Name);
        Assert.True(keyStore.ValidateKeyDetailed(namedKey.Key, ApiKeyScopes.WebUi).IsValid);

        // 2. Re-login with named key, then switch directly to POST /auth/login OTP (without logging out first).
        //    Logout MUST revoke the auto-minted OTP key while keeping the named key untouched.
        loginCsrf = await FetchAntiforgeryTokenAsync(client);
        using (var reloginResp = await client.PostAsync(AuthEndpoints.LoginPostPath, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = loginCsrf,
            ["mode"] = AuthEndpoints.ModeApiKey,
            ["apiKey"] = namedKey.Key
        })))
        {
            Assert.Equal(HttpStatusCode.Redirect, reloginResp.StatusCode);
        }

        var otp = await IssueOtpWithKeyAsync(client, defaultKey, "/protected");
        var otpToken = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(otp.ExchangePath.Split('?')[1])["otp"].ToString();
        loginCsrf = await FetchAntiforgeryTokenAsync(client);
        using (var otpLoginResp = await client.PostAsync(AuthEndpoints.LoginPostPath, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = loginCsrf,
            ["mode"] = AuthEndpoints.ModeOtp,
            ["otp"] = otpToken,
            ["returnUrl"] = "/protected"
        })))
        {
            Assert.Equal(HttpStatusCode.Redirect, otpLoginResp.StatusCode);
            Assert.Equal("/protected", otpLoginResp.Headers.Location?.ToString());
            AssertSessionModeCookieCleared(otpLoginResp);
        }
        Assert.Null(handler.CookieContainer.GetCookies(baseUri)[AuthEndpoints.SessionModeCookieName]);
        Assert.Equal(2, keyStore.GetUserKeys().Count);

        logoutCsrf = await FetchAntiforgeryTokenAsync(client);
        using (var otpLogoutResp = await client.PostAsync(AuthEndpoints.LogoutPostPath, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = logoutCsrf
        })))
        {
            Assert.Equal(HttpStatusCode.Redirect, otpLogoutResp.StatusCode);
        }
        Assert.Single(keyStore.GetUserKeys(), k => k.Name == namedKey.Name);

        // 3. Re-login with named key, then switch directly via GET /auth/otp.
        //    Logout MUST revoke that OTP session key as well.
        loginCsrf = await FetchAntiforgeryTokenAsync(client);
        using (var reloginResp2 = await client.PostAsync(AuthEndpoints.LoginPostPath, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = loginCsrf,
            ["mode"] = AuthEndpoints.ModeApiKey,
            ["apiKey"] = namedKey.Key
        })))
        {
            Assert.Equal(HttpStatusCode.Redirect, reloginResp2.StatusCode);
        }

        var otp2 = await IssueOtpWithKeyAsync(client, defaultKey, "/protected");
        var exchangeResp = await client.GetAsync(otp2.ExchangePath);
        Assert.Equal(HttpStatusCode.Redirect, exchangeResp.StatusCode);
        AssertSessionModeCookieCleared(exchangeResp);
        Assert.Null(handler.CookieContainer.GetCookies(baseUri)[AuthEndpoints.SessionModeCookieName]);
        Assert.Equal(2, keyStore.GetUserKeys().Count);

        logoutCsrf = await FetchAntiforgeryTokenAsync(client);
        using (var otp2LogoutResp = await client.PostAsync(AuthEndpoints.LogoutPostPath, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = logoutCsrf
        })))
        {
            Assert.Equal(HttpStatusCode.Redirect, otp2LogoutResp.StatusCode);
        }
        Assert.Single(keyStore.GetUserKeys(), k => k.Name == namedKey.Name);

        // 4. Re-login with named key, then switch directly to passphrase login.
        //    Logout MUST revoke the passphrase session key while keeping the named key.
        loginCsrf = await FetchAntiforgeryTokenAsync(client);
        using (var reloginResp3 = await client.PostAsync(AuthEndpoints.LoginPostPath, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = loginCsrf,
            ["mode"] = AuthEndpoints.ModeApiKey,
            ["apiKey"] = namedKey.Key
        })))
        {
            Assert.Equal(HttpStatusCode.Redirect, reloginResp3.StatusCode);
        }

        loginCsrf = await FetchAntiforgeryTokenAsync(client);
        using (var passLoginResp = await client.PostAsync(AuthEndpoints.LoginPostPath, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = loginCsrf,
            ["mode"] = AuthEndpoints.ModePassphrase,
            ["passphrase"] = "OwnerSecret!2026"
        })))
        {
            Assert.Equal(HttpStatusCode.Redirect, passLoginResp.StatusCode);
            AssertSessionModeCookieCleared(passLoginResp);
        }
        Assert.Null(handler.CookieContainer.GetCookies(baseUri)[AuthEndpoints.SessionModeCookieName]);
        Assert.Equal(2, keyStore.GetUserKeys().Count);

        logoutCsrf = await FetchAntiforgeryTokenAsync(client);
        using (var passLogoutResp = await client.PostAsync(AuthEndpoints.LogoutPostPath, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = logoutCsrf
        })))
        {
            Assert.Equal(HttpStatusCode.Redirect, passLogoutResp.StatusCode);
        }
        Assert.Single(keyStore.GetUserKeys(), k => k.Name == namedKey.Name);
    }

    [Fact]
    public async Task PostLogout_CorruptedSessionModeCookie_FailsSafeAndRevokesSessionKey()
    {
        await using var host = await CreateAuthHostAsync(isShowcaseMode: false);
        var keyStore = host.Services.GetRequiredService<IApiKeyStore>();
        var passphraseService = host.Services.GetRequiredService<IOwnerPassphraseService>();
        await passphraseService.SetPassphraseAsync("OwnerSecret!2026", CancellationToken.None);

        var baseUri = new Uri(host.Urls.Single());
        using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = true };
        using var client = new HttpClient(handler) { BaseAddress = baseUri };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 Chrome/130.0.0.0 Safari/537.36");

        var loginCsrf = await FetchAntiforgeryTokenAsync(client);
        using (var passLoginResp = await client.PostAsync(AuthEndpoints.LoginPostPath, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = loginCsrf,
            ["mode"] = AuthEndpoints.ModePassphrase,
            ["passphrase"] = "OwnerSecret!2026",
            ["returnUrl"] = "/protected"
        })))
        {
            Assert.Equal(HttpStatusCode.Redirect, passLoginResp.StatusCode);
        }

        Assert.Single(keyStore.GetUserKeys());

        // Inject a corrupted/tampered .NightCodeForge.AuthMode cookie.
        handler.CookieContainer.Add(baseUri, new Cookie(AuthEndpoints.SessionModeCookieName, "corrupted-not-dp-protected", "/"));

        var logoutCsrf = await FetchAntiforgeryTokenAsync(client);
        using (var logoutResp = await client.PostAsync(AuthEndpoints.LogoutPostPath, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = logoutCsrf
        })))
        {
            Assert.Equal(HttpStatusCode.Redirect, logoutResp.StatusCode);
            Assert.Equal("/login", logoutResp.Headers.Location?.ToString());
            AssertSessionModeCookieCleared(logoutResp);
        }

        Assert.Empty(keyStore.GetUserKeys());
        Assert.Null(handler.CookieContainer.GetCookies(baseUri)[AuthEndpoints.SessionModeCookieName]);
    }

    private static void AssertSessionModeCookieCleared(HttpResponseMessage response)
    {
        var setCookies = response.Headers.GetValues("Set-Cookie");
        var modeSetCookie = Assert.Single(
            setCookies,
            v => v.StartsWith($"{AuthEndpoints.SessionModeCookieName}=", StringComparison.Ordinal));
        Assert.StartsWith($"{AuthEndpoints.SessionModeCookieName}=;", modeSetCookie, StringComparison.Ordinal);
        Assert.Contains("path=/", modeSetCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", modeSetCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("httponly", modeSetCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("expires=Thu, 01 Jan 1970", modeSetCookie, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("/login", false)]
    [InlineData("/login?error=invalid_otp", false)]
    [InlineData("/auth", false)]
    [InlineData("/auth/logout", false)]
    [InlineData("/auth/otp?otp=abc", false)]
    [InlineData("//evil.example", false)]
    [InlineData("/settings", true)]
    [InlineData("/w/1/backlog?tab=dag", true)]
    public void AuthEndpoints_IsSafeLocalReturnUrl_RejectsAuthLoopsAndExternalUrls(string url, bool expectedSafe)
    {
        Assert.Equal(expectedSafe, AuthEndpoints.IsSafeLocalReturnUrl(url));
    }

    [Fact]
    public async Task PostLoginAndLogout_SupportsOtpApiKeyPassphrase_EnforcesCsrfAndRateLimit_AndRevokesSessionKey()
    {
        await using var host = await CreateAuthHostAsync(isShowcaseMode: false, rateLimitMaxAttempts: 2);
        var keyStore = host.Services.GetRequiredService<IApiKeyStore>();
        var defaultKey = keyStore.GetDefaultKey();
        var passphraseService = host.Services.GetRequiredService<IOwnerPassphraseService>();
        await passphraseService.SetPassphraseAsync("OwnerSecret!2026", CancellationToken.None);

        using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = true };
        using var client = new HttpClient(handler) { BaseAddress = new Uri(host.Urls.Single()) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 Chrome/130.0.0.0 Safari/537.36");

        // 1. Missing antiforgery token -> /login?error=invalid_csrf
        using (var noCsrfResp = await client.PostAsync(AuthEndpoints.LoginPostPath, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["mode"] = AuthEndpoints.ModePassphrase,
            ["passphrase"] = "OwnerSecret!2026"
        })))
        {
            Assert.Equal(HttpStatusCode.Redirect, noCsrfResp.StatusCode);
            Assert.StartsWith("/login?error=invalid_csrf", noCsrfResp.Headers.Location?.ToString());
        }

        var csrfToken = await FetchAntiforgeryTokenAsync(client);

        // 2. Valid owner passphrase login -> sets cookie and redirects to /protected
        using (var passResp = await client.PostAsync(AuthEndpoints.LoginPostPath, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = csrfToken,
            ["mode"] = AuthEndpoints.ModePassphrase,
            ["passphrase"] = "OwnerSecret!2026",
            ["returnUrl"] = "/protected"
        })))
        {
            Assert.Equal(HttpStatusCode.Redirect, passResp.StatusCode);
            Assert.Equal("/protected", passResp.Headers.Location?.ToString());
        }

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/protected")).StatusCode);
        Assert.Single(keyStore.GetUserKeys());

        // Capture session cookie so we can verify replay fails after logout
        var savedCookie = handler.CookieContainer.GetCookies(new Uri(host.Urls.Single()))[WebAuthServiceCollectionExtensions.AuthCookieName]!;

        // 3. Logout revokes backing webui key in api-keys.json
        var logoutCsrf = await FetchAntiforgeryTokenAsync(client);
        using (var logoutResp = await client.PostAsync(AuthEndpoints.LogoutPostPath, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = logoutCsrf
        })))
        {
            Assert.Equal(HttpStatusCode.Redirect, logoutResp.StatusCode);
            Assert.Equal("/login", logoutResp.Headers.Location?.ToString());
        }

        Assert.Empty(keyStore.GetUserKeys());

        using (var replayHandler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        using (var replayClient = new HttpClient(replayHandler) { BaseAddress = new Uri(host.Urls.Single()) })
        {
            replayClient.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 Chrome/130.0.0.0 Safari/537.36");
            using var replayReq = new HttpRequestMessage(HttpMethod.Get, "/protected");
            replayReq.Headers.Add("Cookie", $"{savedCookie.Name}={savedCookie.Value}");
            replayReq.Headers.Accept.ParseAdd("text/html");
            var replayResp = await replayClient.SendAsync(replayReq);
            Assert.Equal(HttpStatusCode.Redirect, replayResp.StatusCode);
            Assert.StartsWith("/login", replayResp.Headers.Location?.ToString());
        }

        // 4. Scoped webui API key login succeeds
        var webKey = await keyStore.CreateUserKeyAsync("manual-web-key", new ApiKeyCreateOptions
        {
            Scopes = [ApiKeyScopes.WebUi],
            ValidFor = TimeSpan.FromHours(1)
        });
        csrfToken = await FetchAntiforgeryTokenAsync(client);
        using (var keyLoginResp = await client.PostAsync(AuthEndpoints.LoginPostPath, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = csrfToken,
            ["mode"] = AuthEndpoints.ModeApiKey,
            ["apiKey"] = webKey.Created!.Key,
            ["returnUrl"] = "/protected"
        })))
        {
            Assert.Equal(HttpStatusCode.Redirect, keyLoginResp.StatusCode);
            Assert.Equal("/protected", keyLoginResp.Headers.Location?.ToString());
        }

        // 5. Rate limiting triggers after 2 failures with Retry-After header (fresh unauthenticated browser client)
        using var rateLimitHandler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = true };
        using var rateLimitClient = new HttpClient(rateLimitHandler) { BaseAddress = new Uri(host.Urls.Single()) };
        rateLimitClient.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 Chrome/130.0.0.0 Safari/537.36");
        var rateLimitCsrf = await FetchAntiforgeryTokenAsync(rateLimitClient);
        for (var i = 0; i < 2; i++)
        {
            using var badResp = await rateLimitClient.PostAsync(AuthEndpoints.LoginPostPath, new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = rateLimitCsrf,
                ["mode"] = AuthEndpoints.ModePassphrase,
                ["passphrase"] = "wrong-pass"
            }));
            Assert.Equal(HttpStatusCode.Redirect, badResp.StatusCode);
            Assert.StartsWith("/login?error=invalid_passphrase", badResp.Headers.Location?.ToString());
        }

        using (var throttledResp = await rateLimitClient.PostAsync(AuthEndpoints.LoginPostPath, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = rateLimitCsrf,
            ["mode"] = AuthEndpoints.ModePassphrase,
            ["passphrase"] = "OwnerSecret!2026"
        })))
        {
            Assert.Equal(HttpStatusCode.Redirect, throttledResp.StatusCode);
            Assert.StartsWith("/login?error=rate_limited", throttledResp.Headers.Location?.ToString());
            Assert.True(throttledResp.Headers.RetryAfter?.Delta is { TotalSeconds: > 0 and <= 300 });
        }
    }

    [Fact]
    public async Task CookieAuth_AutoRenewsBeforeExpiry_WithGracePeriodForPreviousCookie()
    {
        var timeProvider = new MutableTimeProvider(new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero));
        await using var host = await CreateAuthHostAsync(isShowcaseMode: false, timeProvider: timeProvider);
        var defaultKey = host.Services.GetRequiredService<IApiKeyStore>().GetDefaultKey();

        using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
        using var client = new HttpClient(handler) { BaseAddress = new Uri(host.Urls.Single()) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 Chrome/130.0.0.0 Safari/537.36");

        // Mint OTP with 24-hour session key
        using var otpReq = new HttpRequestMessage(HttpMethod.Post, "/api/companion/auth/otp")
        {
            Content = JsonContent.Create(new { returnUrl = "/protected", keyValidForHours = 24, keyNamePrefix = "renew-ui" })
        };
        otpReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", defaultKey);
        var otp = (await (await client.SendAsync(otpReq)).Content.ReadFromJsonAsync<CreateCompanionOtpResponse>())!;

        var exchangeResp = await client.GetAsync(otp.ExchangePath);
        Assert.Equal(HttpStatusCode.Redirect, exchangeResp.StatusCode);
        var initialCookie = exchangeResp.Headers.GetValues("Set-Cookie").First().Split(';')[0];

        // Advance into the 12-hour AutoRenewBeforeExpiry window (e.g., 14 hours elapsed, 10 hours left)
        timeProvider.Advance(TimeSpan.FromHours(14));

        using var renewReq = new HttpRequestMessage(HttpMethod.Get, "/protected");
        renewReq.Headers.Add("Cookie", initialCookie);
        var renewResp = await client.SendAsync(renewReq);
        Assert.Equal(HttpStatusCode.OK, renewResp.StatusCode);
        Assert.True(renewResp.Headers.TryGetValues("Set-Cookie", out var rotatedCookies));
        var newCookie = rotatedCookies.First().Split(';')[0];
        Assert.NotEqual(initialCookie, newCookie);

        // Within 30-second RenewalGracePeriod, old cookie still works
        timeProvider.Advance(TimeSpan.FromSeconds(15));
        using var graceReq = new HttpRequestMessage(HttpMethod.Get, "/protected");
        graceReq.Headers.Add("Cookie", initialCookie);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(graceReq)).StatusCode);

        // New cookie continues working
        using var newReq = new HttpRequestMessage(HttpMethod.Get, "/protected");
        newReq.Headers.Add("Cookie", newCookie);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(newReq)).StatusCode);

        // Past 30-second grace period, old cookie is rejected
        timeProvider.Advance(TimeSpan.FromSeconds(20));
        using var expiredGraceReq = new HttpRequestMessage(HttpMethod.Get, "/protected");
        expiredGraceReq.Headers.Add("Cookie", initialCookie);
        expiredGraceReq.Headers.Accept.ParseAdd("text/html");
        Assert.Equal(HttpStatusCode.Redirect, (await client.SendAsync(expiredGraceReq)).StatusCode);
    }

    [Fact]
    public async Task HandoffEndpoints_AndExceptionHandler_EnforceExpectedAuthAndResponseFormats()
    {
        await using var host = await CreateAuthHostAsync(isShowcaseMode: false, includeHandoffAndExceptions: true);
        var defaultKey = host.Services.GetRequiredService<IApiKeyStore>().GetDefaultKey();

        using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = true };
        using var client = new HttpClient(handler) { BaseAddress = new Uri(host.Urls.Single()) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 Chrome/130.0.0.0 Safari/537.36");

        // /api/handoff/health allows anonymous
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/handoff/health")).StatusCode);

        // /api/handoff/bundles/{id} rejects anonymous (401 JSON) and api key (401 JSON)
        var bundleId = Guid.NewGuid();
        var anonBundleResp = await client.GetAsync($"/api/handoff/bundles/{bundleId}");
        Assert.Equal(HttpStatusCode.Unauthorized, anonBundleResp.StatusCode);
        Assert.Equal("application/json", anonBundleResp.Content.Headers.ContentType?.MediaType);

        using (var apiKeyReq = new HttpRequestMessage(HttpMethod.Get, $"/api/handoff/bundles/{bundleId}"))
        {
            apiKeyReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", defaultKey);
            var apiKeyResp = await client.SendAsync(apiKeyReq);
            Assert.Equal(HttpStatusCode.Unauthorized, apiKeyResp.StatusCode);
            Assert.Equal("application/json", apiKeyResp.Content.Headers.ContentType?.MediaType);
        }

        // /api/handoff/bundles/{id} allows authenticated webui cookie (404 because bundleId not registered)
        var otp = await IssueOtpWithKeyAsync(client, defaultKey, "/protected");
        await client.GetAsync(otp.ExchangePath);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/handoff/bundles/{bundleId}")).StatusCode);

        // Exception handler: /api/boom -> JSON 500 with INTERNAL_ERROR; /ui-boom -> HTML 500 re-execute (not 302)
        var apiBoomResp = await client.GetAsync("/api/boom");
        Assert.Equal(HttpStatusCode.InternalServerError, apiBoomResp.StatusCode);
        Assert.Equal("application/json", apiBoomResp.Content.Headers.ContentType?.MediaType);
        using (var doc = JsonDocument.Parse(await apiBoomResp.Content.ReadAsStringAsync()))
        {
            Assert.Equal(ApiAuthErrorCodes.InternalError, doc.RootElement.GetProperty("code").GetString());
        }

        var uiBoomResp = await client.GetAsync("/ui-boom");
        Assert.Equal(HttpStatusCode.InternalServerError, uiBoomResp.StatusCode);
        Assert.Equal("text/html", uiBoomResp.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task AccessManagementUiService_CreatesRevokesPrunesKeys_AndIssuesTailscalePairingQr()
    {
        var store = new ApiKeyStore(
            Path.Combine(_tempRoot, "config"),
            KeyProtectorFactory.CreatePlatformDefault(),
            [ApiKeyScopes.Api],
            defaultKeyConstraints: null,
            logger: NullLogger<ApiKeyStore>.Instance,
            timeProvider: TimeProvider.System);
        var otpStore = new InMemoryOneTimePasswordStore(store, TimeProvider.System, NullLogger<InMemoryOneTimePasswordStore>.Instance, 16);
        var passphraseService = new OwnerPassphraseService(
            Path.Combine(_tempRoot, "config", "owner-passphrase.json"),
            TimeProvider.System,
            NullLogger<OwnerPassphraseService>.Instance,
            () => false, () => null, _ => { }, () => { });

        var uiService = new AccessManagementUiService(
            store,
            otpStore,
            passphraseService,
            NullLogger<AccessManagementUiService>.Instance);

        var created = await uiService.CreateScopedApiKeyAsync("cli-reader", [ControlPlaneScopes.ApiRead], 30);
        Assert.True(created.Success);
        Assert.NotNull(created.RawKeyOnce);
        Assert.Single(uiService.GetActiveUserKeys());

        var badScope = await uiService.CreateScopedApiKeyAsync("bad", ["webui"], 1);
        Assert.False(badScope.Success);

        var pairing = uiService.IssueTailscaleMobilePairingQr("https://ncf.tail1234.ts.net");
        Assert.True(pairing.Success);
        Assert.False(string.IsNullOrWhiteSpace(pairing.OtpToken));
        Assert.Equal(
            $"https://ncf.tail1234.ts.net/auth/otp?otp={Uri.EscapeDataString(pairing.OtpToken!)}",
            pairing.PairingUrl);
        Assert.Contains("<svg", pairing.QrSvg);
        Assert.Single(uiService.GetPendingPairingTokens());

        Assert.True(uiService.RevokePairingToken(pairing.OtpId!));
        Assert.Empty(uiService.GetPendingPairingTokens());

        Assert.True(await uiService.RevokeUserKeyAsync("cli-reader"));
        Assert.Empty(uiService.GetActiveUserKeys());
    }

    [Fact]
    public void PairingOtpLifetimes_DefaultToFiveMinutes()
    {
        Assert.Equal(TimeSpan.FromMinutes(5), CompanionEndpoints.CompanionOtpValidFor);
        Assert.Equal(TimeSpan.FromMinutes(5), AccessManagementUiService.TailscaleOtpLifetime);
    }

    [Theory]
    [InlineData(OneTimePasswordRedeemFailure.Expired, "OTP token has expired")]
    [InlineData(OneTimePasswordRedeemFailure.NotFound, "OTP token was not found")]
    [InlineData(OneTimePasswordRedeemFailure.ConstraintMismatch, "request context does not satisfy OTP constraints")]
    public async Task LoggingLocalApiWebUiSessionService_LogsFailureContextWithoutExposingRawToken(
        OneTimePasswordRedeemFailure failure,
        string errorMessage)
    {
        const string secretToken = "super-secret-otp-token-value-123456";
        var inner = new Mock<ILocalApiWebUiSessionService>();
        inner.Setup(s => s.ExchangeOtpForCookieAsync(
                It.IsAny<HttpContext>(),
                secretToken,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OneTimePasswordRedeemResult(false, null, errorMessage, failure));

        var logger = new RecordingLogger<LoggingLocalApiWebUiSessionService>();
        var decorator = new LoggingLocalApiWebUiSessionService(inner.Object, logger);

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Path = AuthEndpoints.OtpExchangePath;
        httpContext.Request.Scheme = "https";
        httpContext.Request.Headers.UserAgent = "Mozilla/5.0 Firefox/135.0";
        httpContext.Connection.RemoteIpAddress = IPAddress.Parse("100.64.0.42");

        var result = await decorator.ExchangeOtpForCookieAsync(httpContext, secretToken);

        Assert.False(result.Success);
        Assert.Equal(failure, result.Failure);
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains(failure.ToString(), entry.Message);
        Assert.Contains(errorMessage, entry.Message);
        Assert.Contains("Tailscale", entry.Message);
        Assert.Contains("https", entry.Message);
        Assert.Contains("firefox", entry.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(secretToken, entry.Message);
    }

    [Fact]
    public async Task LoggingLocalApiWebUiSessionService_LogsSuccessRenewalAndSignOut_AndDiWrapsLastDescriptor()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = _tempRoot });
        builder.Logging.ClearProviders();
        builder.Services.AddNightCodeForgeWebAuth(_tempRoot, isShowcaseMode: false, bootstrapLogger: null);
        await using var app = builder.Build();
        Assert.IsType<LoggingLocalApiWebUiSessionService>(app.Services.GetRequiredService<ILocalApiWebUiSessionService>());

        const string secretToken = "super-secret-otp-token-success-999";
        const string secretKey = "super-secret-api-key-value-999";
        var now = DateTimeOffset.UtcNow;
        var created = new ApiKeyCreated("tailscale-mobile-test", secretKey, now, now.AddDays(30), [ApiKeyScopes.WebUi], ApiKeyConstraints.None);

        var inner = new Mock<ILocalApiWebUiSessionService>();
        inner.Setup(s => s.ExchangeOtpForCookieAsync(It.IsAny<HttpContext>(), secretToken, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OneTimePasswordRedeemResult(true, created, null, OneTimePasswordRedeemFailure.None));
        inner.Setup(s => s.RenewCookieKeyAsync(It.IsAny<HttpContext>(), false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiKeyReplaceResult(ApiKeyReplaceStatus.PersistError, null, "disk full"));
        inner.Setup(s => s.SignOutAsync(It.IsAny<HttpContext>(), true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var logger = new RecordingLogger<LoggingLocalApiWebUiSessionService>();
        var decorator = new LoggingLocalApiWebUiSessionService(inner.Object, logger);

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Path = AuthEndpoints.OtpExchangePath;
        httpContext.Request.Scheme = "https";
        httpContext.Request.Headers.UserAgent = "Mozilla/5.0 Firefox/135.0";
        httpContext.Connection.RemoteIpAddress = IPAddress.Parse("100.64.0.42");

        Assert.True((await decorator.ExchangeOtpForCookieAsync(httpContext, secretToken)).Success);
        Assert.Equal(ApiKeyReplaceStatus.PersistError, (await decorator.RenewCookieKeyAsync(httpContext)).Status);
        Assert.True(await decorator.SignOutAsync(httpContext, revokeKey: true));

        Assert.Equal(3, logger.Entries.Count);
        Assert.Equal(LogLevel.Information, logger.Entries[0].Level);
        Assert.Contains("tailscale-mobile-test", logger.Entries[0].Message);
        Assert.Contains("100.64.0.42", logger.Entries[0].Message);
        Assert.Equal(LogLevel.Warning, logger.Entries[1].Level);
        Assert.Contains("PersistError", logger.Entries[1].Message);
        Assert.Contains("disk full", logger.Entries[1].Message);
        Assert.Equal(LogLevel.Information, logger.Entries[2].Level);
        Assert.Contains("KeyRevoked=True", logger.Entries[2].Message);

        foreach (var entry in logger.Entries)
        {
            Assert.DoesNotContain(secretToken, entry.Message);
            Assert.DoesNotContain(secretKey, entry.Message);
        }
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    [Fact]
    public void OrchestratorHubAuthorization_RequiresMatchedAuthMethodAndScope()
    {
        var cookieWebUi = MakePrincipal("cookie", ApiKeyScopes.WebUi);
        var apiKeyApi = MakePrincipal("apikey", ApiKeyScopes.Api);
        var apiKeyWebUi = MakePrincipal("apikey", ApiKeyScopes.WebUi);
        var apiKeyRead = MakePrincipal("apikey", ControlPlaneScopes.ApiRead);
        var cookieApi = MakePrincipal("cookie", ApiKeyScopes.Api);
        var showcase = MakePrincipal(ShowcaseLoopbackAuthHandler.AuthMethodValue, ApiKeyScopes.WebUi);

        Assert.True(WebAuthServiceCollectionExtensions.IsAuthorizedForOrchestratorHub(cookieWebUi, isShowcaseMode: false));
        Assert.True(WebAuthServiceCollectionExtensions.IsAuthorizedForOrchestratorHub(apiKeyApi, isShowcaseMode: false));
        Assert.False(WebAuthServiceCollectionExtensions.IsAuthorizedForOrchestratorHub(apiKeyWebUi, isShowcaseMode: false));
        Assert.False(WebAuthServiceCollectionExtensions.IsAuthorizedForOrchestratorHub(apiKeyRead, isShowcaseMode: false));
        Assert.False(WebAuthServiceCollectionExtensions.IsAuthorizedForOrchestratorHub(cookieApi, isShowcaseMode: false));
        Assert.False(WebAuthServiceCollectionExtensions.IsAuthorizedForOrchestratorHub(showcase, isShowcaseMode: false));
        Assert.True(WebAuthServiceCollectionExtensions.IsAuthorizedForOrchestratorHub(showcase, isShowcaseMode: true));
    }

    private static ClaimsPrincipal MakePrincipal(string authMethod, string scope) =>
        new(new ClaimsIdentity(
        [
            new Claim(LocalApiClaimTypes.AuthMethod, authMethod),
            new Claim(LocalApiClaimTypes.Scope, scope)
        ], "Test"));

    private static async Task<CreateCompanionOtpResponse> IssueOtpWithKeyAsync(
        HttpClient client,
        string apiKey,
        string returnUrl)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/companion/auth/otp")
        {
            Content = JsonContent.Create(new { returnUrl, keyNamePrefix = "test-ui" })
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        var resp = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
        return (await resp.Content.ReadFromJsonAsync<CreateCompanionOtpResponse>())!;
    }

    private static async Task<string> FetchAntiforgeryTokenAsync(HttpClient client)
    {
        var resp = await client.GetAsync("/csrf-token");
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync();
    }

    private async Task<WebApplication> CreateAuthHostAsync(
        bool isShowcaseMode,
        TimeProvider? timeProvider = null,
        int rateLimitMaxAttempts = LoginRateLimiter.DefaultMaxAttempts,
        bool includeHandoffAndExceptions = false)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = _tempRoot });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();

        var effectiveTimeProvider = timeProvider ?? TimeProvider.System;
        builder.Services.AddSingleton(effectiveTimeProvider);
        builder.Services.Configure<ForwardedHeadersOptions>(ForwardedHeadersConfiguration.ApplyLoopbackTrust);
        builder.Services.AddNightCodeForgeWebAuth(_tempRoot, isShowcaseMode, bootstrapLogger: null);
        builder.Services.AddSingleton(new LoginRateLimiter(effectiveTimeProvider, rateLimitMaxAttempts, LoginRateLimiter.DefaultWindow));
        builder.Services.AddSingleton<ICompanionTriageDraftStore>(sp => new CompanionTriageDraftStore(sp.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton<IApiKeySecretStore>(new FakeApiKeySecretStore());
        builder.Services.AddSingleton<IWorkspaceRepository>(new InMemoryWorkspaceRepository());
        builder.Services.AddSingleton<ITaskRepository>(new InMemoryTaskRepository());
        builder.Services.AddSingleton<ITriageService>(Mock.Of<ITriageService>());
        builder.Services.AddSingleton<HandoffDownloadRegistry>();
        var ownershipMock = new Mock<IInstanceOwnershipStore>();
        ownershipMock.Setup(o => o.GetCurrent()).Returns(new InstanceOwnershipRecord { State = InstanceOwnershipState.Active });
        builder.Services.AddSingleton(ownershipMock.Object);
        builder.Services.Configure<LlmProviderOptions>(_ => { });
        builder.Services.AddSignalR();
        builder.Services.AddAntiforgery();

        var app = builder.Build();
        if (!isShowcaseMode)
        {
            app.Services.GetRequiredService<IApiKeyStore>().GetDefaultKey();
        }

        app.UseForwardedHeaders();
        if (includeHandoffAndExceptions)
        {
            app.UseExceptionHandler("/Error", createScopeForErrors: true);
        }

        app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
        app.Use(static async (context, next) =>
        {
            if (ApiAuthorizationMiddlewareResultHandler.IsApiRequest(context.Request.Path))
            {
                var feature = context.Features.Get<IStatusCodePagesFeature>();
                if (feature is not null) feature.Enabled = false;
            }
            await next(context);
        });
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseAntiforgery();

        app.MapLocalApiOtpExchange(AuthEndpoints.OtpExchangePath, o =>
        {
            o.FailureRedirectPath = $"{AuthEndpoints.LoginPagePath}?error={AuthEndpoints.ErrorInvalidOtp}";
        });
        app.MapAuthEndpoints();
        app.MapCompanionEndpoints();
        if (includeHandoffAndExceptions)
        {
            app.MapHandoffEndpoints();
            app.MapGet("/api/boom", () => { throw new InvalidOperationException("boom"); }).AllowAnonymous();
            app.MapGet("/ui-boom", () => { throw new InvalidOperationException("ui boom"); }).AllowAnonymous();
            app.MapGet("/Error", () => Results.Content("<html>error</html>", "text/html")).AllowAnonymous();
        }

        app.MapGet("/csrf-token", (HttpContext ctx, IAntiforgery antiforgery) =>
            Results.Text(antiforgery.GetAndStoreTokens(ctx).RequestToken!)).AllowAnonymous();
        app.MapGet("/not-found", () => Results.Content("<html>not-found</html>", "text/html")).AllowAnonymous();
        app.MapGet("/protected", () => Results.Ok("ok")).RequireAuthorization();
        app.MapGet("/_blazor", () => Results.Ok("blazor")).RequireAuthorization();
        app.MapGet("/login", () => Results.Ok("login")).AllowAnonymous();
        app.MapHub<OrchestratorHub>("/hubs/orchestrator").RequireAuthorization(AuthPolicyNames.OrchestratorHub);

        await app.StartAsync();
        return app;
    }

    private sealed class MutableTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow;
        public MutableTimeProvider(DateTimeOffset initialUtcNow) => _utcNow = initialUtcNow;
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public void Advance(TimeSpan duration) => _utcNow = _utcNow.Add(duration);
    }
}
