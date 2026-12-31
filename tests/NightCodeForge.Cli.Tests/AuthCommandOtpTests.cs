using Moq;
using NightCodeForge.Cli.Commands;
using NightCodeForge.Cli.Server;
using NightCodeForge.Cli.Web;
using NightCodeForge.Core.Lifecycle;
using Xunit;

namespace NightCodeForge.Cli.Tests;

[CollectionDefinition("EnvVarTests", DisableParallelization = true)]
public sealed class EnvVarTestsCollectionDefinition
{
}

[Collection("EnvVarTests")]
public sealed class AuthCommandOtpTests : IDisposable
{
    private readonly string _tempRoot;

    public AuthCommandOtpTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"ncf-cli-auth-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(_tempRoot, "config"));
        File.WriteAllText(Path.Combine(_tempRoot, "config", "config.json"), """{"Urls":"http://127.0.0.1:5299"}""");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            try { Directory.Delete(_tempRoot, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public void ParseAuthOtpOptions_ValidAndInvalidArguments()
    {
        var parsed = NightCodeForge.Cli.Program.ParseAuthOtpOptions(
            ["otp", "--install-dir", _tempRoot, "--return-url", "/settings", "--networks", "local,tailscale", "--hours", "48", "--print-url", "--no-start"],
            out var error);

        Assert.Null(error);
        Assert.NotNull(parsed);
        Assert.Equal(_tempRoot, parsed!.InstallDir);
        Assert.Equal("/settings", parsed.ReturnUrl);
        Assert.Equal(["local", "tailscale"], parsed.AllowedNetworks);
        Assert.Equal(48, parsed.KeyValidForHours);
        Assert.True(parsed.NoOpen);
        Assert.True(parsed.NoStart);

        Assert.Null(NightCodeForge.Cli.Program.ParseAuthOtpOptions(["bad"], out var badSub));
        Assert.NotNull(badSub);
        Assert.Null(NightCodeForge.Cli.Program.ParseAuthOtpOptions(["otp", "--hours", "999"], out var badHours));
        Assert.NotNull(badHours);
    }

    [Fact]
    public async Task ExecuteOtpAsync_WithPrintUrl_WritesOnlyPairingUrlToStdout_AndDoesNotLaunchBrowser()
    {
        var liveness = Mock.Of<IProcessLivenessChecker>();
        var health = new Mock<IServerHealthClient>();
        health.Setup(h => h.ProbeHealthAsync(It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ServerHealthProbeResult(true, true, new ServerHealthResponse(true, "Active", "boot-1"), null));

        var server = new ServerCommand(
            liveness,
            health.Object,
            Mock.Of<IServerProcessController>(),
            new ServerLogTailer(),
            TimeProvider.System,
            _ => null,
            _tempRoot,
            () => null);

        var otpClient = new Mock<ICompanionOtpClient>();
        otpClient.Setup(c => c.TryIssueOtpAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CompanionOtpIssueRequest>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CompanionOtpIssueResult(
                new CompanionOtpIssueResponse(
                    "id-1",
                    "tok-1",
                    DateTimeOffset.UtcNow.AddMinutes(5),
                    "/auth/otp?otp=tok-1&returnUrl=%2Fsettings"),
                StatusCode: 200,
                ErrorMessage: null));

        var launcher = new Mock<IBrowserLauncher>();
        var cmd = new AuthCommand(liveness, health.Object, server, otpClient.Object, launcher.Object, _ => null, _tempRoot, () => null);
        var stdout = new List<string>();
        var stderr = new List<string>();

        var exit = await cmd.ExecuteOtpAsync(
            new AuthOtpOptions { InstallDir = _tempRoot, ReturnUrl = "/settings", NoOpen = true, NoStart = true },
            stdout.Add,
            stderr.Add,
            CancellationToken.None);

        Assert.Equal(0, exit);
        Assert.Empty(stderr);
        Assert.Equal(["http://127.0.0.1:5299/auth/otp?otp=tok-1&returnUrl=%2Fsettings"], stdout);
        launcher.Verify(l => l.TryOpen(It.IsAny<string>(), out It.Ref<string?>.IsAny), Times.Never);
    }

    [Fact]
    public async Task ExecuteOtpAsync_SurfacesHttpErrorMessage_InsteadOfBlamingDefaultKey()
    {
        var liveness = Mock.Of<IProcessLivenessChecker>();
        var health = new Mock<IServerHealthClient>();
        health.Setup(h => h.ProbeHealthAsync(It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ServerHealthProbeResult(true, true, new ServerHealthResponse(true, "Active", "boot-1"), null));

        var server = new ServerCommand(
            liveness,
            health.Object,
            Mock.Of<IServerProcessController>(),
            new ServerLogTailer(),
            TimeProvider.System,
            _ => null,
            _tempRoot,
            () => null);

        var otpClient = new Mock<ICompanionOtpClient>();
        otpClient.Setup(c => c.TryIssueOtpAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CompanionOtpIssueRequest>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CompanionOtpIssueResult(
                Response: null,
                StatusCode: 403,
                ErrorMessage: "POST /api/companion/auth/otp returned HTTP 403 (Forbidden): remote denied"));

        var cmd = new AuthCommand(liveness, health.Object, server, otpClient.Object, Mock.Of<IBrowserLauncher>(), _ => null, _tempRoot, () => null);
        var stdout = new List<string>();
        var stderr = new List<string>();

        var exit = await cmd.ExecuteOtpAsync(
            new AuthOtpOptions { InstallDir = _tempRoot, NoOpen = true, NoStart = true },
            stdout.Add,
            stderr.Add,
            CancellationToken.None);

        Assert.Equal(1, exit);
        Assert.Empty(stdout);
        Assert.Contains(stderr, e => e.Contains("403", StringComparison.Ordinal) && e.Contains("remote denied", StringComparison.Ordinal));
        Assert.DoesNotContain(stderr, e => e.Contains("default-key.dat", StringComparison.Ordinal));
    }

    [Fact]
    public async Task HttpCompanionOtpClient_RejectsNonLoopback_WithoutSendingKeyOrRequest()
    {
        var keyDir = Path.Combine(_tempRoot, "key-dir");
        Directory.CreateDirectory(keyDir);
        WriteProtectedDefaultKey(Path.Combine(keyDir, "default-key.dat"), "super-secret-local-key");

        var requestSent = false;
        var client = new HttpCompanionOtpClient(() => new StubHttpMessageHandler(_ =>
        {
            requestSent = true;
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK);
        }));

        var result = await client.TryIssueOtpAsync(
            keyDir,
            "http://example.com:5299",
            new CompanionOtpIssueRequest("/", null, null, "cli-otp"),
            CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.False(requestSent);
        Assert.Contains("non-loopback", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task HttpCompanionOtpClient_ScopesReaderStrictlyToInstallDirectory()
    {
        var emptyInstallDir = Path.Combine(_tempRoot, "empty-install");
        Directory.CreateDirectory(emptyInstallDir);

        var otherHome = Path.Combine(_tempRoot, "other-home");
        Directory.CreateDirectory(Path.Combine(otherHome, "config"));
        WriteProtectedDefaultKey(Path.Combine(otherHome, "config", "default-key.dat"), "other-instance-key");

        var previousHome = Environment.GetEnvironmentVariable(NightCodeForge.Cli.Common.CliInstanceResolver.NightCodeForgeHomeEnvVar);
        Environment.SetEnvironmentVariable(NightCodeForge.Cli.Common.CliInstanceResolver.NightCodeForgeHomeEnvVar, otherHome);
        try
        {
            var requestSent = false;
            var client = new HttpCompanionOtpClient(() => new StubHttpMessageHandler(_ =>
            {
                requestSent = true;
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK);
            }));

            var result = await client.TryIssueOtpAsync(
                emptyInstallDir,
                "http://127.0.0.1:5299",
                new CompanionOtpIssueRequest("/", null, null, "cli-otp"),
                CancellationToken.None);

            Assert.False(result.IsSuccess);
            Assert.False(requestSent);
            Assert.Contains(emptyInstallDir, result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Environment.SetEnvironmentVariable(NightCodeForge.Cli.Common.CliInstanceResolver.NightCodeForgeHomeEnvVar, previousHome);
        }
    }

    [Fact]
    public async Task HttpCompanionOtpClient_NonSuccessStatus_ReturnsStatusCodeAndErrorDetail()
    {
        var keyDir = Path.Combine(_tempRoot, "http-err-dir");
        Directory.CreateDirectory(keyDir);
        WriteProtectedDefaultKey(Path.Combine(keyDir, "default-key.dat"), "local-key-123");

        var client = new HttpCompanionOtpClient(() => new StubHttpMessageHandler(_ =>
            new HttpResponseMessage(System.Net.HttpStatusCode.BadRequest)
            {
                Content = new StringContent("""{"error":"invalid allowedNetworks"}""")
            }));

        var result = await client.TryIssueOtpAsync(
            keyDir,
            "http://127.0.0.1:5299",
            new CompanionOtpIssueRequest("/", ["bogus"], null, "cli-otp"),
            CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(400, result.StatusCode);
        Assert.Contains("400", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("invalid allowedNetworks", result.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void HttpCompanionOtpClient_CreateDefaultHandler_DisablesAutoRedirect()
    {
        using var handler = HttpCompanionOtpClient.CreateDefaultHandler();
        Assert.False(handler.AllowAutoRedirect);
    }

    private static void WriteProtectedDefaultKey(string path, string apiKey)
    {
        var protector = Pmad.LocalApi.Security.KeyProtectorFactory.CreatePlatformDefault();
        var json = System.Text.Encoding.UTF8.GetBytes($$"""{"key":"{{apiKey}}"}""");
        File.WriteAllBytes(path, protector.Protect(json));
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }
}
