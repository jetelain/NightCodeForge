using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using NightCodeForge.Core.Security;
using NightCodeForge.Infrastructure.Configuration;
using NightCodeForge.Web.Services;
using Pmad.LocalApi.AspNetCore;
using Pmad.LocalApi.Security;

namespace NightCodeForge.Web.Auth;

/// <summary>
/// Centralized DI registration for Step 12.43 Web UI authentication, persistent Data Protection keys,
/// declarative authorization policies, JSON <c>/api/*</c> error handling, and periodic key pruning.
/// MUST be invoked BEFORE <c>AddNightCodeForgeCoreAndInfrastructure</c> so <c>TryAddSingleton&lt;IApiKeyStore&gt;</c>
/// does not shadow <c>DefaultKeyScopes</c> or <c>MaxActiveOtpTokens</c>.
/// </summary>
public static class WebAuthServiceCollectionExtensions
{
    public const string AuthCookieName = ".NightCodeForge.Auth";
    public const string DataProtectionPurpose = "NightCodeForge.WebUi.AuthCookie.v1";
    public const int MaxActiveOtpTokens = 256;
    public static readonly TimeSpan AutoRenewBeforeExpiry = TimeSpan.FromHours(12);
    public static readonly TimeSpan RenewalGracePeriod = TimeSpan.FromSeconds(30);

    public static IServiceCollection AddNightCodeForgeWebAuth(
        this IServiceCollection services,
        string contentRootPath,
        bool isShowcaseMode,
        ILogger? bootstrapLogger)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(contentRootPath);

        var configDirectory = Path.Combine(contentRootPath, HostConfigurationSources.UserConfigDirectoryName);

        if (isShowcaseMode)
        {
            // Showcase mode stays disk-clean: use an ephemeral in-memory key ring without creating config/dataprotection-keys/.
            services.AddDataProtection()
                .SetApplicationName(DataProtectionConfiguration.ApplicationName)
                .UseEphemeralDataProtectionProvider();
        }
        else
        {
            services.AddNightCodeForgeDataProtection(configDirectory, bootstrapLogger);
        }

        services.AddLocalApiSecurity(
            configDirectory,
            security =>
            {
                security.DefaultKeyScopes = [ApiKeyScopes.Api];
                security.MaxActiveOtpTokens = MaxActiveOtpTokens;
            },
            cookie =>
            {
                cookie.CookieName = AuthCookieName;
                cookie.DataProtectionPurpose = DataProtectionPurpose;
                cookie.RequiredScope = ApiKeyScopes.WebUi;
                cookie.SameSite = SameSiteMode.Lax;
                cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
                cookie.AutoRenewBeforeExpiry = AutoRenewBeforeExpiry;
                cookie.RenewalGracePeriod = RenewalGracePeriod;
            });

        DecorateWebUiSessionServiceWithLogging(services);

        var authBuilder = services.AddAuthentication(LocalApiAuthenticationDefaults.CookieScheme);
        if (isShowcaseMode)
        {
            authBuilder.AddScheme<AuthenticationSchemeOptions, ShowcaseLoopbackAuthHandler>(
                LocalApiAuthenticationDefaults.CookieScheme,
                configureOptions: null);
        }
        else
        {
            authBuilder.AddLocalApiCookie(options =>
            {
                options.LoginPath = AuthEndpoints.LoginPagePath;
                options.ShouldRedirectOnChallenge = ShouldRedirectToLogin;
            });
        }

        authBuilder.AddLocalApiKey(options =>
        {
            // Leave RequiredScope unset so least-privilege keys (api:read, api:tasks, api:admin)
            // authenticate and emit scope claims; ASP.NET Core policies enforce exact scopes per route group.
            options.RequiredScope = null;
        });

        services.AddAuthorizationBuilder()
            .AddPolicy(AuthPolicyNames.Companion, policy =>
            {
                policy.AddAuthenticationSchemes(LocalApiAuthenticationDefaults.ApiKeyScheme);
                policy.RequireAuthenticatedUser();
                policy.RequireClaim(LocalApiClaimTypes.Scope, ApiKeyScopes.Api);
            })
            .AddPolicy(AuthPolicyNames.WebUiCookie, policy =>
            {
                policy.AddAuthenticationSchemes(LocalApiAuthenticationDefaults.CookieScheme);
                policy.RequireAuthenticatedUser();
                policy.RequireClaim(LocalApiClaimTypes.Scope, ApiKeyScopes.WebUi);
            })
            .AddPolicy(AuthPolicyNames.OrchestratorHub, policy =>
            {
                policy.AddAuthenticationSchemes(
                    LocalApiAuthenticationDefaults.CookieScheme,
                    LocalApiAuthenticationDefaults.ApiKeyScheme);
                policy.RequireAuthenticatedUser();
                policy.RequireAssertion(context => IsAuthorizedForOrchestratorHub(context.User, isShowcaseMode));
            })
            .AddPolicy(AuthPolicyNames.ControlPlaneRead, policy =>
            {
                policy.AddAuthenticationSchemes(LocalApiAuthenticationDefaults.ApiKeyScheme);
                policy.RequireAuthenticatedUser();
                policy.RequireAssertion(context => HasAnyScope(context.User, ApiKeyScopes.Api, ControlPlaneScopes.ApiRead));
            })
            .AddPolicy(AuthPolicyNames.ControlPlaneTasks, policy =>
            {
                policy.AddAuthenticationSchemes(LocalApiAuthenticationDefaults.ApiKeyScheme);
                policy.RequireAuthenticatedUser();
                policy.RequireAssertion(context => HasAnyScope(context.User, ApiKeyScopes.Api, ControlPlaneScopes.ApiTasks));
            })
            .AddPolicy(AuthPolicyNames.ControlPlaneAdmin, policy =>
            {
                policy.AddAuthenticationSchemes(LocalApiAuthenticationDefaults.ApiKeyScheme);
                policy.RequireAuthenticatedUser();
                policy.RequireAssertion(context => HasAnyScope(context.User, ApiKeyScopes.Api, ControlPlaneScopes.ApiAdmin));
            });

