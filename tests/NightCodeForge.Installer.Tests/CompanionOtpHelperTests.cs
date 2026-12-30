namespace NightCodeForge.Installer.Tests;

using System.Net;
using System.Text;
using NightCodeForge.Installer.Core.Services;
using Xunit;

public sealed class CompanionOtpHelperTests
{
    [Fact]
    public async Task ResolveAuthenticatedLaunchUrlAsync_WhenOtpIssued_ReturnsExchangeUrl()
    {
        using var client = new HttpClient(new StubHttpMessageHandler((req, _) =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("/api/companion/auth/otp", req.RequestUri?.AbsolutePath);

            var body = """{"id":"abc","token":"tok123","expiresAt":"2026-12-30T14:00:00+00:00","exchangePath":"/auth/otp?otp=tok123&returnUrl=%2F"}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }));

        var url = await CompanionOtpHelper.ResolveAuthenticatedLaunchUrlAsync(
            client,
            "http://127.0.0.1:5270/",
            "/",
            CancellationToken.None);

        Assert.Equal("http://127.0.0.1:5270/auth/otp?otp=tok123&returnUrl=%2F", url);
    }

    [Fact]
    public async Task ResolveAuthenticatedLaunchUrlAsync_WhenEndpointFails_FallsBackToPlainUrl()
    {
        using var client = new HttpClient(new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized))));

        var url = await CompanionOtpHelper.ResolveAuthenticatedLaunchUrlAsync(
            client,
            "http://127.0.0.1:5270",
            "/handoff",
            CancellationToken.None);

        Assert.Equal("http://127.0.0.1:5270/handoff", url);
    }
}
