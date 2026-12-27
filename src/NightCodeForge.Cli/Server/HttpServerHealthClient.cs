using System.Net;
using System.Text.Json;
using NightCodeForge.Cli.Common;

namespace NightCodeForge.Cli.Server;

/// <summary>
/// Probes the NightCodeForge health endpoint and requests graceful loopback-only shutdown.
/// </summary>
public sealed class HttpServerHealthClient : IServerHealthClient
{
    internal static readonly HttpClient SharedHttpClient = new();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;

    public HttpServerHealthClient(HttpClient httpClient)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
    }

    public async Task<ServerHealthProbeResult> ProbeHealthAsync(
        string baseUrl,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        if (!CliInstanceResolver.TryNormalizeHttpUrl(baseUrl, out var normalizedBase))
        {
            return new ServerHealthProbeResult(
                IsReachable: false,
                IsHealthy: false,
                Response: null,
                Diagnostic: $"Invalid server base URL '{baseUrl}'.");
        }

        var healthUrl = $"{normalizedBase}{ServerConstants.HealthEndpointPath}";
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        try
        {
            using var response = await _httpClient.GetAsync(healthUrl, timeoutCts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return new ServerHealthProbeResult(
                    IsReachable: true,
                    IsHealthy: false,
                    Response: null,
                    Diagnostic: $"Health endpoint returned HTTP {(int)response.StatusCode} ({response.StatusCode}).");
            }

            var payload = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            ServerHealthResponse? health;
            try
            {
                health = JsonSerializer.Deserialize<ServerHealthResponse>(payload, JsonOptions);
            }
            catch (JsonException ex)
            {
                return new ServerHealthProbeResult(
                    IsReachable: true,
                    IsHealthy: false,
                    Response: null,
                    Diagnostic: $"Health endpoint returned non-NightCodeForge JSON payload: {ex.Message}");
            }

            if (health is null ||
                !health.Ready ||
                string.IsNullOrWhiteSpace(health.OwnershipState) ||
                string.IsNullOrWhiteSpace(health.BootId))
            {
                return new ServerHealthProbeResult(
                    IsReachable: true,
                    IsHealthy: false,
                    Response: health,
                    Diagnostic: "Health endpoint responded without a ready NightCodeForge health payload (expected ready=true, ownershipState, bootId).");
            }

            return new ServerHealthProbeResult(
                IsReachable: true,
                IsHealthy: true,
                Response: health,
                Diagnostic: null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new ServerHealthProbeResult(
                IsReachable: false,
                IsHealthy: false,
                Response: null,
                Diagnostic: $"Health probe timed out after {timeout.TotalSeconds:0.#}s.");
        }
        catch (HttpRequestException ex)
        {
            return new ServerHealthProbeResult(
                IsReachable: false,
                IsHealthy: false,
                Response: null,
                Diagnostic: ex.Message);
        }
    }

    public async Task<bool> RequestShutdownAsync(
        string baseUrl,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        if (!CliInstanceResolver.TryNormalizeHttpUrl(baseUrl, out var normalizedBase))
        {
            return false;
        }

        // Security guardrail: never transmit shutdown POST requests to non-loopback hosts.
        if (!CliInstanceResolver.IsExplicitLoopbackUri(normalizedBase))
        {
            return false;
        }

        var shutdownUrl = $"{normalizedBase}{ServerConstants.ShutdownEndpointPath}";
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, shutdownUrl);
            using var response = await _httpClient.SendAsync(request, timeoutCts.Token).ConfigureAwait(false);
            return response.StatusCode == HttpStatusCode.Accepted;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Justification: Shutdown request timed out; caller falls back to OS process termination.
            return false;
        }
        catch (HttpRequestException)
        {
            // Justification: Endpoint unreachable or closed during shutdown; caller checks liveness and falls back if needed.
            return false;
        }
    }
}
