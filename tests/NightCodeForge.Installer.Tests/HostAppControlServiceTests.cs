namespace NightCodeForge.Installer.Tests;

using System.ComponentModel;
using System.Net;
using System.Text;
using Moq;
using NightCodeForge.Installer.Core.Abstractions;
using NightCodeForge.Installer.Core.Constants;
using NightCodeForge.Installer.Core.Models;
using NightCodeForge.Installer.Core.Services;

public sealed class HostAppControlServiceTests : IDisposable
{
    private readonly TempTestWorkspace _workspace = new();

    public void Dispose() => _workspace.Dispose();

    [Theory]
    [InlineData("http://*:5270", "http://localhost:5270")]
    [InlineData("https://+:8443/", "https://localhost:8443")]
    [InlineData("http://0.0.0.0:5000", "http://localhost:5000")]
    [InlineData("http://[::]:5270", "http://localhost:5270")]
    [InlineData("http://*", "http://localhost")]
    [InlineData("https://+", "https://localhost")]
    [InlineData("http://0.0.0.0/app/", "http://localhost/app")]
    [InlineData("file:///etc/passwd;https://[::]:9443", "https://localhost:9443")]
    [InlineData("file:///tmp/bad", InstallerConstants.DefaultWebUrls)]
    [InlineData("javascript:alert(1)", InstallerConstants.DefaultWebUrls)]
    [InlineData("", InstallerConstants.DefaultWebUrls)]
    public void NormalizeListeningUrlToLocalhost_HandlesWildcardsPortlessUrlsAndRejectsUnsafeSchemes(
        string rawUrls,
        string expected)
    {
        Assert.Equal(expected, HostAppControlService.NormalizeListeningUrlToLocalhost(rawUrls));
    }

    [Fact]
    public void GetConfiguredWebUrl_HonorsConfigurationPrecedence()
    {
        var installDir = _workspace.CreateSubdirectory("ncf-config");
        Directory.CreateDirectory(Path.Combine(installDir, InstallerConstants.ConfigDirectoryName));
        File.WriteAllText(
            Path.Combine(installDir, InstallerConstants.AppSettingsFileName),
            """{"Urls": "http://localhost:5001"}""");
        File.WriteAllText(
            Path.Combine(installDir, InstallerConstants.AppSettingsProductionFileName),
            """{"Urls": "http://0.0.0.0:5280"}""");

        var sut = CreateSut(HostPlatformType.Windows, out _, out _, out _);
        Assert.Equal("http://localhost:5280", sut.GetConfiguredWebUrl(installDir));

        File.WriteAllText(
            Path.Combine(installDir, InstallerConstants.ConfigDirectoryName, InstallerConstants.UserConfigFileName),
            """{"urls": "https://*:6443/"}""");
        Assert.Equal("https://localhost:6443", sut.GetConfiguredWebUrl(installDir));
    }

