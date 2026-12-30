using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Pmad.LocalApi.Client;
using Pmad.LocalApi.Security;

namespace NightCodeForge.Cli.Web;

public sealed record CompanionOtpIssueRequest(
    [property: JsonPropertyName("returnUrl")] string? ReturnUrl,
    [property: JsonPropertyName("allowedNetworks")] IReadOnlyList<string>? AllowedNetworks,
    [property: JsonPropertyName("keyValidForHours")] int? KeyValidForHours,
    [property: JsonPropertyName("keyNamePrefix")] string? KeyNamePrefix);

public sealed record CompanionOtpIssueResponse(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("token")] string Token,
    [property: JsonPropertyName("expiresAt")] DateTimeOffset ExpiresAt,
    [property: JsonPropertyName("exchangePath")] string ExchangePath);

public interface ICompanionOtpClient
{
    Task<CompanionOtpIssueResponse?> TryIssueOtpAsync(
        string installDirectory,
        string baseUrl,
        CompanionOtpIssueRequest request,
        CancellationToken cancellationToken);
}

/// <summary>
/// Calls <c>POST /api/companion/auth/otp</c> using <see cref="DefaultKeyReader"/> and
/// <see cref="LocalApiKeyDelegatingHandler"/> so <c>ncf open</c> and <c>ncf auth otp</c>
/// can mint short-lived browser pairing tokens without storing raw <c>webui</c> keys.
/// </summary>
public sealed class HttpCompanionOtpClient : ICompanionOtpClient
{
    public const string CompanionOtpApiPath = "/api/companion/auth/otp";
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

    public async Task<CompanionOtpIssueResponse?> TryIssueOtpAsync(
        string installDirectory,
        string baseUrl,
        CompanionOtpIssueRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseUrl);
        ArgumentNullException.ThrowIfNull(request);

        var reader = DefaultKeyReader.CreateForApp(
            appDirectoryName: "NightCodeForge",
            unixDotDirectoryName: "nightcodeforge",
            homeEnvironmentVariable: NightCodeForge.Cli.Common.CliInstanceResolver.NightCodeForgeHomeEnvVar,
            configDirectory: string.IsNullOrWhiteSpace(installDirectory) ? null : installDirectory);

        if (string.IsNullOrWhiteSpace(reader.ReadDefaultKey()))
        {
            return null;
        }

        using var authHandler = new LocalApiKeyDelegatingHandler(reader)
        {
            InnerHandler = new HttpClientHandler()
        };
        using var client = new HttpClient(authHandler)
        {
            Timeout = DefaultTimeout
        };

        try
        {
            var endpointUrl = $"{baseUrl.Trim().TrimEnd('/')}{CompanionOtpApiPath}";
            using var response = await client
                .PostAsJsonAsync(endpointUrl, request, cancellationToken)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            return await response.Content
                .ReadFromJsonAsync<CompanionOtpIssueResponse>(cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or IOException)
        {
            // Justification: Callers surface diagnostic errors or fall back to plain URL.
            _ = ex;
            return null;
        }
    }
}
