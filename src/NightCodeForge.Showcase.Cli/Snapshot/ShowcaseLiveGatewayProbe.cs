using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Showcase;
using NightCodeForge.Infrastructure.Inference;
using NightCodeForge.Showcase.Cli.Cli;

namespace NightCodeForge.Showcase.Cli.Snapshot;

/// <summary>
/// Optional live gateway telemetry probe executed during <c>snapshot</c> when <c>--gateway-url</c> is supplied.
/// </summary>
public static class ShowcaseLiveGatewayProbe
{
    private const string DefaultResidentModelExpiresOffset = "+20m";

    public static async Task<ShowcaseGatewayOverlay?> TryCaptureAsync(
        string? gatewayUrl,
        Action<string> logWarning,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(logWarning);
        if (string.IsNullOrWhiteSpace(gatewayUrl))
        {
            return null;
        }

        if (!Uri.TryCreate(gatewayUrl.Trim(), UriKind.Absolute, out var parsedUri) ||
            (parsedUri.Scheme != Uri.UriSchemeHttp && parsedUri.Scheme != Uri.UriSchemeHttps))
        {
            logWarning($"Ignoring invalid --gateway-url '{gatewayUrl}' (expected absolute http:// or https:// URL).");
            return null;
        }

        var normalizedEndpoint = parsedUri.ToString().TrimEnd('/');
        var baseAddressWithSlash = new Uri(normalizedEndpoint + "/");

        using var httpClient = new HttpClient
        {
            BaseAddress = baseAddressWithSlash,
            Timeout = TimeSpan.FromSeconds(ShowcaseCliConstants.DefaultGatewayProbeTimeoutSeconds)
        };

        var endpointOptions = new NightCodeForge.Core.Inference.StaticOptionsMonitor<LlmEndpointOptions>(new LlmEndpointOptions
        {
            Endpoint = normalizedEndpoint
        });

        try
        {
            // 1. Try OllamaRouter first
            var routerGateway = new OllamaRouterGatewayService(
                httpClient,
                endpointOptions,
                EmptyLlmContextWindowCache.Instance,
                NullLogger<OllamaRouterGatewayService>.Instance);

            var routerReport = await routerGateway.GetGatewayStatusAsync(cancellationToken).ConfigureAwait(false);
            if (routerReport.IsConnected)
            {
                var resident = await routerGateway.GetResidentModelsAsync(cancellationToken).ConfigureAwait(false);
                return MapReportToOverlay(routerReport, resident);
            }

            // 2. Fall back to standalone Ollama
            var ollamaGateway = new OllamaGatewayService(
                httpClient,
                endpointOptions,
                EmptyLlmContextWindowCache.Instance,
                NullLogger<OllamaGatewayService>.Instance);

            var ollamaReport = await ollamaGateway.GetGatewayStatusAsync(cancellationToken).ConfigureAwait(false);
            if (ollamaReport.IsConnected)
            {
                var resident = await ollamaGateway.GetResidentModelsAsync(cancellationToken).ConfigureAwait(false);
                return MapReportToOverlay(ollamaReport, resident);
            }

            logWarning($"Gateway endpoint '{gatewayUrl}' did not respond as OllamaRouter or Ollama; falling back to recipe/default topology.");
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logWarning($"Live gateway probe failed for '{gatewayUrl}': {ex.Message}");
            return null;
        }
    }

    internal static ShowcaseGatewayOverlay MapReportToOverlay(
        GatewayStatusReport report,
        IReadOnlyList<ResidentModelInfo> residentModels)
    {
        return new ShowcaseGatewayOverlay
        {
            ProviderType = report.ProviderType,
            IsConnected = report.IsConnected,
            BaseUrl = report.BaseUrl,
            Version = report.Version,
            FleetTargets = report.FleetTargets.Select(t => new ShowcaseFleetTargetOverlay
            {
                Name = t.Name,
                Url = t.Url,
                Enabled = t.Enabled,
                Liveness = t.Liveness,
                LatencyMs = t.LatencyMs,
                Hardware = t.Hardware == null
                    ? null
                    : new ShowcaseFleetTargetHardwareOverlay
                    {
                        HardwareHint = t.Hardware.HardwareHint,
                        GpuVendor = t.Hardware.GpuVendor,
                        Devices = t.Hardware.Devices,
                        MaxVramMB = t.Hardware.MaxVramMB,
                        MaxParallel = t.Hardware.MaxParallel,
                        SpeedFactor = t.Hardware.SpeedFactor
                    },
                Execution = t.Execution == null
                    ? null
                    : new ShowcaseFleetTargetExecutionOverlay
                    {
                        InFlightRequests = t.Execution.InFlightRequests,
                        ActiveModel = t.Execution.ActiveModel,
                        ContextAllocation = t.Execution.ContextAllocation
                    }
            }).ToList(),
            ResidentModels = residentModels.Select(rm => new ShowcaseResidentModelOverlay
            {
                Name = rm.Name,
                Model = rm.Model,
                Size = rm.Size,
                SizeVram = rm.SizeVram,
                ExpiresAt = rm.ExpiresAt.HasValue ? DefaultResidentModelExpiresOffset : null,
                Digest = rm.Digest
            }).ToList()
        };
    }
}