    [Fact]
    public async Task StartAndStopWebServerAsync_GuardsAlreadyRunningAndVerifiesStoppedState()
    {
        var installDir = _workspace.CreateSubdirectory("ncf-run");
        Directory.CreateDirectory(Path.Combine(installDir, InstallerConstants.BinDirectoryName));
        var shortLauncher = Path.Combine(installDir, InstallerConstants.BinDirectoryName, InstallerConstants.LauncherShortWindows);
        File.WriteAllText(shortLauncher, "exe");

        var isRunning = true;
        var sut = CreateSut(HostPlatformType.Windows, out var runner, out var processControl, out _);
        processControl.Setup(c => c.IsAnyProcessRunning(It.IsAny<IEnumerable<string>>())).Returns(() => isRunning);
        processControl.Setup(c => c.StopProcessesAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        // Already running -> short-circuits without spawning second instance
        Assert.True(await sut.StartWebServerAsync(installDir));
        runner.Verify(r => r.RunAsync(It.IsAny<ProcessRunRequest>(), It.IsAny<CancellationToken>()), Times.Never);

        // Stop succeeds only when processes stop AND IsWebServerRunning becomes false
        Assert.False(await sut.StopWebServerAsync());
        isRunning = false;
        Assert.True(await sut.StopWebServerAsync());

        // Stopped -> spawns preferred bin/ncf-web.exe
        runner.Setup(r => r.RunAsync(It.IsAny<ProcessRunRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, string.Empty, string.Empty));
        Assert.True(await sut.StartWebServerAsync(installDir));
        runner.Verify(r => r.RunAsync(
            It.Is<ProcessRunRequest>(q => q.FileName == shortLauncher && q.Detached),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task OpenWebUiInBrowserAsync_AndLaunchers_EnforceAllowedSchemesAndHandleWin32Exception()
    {
        var sut = CreateSut(HostPlatformType.Windows, out var runner, out _, out _);

        Assert.False(await sut.OpenWebUiInBrowserAsync("file:///C:/Windows/System32/cmd.exe"));
        Assert.False(await sut.OpenWebUiInBrowserAsync("ftp://example.com"));
        runner.Verify(r => r.RunAsync(It.IsAny<ProcessRunRequest>(), It.IsAny<CancellationToken>()), Times.Never);

        runner.Setup(r => r.RunAsync(It.IsAny<ProcessRunRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Win32Exception("No browser"));
        Assert.False(await sut.OpenWebUiInBrowserAsync("https://localhost:5270"));
        Assert.False(await sut.OpenOllamaRouterAppAsync());
    }

    [Fact]
    public async Task OpenCliTerminalAsync_Linux_ProbesTerminalFallbacksAndHandlesNoneAvailable()
    {
        var workDir = _workspace.CreateSubdirectory("terminal-dir");
        var sut = CreateSut(HostPlatformType.Linux, out var runner, out _, out var platform);
        platform.Setup(p => p.IsCommandOnPath("kitty")).Returns(true);
        runner.Setup(r => r.RunAsync(It.IsAny<ProcessRunRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, string.Empty, string.Empty));

        Assert.True(await sut.OpenCliTerminalAsync(workDir));
        runner.Verify(r => r.RunAsync(
            It.Is<ProcessRunRequest>(q => q.FileName == "kitty" && q.Detached),
            It.IsAny<CancellationToken>()), Times.Once);

        platform.Setup(p => p.IsCommandOnPath("kitty")).Returns(false);
        Assert.False(await sut.OpenCliTerminalAsync(workDir));
    }

    [Fact]
    public void ScanBundleDirectoryAssets_FiltersKnownBundlesAndIgnoresStrayFiles()
    {
        var bundleDir = _workspace.CreateSubdirectory("bundle-scan");
        File.WriteAllText(Path.Combine(bundleDir, "NightCodeForge-Web-win-x64.zip"), "zip");
        File.WriteAllText(Path.Combine(bundleDir, "OllamaRouter-linux-x64.tar.gz"), "tgz");
        File.WriteAllText(Path.Combine(bundleDir, "NightCodeForge.Cli.1.0.0.nupkg"), "nupkg");
        File.WriteAllText(Path.Combine(bundleDir, InstallerConstants.Sha256SumsFileName), "sums");
        File.WriteAllText(Path.Combine(bundleDir, "unrelated.zip"), "ignore");
        File.WriteAllText(Path.Combine(bundleDir, "notes.txt"), "ignore");

        var sut = CreateSut(HostPlatformType.Windows, out _, out _, out _);
        var assets = sut.ScanBundleDirectoryAssets(bundleDir);

        Assert.Equal(4, assets.Count);
        Assert.Contains("NightCodeForge-Web-win-x64.zip", assets);
        Assert.Contains("OllamaRouter-linux-x64.tar.gz", assets);
        Assert.Contains("NightCodeForge.Cli.1.0.0.nupkg", assets);
        Assert.Contains(InstallerConstants.Sha256SumsFileName, assets);
        Assert.DoesNotContain("unrelated.zip", assets);
        Assert.Empty(sut.ScanBundleDirectoryAssets(Path.Combine(_workspace.RootPath, "missing")));
    }

    [Fact]
    public async Task WaitForWebServerReadyAsync_PollsHandoffHealthAndRejectsNonNightCodeForgeResponses()
    {
        var attempt = 0;
        using var httpClient = new HttpClient(new StubHttpMessageHandler((req, _) =>
        {
            Assert.Equal("http://localhost:5270/api/handoff/health", req.RequestUri?.ToString());
            attempt++;
            return attempt switch
            {
                1 => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("<html>unrelated app</html>", Encoding.UTF8, "text/html")
                }),
                2 => Task.FromResult(TestArchiveHelper.JsonResponse("""{"ready":false}""")),
                _ => Task.FromResult(TestArchiveHelper.JsonResponse(
                    """{"ready":true,"ownershipState":"Active","bootId":"boot-123"}"""))
            };
        }));

        var sut = CreateSut(HostPlatformType.Windows, out _, out var processControl, out _, httpClient: httpClient);
        processControl.Setup(c => c.IsAnyProcessRunning(It.IsAny<IEnumerable<string>>())).Returns(true);

        var result = await sut.WaitForWebServerReadyAsync(
            "http://localhost:5270/",
            TimeSpan.FromSeconds(5),
            TimeSpan.FromMilliseconds(10),
            TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(1),
            CancellationToken.None);

        Assert.Equal(WebServerReadinessStatus.Ready, result.Status);
        Assert.Equal("http://localhost:5270", result.BaseUrl);
        Assert.Equal(3, attempt);
    }

    [Fact]
    public async Task WaitForWebServerReadyAsync_DetectsEarlyProcessExitAndTimeout()
    {
        using var failingHttp = new HttpClient(new StubHttpMessageHandler((_, _) =>
            throw new HttpRequestException("Connection refused")));

        var sutEarlyExit = CreateSut(HostPlatformType.Windows, out _, out var processControlEarly, out _, httpClient: failingHttp);
        processControlEarly.Setup(c => c.IsAnyProcessRunning(It.IsAny<IEnumerable<string>>())).Returns(false);

        var earlyResult = await sutEarlyExit.WaitForWebServerReadyAsync(
            "http://localhost:5270",
            TimeSpan.FromSeconds(5),
            TimeSpan.FromMilliseconds(10),
            TimeSpan.Zero,
            TimeSpan.FromMilliseconds(100),
            CancellationToken.None);

        Assert.Equal(WebServerReadinessStatus.ProcessExitedEarly, earlyResult.Status);
        Assert.Contains("exited before becoming ready", earlyResult.DiagnosticDetail, StringComparison.OrdinalIgnoreCase);

        var sutTimeout = CreateSut(HostPlatformType.Windows, out _, out var processControlRunning, out _, httpClient: failingHttp);
        processControlRunning.Setup(c => c.IsAnyProcessRunning(It.IsAny<IEnumerable<string>>())).Returns(true);

        var timeoutResult = await sutTimeout.WaitForWebServerReadyAsync(
            "http://localhost:5270",
            TimeSpan.FromMilliseconds(30),
            TimeSpan.FromMilliseconds(10),
            TimeSpan.FromSeconds(10),
            TimeSpan.FromMilliseconds(100),
            CancellationToken.None);

        Assert.Equal(WebServerReadinessStatus.TimedOut, timeoutResult.Status);
        Assert.Contains("Connection refused", timeoutResult.DiagnosticDetail, StringComparison.OrdinalIgnoreCase);

        var invalidResult = await sutTimeout.WaitForWebServerReadyAsync("file:///tmp/bad", TimeSpan.FromSeconds(1));
        Assert.Equal(WebServerReadinessStatus.InvalidUrl, invalidResult.Status);
    }

    [Fact]
    public async Task WaitForWebServerReadyAsync_RecoversFromTransientIoExceptionAndRequestTimeout()
    {
        var attempt = 0;
        using var httpClient = new HttpClient(new StubHttpMessageHandler(async (_, ct) =>
        {
            attempt++;
            if (attempt == 1)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ThrowingReadHttpContent(new IOException("Mid-stream connection reset"))
                };
            }

            if (attempt == 2)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }

            return TestArchiveHelper.JsonResponse(
                """{"ready":true,"ownershipState":"Active","bootId":"boot-456"}""");
        }));

        var sut = CreateSut(HostPlatformType.Windows, out _, out var processControl, out _, httpClient: httpClient);
        processControl.Setup(c => c.IsAnyProcessRunning(It.IsAny<IEnumerable<string>>())).Returns(true);

        var result = await sut.WaitForWebServerReadyAsync(
            "http://localhost:5270",
            TimeSpan.FromSeconds(5),
            TimeSpan.FromMilliseconds(10),
            TimeSpan.FromSeconds(5),
            TimeSpan.FromMilliseconds(40),
            CancellationToken.None);

        Assert.Equal(WebServerReadinessStatus.Ready, result.Status);
        Assert.Equal(3, attempt);
    }

