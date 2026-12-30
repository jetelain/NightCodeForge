using Moq;
using NightCodeForge.Cli.Commands;
using NightCodeForge.Cli.Server;
using NightCodeForge.Cli.Web;
using NightCodeForge.Core.Lifecycle;
using Xunit;

namespace NightCodeForge.Cli.Tests;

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
            .ReturnsAsync(new CompanionOtpIssueResponse(
                "id-1",
                "tok-1",
                DateTimeOffset.UtcNow.AddMinutes(2),
                "/auth/otp?otp=tok-1&returnUrl=%2Fsettings"));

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
}
