using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Pmad.LocalApi.AspNetCore;
using Pmad.LocalApi.Security;

namespace NightCodeForge.Web.Auth;

/// <summary>
/// Explicit loopback-only authentication handler used exclusively in Frozen Showcase Host Mode (<c>--showcase</c>).
/// Authenticates loopback requests as a read-only <c>showcase</c> principal with <see cref="ApiKeyScopes.WebUi"/>
/// without creating <c>default-key.dat</c> or <c>api-keys.json</c>.
/// </summary>
public sealed class ShowcaseLoopbackAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    public const string PrincipalName = "showcase";
    public const string AuthMethodValue = "showcase";

    public ShowcaseLoopbackAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : base(options, logger, encoder)
    {
    }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var networkType = NetworkTypeClassifier.Classify(Context.Connection.RemoteIpAddress);
        if (networkType != ApiKeyNetworkType.Local)
        {
            return Task.FromResult(AuthenticateResult.Fail("Showcase mode only permits loopback requests."));
        }

        Claim[] claims =
        [
            new(ClaimTypes.Name, PrincipalName),
            new(LocalApiClaimTypes.AuthMethod, AuthMethodValue),
            new(LocalApiClaimTypes.Scope, ApiKeyScopes.WebUi),
            new(LocalApiClaimTypes.NetworkType, ApiKeyNetworkType.Local.ToString())
        ];

        var identity = new ClaimsIdentity(claims, Scheme.Name);
        var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name);
        return Task.FromResult(AuthenticateResult.Success(ticket));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status403Forbidden;
        return Task.CompletedTask;
    }
}
