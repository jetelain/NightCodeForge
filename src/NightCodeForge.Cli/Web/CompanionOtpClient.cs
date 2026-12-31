using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using NightCodeForge.Cli.Common;
using NightCodeForge.Cli.ControlPlane;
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

public sealed record CompanionOtpIssueResult(
    CompanionOtpIssueResponse? Response,
    int? StatusCode,
    string? ErrorMessage)
{
    public bool IsSuccess => Response is not null;
}

public interface ICompanionOtpClient
{
    Task<CompanionOtpIssueResult> TryIssueOtpAsync(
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
    public const int MaxErrorDetailChars = 300;
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

    private readonly Func<HttpMessageHandler> _innerHandlerFactory;

    public HttpCompanionOtpClient()
        : this(CreateDefaultHandler)
    {
    }

    internal static HttpClientHandler CreateDefaultHandler() =>
        new() { AllowAutoRedirect = false };

    internal HttpCompanionOtpClient(Func<HttpMessageHandler> innerHandlerFactory)
    {
        _innerHandlerFactory = innerHandlerFactory ?? throw new ArgumentNullException(nameof(innerHandlerFactory));
    }

    public async Task<CompanionOtpIssueResult> TryIssueOtpAsync(
        string installDirectory,
        string baseUrl,
        CompanionOtpIssueRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseUrl);
        ArgumentNullException.ThrowIfNull(request);

        var trimmedBaseUrl = baseUrl.Trim().TrimEnd('/');
        if (!CliInstanceResolver.IsExplicitLoopbackUri(trimmedBaseUrl))
        {
            return new CompanionOtpIssueResult(
                Response: null,
                StatusCode: null,
                ErrorMessage: $"Refusing to send local '{ControlPlaneCredentialResolver.DefaultKeyFileName}' to non-loopback URL '{trimmedBaseUrl}'.");
        }

        var reader = CreateScopedReader(installDirectory);
        if (string.IsNullOrWhiteSpace(reader.ReadDefaultKey()))
        {
            var hintPath = string.IsNullOrWhiteSpace(installDirectory)
                ? ControlPlaneCredentialResolver.DefaultKeyFileName
                : Path.Combine(installDirectory.Trim(), ControlPlaneCredentialResolver.DefaultKeyFileName);
            return new CompanionOtpIssueResult(
                Response: null,
                StatusCode: null,
                ErrorMessage: $"Could not read local API key from '{hintPath}'. Ensure the server has been started once and the file is readable by the current user.");
        }

        using var authHandler = new LocalApiKeyDelegatingHandler(reader)
        {
            InnerHandler = _innerHandlerFactory()
        };
        using var client = new HttpClient(authHandler)
        {
            Timeout = DefaultTimeout
        };

        try
        {
            var endpointUrl = $"{trimmedBaseUrl}{CompanionOtpApiPath}";
            using var response = await client
                .PostAsJsonAsync(endpointUrl, request, cancellationToken)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                var detail = FormatHttpErrorDetail(body, response.ReasonPhrase);
                return new CompanionOtpIssueResult(
                    Response: null,
                    StatusCode: (int)response.StatusCode,
                    ErrorMessage: $"POST {CompanionOtpApiPath} returned HTTP {(int)response.StatusCode} ({response.StatusCode}): {detail}");
            }

            var payload = await response.Content
                .ReadFromJsonAsync<CompanionOtpIssueResponse>(cancellationToken)
                .ConfigureAwait(false);

            if (payload is null)
            {
                return new CompanionOtpIssueResult(
                    Response: null,
                    StatusCode: (int)response.StatusCode,
                    ErrorMessage: $"POST {CompanionOtpApiPath} returned an empty response body.");
            }

            return new CompanionOtpIssueResult(payload, (int)response.StatusCode, ErrorMessage: null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or IOException)
        {
            return new CompanionOtpIssueResult(
                Response: null,
                StatusCode: null,
                ErrorMessage: $"Request to {CompanionOtpApiPath} failed: {ex.Message}");
        }
    }

    internal static DefaultKeyReader CreateScopedReader(string installDirectory)
    {
        if (string.IsNullOrWhiteSpace(installDirectory))
        {
            return DefaultKeyReader.CreateForApp(
                appDirectoryName: "NightCodeForge",
                unixDotDirectoryName: "nightcodeforge",
                homeEnvironmentVariable: CliInstanceResolver.NightCodeForgeHomeEnvVar,
                configDirectory: null);
        }

        var trimmedDir = installDirectory.Trim();
        // Scope DefaultKeyReader strictly to the specified directory so an explicit install/config directory
        // missing default-key.dat never silently falls back to another installation's platform default path.
        return new DefaultKeyReader([
            Path.Combine(trimmedDir, "config", ControlPlaneCredentialResolver.DefaultKeyFileName),
            Path.Combine(trimmedDir, ControlPlaneCredentialResolver.DefaultKeyFileName)
        ]);
    }

    private static string FormatHttpErrorDetail(string? body, string? reasonPhrase)
    {
        var text = string.IsNullOrWhiteSpace(body) ? reasonPhrase : body.Trim();
        if (string.IsNullOrWhiteSpace(text))
        {
            return "no error details returned.";
        }

        var collapsed = string.Join(' ', text.Split(['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries)).Trim();
        return collapsed.Length > MaxErrorDetailChars
            ? $"{collapsed[..MaxErrorDetailChars]}..."
            : collapsed;
    }
}
