using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Resilience;

namespace NightCodeForge.Infrastructure.Resilience;

/// <summary>
/// Extension methods for configuring transient HTTP error retry policies on IHttpClientBuilder instances.
/// </summary>
public static class HttpClientBuilderExtensions
{
    /// <summary>
    /// Binds <typeparamref name="TOptions"/> from <see cref="IConfiguration"/> section <paramref name="sectionName"/>
    /// as the base configuration layer so explicit <c>services.Configure&lt;TOptions&gt;</c> delegates always take precedence
    /// regardless of registration order.
    /// </summary>
    public static IServiceCollection BindConfigurationSectionAsDefault<TOptions>(
        this IServiceCollection services,
        string sectionName)
        where TOptions : class
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);

        services.AddOptions<TOptions>();
        var alreadyBound = services.Any(d =>
            d.ImplementationInstance is BoundConfigurationSectionMarker marker &&
            marker.OptionsType == typeof(TOptions) &&
            string.Equals(marker.SectionName, sectionName, StringComparison.OrdinalIgnoreCase));

        if (!alreadyBound)
        {
            services.AddSingleton(new BoundConfigurationSectionMarker(typeof(TOptions), sectionName));

            Func<IServiceProvider, ConfigurationSectionConfigureOptions<TOptions>> configureFactory =
                sp => new ConfigurationSectionConfigureOptions<TOptions>(sp.GetService<IConfiguration>(), sectionName);
            services.Insert(0, ServiceDescriptor.Singleton<IConfigureOptions<TOptions>, ConfigurationSectionConfigureOptions<TOptions>>(configureFactory));

            Func<IServiceProvider, ConfigurationSectionChangeTokenSource<TOptions>> changeTokenFactory =
                sp => new ConfigurationSectionChangeTokenSource<TOptions>(sp.GetService<IConfiguration>(), sectionName);
            services.AddSingleton<IOptionsChangeTokenSource<TOptions>>(changeTokenFactory);
        }

        return services;
    }

    /// <summary>
    /// Attaches the TransientHttpErrorRetryHandler to the HTTP client pipeline, enabling automatic
    /// retries with exponential backoff and random jitter for transient socket, transport, and 5xx errors.
    /// </summary>
    public static IHttpClientBuilder AddTransientHttpErrorRetry(this IHttpClientBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.BindConfigurationSectionAsDefault<RetryPolicyOptions>(RetryPolicyOptions.SectionName);
        builder.Services.TryAddTransient<TransientHttpErrorRetryHandler>(sp =>
        {
            var options = sp.GetRequiredService<IOptions<RetryPolicyOptions>>().Value;
            return CreateRetryHandler(sp, options);
        });

        return builder.AddHttpMessageHandler<TransientHttpErrorRetryHandler>();
    }

    /// <summary>
    /// Attaches a dedicated <see cref="TransientHttpErrorRetryHandler"/> configured with a per-client
    /// transformation of <see cref="RetryPolicyOptions"/> without mutating the shared options instance.
    /// </summary>
    public static IHttpClientBuilder AddTransientHttpErrorRetry(
        this IHttpClientBuilder builder,
        Func<RetryPolicyOptions, RetryPolicyOptions> configureOptions)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configureOptions);

        builder.Services.BindConfigurationSectionAsDefault<RetryPolicyOptions>(RetryPolicyOptions.SectionName);
        return builder.AddHttpMessageHandler(sp =>
        {
            var baseOptions = sp.GetRequiredService<IOptions<RetryPolicyOptions>>().Value;
            var effectiveOptions = configureOptions(baseOptions)
                ?? throw new InvalidOperationException("Retry policy options transform returned null.");
            return CreateRetryHandler(sp, effectiveOptions);
        });
    }

    private static TransientHttpErrorRetryHandler CreateRetryHandler(IServiceProvider sp, RetryPolicyOptions options)
    {
        var logger = sp.GetRequiredService<ILogger<TransientHttpErrorRetryHandler>>();
        var timeProvider = sp.GetRequiredService<TimeProvider>();
        var opsControl = sp.GetService<IOperationsControlService>();
        return opsControl != null
            ? new TransientHttpErrorRetryHandler(logger, timeProvider, options, opsControl)
            : new TransientHttpErrorRetryHandler(logger, timeProvider, options);
    }

    private sealed record BoundConfigurationSectionMarker(Type OptionsType, string SectionName);

    private sealed class ConfigurationSectionConfigureOptions<TOptions> : IConfigureOptions<TOptions>
        where TOptions : class
    {
        private readonly IConfiguration? _configuration;
        private readonly string _sectionName;

        public ConfigurationSectionConfigureOptions(IConfiguration? configuration, string sectionName)
        {
            _configuration = configuration;
            _sectionName = sectionName;
        }

        public void Configure(TOptions options)
        {
            _configuration?.GetSection(_sectionName).Bind(options);
        }
    }

    private sealed class ConfigurationSectionChangeTokenSource<TOptions> : IOptionsChangeTokenSource<TOptions>
        where TOptions : class
    {
        private readonly IConfiguration? _configuration;
        private readonly string _sectionName;

        public ConfigurationSectionChangeTokenSource(IConfiguration? configuration, string sectionName)
        {
            _configuration = configuration;
            _sectionName = sectionName;
            Name = Options.DefaultName;
        }

        public string Name { get; }

        public IChangeToken GetChangeToken() =>
            _configuration?.GetSection(_sectionName).GetReloadToken() ?? NullChangeToken.Singleton;
    }
}