        services.AddSingleton<IAuthorizationMiddlewareResultHandler, ApiAuthorizationMiddlewareResultHandler>();
        services.AddExceptionHandler<ApiJsonExceptionHandler>();
        services.AddSingleton<IOwnerPassphraseService, OwnerPassphraseService>();
        services.AddSingleton<LoginRateLimiter>();
        services.AddSingleton<IAccessManagementUiService, AccessManagementUiService>();
        services.AddCascadingAuthenticationState();

        if (!isShowcaseMode)
        {
            services.AddHostedService<KeyPruningHostedService>();
        }

        return services;
    }

    public static bool IsAuthorizedForOrchestratorHub(ClaimsPrincipal? user, bool isShowcaseMode)
    {
        if (user?.Identity?.IsAuthenticated != true)
        {
            return false;
        }

        var authMethod = user.FindFirst(LocalApiClaimTypes.AuthMethod)?.Value;
        var hasWebUiScope = user.HasClaim(LocalApiClaimTypes.Scope, ApiKeyScopes.WebUi);
        var hasApiScope = user.HasClaim(LocalApiClaimTypes.Scope, ApiKeyScopes.Api);

        if (string.Equals(authMethod, AuthMethodNames.Cookie, StringComparison.OrdinalIgnoreCase) && hasWebUiScope)
        {
            return true;
        }

        if (string.Equals(authMethod, AuthMethodNames.ApiKey, StringComparison.OrdinalIgnoreCase) && hasApiScope)
        {
            return true;
        }

        if (isShowcaseMode &&
            string.Equals(authMethod, ShowcaseLoopbackAuthHandler.AuthMethodValue, StringComparison.OrdinalIgnoreCase) &&
            hasWebUiScope)
        {
            return true;
        }

        return false;
    }

    public static bool ShouldRedirectToLogin(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var path = context.Request.Path;
        if (path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWithSegments("/_blazor", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWithSegments("/hubs", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWithSegments("/hangfire", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var request = context.Request;
        if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method))
        {
            return false;
        }

        if (context.WebSockets.IsWebSocketRequest)
        {
            return false;
        }

        if (string.Equals(request.Headers["X-Requested-With"], "XMLHttpRequest", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (request.Headers.TryGetValue("Sec-Fetch-Mode", out var fetchMode) &&
            !string.IsNullOrWhiteSpace(fetchMode) &&
            !string.Equals(fetchMode.ToString(), "navigate", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var accept = request.Headers.Accept.ToString();
        if (string.IsNullOrWhiteSpace(accept))
        {
            return true;
        }

        return accept.Contains("text/html", StringComparison.OrdinalIgnoreCase) ||
               accept.Contains("application/xhtml+xml", StringComparison.OrdinalIgnoreCase) ||
               accept.Contains("*/*", StringComparison.OrdinalIgnoreCase);
    }

    private static void DecorateWebUiSessionServiceWithLogging(IServiceCollection services)
    {
        var descriptorIndex = -1;
        for (var i = services.Count - 1; i >= 0; i--)
        {
            var candidate = services[i];
            if (candidate.ServiceType == typeof(ILocalApiWebUiSessionService) && !candidate.IsKeyedService)
            {
                descriptorIndex = i;
                break;
            }
        }

        if (descriptorIndex < 0)
        {
            throw new InvalidOperationException(
                $"Expected '{nameof(ILocalApiWebUiSessionService)}' to be registered by AddLocalApiSecurity before applying logging decoration.");
        }

        var descriptor = services[descriptorIndex];
        ServiceDescriptor wrappedDescriptor = new(
            typeof(ILocalApiWebUiSessionService),
            serviceProvider =>
            {
                var inner = descriptor switch
                {
                    { ImplementationInstance: ILocalApiWebUiSessionService instance } => instance,
                    { ImplementationFactory: not null } => (ILocalApiWebUiSessionService)descriptor.ImplementationFactory(serviceProvider),
                    { ImplementationType: not null } => (ILocalApiWebUiSessionService)ActivatorUtilities.CreateInstance(
                        serviceProvider,
                        descriptor.ImplementationType),
                    _ => throw new InvalidOperationException(
                        $"Unsupported ServiceDescriptor for '{nameof(ILocalApiWebUiSessionService)}'.")
                };

                var logger = serviceProvider.GetRequiredService<ILogger<LoggingLocalApiWebUiSessionService>>();
                return new LoggingLocalApiWebUiSessionService(inner, logger);
            },
            descriptor.Lifetime);

        services[descriptorIndex] = wrappedDescriptor;
    }

    private static bool HasAnyScope(ClaimsPrincipal user, params string[] allowedScopes)
    {
        foreach (var scope in allowedScopes)
        {
            if (user.HasClaim(LocalApiClaimTypes.Scope, scope))
            {
                return true;
            }
        }

        return false;
    }
}
