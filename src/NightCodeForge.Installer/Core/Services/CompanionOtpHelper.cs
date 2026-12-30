namespace NightCodeForge.Installer.Core.Services;

using System.Net.Http.Json;
using System.Text.Json;
using NightCodeForge.Installer.Core.Serialization;
using Pmad.LocalApi.Client;
using Pmad.LocalApi.Security;

/// <summary>
/// AOT-compatible helper that reads <c>&lt;InstallDirectory&gt;/config/default-key.dat</c> via
/// <see cref="DefaultKeyReader"/> and mints a single-use browser pairing OTP via
/// <c>POST /api/companion/auth/otp</c>. Falls back cleanly to the plain target URL when
/// the key file is absent or the endpoint cannot be reached.
/// </summary>
public static class CompanionOtpHelper
{
    public const string CompanionOtpApiPath = "/api/companion/auth/otp";
    public const string InstallerKeyNamePrefix = "installer-ui";
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);

    public static async Task<string> ResolveAuthenticatedLaunchUrlAsync(
        string? installDirectory,
        string baseUrl,
        string returnUrl,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseUrl);
        var normalizedBaseUrl = baseUrl.Trim().TrimEnd('/');
        var normalizedReturnUrl = NormalizeReturnUrl(returnUrl);
        var fallbackUrl = normalizedReturnUrl == "/"
            ? normalizedBaseUrl
            : $"{normalizedBaseUrl}{normalizedReturnUrl}";

        if (string.IsNullOrWhiteSpace(installDirectory))
        {
            return fallbackUrl;
        }

        var reader = DefaultKeyReader.CreateForApp(
            appDirectoryName: "NightCodeForge",
            unixDotDirectoryName: "nightcodeforge",
            homeEnvironmentVariable: "NIGHTCODEFORGE_HOME",
            configDirectory: installDirectory);

        if (string.IsNullOrWhiteSpace(reader.ReadDefaultKey()))
        {
            return fallbackUrl;
        }

        using var authHandler = new LocalApiKeyDelegatingHandler(reader)
        {
            InnerHandler = new HttpClientHandler()
        };
        using var client = new HttpClient(authHandler)
        {
            Timeout = RequestTimeout
        };

        return await ResolveAuthenticatedLaunchUrlAsync(
            client,
            normalizedBaseUrl,
            normalizedReturnUrl,
            cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<string> ResolveAuthenticatedLaunchUrlAsync(
        HttpClient authenticatedClient,
        string baseUrl,
        string returnUrl,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(authenticatedClient);
        var normalizedBaseUrl = baseUrl.Trim().TrimEnd('/');
        var normalizedReturnUrl = NormalizeReturnUrl(returnUrl);
        var fallbackUrl = normalizedReturnUrl == "/"
            ? normalizedBaseUrl
            : $"{normalizedBaseUrl}{normalizedReturnUrl}";

        try
        {
            var payload = new CreateCompanionOtpRequestDto(normalizedReturnUrl, InstallerKeyNamePrefix);
            using var content = JsonContent.Create(payload, InstallerJsonContext.Default.CreateCompanionOtpRequestDto);
            using var response = await authenticatedClient
                .PostAsync($"{normalizedBaseUrl}{CompanionOtpApiPath}", content, cancellationToken)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                return fallbackUrl;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var dto = await JsonSerializer
                .DeserializeAsync(stream, InstallerJsonContext.Default.CreateCompanionOtpResponseDto, cancellationToken)
                .ConfigureAwait(false);

            if (dto is null || string.IsNullOrWhiteSpace(dto.ExchangePath) || !dto.ExchangePath.StartsWith('/'))
            {
                return fallbackUrl;
            }

            return $"{normalizedBaseUrl}{dto.ExchangePath}";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or IOException)
        {
            // Justification: Fallback to plain Web URL if OTP endpoint is unreachable or older server version.
            _ = ex;
            return fallbackUrl;
        }
    }

    private static string NormalizeReturnUrl(string? returnUrl) =>
        string.IsNullOrWhiteSpace(returnUrl) || !returnUrl.StartsWith('/')
            ? "/"
            : returnUrl.Trim();
}