    [Fact]
    public async Task WaitForWebServerReadyAsync_DoesNotIssueExtraRequestPastOverallTimeout()
    {
        var attempt = 0;
        var timeProvider = new StepAdvancingTimeProvider(TimeSpan.FromMilliseconds(20));
        using var httpClient = new HttpClient(new StubHttpMessageHandler((_, _) =>
        {
            attempt++;
            throw new HttpRequestException("Connection refused");
        }));

        var sut = CreateSut(HostPlatformType.Windows, out _, out var processControl, out _, httpClient: httpClient, timeProvider: timeProvider);
        processControl.Setup(c => c.IsAnyProcessRunning(It.IsAny<IEnumerable<string>>())).Returns(true);

        var result = await sut.WaitForWebServerReadyAsync(
            "http://localhost:5270",
            TimeSpan.FromMilliseconds(60),
            TimeSpan.FromMilliseconds(5),
            TimeSpan.FromSeconds(10),
            TimeSpan.FromSeconds(1),
            CancellationToken.None);

        Assert.Equal(WebServerReadinessStatus.TimedOut, result.Status);
        Assert.Equal(1, attempt);
    }

    private HostAppControlService CreateSut(
        HostPlatformType platformType,
        out Mock<IProcessRunner> runner,
        out Mock<IProcessControlService> processControl,
        out Mock<IPlatformEnvironment> platform,
        HttpClient? httpClient = null,
        TimeProvider? timeProvider = null)
    {
        var rid = platformType switch
        {
            HostPlatformType.Windows => InstallerConstants.RuntimeWinX64,
            HostPlatformType.MacOS => InstallerConstants.RuntimeOsxArm64,
            _ => InstallerConstants.RuntimeLinuxX64
        };
        platform = TestArchiveHelper.CreateMockPlatform(platformType, rid, _workspace.RootPath);
        runner = new Mock<IProcessRunner>();
        processControl = new Mock<IProcessControlService>();
        var detector = new Mock<IInstallationDetector>();
        detector.Setup(d => d.Detect(It.IsAny<string?>(), It.IsAny<string?>()))
            .Returns(new InstallationDiscoveryResult(
                new InstalledComponentInfo(false, _workspace.RootPath, null, false, false, false, false, null),
                new InstalledComponentInfo(false, _workspace.RootPath, null, false, false, false, false, null),
                InstallSourceMode.Online,
                null,
                []));

        var resolvedHttp = httpClient ?? new HttpClient(new StubHttpMessageHandler((_, _) =>
            Task.FromResult(TestArchiveHelper.JsonResponse("{}"))));
        return new HostAppControlService(
            resolvedHttp,
            platform.Object,
            runner.Object,
            processControl.Object,
            detector.Object,
            timeProvider ?? TimeProvider.System);
    }

