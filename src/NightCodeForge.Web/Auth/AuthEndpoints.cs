using System.Security.Cryptography;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using NightCodeForge.Core.Security;
using Pmad.LocalApi.AspNetCore;
using Pmad.LocalApi.Security;

namespace NightCodeForge.Web.Auth;

/// <summary>
/// Maps HTTP authentication endpoints (<c>POST /auth/login</c> and <c>POST /auth/logout</c>)
/// required for mutating DataProtection-encrypted cookies outside active Blazor Server circuits.
/// </summary>
public static class AuthEndpoints
{
    public const string LoginPagePath = "/login";
    public const string LoginPostPath = "/auth/login";
    public const string LogoutPostPath = "/auth/logout";
    public const string OtpExchangePath = "/auth/otp";

    public const string ErrorInvalidOtp = "invalid_otp";
    public const string ErrorInvalidKey = "invalid_key";
    public const string ErrorInvalidPassphrase = "invalid_passphrase";
    public const string ErrorMissingCredentials = "missing_credentials";
    public const string ErrorRateLimited = "rate_limited";
    public const string ErrorInvalidCsrf = "invalid_csrf";

    public const string ModeOtp = "otp";
    public const string ModeApiKey = "apikey";
    public const string ModePassphrase = "passphrase";

    public const string SessionModeCookieName = ".NightCodeForge.AuthMode";
    public const string SessionModeDataProtectionPurpose = "NightCodeForge.WebUi.AuthModeCookie.v1";

    public const int PassphraseSessionValidDays = 7;
    public const int MaxGeneratedKeyNameLength = 36;
    private const string AuthRoutePrefix = "/auth";
    private const string UnknownValue = "unknown";

    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        endpoints.MapPost(LoginPostPath, HandleLoginAsync)
            .AllowAnonymous()
            .DisableAntiforgery(); // Validated explicitly below so CSRF failures redirect cleanly to /login.

        endpoints.MapPost(LogoutPostPath, HandleLogoutAsync)
            .RequireAuthorization(AuthPolicyNames.WebUiCookie)
            .DisableAntiforgery(); // Validated explicitly below.

