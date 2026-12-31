using Microsoft.AspNetCore.Http;
using Pmad.LocalApi.AspNetCore;
using Pmad.LocalApi.Security;

namespace NightCodeForge.Web.Auth;

/// <summary>
/// Decorates <see cref="ILocalApiWebUiSessionService"/> with structured, secret-safe authentication
/// diagnostics for both <c>GET /auth/otp</c> and <c>POST /auth/login</c> flows.
/// Raw OTP tokens and API keys are never logged.
/// </summary>
public sealed class LoggingLocalApiWebUiSessionService : ILocalApiWebUiSessionService
{
    private const string UnknownValue = "unknown";

    private readonly ILocalApiWebUiSessionService _inner;
    private readonly ILogger<LoggingLocalApiWebUiSessionService> _logger;

    public LoggingLocalApiWebUiSessionService(
        ILocalApiWebUiSessionService inner,
        ILogger<LoggingLocalApiWebUiSessionService> logger)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<OneTimePasswordRedeemResult> ExchangeOtpForCookieAsync(
        HttpContext httpContext,
        string? otpToken,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        var result = await _inner
            .ExchangeOtpForCookieAsync(httpContext, otpToken, cancellationToken)
            .ConfigureAwait(false);

        var context = httpContext.GetApiKeyRequestContext();
        var remoteIp = httpContext.Connection.RemoteIpAddress?.ToString() ?? UnknownValue;
        if (result.Success)
        {
            AuthEndpoints.ClearSessionModeCookie(httpContext);
            _logger.LogInformation(
                "Pairing OTP exchange succeeded on {Path} into key '{KeyName}' (RemoteIp={RemoteIp}, Network={NetworkType}, Protocol={Protocol}, UA={UserAgentFamily}).",
                httpContext.Request.Path,
                result.Created?.Name ?? UnknownValue,
                remoteIp,
                context.NetworkType,
                context.Protocol ?? UnknownValue,
                context.UserAgentFamily ?? UnknownValue);
        }
        else
        {
            _logger.LogWarning(
                "Pairing OTP exchange failed on {Path} (Failure={Failure}, Reason={Reason}, RemoteIp={RemoteIp}, Network={NetworkType}, Protocol={Protocol}, UA={UserAgentFamily}).",
                httpContext.Request.Path,
                result.Failure,
                result.Error ?? UnknownValue,
                remoteIp,
                context.NetworkType,
                context.Protocol ?? UnknownValue,
                context.UserAgentFamily ?? UnknownValue);
        }

        return result;
    }

    public async Task<ApiKeyReplaceResult> RenewCookieKeyAsync(
        HttpContext httpContext,
        bool force = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        var result = await _inner
            .RenewCookieKeyAsync(httpContext, force, cancellationToken)
            .ConfigureAwait(false);

        if (result.Replaced)
        {
            _logger.LogInformation(
                "Auto-renewed Web UI session cookie into key '{KeyName}'.",
                result.Created?.Name ?? UnknownValue);
        }
        else if (result.Status != ApiKeyReplaceStatus.NotDue)
        {
            var context = httpContext.GetApiKeyRequestContext();
            _logger.LogWarning(
                "Web UI session cookie renewal failed (Status={Status}, Reason={Reason}, Network={NetworkType}, Protocol={Protocol}, UA={UserAgentFamily}).",
                result.Status,
                result.Error ?? UnknownValue,
                context.NetworkType,
                context.Protocol ?? UnknownValue,
                context.UserAgentFamily ?? UnknownValue);
        }

        return result;
    }

    public void SignInWithKey(HttpContext httpContext, string rawApiKey, DateTimeOffset? expiresAt = null)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        _inner.SignInWithKey(httpContext, rawApiKey, expiresAt);
    }

    public async Task<bool> SignOutAsync(
        HttpContext httpContext,
        bool revokeKey = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        var revoked = await _inner
            .SignOutAsync(httpContext, revokeKey, cancellationToken)
            .ConfigureAwait(false);

        var context = httpContext.GetApiKeyRequestContext();
        _logger.LogInformation(
            "Web UI sign-out completed (RevokeRequested={RevokeKey}, KeyRevoked={Revoked}, Network={NetworkType}).",
            revokeKey,
            revoked,
            context.NetworkType);

        return revoked;
    }
}