    private sealed class ThrowingReadHttpContent(Exception exceptionToThrow) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            Task.FromException(exceptionToThrow);

        protected override Task<Stream> CreateContentReadStreamAsync() =>
            Task.FromResult<Stream>(new ThrowingStream(exceptionToThrow));

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        private sealed class ThrowingStream(Exception ex) : Stream
        {
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => 0;
            public override long Position { get; set; }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => throw ex;
            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                Task.FromException<int>(ex);
            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
                ValueTask.FromException<int>(ex);
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }

    private sealed class StepAdvancingTimeProvider(TimeSpan stepPerTimestampQuery) : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() =>
            Interlocked.Add(ref _ticks, stepPerTimestampQuery.Ticks);
    }

    [Fact]
    public async Task StopWebServerAsync_SendsGracefulShutdownAndSkipsHardKillWhenExitedInGracePeriod()
    {
        var installDir = _workspace.CreateSubdirectory("ncf-graceful-stop");
        File.WriteAllText(
            Path.Combine(installDir, InstallerConstants.AppSettingsProductionFileName),
            """{"Urls":"http://0.0.0.0:5288"}""");

        var isRunning = true;
        var shutdownRequested = false;
        Uri? capturedShutdownUri = null;
        using var httpClient = new HttpClient(new StubHttpMessageHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == InstallerConstants.WebShutdownApiPath)
            {
                shutdownRequested = true;
                capturedShutdownUri = req.RequestUri;
                isRunning = false;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Accepted));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }));

        var sut = CreateSut(HostPlatformType.Windows, out _, out var processControl, out _, httpClient);
        processControl.Setup(c => c.IsAnyProcessRunning(It.IsAny<IEnumerable<string>>())).Returns(() => isRunning);

        var stopped = await sut.StopWebServerAsync(
            installDir,
            TimeSpan.FromMilliseconds(500),
            TimeSpan.FromMilliseconds(5),
            CancellationToken.None);

        Assert.True(stopped);
        Assert.True(shutdownRequested);
        Assert.Equal("http://localhost:5288/api/handoff/shutdown", capturedShutdownUri?.ToString());
        processControl.Verify(c => c.StopProcessesAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task StopWebServerAsync_FallsBackToStopProcessesWhenShutdownEndpointUnavailableOrTimedOut()
    {
        var installDir = _workspace.CreateSubdirectory("ncf-fallback-stop");
        File.WriteAllText(
            Path.Combine(installDir, InstallerConstants.AppSettingsProductionFileName),
            """{"Urls":"http://localhost:5289"}""");

        var isRunning = true;
        using var httpClient = new HttpClient(new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Accepted))));

        var sut = CreateSut(HostPlatformType.Windows, out _, out var processControl, out _, httpClient);
        processControl.Setup(c => c.IsAnyProcessRunning(It.IsAny<IEnumerable<string>>())).Returns(() => isRunning);
        processControl.Setup(c => c.StopProcessesAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Callback(() => isRunning = false)
            .ReturnsAsync(true);

        var stopped = await sut.StopWebServerAsync(
            installDir,
            TimeSpan.FromMilliseconds(20),
            TimeSpan.FromMilliseconds(5),
            CancellationToken.None);

        Assert.True(stopped);
        processControl.Verify(
            c => c.StopProcessesAsync(InstallerConstants.NightCodeForgeLauncherProcesses, It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task StopWebServerAsync_ReturnsTrueWhenRunningProcessExitsBetweenFailedShutdownAndFallbackKill()
    {
        var installDir = _workspace.CreateSubdirectory("ncf-race-stop");
        File.WriteAllText(
            Path.Combine(installDir, InstallerConstants.AppSettingsProductionFileName),
            """{"Urls":"http://localhost:5290"}""");

        var isRunning = true;
        using var httpClient = new HttpClient(new StubHttpMessageHandler((_, _) =>
        {
            // Simulate server closing socket mid-shutdown right as it exits cleanly.
            isRunning = false;
            throw new HttpRequestException("Connection reset by peer");
        }));

        var sut = CreateSut(HostPlatformType.Windows, out _, out var processControl, out _, httpClient);
        processControl.Setup(c => c.IsAnyProcessRunning(It.IsAny<IEnumerable<string>>())).Returns(() => isRunning);
        processControl.Setup(c => c.StopProcessesAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var stopped = await sut.StopWebServerAsync(
            installDir,
            TimeSpan.FromMilliseconds(100),
            TimeSpan.FromMilliseconds(5),
            CancellationToken.None);

        Assert.True(stopped);
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(4242, true)]
    public void SystemProcessControlService_IsValidPosixKillPid_RejectsNonPositivePids(int pid, bool expected)
    {
        Assert.Equal(expected, SystemProcessControlService.IsValidPosixKillPid(pid));
    }
}