        return endpoints;
    }

    public static bool IsSafeLocalReturnUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || url.Length > 2048)
        {
            return false;
        }

        foreach (var ch in url)
        {
            if (ch < '!' || ch > '~')
            {
                return false;
            }
        }

        if (url[0] != '/')
        {
            return false;
        }

        if (url.Length > 1 && (url[1] == '/' || url[1] == '\\'))
        {
            return false;
        }

        if (url.Contains('\\'))
        {
            return false;
        }

        var pathOnly = url.Split('?', '#')[0];
        if (string.Equals(pathOnly, LoginPagePath, StringComparison.OrdinalIgnoreCase) ||
            pathOnly.StartsWith($"{LoginPagePath}/", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(pathOnly, AuthRoutePrefix, StringComparison.OrdinalIgnoreCase) ||
            pathOnly.StartsWith($"{AuthRoutePrefix}/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    public static string SanitizeReturnUrl(string? rawReturnUrl) =>
        IsSafeLocalReturnUrl(rawReturnUrl) ? rawReturnUrl! : "/";

    public static string BuildLoginRedirectUrl(string? errorCode, string? returnUrl)
    {
        var query = new Dictionary<string, string?>();
        if (!string.IsNullOrWhiteSpace(errorCode))
        {
            query["error"] = errorCode;
        }

        var safeReturn = SanitizeReturnUrl(returnUrl);
        if (!string.Equals(safeReturn, "/", StringComparison.Ordinal))
        {
            query["returnUrl"] = safeReturn;
        }

        return query.Count == 0
            ? LoginPagePath
            : QueryHelpers.AddQueryString(LoginPagePath, query);
    }

    private static async Task<IResult> HandleLoginAsync(
        HttpContext httpContext,
        IAntiforgery antiforgery,
        ILocalApiWebUiSessionService sessionService,
        IApiKeyStore apiKeyStore,
        IOwnerPassphraseService passphraseService,
        LoginRateLimiter rateLimiter,
        TimeProvider timeProvider,
        IDataProtectionProvider dataProtectionProvider,
        ILoggerFactory loggerFactory)
    {
        ApplyNoStoreHeaders(httpContext);

        var logger = loggerFactory.CreateLogger("NightCodeForge.Web.Auth.AuthEndpoints");
        var clientKey = httpContext.Connection.RemoteIpAddress?.ToString() ?? UnknownValue;

        try
        {
            await antiforgery.ValidateRequestAsync(httpContext).ConfigureAwait(false);
        }
        catch (AntiforgeryValidationException)
        {
            logger.LogWarning(
                "Web UI login rejected due to invalid antiforgery token (RemoteIp={RemoteIp}).",
                clientKey);
            return Results.Redirect(BuildLoginRedirectUrl(ErrorInvalidCsrf, returnUrl: null));
        }

        IFormCollection form;
        try
        {
            form = await httpContext.Request.ReadFormAsync(httpContext.RequestAborted).ConfigureAwait(false);
        }
        catch (InvalidDataException)
        {
            logger.LogWarning(
                "Web UI login rejected due to malformed form payload (RemoteIp={RemoteIp}).",
                clientKey);
            return Results.Redirect(BuildLoginRedirectUrl(ErrorMissingCredentials, returnUrl: null));
        }

        var returnUrl = SanitizeReturnUrl(form["returnUrl"].FirstOrDefault());

        if (!rateLimiter.TryAcquire(clientKey, out var retryAfter))
        {
            var retryAfterSeconds = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds));
            httpContext.Response.Headers.RetryAfter = retryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
            logger.LogWarning(
                "Web UI login rate-limited (RemoteIp={RemoteIp}, RetryAfterSeconds={RetryAfterSeconds}).",
                clientKey,
                retryAfterSeconds);
            return Results.Redirect(BuildLoginRedirectUrl(ErrorRateLimited, returnUrl));
        }

        var mode = form["mode"].FirstOrDefault()?.Trim().ToLowerInvariant();
        var otpToken = form["otp"].FirstOrDefault()?.Trim();
        var apiKey = form["apiKey"].FirstOrDefault()?.Trim();
        var passphrase = form["passphrase"].FirstOrDefault();

        if (string.IsNullOrWhiteSpace(mode))
        {
            if (!string.IsNullOrWhiteSpace(otpToken))
            {
                mode = ModeOtp;
            }
            else if (!string.IsNullOrWhiteSpace(apiKey))
            {
                mode = ModeApiKey;
            }
            else if (!string.IsNullOrEmpty(passphrase))
            {
                mode = ModePassphrase;
            }
        }

        switch (mode)
        {
            case ModeOtp:
            {
                if (string.IsNullOrWhiteSpace(otpToken))
                {
                    rateLimiter.RecordFailure(clientKey);
                    logger.LogWarning("Web UI OTP login rejected: empty token (RemoteIp={RemoteIp}).", clientKey);
                    return Results.Redirect(BuildLoginRedirectUrl(ErrorInvalidOtp, returnUrl));
                }

                var redeem = await sessionService
                    .ExchangeOtpForCookieAsync(httpContext, otpToken, httpContext.RequestAborted)
                    .ConfigureAwait(false);
                if (!redeem.Success)
                {
                    rateLimiter.RecordFailure(clientKey);
                    return Results.Redirect(BuildLoginRedirectUrl(ErrorInvalidOtp, returnUrl));
                }

                ClearSessionModeCookie(httpContext);
                rateLimiter.RecordSuccess(clientKey);
                return Results.Redirect(returnUrl);
            }

            case ModeApiKey:
            {
                var requestContext = httpContext.GetApiKeyRequestContext();
                if (string.IsNullOrWhiteSpace(apiKey))
                {
                    rateLimiter.RecordFailure(clientKey);
                    logger.LogWarning("Web UI API key login rejected: empty key (RemoteIp={RemoteIp}).", clientKey);
                    return Results.Redirect(BuildLoginRedirectUrl(ErrorInvalidKey, returnUrl));
                }

                var validation = apiKeyStore.ValidateKeyDetailed(apiKey, ApiKeyScopes.WebUi, requestContext);
                if (!validation.IsValid || validation.KeyInfo is null || validation.IsDefaultKey)
                {
                    rateLimiter.RecordFailure(clientKey);
                    logger.LogWarning(
                        "Web UI API key login failed (Failure={Failure}, IsDefaultKey={IsDefaultKey}, RemoteIp={RemoteIp}, Network={NetworkType}, Protocol={Protocol}, UA={UserAgentFamily}).",
                        validation.Failure,
                        validation.IsDefaultKey,
                        clientKey,
                        requestContext.NetworkType,
                        requestContext.Protocol ?? UnknownValue,
                        requestContext.UserAgentFamily ?? UnknownValue);
                    return Results.Redirect(BuildLoginRedirectUrl(ErrorInvalidKey, returnUrl));
                }

                sessionService.SignInWithKey(httpContext, apiKey, validation.KeyInfo.ExpiresAt);
                SetNamedApiKeySessionModeCookie(httpContext, dataProtectionProvider, validation.KeyInfo.ExpiresAt);
                rateLimiter.RecordSuccess(clientKey);
                logger.LogInformation("Web UI login succeeded via scoped API key '{KeyName}'.", validation.KeyInfo.Name);
                return Results.Redirect(returnUrl);
            }

            case ModePassphrase:
            {
                var requestContext = httpContext.GetApiKeyRequestContext();
                var passphraseConfigured = passphraseService.IsConfigured();
                if (!passphraseConfigured || !passphraseService.VerifyPassphrase(passphrase))
                {
                    rateLimiter.RecordFailure(clientKey);
                    logger.LogWarning(
                        "Web UI owner passphrase login failed (Configured={Configured}, RemoteIp={RemoteIp}, Network={NetworkType}, Protocol={Protocol}, UA={UserAgentFamily}).",
                        passphraseConfigured,
                        clientKey,
                        requestContext.NetworkType,
                        requestContext.Protocol ?? UnknownValue,
                        requestContext.UserAgentFamily ?? UnknownValue);
                    return Results.Redirect(BuildLoginRedirectUrl(ErrorInvalidPassphrase, returnUrl));
                }

                var constraints = new ApiKeyConstraints(
                    AllowedNetworks: requestContext.NetworkType,
                    Protocol: requestContext.Protocol,
                    UserAgentFamily: requestContext.UserAgentFamily);

                var keyName = $"web-passphrase-{timeProvider.GetUtcNow():yyyyMMddHHmmss}-{Guid.NewGuid():N}"[..MaxGeneratedKeyNameLength];
                var created = await apiKeyStore.CreateUserKeyAsync(keyName, new ApiKeyCreateOptions
                {
                    Scopes = [ApiKeyScopes.WebUi],
                    ValidFor = TimeSpan.FromDays(PassphraseSessionValidDays),
                    Constraints = constraints
                }).ConfigureAwait(false);

                if (!created.Success || created.Created is null)
                {
                    logger.LogError("Failed to mint session API key for owner passphrase login: {Error}", created.Error);
                    return Results.Redirect(BuildLoginRedirectUrl(ErrorInvalidPassphrase, returnUrl));
                }

                sessionService.SignInWithKey(httpContext, created.Created.Key, created.Created.ExpiresAt);
                ClearSessionModeCookie(httpContext);
                rateLimiter.RecordSuccess(clientKey);
                logger.LogInformation("Web UI login succeeded via owner passphrase (session key '{KeyName}').", created.Created.Name);
                return Results.Redirect(returnUrl);
            }

            default:
                rateLimiter.RecordFailure(clientKey);
                logger.LogWarning(
                    "Web UI login rejected: missing or unrecognized credentials mode (RemoteIp={RemoteIp}).",
                    clientKey);
                return Results.Redirect(BuildLoginRedirectUrl(ErrorMissingCredentials, returnUrl));
        }
    }

    private static async Task<IResult> HandleLogoutAsync(
        HttpContext httpContext,
        IAntiforgery antiforgery,
        ILocalApiWebUiSessionService sessionService,
        IDataProtectionProvider dataProtectionProvider,
        ILoggerFactory loggerFactory)
    {
        ApplyNoStoreHeaders(httpContext);

        try
        {
            await antiforgery.ValidateRequestAsync(httpContext).ConfigureAwait(false);
        }
        catch (AntiforgeryValidationException)
        {
            return Results.BadRequest(new ApiAuthErrorResponse("Invalid antiforgery token.", ApiAuthErrorCodes.Forbidden));
        }

        var logger = loggerFactory.CreateLogger("NightCodeForge.Web.Auth.AuthEndpoints");
        var isNamedApiKeySession = IsNamedApiKeySession(httpContext, dataProtectionProvider, logger);
        ClearSessionModeCookie(httpContext);

        // Preserve user-supplied named webui API keys on logout; revoke auto-minted OTP/passphrase session keys.
        var revokeKey = !isNamedApiKeySession;
        await sessionService.SignOutAsync(httpContext, revokeKey, httpContext.RequestAborted).ConfigureAwait(false);
        return Results.Redirect(LoginPagePath);
    }

    internal static void SetNamedApiKeySessionModeCookie(
        HttpContext httpContext,
        IDataProtectionProvider dataProtectionProvider,
        DateTimeOffset? expiresAt)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ArgumentNullException.ThrowIfNull(dataProtectionProvider);

        if (httpContext.Response.HasStarted)
        {
            return;
        }

        var protector = dataProtectionProvider.CreateProtector(SessionModeDataProtectionPurpose);
        var protectedValue = protector.Protect(ModeApiKey);
        httpContext.Response.Cookies.Append(
            SessionModeCookieName,
            protectedValue,
            BuildSessionModeCookieOptions(httpContext, expiresAt));
    }

    internal static void ClearSessionModeCookie(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        if (httpContext.Response.HasStarted)
        {
            return;
        }

        httpContext.Response.Cookies.Delete(
            SessionModeCookieName,
            BuildSessionModeCookieOptions(httpContext, expiresAt: null));
    }

    internal static bool IsNamedApiKeySession(
        HttpContext httpContext,
        IDataProtectionProvider dataProtectionProvider,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ArgumentNullException.ThrowIfNull(dataProtectionProvider);
        ArgumentNullException.ThrowIfNull(logger);

        if (!httpContext.Request.Cookies.TryGetValue(SessionModeCookieName, out var protectedValue) ||
            string.IsNullOrWhiteSpace(protectedValue))
        {
            return false;
        }

        try
        {
            var protector = dataProtectionProvider.CreateProtector(SessionModeDataProtectionPurpose);
            var mode = protector.Unprotect(protectedValue);
            return string.Equals(mode, ModeApiKey, StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            logger.LogWarning(ex, "Failed to unprotect Web UI session mode cookie; defaulting logout to revoke the session key.");
            return false;
        }
    }

    private static CookieOptions BuildSessionModeCookieOptions(HttpContext httpContext, DateTimeOffset? expiresAt) =>
        new()
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            Secure = httpContext.Request.IsHttps,
            Path = "/",
            IsEssential = true,
            Expires = expiresAt
        };

    private static void ApplyNoStoreHeaders(HttpContext httpContext)
    {
        httpContext.Response.Headers.CacheControl = "no-store, no-cache";
        httpContext.Response.Headers.Pragma = "no-cache";
        httpContext.Response.Headers["Referrer-Policy"] = "no-referrer";
    }
}
