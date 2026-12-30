using System.Security.Claims;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.Extensions.Options;
using NightCodeForge.Core.Security;
using NightCodeForge.Web.Tailscale;
using Pmad.LocalApi.AspNetCore;
using Pmad.LocalApi.Security;

namespace NightCodeForge.Web.Auth;

/// <summary>
/// Middleware that optionally authenticates direct loopback browser requests when
/// <see cref="SecurityOptions.AllowUnauthenticatedLoopback"/> is explicitly enabled AND every safety
/// guardrail in <see cref="LoopbackBypassAuthEvaluator"/> passes.
/// Never applies to <c>/api/*</c> endpoints and logs a clear warning when refused.
/// </summary>
public sealed class LoopbackBypassMiddleware
{
    private readonly RequestDelegate _next;
    private readonly IOptionsMonitor<SecurityOptions> _securityOptions;
    private readonly ITailscaleServeService _tailscaleServeService;
    private readonly IServer _server;
    private readonly IConfiguration _configuration;
    private readonly ILogger<LoopbackBypassMiddleware> _logger;
    private string? _lastLoggedDenialReason;

    public LoopbackBypassMiddleware(
        RequestDelegate next,
        IOptionsMonitor<SecurityOptions> securityOptions,
        ITailscaleServeService tailscaleServeService,
        IServer server,
        IConfiguration configuration,
        ILogger<LoopbackBypassMiddleware> logger)
    {
        _next = next ?? throw new ArgumentNullException(nameof(next));
        _securityOptions = securityOptions ?? throw new ArgumentNullException(nameof(securityOptions));
        _tailscaleServeService = tailscaleServeService ?? throw new ArgumentNullException(nameof(tailscaleServeService));
        _server = server ?? throw new ArgumentNullException(nameof(server));
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var securityOpts = _securityOptions.CurrentValue;
        if (securityOpts.AllowUnauthenticatedLoopback &&
            context.User.Identity?.IsAuthenticated != true &&
            !ApiAuthorizationMiddlewareResultHandler.IsApiRequest(context.Request.Path))
        {
            var effectiveTailscale = _tailscaleServeService.GetCurrentOptions();
            var decision = LoopbackBypassAuthEvaluator.Evaluate(
                context,
                securityOpts,
                effectiveTailscale,
                _tailscaleServeService.IsRouteActive,
                _server,
                _configuration);

            if (decision.Allowed)
            {
                Interlocked.Exchange(ref _lastLoggedDenialReason, null);
                Claim[] claims =
                [
                    new(ClaimTypes.Name, LoopbackBypassAuthEvaluator.PrincipalName),
                    new(LocalApiClaimTypes.AuthMethod, LoopbackBypassAuthEvaluator.AuthMethodValue),
                    new(LocalApiClaimTypes.Scope, ApiKeyScopes.WebUi),
                    new(LocalApiClaimTypes.NetworkType, ApiKeyNetworkType.Local.ToString())
                ];

                var identity = new ClaimsIdentity(claims, LoopbackBypassAuthEvaluator.AuthenticationType);
                context.User = new ClaimsPrincipal(identity);
            }
            else if (decision.DenialReason is not null)
            {
                var previous = Interlocked.Exchange(ref _lastLoggedDenialReason, decision.DenialReason);
                if (!string.Equals(previous, decision.DenialReason, StringComparison.Ordinal))
                {
                    _logger.LogWarning("{Reason}", decision.DenialReason);
                }
            }
        }

        await _next(context);
    }
}
