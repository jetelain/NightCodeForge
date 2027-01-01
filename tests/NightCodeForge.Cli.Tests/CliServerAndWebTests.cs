using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using NightCodeForge.Cli.Commands;
using NightCodeForge.Cli.Common;
using NightCodeForge.Cli.Server;
using NightCodeForge.Cli.Web;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Lifecycle;
using NightCodeForge.Infrastructure.Handoff;
using NightCodeForge.Infrastructure.Lifecycle;

namespace NightCodeForge.Cli.Tests;

public sealed class CliServerAndWebTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"ncf_cli_srv_{Guid.NewGuid():N}");

    public CliServerAndWebTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            foreach (var file in Directory.EnumerateFiles(_tempDir, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_tempDir, recursive: true);
        }
    }

    // --- Helpers ---

    private string CreateInstallRoot(string name, string? urlsConfig = null, string? customLogsDir = null)
    {
        var root = Path.Combine(_tempDir, name);
        Directory.CreateDirectory(Path.Combine(root, "config"));
        Directory.CreateDirectory(Path.Combine(root, "logs"));

        var configObj = new Dictionary<string, object?>();
        if (!string.IsNullOrWhiteSpace(urlsConfig))
        {
            configObj["Urls"] = urlsConfig;
        }

        if (!string.IsNullOrWhiteSpace(customLogsDir))
        {
            configObj["Logging"] = new Dictionary<string, object?> { ["LogsDirectory"] = customLogsDir };
        }

        File.WriteAllText(
            Path.Combine(root, "config", "config.json"),
            JsonSerializer.Serialize(configObj));
        return root;
    }

    private static void WriteLifecycleState(
        string installRoot,
        InstanceLifecycleStatus status,
        int pid = 4242,
        IReadOnlyList<string>? listeningUrls = null,
        DateTimeOffset? startedAtUtc = null)
    {
        var start = startedAtUtc ?? new DateTimeOffset(2026, 12, 27, 10, 0, 0, TimeSpan.Zero);
        var store = new InstanceLifecycleStateStore(
            Path.Combine(installRoot, "logs", InstanceLifecycleStateStore.StateFileName),
            new StubLivenessChecker(_ => false));
        store.TryWriteState(new InstanceLifecycleState
        {
            ProcessId = pid,
            SessionId = "sess-001",
            Version = "1.2.3",
            EnvironmentName = "Production",
            ContentRootPath = installRoot,
            ProcessStartedAtUtc = start,
            RecordedStartedAtUtc = start,
            Status = status,
            ListeningUrls = listeningUrls
        }, out _);
    }

    private sealed class StubLivenessChecker(Func<int, bool> isLive) : IProcessLivenessChecker
    {
        public bool IsProcessRunning(int processId, DateTimeOffset expectedStartTimeUtc) => isLive(processId);
    }

    private sealed class ManualTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _now = initialUtc;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    private sealed class FakeHealthClient : IServerHealthClient
    {
        public Queue<ServerHealthProbeResult> ProbeQueue { get; } = new();
        public ServerHealthProbeResult DefaultProbeResult { get; set; } =
            new(IsReachable: false, IsHealthy: false, Response: null, Diagnostic: "Connection refused");
        public bool ShutdownResult { get; set; } = true;
        public List<string> ProbedUrls { get; } = [];
        public List<string> ShutdownUrls { get; } = [];
        public Action? OnProbe { get; set; }

        public Task<ServerHealthProbeResult> ProbeHealthAsync(string baseUrl, TimeSpan timeout, CancellationToken cancellationToken)
        {
            ProbedUrls.Add(baseUrl);
            OnProbe?.Invoke();
            var result = ProbeQueue.Count > 0 ? ProbeQueue.Dequeue() : DefaultProbeResult;
            return Task.FromResult(result);
        }

        public Task<bool> RequestShutdownAsync(string baseUrl, TimeSpan timeout, CancellationToken cancellationToken)
        {
            ShutdownUrls.Add(baseUrl);
            return Task.FromResult(ShutdownResult);
        }
    }

    private sealed class FakeProcessController : IServerProcessController
    {
        public List<ServerProcessInfo> Launchers { get; } = [];
        public List<ServerProcessInfo> WebProcesses { get; } = [];
        public bool StartDetachedResult { get; set; } = true;
        public int? SpawnedPid { get; set; } = 9001;
        public string? StartWarning { get; set; }
        public string? StartError { get; set; }
        public bool SpawnedProcessExited { get; set; }
        public int AttachedExitCode { get; set; }
        public bool StopResult { get; set; } = true;
        public List<ResolvedExecutable> DetachedCalls { get; } = [];
        public List<ResolvedExecutable> AttachedCalls { get; } = [];
        public List<(int Pid, bool Force)> StopCalls { get; } = [];

        public IReadOnlyList<ServerProcessInfo> FindMatchingProcesses(string installRoot, IReadOnlySet<string> processNames)
        {
            if (processNames.Overlaps(ServerConstants.LauncherProcessNames))
            {
                return Launchers.ToList();
            }

            if (processNames.Overlaps(ServerConstants.WebProcessNames))
            {
                return WebProcesses.ToList();
            }

            return [];
        }

        public bool TryGetProcessById(int pid, out ServerProcessInfo? info)
        {
            info = Launchers.Concat(WebProcesses).FirstOrDefault(p => p.ProcessId == pid);
            return info is not null;
        }

        public bool TryStartDetached(ResolvedExecutable executable, string workingDirectory, out int? processId, out string? warning, out string? error)
        {
            DetachedCalls.Add(executable);
            processId = SpawnedPid;
            warning = StartWarning;
            error = StartError;
            return StartDetachedResult;
        }

        public Task<int> RunAttachedAsync(ResolvedExecutable executable, string workingDirectory, CancellationToken cancellationToken)
        {
            AttachedCalls.Add(executable);
            return Task.FromResult(AttachedExitCode);
        }

        public Task<bool> StopProcessAsync(int pid, TimeSpan graceTimeout, bool force, CancellationToken cancellationToken)
        {
            StopCalls.Add((pid, force));
            if (StopResult)
            {
                Launchers.RemoveAll(p => p.ProcessId == pid);
                WebProcesses.RemoveAll(p => p.ProcessId == pid);
            }

            return Task.FromResult(StopResult);
        }

        public bool HasProcessExited(int pid) => SpawnedProcessExited;
    }

    private sealed class FakeBrowserLauncher : IBrowserLauncher
    {
        public List<string> OpenedUrls { get; } = [];
        public bool Succeed { get; set; } = true;

        public bool TryOpen(string url, out string? error)
        {
            OpenedUrls.Add(url);
            error = Succeed ? null : "browser failed";
            return Succeed;
        }
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(handler(request));
        }
    }

    // --- 1. CliInstanceResolver tests ---

    [Theory]
    [InlineData("bin/ncf-web")]
    [InlineData("bin/ncf-web.exe")]
    [InlineData("bin/nightcodeforge-web")]
    [InlineData("bin/nightcodeforge-web.exe")]
    [InlineData("config/config.json")]
    public void CliInstanceResolver_RecognizesBinAndConfigMarkers(string relativeMarker)
    {
        var dir = Path.Combine(_tempDir, $"marker_{Guid.NewGuid():N}");
        var fullMarker = Path.Combine(dir, relativeMarker.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(fullMarker)!);
        File.WriteAllText(fullMarker, "stub");

        Assert.True(CliInstanceResolver.HasInstallationMarker(dir));

        var resolved = CliInstanceResolver.ResolveInstallRoot(
            explicitInstallDir: null,
            _ => null,
            currentDirectory: dir,
            isWindows: false,
            isMacOs: false,
            registryInstallLocationLookup: null);

        Assert.Equal(Path.GetFullPath(dir), resolved);
    }

    [Fact]
    public void CliInstanceResolver_UsesRegistryFallbackOnWindowsAndSkipsOnUnix()
    {
        var regInstallDir = CreateInstallRoot("reg-install");
        var emptyCwd = Path.Combine(_tempDir, "empty-cwd");
        Directory.CreateDirectory(emptyCwd);
        var called = false;

        var winResolved = CliInstanceResolver.ResolveInstallRoot(
            explicitInstallDir: null,
            _ => null,
            currentDirectory: emptyCwd,
            isWindows: true,
            isMacOs: false,
            registryInstallLocationLookup: () =>
            {
                called = true;
                return regInstallDir;
            });

        Assert.True(called);
        Assert.Equal(Path.GetFullPath(regInstallDir), winResolved);

        called = false;
        Assert.Throws<InvalidOperationException>(() =>
            CliInstanceResolver.ResolveInstallRoot(
                explicitInstallDir: null,
                _ => null,
                currentDirectory: emptyCwd,
                isWindows: false,
                isMacOs: false,
                registryInstallLocationLookup: () =>
                {
                    called = true;
                    return regInstallDir;
                }));
        Assert.False(called);
    }

    [Fact]
    public void CliInstanceResolver_WebBaseUrlPrecedence_RespectsLiveEnvConfigDefault()
    {
        var root = CreateInstallRoot("url-precedence", urlsConfig: "http://0.0.0.0:6100/");
        using var instance = CliInstanceResolver.Resolve(root, _ => null, _tempDir);

        // 4. Default
        var emptyRoot = CreateInstallRoot("url-default");
        using var emptyInstance = CliInstanceResolver.Resolve(emptyRoot, _ => null, _tempDir);
        Assert.Equal(
            CliInstanceResolver.DefaultWebBaseUrl,
            CliInstanceResolver.ResolveWebBaseUrl(emptyInstance, liveState: null, _ => null));

        // 3. Config Urls (wildcard normalized)
        Assert.Equal(
            "http://localhost:6100",
            CliInstanceResolver.ResolveWebBaseUrl(instance, liveState: null, _ => null));

        // 2. ASPNETCORE_URLS beats config
        Assert.Equal(
            "https://localhost:7200",
            CliInstanceResolver.ResolveWebBaseUrl(
                instance,
                liveState: null,
                key => key == CliInstanceResolver.AspNetCoreUrlsEnvVar ? "ftp://bad;https://+:7200/;http://localhost:7201" : null));

        // 1. Live ListeningUrls beats env & config
        var live = new InstanceLifecycleState
        {
            ProcessId = 1,
            SessionId = "s",
            Version = "1",
            EnvironmentName = "Production",
            ContentRootPath = root,
            ProcessStartedAtUtc = DateTimeOffset.UtcNow,
            RecordedStartedAtUtc = DateTimeOffset.UtcNow,
            Status = InstanceLifecycleStatus.Running,
            ListeningUrls = ["http://[::]:8300/"]
        };
        Assert.Equal(
            "http://localhost:8300",
            CliInstanceResolver.ResolveWebBaseUrl(
                instance,
                live,
                key => key == CliInstanceResolver.AspNetCoreUrlsEnvVar ? "https://localhost:7200" : null));
    }

    [Theory]
    [InlineData("http://0.0.0.0:5270/", true, "http://localhost:5270")]
    [InlineData("http://*:5270", true, "http://localhost:5270")]
    [InlineData("https://+:5271/", true, "https://localhost:5271")]
    [InlineData("http://[::]:5272", true, "http://localhost:5272")]
    [InlineData("http://[0:0:0:0:0:0:0:0]:5273/", true, "http://localhost:5273")]
    [InlineData("http://127.0.0.1:5270/", true, "http://127.0.0.1:5270")]
    [InlineData("ftp://localhost:21", false, null)]
    [InlineData("file:///etc/passwd", false, null)]
    [InlineData("not-a-url", false, null)]
    [InlineData("", false, null)]
    public void CliInstanceResolver_TryNormalizeHttpUrl_HandlesWildcardsAndRejectsNonHttp(
        string input,
        bool expectedOk,
        string? expectedUrl)
    {
        var ok = CliInstanceResolver.TryNormalizeHttpUrl(input, out var normalized);
        Assert.Equal(expectedOk, ok);
        Assert.Equal(expectedUrl, normalized);
    }

    [Theory]
    [InlineData("http://localhost:5270", true)]
    [InlineData("https://LOCALHOST:5271/api", true)]
    [InlineData("http://127.0.0.1:5270", true)]
    [InlineData("http://[::1]:5270", true)]
    [InlineData("http://192.168.1.10:5270", false)]
    [InlineData("http://0.0.0.0:5270", false)]
    [InlineData("http://example.com:5270", false)]
    [InlineData("ftp://localhost:21", false)]
    public void CliInstanceResolver_IsExplicitLoopbackUri_ChecksLoopbackStrictly(string url, bool expected)
    {
        Assert.Equal(expected, CliInstanceResolver.IsExplicitLoopbackUri(url));
    }

    [Fact]
    public void CliInstanceResolver_ResolveServerExecutable_FollowsProbeOrder()
    {
        var root = Path.Combine(_tempDir, "probe-order");
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        Assert.Null(CliInstanceResolver.ResolveServerExecutable(root, isWindows: false, files.Contains));

        var dll = Path.Combine(root, "NightCodeForge.Web.dll");
        files.Add(dll);
        var res1 = CliInstanceResolver.ResolveServerExecutable(root, isWindows: false, files.Contains);
        Assert.Equal("dotnet", res1!.FileName);
        Assert.Equal([dll], res1.Arguments);
        Assert.False(res1.IsLauncher);

        var webExe = Path.Combine(root, "NightCodeForge.Web");
        files.Add(webExe);
        Assert.Equal(webExe, CliInstanceResolver.ResolveServerExecutable(root, isWindows: false, files.Contains)!.FileName);

        var rootLauncher = Path.Combine(root, "nightcodeforge-web");
        files.Add(rootLauncher);
        var res3 = CliInstanceResolver.ResolveServerExecutable(root, isWindows: false, files.Contains);
        Assert.Equal(rootLauncher, res3!.FileName);
        Assert.True(res3.IsLauncher);

        var binLong = Path.Combine(root, "bin", "nightcodeforge-web");
        files.Add(binLong);
        Assert.Equal(binLong, CliInstanceResolver.ResolveServerExecutable(root, isWindows: false, files.Contains)!.FileName);

        var binShort = Path.Combine(root, "bin", "ncf-web");
        files.Add(binShort);
        Assert.Equal(binShort, CliInstanceResolver.ResolveServerExecutable(root, isWindows: false, files.Contains)!.FileName);
    }

    [Fact]
    public void CliInstanceResolver_ResolveLauncherLogPath_HonorsLauncherConfInRootAndBin()
    {
        var customFromRoot = Path.Combine(_tempDir, "custom-logs-root");
        var customFromBin = Path.Combine(_tempDir, "custom-logs-bin");
        var root = Path.Combine(_tempDir, "launcher-conf-test");
        var defaultLogs = Path.Combine(root, "logs");

        var rootConf = Path.Combine(root, "launcher.conf");
        var binConf = Path.Combine(root, "bin", "launcher.conf");

        // Fallback to default
        Assert.Equal(
            Path.Combine(defaultLogs, "launcher.log"),
            CliInstanceResolver.ResolveLauncherLogPath(root, defaultLogs, _ => false, _ => []));

        // bin/launcher.conf used when root conf missing
        Assert.Equal(
            Path.Combine(customFromBin, "launcher.log"),
            CliInstanceResolver.ResolveLauncherLogPath(
                root,
                defaultLogs,
                p => p == binConf,
                _ => ["# comment", $"logs_dir={customFromBin}"]));

        // root launcher.conf wins over bin/launcher.conf
        Assert.Equal(
            Path.Combine(customFromRoot, "launcher.log"),
            CliInstanceResolver.ResolveLauncherLogPath(
                root,
                defaultLogs,
                p => p == rootConf || p == binConf,
                p => p == rootConf ? [$"logs_dir={customFromRoot}"] : [$"logs_dir={customFromBin}"]));
    }

    [Fact]
    public void CliInstanceResolver_GetStandardInstallCandidates_ReturnsExpectedOsPaths()
    {
        var winCandidates = CliInstanceResolver.GetStandardInstallCandidates(
            key => key == "LOCALAPPDATA" ? @"C:\Users\dev\AppData\Local" : null,
            isWindows: true,
            isMacOs: false);
        Assert.Equal(2, winCandidates.Count);
        Assert.Contains(winCandidates, p => p.EndsWith("NightCodeForge", StringComparison.Ordinal));
        Assert.Contains(winCandidates, p => p.Contains("Programs", StringComparison.Ordinal));

        var macCandidates = CliInstanceResolver.GetStandardInstallCandidates(
            key => key == "HOME" ? "/Users/dev" : null,
            isWindows: false,
            isMacOs: true);
        Assert.Equal(2, macCandidates.Count);
        Assert.Contains(macCandidates, p => p.Contains(".nightcodeforge", StringComparison.Ordinal));
        Assert.Contains(macCandidates, p => p.Contains("Applications", StringComparison.Ordinal));

        var linuxCandidates = CliInstanceResolver.GetStandardInstallCandidates(
            key => key == "HOME" ? "/home/dev" : null,
            isWindows: false,
            isMacOs: false);
        Assert.Equal(2, linuxCandidates.Count);
        Assert.Contains(linuxCandidates, p => p.Contains(".nightcodeforge", StringComparison.Ordinal));
        Assert.Contains(linuxCandidates, p => p.Contains("share", StringComparison.Ordinal));
    }

    // --- 2. HttpServerHealthClient security & parsing ---

    [Fact]
    public async Task HttpServerHealthClient_RefusesShutdownForNonLoopbackAndValidatesHealthPayload()
    {
        var handler = new StubHttpMessageHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == ServerConstants.ShutdownEndpointPath)
            {
                return new HttpResponseMessage(HttpStatusCode.Accepted);
            }

            if (req.RequestUri.Host == "good.local")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"ready":true,"ownershipState":"Active","bootId":"boot-1"}""", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"ready":true}""", Encoding.UTF8, "application/json")
            };
        });

        using var httpClient = new HttpClient(handler);
        var client = new HttpServerHealthClient(httpClient);

        // Non-loopback shutdown MUST NOT send any HTTP request
        Assert.False(await client.RequestShutdownAsync("http://192.168.1.50:5270", TimeSpan.FromSeconds(2), CancellationToken.None));
        Assert.Empty(handler.Requests);

        // Loopback shutdown sends POST and returns true on 202
        Assert.True(await client.RequestShutdownAsync("http://127.0.0.1:5270", TimeSpan.FromSeconds(2), CancellationToken.None));
        Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, handler.Requests[0].Method);

        // Healthy JSON requires ready=true + ownershipState + bootId
        var goodProbe = await client.ProbeHealthAsync("http://good.local:5270", TimeSpan.FromSeconds(2), CancellationToken.None);
        Assert.True(goodProbe.IsHealthy);
        Assert.Equal("Active", goodProbe.Response!.OwnershipState);
        Assert.Equal("boot-1", goodProbe.Response.BootId);

        var incompleteProbe = await client.ProbeHealthAsync("http://other.local:5270", TimeSpan.FromSeconds(2), CancellationToken.None);
        Assert.True(incompleteProbe.IsReachable);
        Assert.False(incompleteProbe.IsHealthy);
    }

    // --- 3. ServerCommand tests ---

    [Fact]
    public async Task ServerCommand_Status_ReportsHealthyUnhealthyAndStoppedWithJson()
    {
        var root = CreateInstallRoot("srv-status");
        var startedAt = new DateTimeOffset(2026, 12, 27, 10, 0, 0, TimeSpan.Zero);
        WriteLifecycleState(root, InstanceLifecycleStatus.Running, pid: 555, listeningUrls: ["http://localhost:5299"], startedAtUtc: startedAt);

        var time = new ManualTimeProvider(startedAt.AddSeconds(125));
        var health = new FakeHealthClient
        {
            DefaultProbeResult = new(true, true, new ServerHealthResponse(true, "Active", "boot-9"), null)
        };
        var procs = new FakeProcessController();
        procs.Launchers.Add(new ServerProcessInfo(100, "ncf-web", Path.Combine(root, "bin", "ncf-web")));

        var cmd = new ServerCommand(new StubLivenessChecker(p => p == 555), health, procs, new ServerLogTailer(), time, _ => null, root, null);
        var stdout = new List<string>();
        var stderr = new List<string>();

        var healthyExit = await cmd.ExecuteAsync(new ServerOptions { Subcommand = ServerSubcommand.Status, InstallDir = root, Json = true }, stdout.Add, stderr.Add, CancellationToken.None);
        Assert.Equal(0, healthyExit);
        using var doc = JsonDocument.Parse(string.Join('\n', stdout));
        Assert.Equal(ServerConstants.StatusRunningHealthy, doc.RootElement.GetProperty("status").GetString());
        Assert.True(doc.RootElement.GetProperty("healthy").GetBoolean());
        Assert.Equal("http://localhost:5299", doc.RootElement.GetProperty("url").GetString());
        Assert.Equal(555, doc.RootElement.GetProperty("pid").GetInt32());
        Assert.Equal(125, doc.RootElement.GetProperty("uptimeSeconds").GetInt64());
        Assert.Equal("Active", doc.RootElement.GetProperty("ownershipState").GetString());
        Assert.Equal("boot-9", doc.RootElement.GetProperty("bootId").GetString());
        Assert.True(doc.RootElement.GetProperty("launcherRunning").GetBoolean());

        // Starting/Unhealthy when launcher running but health unreachable
        stdout.Clear();
        health.DefaultProbeResult = new(false, false, null, "refused");
        var unhealthyExit = await cmd.ExecuteAsync(new ServerOptions { Subcommand = ServerSubcommand.Status, InstallDir = root }, stdout.Add, stderr.Add, CancellationToken.None);
        Assert.Equal(1, unhealthyExit);
        Assert.Contains(stdout, l => l.Contains(ServerConstants.StatusRunningUnhealthy, StringComparison.Ordinal));

        // Stopped with previous-run kind
        stdout.Clear();
        procs.Launchers.Clear();
        WriteLifecycleState(root, InstanceLifecycleStatus.StoppedCleanly, pid: 555);
        var stoppedExit = await cmd.ExecuteAsync(new ServerOptions { Subcommand = ServerSubcommand.Status, InstallDir = root, Json = true }, stdout.Add, stderr.Add, CancellationToken.None);
        Assert.Equal(1, stoppedExit);
        using var stoppedDoc = JsonDocument.Parse(string.Join('\n', stdout));
        Assert.Equal(ServerConstants.StatusStopped, stoppedDoc.RootElement.GetProperty("status").GetString());
        Assert.Equal("StoppedCleanly", stoppedDoc.RootElement.GetProperty("previousRunKind").GetString());
    }

    [Fact]
    public async Task ServerCommand_Start_HandlesIdempotencyForegroundConflictAndEarlyExit()
    {
        var root = CreateInstallRoot("srv-start");
        File.WriteAllText(Path.Combine(root, "NightCodeForge.Web.dll"), "stub");

        var health = new FakeHealthClient
        {
            DefaultProbeResult = new(true, true, new ServerHealthResponse(true, "Active", "boot-1"), null)
        };
        var procs = new FakeProcessController();
        var cmd = new ServerCommand(new StubLivenessChecker(_ => false), health, procs, new ServerLogTailer(), TimeProvider.System, _ => null, root, null);
        var stdout = new List<string>();
        var stderr = new List<string>();

        // Idempotent when healthy
        Assert.Equal(0, await cmd.ExecuteAsync(new ServerOptions { Subcommand = ServerSubcommand.Start, InstallDir = root }, stdout.Add, stderr.Add, CancellationToken.None));
        Assert.Empty(procs.DetachedCalls);

        // Foreground fails when already healthy
        Assert.Equal(1, await cmd.ExecuteAsync(new ServerOptions { Subcommand = ServerSubcommand.Start, InstallDir = root, Foreground = true }, stdout.Add, stderr.Add, CancellationToken.None));

        // Early exit fails fast hinting ncf server logs
        stderr.Clear();
        health.DefaultProbeResult = new(false, false, null, "refused");
        procs.SpawnedProcessExited = true;
        Assert.Equal(1, await cmd.ExecuteAsync(new ServerOptions { Subcommand = ServerSubcommand.Start, InstallDir = root, TimeoutSeconds = 5 }, stdout.Add, stderr.Add, CancellationToken.None));
        Assert.Contains(stderr, l => l.Contains("ncf server logs", StringComparison.OrdinalIgnoreCase));

        // --no-wait succeeds immediately
        stdout.Clear();
        procs.SpawnedProcessExited = false;
        Assert.Equal(0, await cmd.ExecuteAsync(new ServerOptions { Subcommand = ServerSubcommand.Start, InstallDir = root, NoWait = true }, stdout.Add, stderr.Add, CancellationToken.None));
        Assert.Equal(2, procs.DetachedCalls.Count);

        // Waits and re-resolves ListeningUrls written during startup
        health.ProbedUrls.Clear();
        health.ProbeQueue.Enqueue(new(false, false, null, "starting")); // initial probe
        health.OnProbe = () =>
        {
            if (health.ProbedUrls.Count == 2)
            {
                WriteLifecycleState(root, InstanceLifecycleStatus.Running, pid: 9001, listeningUrls: ["http://localhost:5333"]);
            }
        };
        health.ProbeQueue.Enqueue(new(false, false, null, "still starting"));
        health.ProbeQueue.Enqueue(new(true, true, new ServerHealthResponse(true, "Active", "boot-2"), null));

        var liveCmd = new ServerCommand(new StubLivenessChecker(p => p == 9001), health, procs, new ServerLogTailer(), TimeProvider.System, _ => null, root, null);
        stdout.Clear();
        Assert.Equal(0, await liveCmd.ExecuteAsync(new ServerOptions { Subcommand = ServerSubcommand.Start, InstallDir = root, TimeoutSeconds = 5 }, stdout.Add, stderr.Add, CancellationToken.None));
        Assert.Contains("http://localhost:5333", health.ProbedUrls);
    }

    [Fact]
    public async Task ServerCommand_Start_EmitsDetachedWarningInBothNoWaitAndWaitForHealthyPaths_WithoutFailingStartup()
    {
        var root = CreateInstallRoot("srv-start-warning");
        File.WriteAllText(Path.Combine(root, "NightCodeForge.Web.dll"), "stub");

        var health = new FakeHealthClient();
        health.ProbeQueue.Enqueue(new(false, false, null, "not started"));

        var procs = new FakeProcessController
        {
            StartDetachedResult = true,
            SpawnedPid = 7777,
            StartWarning = WindowsDetachedProcessLauncher.JobBreakawayWarningMessage
        };

        var cmd = new ServerCommand(new StubLivenessChecker(_ => false), health, procs, new ServerLogTailer(), TimeProvider.System, _ => null, root, null);
        var stdout = new List<string>();
        var stderr = new List<string>();

        // 1. --no-wait path emits warning to stderr and exits 0
        var noWaitExit = await cmd.ExecuteAsync(
            new ServerOptions { Subcommand = ServerSubcommand.Start, InstallDir = root, NoWait = true },
            stdout.Add,
            stderr.Add,
            CancellationToken.None);

        Assert.Equal(0, noWaitExit);
        Assert.Contains(stderr, l => l.StartsWith("[ncf] Warning: ", StringComparison.Ordinal) && l.Contains("--foreground", StringComparison.Ordinal));
        Assert.Contains(stdout, l => l.Contains("PID 7777", StringComparison.Ordinal));

        // 2. wait-for-healthy path emits warning to stderr and exits 0 once healthy
        stdout.Clear();
        stderr.Clear();
        health.ProbeQueue.Enqueue(new(false, false, null, "not started"));
        health.ProbeQueue.Enqueue(new(true, true, new ServerHealthResponse(true, "Active", "boot-warn"), null));

        var waitExit = await cmd.ExecuteAsync(
            new ServerOptions { Subcommand = ServerSubcommand.Start, InstallDir = root, TimeoutSeconds = 5 },
            stdout.Add,
            stderr.Add,
            CancellationToken.None);

        Assert.Equal(0, waitExit);
        Assert.Contains(stderr, l => l.StartsWith("[ncf] Warning: ", StringComparison.Ordinal) && l.Contains("JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE", StringComparison.Ordinal));
        Assert.Contains(stdout, l => l.Contains("running and healthy", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ServerCommand_Stop_And_Restart_FollowLoopbackAndLauncherFirstOrder()
    {
        var root = CreateInstallRoot("srv-stop");
        WriteLifecycleState(root, InstanceLifecycleStatus.Running, pid: 200, listeningUrls: ["http://127.0.0.1:5270"]);

        var health = new FakeHealthClient
        {
            DefaultProbeResult = new(false, false, null, "stopped")
        };
        health.ProbeQueue.Enqueue(new(true, true, new ServerHealthResponse(true, "Active", "b1"), null));
        health.ProbeQueue.Enqueue(new(false, false, null, "stopped"));

        var pid200Live = true;
        health.OnProbe = () =>
        {
            if (health.ShutdownUrls.Count > 0)
            {
                pid200Live = false;
            }
        };

        var procs = new FakeProcessController();
        var cmd = new ServerCommand(new StubLivenessChecker(p => p == 200 && pid200Live), health, procs, new ServerLogTailer(), TimeProvider.System, _ => null, root, null);
        var stdout = new List<string>();
        var stderr = new List<string>();

        // Loopback graceful shutdown succeeds
        Assert.Equal(0, await cmd.ExecuteAsync(new ServerOptions { Subcommand = ServerSubcommand.Stop, InstallDir = root, TimeoutSeconds = 5 }, stdout.Add, stderr.Add, CancellationToken.None));
        Assert.Single(health.ShutdownUrls);
        Assert.Equal("http://127.0.0.1:5270", health.ShutdownUrls[0]);

        // --force stops launcher BEFORE web host
        procs.Launchers.Add(new ServerProcessInfo(100, "ncf-web", Path.Combine(root, "bin", "ncf-web")));
        procs.WebProcesses.Add(new ServerProcessInfo(200, "NightCodeForge.Web", Path.Combine(root, "NightCodeForge.Web")));
        procs.WebProcesses.Add(new ServerProcessInfo(201, "NightCodeForge.Web", Path.Combine(root, "NightCodeForge.Web")));
        health.ShutdownUrls.Clear();

        var forceCmd = new ServerCommand(new StubLivenessChecker(p => p == 200), health, procs, new ServerLogTailer(), TimeProvider.System, _ => null, root, null);
        Assert.Equal(0, await forceCmd.ExecuteAsync(new ServerOptions { Subcommand = ServerSubcommand.Stop, InstallDir = root, Force = true, TimeoutSeconds = 5 }, stdout.Add, stderr.Add, CancellationToken.None));
        Assert.Empty(health.ShutdownUrls);
        Assert.Equal([100, 200, 201], procs.StopCalls.Select(c => c.Pid).ToArray());

        // Restart fails fast without starting when stop fails
        procs.Launchers.Add(new ServerProcessInfo(300, "ncf-web", Path.Combine(root, "bin", "ncf-web")));
        procs.StopResult = false;
        File.WriteAllText(Path.Combine(root, "NightCodeForge.Web.dll"), "stub");
        Assert.Equal(1, await forceCmd.ExecuteAsync(new ServerOptions { Subcommand = ServerSubcommand.Restart, InstallDir = root, Force = true, TimeoutSeconds = 2 }, stdout.Add, stderr.Add, CancellationToken.None));
        Assert.Empty(procs.DetachedCalls);

        // Non-loopback stop skips HTTP shutdown POST
        procs.StopResult = true;
        procs.StopCalls.Clear();
        WriteLifecycleState(root, InstanceLifecycleStatus.Running, pid: 400, listeningUrls: ["http://192.168.1.99:5270"]);
        health.ProbeQueue.Enqueue(new(true, true, new ServerHealthResponse(true, "Active", "b2"), null));
        var nonLoopbackCmd = new ServerCommand(new StubLivenessChecker(p => p == 400), health, procs, new ServerLogTailer(), TimeProvider.System, _ => null, root, null);
        Assert.Equal(0, await nonLoopbackCmd.ExecuteAsync(new ServerOptions { Subcommand = ServerSubcommand.Stop, InstallDir = root, TimeoutSeconds = 2 }, stdout.Add, stderr.Add, CancellationToken.None));
        Assert.Empty(health.ShutdownUrls);
        Assert.Contains(procs.StopCalls, c => c.Pid == 400);
    }

    // --- 4. ServerLogTailer tests ---

    [Fact]
    public async Task ServerLogTailer_ReadsSharedHandlesTruncationAndRotation()
    {
        var root = CreateInstallRoot("srv-logs");
        using var instance = CliInstanceResolver.Resolve(root, _ => null, _tempDir);
        var log1 = Path.Combine(instance.LogsDirectory, "nightcodeforge-20261226.log");
        var log2 = Path.Combine(instance.LogsDirectory, "nightcodeforge-20261227.log");

        // Keep file open with write lock allowing ReadWrite | Delete sharing
        using (var writer = new FileStream(log1, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        using (var sw = new StreamWriter(writer, Encoding.UTF8) { AutoFlush = true })
        {
            await sw.WriteLineAsync("line-1");
            await sw.WriteLineAsync("line-2");
            await sw.WriteLineAsync("line-3");

            var tailer = new ServerLogTailer();
            Assert.Equal(["line-2", "line-3"], tailer.ReadTailLines(log1, 2));
            Assert.Equal(["line-1", "line-2", "line-3"], tailer.ReadTailLines(log1, 0));
        }

        // Follow mode: append, truncate, rotate
        var collected = new List<string>();
        using var cts = new CancellationTokenSource();
        var followTailer = new ServerLogTailer();
        var followTask = followTailer.FollowAsync(
            instance,
            isLauncher: false,
            tailCount: 1,
            line =>
            {
                lock (collected)
                {
                    collected.Add(line);
                }
            },
            _ => { },
            TimeSpan.FromMilliseconds(40),
            cts.Token);

        await Task.Delay(120);
        await File.AppendAllTextAsync(log1, "line-4\n");
        await Task.Delay(150);

        // Truncate log1
        await File.WriteAllTextAsync(log1, "after-truncate\n");
        await Task.Delay(150);

        // Rotate to newer file
        await File.WriteAllTextAsync(log2, "rotated-line\n");
        File.SetLastWriteTimeUtc(log2, DateTime.UtcNow.AddSeconds(5));
        await Task.Delay(200);

        cts.Cancel();
        await followTask;

        lock (collected)
        {
            Assert.Contains("line-3", collected);
            Assert.Contains("line-4", collected);
            Assert.Contains("after-truncate", collected);
            Assert.Contains("rotated-line", collected);
        }
    }

    // --- 5. WebCommand, WorkspaceContextDetector, BrowserLauncher ---

    [Fact]
    public async Task WebCommand_HandlesWorkspaceDetectionGlobalPagesNoStartAutoStartAndPrintUrl()
    {
        var root = CreateInstallRoot("web-test");
        var repoDir = Path.Combine(_tempDir, "my-repo");
        var subDir = Path.Combine(repoDir, "src", "sub");
        Directory.CreateDirectory(Path.Combine(repoDir, ".git"));
        Directory.CreateDirectory(subDir);

        // Create minimal SQLite DB with Workspaces table
        var dbPath = Path.Combine(root, "nightcodeforge.db");
        var wsUid = Guid.NewGuid();
        var connStr = new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ConnectionString;
        using (var conn = new SqliteConnection(connStr))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TABLE Workspaces (Id INTEGER PRIMARY KEY, Uid TEXT, RepositoryPath TEXT); INSERT INTO Workspaces VALUES (7, @uid, @path);";
            cmd.Parameters.AddWithValue("@uid", wsUid.ToString());
            cmd.Parameters.AddWithValue("@path", Path.Combine(_tempDir, "different-machine-path"));
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();

        // Bind UID to repoDir in machine-bindings.json
        new FileMachineBindingsStore(root).UpsertWorkspaceBinding(wsUid, new WorkspaceMachineBinding { RepositoryPath = repoDir });

        using (var resolved = CliInstanceResolver.Resolve(root, _ => null, subDir))
        {
            Assert.Equal(7, WorkspaceContextDetector.TryDetectWorkspaceId(resolved, subDir));
        }

        var health = new FakeHealthClient
        {
            DefaultProbeResult = new(true, true, new ServerHealthResponse(true, "Active", "boot-w"), null)
        };
        var procs = new FakeProcessController();
        var serverCmd = new ServerCommand(new StubLivenessChecker(_ => false), health, procs, new ServerLogTailer(), TimeProvider.System, _ => null, root, null);
        var browser = new FakeBrowserLauncher();
        var webCmd = new WebCommand(new StubLivenessChecker(_ => false), health, serverCmd, browser, _ => null, subDir, null);

        var stdout = new List<string>();
        var stderr = new List<string>();

        // Unknown page -> exit 2 listing supported pages
        Assert.Equal(2, await webCmd.ExecuteAsync(new WebOptions { InstallDir = root, Page = "bogus" }, stdout.Add, stderr.Add, CancellationToken.None));
        Assert.Contains(stderr, l => l.Contains("review", StringComparison.Ordinal) && l.Contains("handoff", StringComparison.Ordinal));

        // Workspace-prefixed page
        stdout.Clear();
        Assert.Equal(0, await webCmd.ExecuteAsync(new WebOptions { InstallDir = root, Page = "review" }, stdout.Add, stderr.Add, CancellationToken.None));
        Assert.Equal("http://localhost:5270/w/7/review", stdout[0]);
        Assert.Equal(["http://localhost:5270/w/7/review"], browser.OpenedUrls);

        // Home page with workspace prefix
        stdout.Clear();
        browser.OpenedUrls.Clear();
        Assert.Equal(0, await webCmd.ExecuteAsync(new WebOptions { InstallDir = root, Page = "home", NoOpen = true }, stdout.Add, stderr.Add, CancellationToken.None));
        Assert.Equal("http://localhost:5270/w/7", stdout[0]);
        Assert.Empty(browser.OpenedUrls);

        // Global-only page handoff is NEVER workspace-prefixed
        stdout.Clear();
        Assert.Equal(0, await webCmd.ExecuteAsync(new WebOptions { InstallDir = root, Page = "handoff", NoOpen = true }, stdout.Add, stderr.Add, CancellationToken.None));
        Assert.Equal("http://localhost:5270/handoff", stdout[0]);

        // Global-only page guide is NEVER workspace-prefixed
        stdout.Clear();
        Assert.Equal(0, await webCmd.ExecuteAsync(new WebOptions { InstallDir = root, Page = "guide", NoOpen = true }, stdout.Add, stderr.Add, CancellationToken.None));
        Assert.Equal("http://localhost:5270/guide", stdout[0]);

        // --root suppresses workspace prefix
        stdout.Clear();
        Assert.Equal(0, await webCmd.ExecuteAsync(new WebOptions { InstallDir = root, Page = "review", Root = true, NoOpen = true }, stdout.Add, stderr.Add, CancellationToken.None));
        Assert.Equal("http://localhost:5270/review", stdout[0]);

        // --no-start fails when server unhealthy
        stderr.Clear();
        health.DefaultProbeResult = new(false, false, null, "down");
        Assert.Equal(1, await webCmd.ExecuteAsync(new WebOptions { InstallDir = root, NoStart = true }, stdout.Add, stderr.Add, CancellationToken.None));

        // Auto-start spawns detached and opens once healthy
        File.WriteAllText(Path.Combine(root, "NightCodeForge.Web.dll"), "stub");
        health.ProbeQueue.Enqueue(new(false, false, null, "down")); // WebCommand initial
        health.ProbeQueue.Enqueue(new(false, false, null, "down")); // ServerCommand initial
        health.ProbeQueue.Enqueue(new(true, true, new ServerHealthResponse(true, "Active", "boot-new"), null)); // first poll ready
        stdout.Clear();
        Assert.Equal(0, await webCmd.ExecuteAsync(new WebOptions { InstallDir = root, Page = "tasks", NoOpen = true }, stdout.Add, stderr.Add, CancellationToken.None));
        Assert.Single(procs.DetachedCalls);
        Assert.Contains("http://localhost:5270/w/7/tasks", stdout);
    }

    [Fact]
    public void WorkspaceContextDetector_DoesNotCreateMissingDatabase()
    {
        var root = CreateInstallRoot("no-db");
        var repoDir = Path.Combine(_tempDir, "repo-no-db");
        Directory.CreateDirectory(Path.Combine(repoDir, ".git"));
        var missingDb = Path.Combine(root, "nightcodeforge.db");
        Assert.False(File.Exists(missingDb));

        using var resolved = CliInstanceResolver.Resolve(root, _ => null, repoDir);
        Assert.Null(WorkspaceContextDetector.TryDetectWorkspaceId(resolved, repoDir));
        Assert.False(File.Exists(missingDb));
    }

    [Fact]
    public void BrowserLauncher_SelectsSafeCommandsPerPlatformAndWsl2()
    {
        const string url = "http://localhost:5270/w/1/review";

        var win = SystemBrowserLauncher.ResolveLaunchCommand(url, isWindows: true, isMacOs: false, isWsl2: false, _ => false, _ => null);
        Assert.True(win.UseShellExecute);
        Assert.Equal(url, win.FileName);

        var mac = SystemBrowserLauncher.ResolveLaunchCommand(url, isWindows: false, isMacOs: true, isWsl2: false, _ => false, _ => null);
        Assert.False(mac.UseShellExecute);
        Assert.Equal("open", mac.FileName);
        Assert.Equal([url], mac.Arguments);

        var linux = SystemBrowserLauncher.ResolveLaunchCommand(url, isWindows: false, isMacOs: false, isWsl2: false, _ => false, _ => null);
        Assert.Equal("xdg-open", linux.FileName);

        // WSL2 prefers wslview
        var wslView = SystemBrowserLauncher.ResolveLaunchCommand(url, isWindows: false, isMacOs: false, isWsl2: true, cmd => cmd == "wslview", _ => null);
        Assert.Equal("wslview", wslView.FileName);
        Assert.Equal([url], wslView.Arguments);

        // WSL2 falls back to xdg-open when DISPLAY/WAYLAND_DISPLAY set
        var wslXdg = SystemBrowserLauncher.ResolveLaunchCommand(url, isWindows: false, isMacOs: false, isWsl2: true, cmd => cmd == "xdg-open", k => k == "DISPLAY" ? ":0" : null);
        Assert.Equal("xdg-open", wslXdg.FileName);

        // WSL2 falls back to explorer.exe (NEVER cmd.exe)
        var wslExplorer = SystemBrowserLauncher.ResolveLaunchCommand(url, isWindows: false, isMacOs: false, isWsl2: true, _ => false, _ => null);
        Assert.Equal("explorer.exe", wslExplorer.FileName);
        Assert.False(wslExplorer.UseShellExecute);
        Assert.Equal([url], wslExplorer.Arguments);

        // Non-HTTP(S) rejected
        Assert.Throws<ArgumentException>(() =>
            SystemBrowserLauncher.ResolveLaunchCommand("javascript:alert(1)", isWindows: true, isMacOs: false, isWsl2: false, _ => false, _ => null));

        // WSL2 detection
        Assert.True(SystemBrowserLauncher.IsWsl2Environment(k => k == "WSL_DISTRO_NAME" ? "Ubuntu" : null, () => null));
        Assert.True(SystemBrowserLauncher.IsWsl2Environment(_ => null, () => "Linux version 5.15.0-microsoft-standard-WSL2"));
        Assert.False(SystemBrowserLauncher.IsWsl2Environment(_ => null, () => "Linux version 6.5.0-generic"));
    }

    // --- 6. InstallerCommand tests ---

    [Fact]
    public async Task InstallerCommand_RoutesGuiDetachedCliAttachedAndUpgrade()
    {
        var root = CreateInstallRoot("installer-test");
        var exeName = OperatingSystem.IsWindows() ? CliInstanceResolver.InstallerExeWindows : CliInstanceResolver.InstallerExeUnix;
        var nestedExe = Path.Combine(root, CliInstanceResolver.InstallerDirName, exeName);
        Directory.CreateDirectory(Path.GetDirectoryName(nestedExe)!);
        File.WriteAllText(nestedExe, "stub");

        var procs = new FakeProcessController { AttachedExitCode = 7 };
        var cmd = new InstallerCommand(procs, _ => null, root, null);
        var stdout = new List<string>();
        var stderr = new List<string>();

        // GUI detached launch injects --install-dir
        Assert.Equal(0, await cmd.ExecuteInstallerAsync(new InstallerOptions { InstallDir = root }, stdout.Add, stderr.Add, CancellationToken.None));
        Assert.Single(procs.DetachedCalls);
        Assert.Equal(nestedExe, procs.DetachedCalls[0].FileName);
        Assert.Equal(["--install-dir", Path.GetFullPath(root)], procs.DetachedCalls[0].Arguments);

        // CLI mode attaches and returns exit code
        var cliOpts = new InstallerOptions { InstallDir = root };
        cliOpts.ForwardedArgs.Add("uninstall");
        cliOpts.ForwardedArgs.Add("--keep-data");
        Assert.Equal(7, await cmd.ExecuteInstallerAsync(cliOpts, stdout.Add, stderr.Add, CancellationToken.None));
        Assert.Single(procs.AttachedCalls);
        Assert.Equal(["--install-dir", Path.GetFullPath(root), "uninstall", "--keep-data"], procs.AttachedCalls[0].Arguments);

        // Upgrade passes all requested flags
        procs.AttachedCalls.Clear();
        Assert.Equal(7, await cmd.ExecuteUpgradeAsync(
            new UpgradeOptions
            {
                InstallDir = root,
                IncludeOllamaRouter = true,
                Prerelease = true,
                AirGapped = true,
                BundlePath = "/tmp/bundle",
                Quiet = true
            },
            stdout.Add,
            stderr.Add,
            CancellationToken.None));
        Assert.Single(procs.AttachedCalls);
        Assert.Equal(
            ["upgrade", "--install-dir", Path.GetFullPath(root), "--include-ollamarouter", "--prerelease", "--air-gapped", "--bundle", "/tmp/bundle", "--quiet"],
            procs.AttachedCalls[0].Arguments);
    }

    // --- 7. Program parsing & per-command help ---

    [Fact]
    public void ProgramParsers_ParseServerWebInstallerAndUpgradeOptions()
    {
        var srvStatus = Program.ParseServerOptions(["status", "--install-dir", "/opt/ncf", "--json"], out var err1);
        Assert.Null(err1);
        Assert.Equal(ServerSubcommand.Status, srvStatus!.Subcommand);
        Assert.True(srvStatus.Json);

        var srvLogs = Program.ParseServerOptions(["logs", "--tail", "0", "-f", "--launcher"], out var err2);
        Assert.Null(err2);
        Assert.Equal(0, srvLogs!.TailLines);
        Assert.True(srvLogs.Follow);
        Assert.True(srvLogs.Launcher);

        Assert.Null(Program.ParseServerOptions(["start", "--foreground", "--no-wait"], out _));
        Assert.Null(Program.ParseServerOptions(["start", "--timeout", "0"], out _));
        Assert.Null(Program.ParseServerOptions(["logs", "--tail", "-1"], out _));

        var webOpts = Program.ParseWebOptions(["review", "--no-start", "--print-url", "--root", "--timeout", "15"], out var err3);
        Assert.Null(err3);
        Assert.Equal("review", webOpts!.Page);
        Assert.True(webOpts.NoStart);
        Assert.True(webOpts.NoOpen);
        Assert.True(webOpts.Root);
        Assert.Equal(15, webOpts.TimeoutSeconds);

        var instOpts = Program.ParseInstallerOptions(["--install-dir", "/opt/ncf", "--", "--help", "--quiet"], out var err4);
        Assert.Null(err4);
        Assert.Equal("/opt/ncf", instOpts!.InstallDir);
        Assert.Equal(["--help", "--quiet"], instOpts.ForwardedArgs);

        var upgOpts = Program.ParseUpgradeOptions(["--include-ollamarouter", "--prerelease", "--bundle", "offline", "--quiet"], out var err5);
        Assert.Null(err5);
        Assert.True(upgOpts!.IncludeOllamaRouter);
        Assert.True(upgOpts.Prerelease);
        Assert.True(upgOpts.AirGapped);
        Assert.Equal("offline", upgOpts.BundlePath);
        Assert.True(upgOpts.Quiet);
    }

    [Theory]
    [InlineData("init", "--help")]
    [InlineData("audit", "--help")]
    [InlineData("skills", "--help")]
    [InlineData("transcript", "--help")]
    [InlineData("handoff", "--help")]
    [InlineData("server", "--help")]
    [InlineData("server", "-h")]
    [InlineData("web", "--help")]
    [InlineData("ui", "--help")]
    [InlineData("open", "-h")]
    [InlineData("installer", "--help")]
    [InlineData("upgrade", "--help")]
    public async Task Program_AllCommands_ReturnZeroForPerCommandHelp(string cmd, string flag)
    {
        Assert.Equal(0, await Program.Main([cmd, flag]));
    }

    // --- 8. Review-requested edge cases ---

    [Fact]
    public void CliInstanceResolver_ErrorPaths_And_QuotedOrMalformedRegistryValues()
    {
        var missingDir = Path.Combine(_tempDir, "does-not-exist");
        Assert.Throws<DirectoryNotFoundException>(() =>
            CliInstanceResolver.ResolveInstallRoot(missingDir, _ => null, _tempDir, isWindows: true, isMacOs: false, registryInstallLocationLookup: null));

        Assert.Throws<DirectoryNotFoundException>(() =>
            CliInstanceResolver.ResolveInstallRoot(
                explicitInstallDir: null,
                key => key == CliInstanceResolver.NightCodeForgeHomeEnvVar ? missingDir : null,
                _tempDir,
                isWindows: true,
                isMacOs: false,
                registryInstallLocationLookup: null));

        // Quoted registry InstallLocation succeeds
        var quotedInstall = CreateInstallRoot("quoted-reg");
        var emptyCwd = Path.Combine(_tempDir, "empty-cwd-2");
        Directory.CreateDirectory(emptyCwd);
        var resolvedQuoted = CliInstanceResolver.ResolveInstallRoot(
            explicitInstallDir: null,
            _ => null,
            emptyCwd,
            isWindows: true,
            isMacOs: false,
            registryInstallLocationLookup: () => $"  \"{quotedInstall}\"  ");
        Assert.Equal(Path.GetFullPath(quotedInstall), resolvedQuoted);

        // Malformed registry path (invalid chars) fails open cleanly instead of throwing ArgumentException
        Assert.Throws<InvalidOperationException>(() =>
            CliInstanceResolver.ResolveInstallRoot(
                explicitInstallDir: null,
                key => key is "LOCALAPPDATA" or "HOME" ? missingDir : null,
                emptyCwd,
                isWindows: true,
                isMacOs: false,
                registryInstallLocationLookup: () => "invalid\0path"));
    }

    [Fact]
    public void CliInstanceResolver_IsExplicitLoopbackUri_RejectsUserInfo()
    {
        Assert.False(CliInstanceResolver.IsExplicitLoopbackUri("http://user:pass@localhost:5270"));
        Assert.False(CliInstanceResolver.IsExplicitLoopbackUri("http://user@127.0.0.1:5270"));
        Assert.False(CliInstanceResolver.IsExplicitLoopbackUri("http://evil@[::1]:5270"));
    }

    [Fact]
    public void SystemServerProcessController_MatchesTruncatedUnixProcessNames()
    {
        Assert.True(SystemServerProcessController.ProcessMatchesTargetName(
            "nightcodeforge-",
            executablePath: null,
            ServerConstants.LauncherProcessNames,
            isWindows: false));
        Assert.True(SystemServerProcessController.ProcessMatchesTargetName(
            "NightCodeForge.",
            executablePath: null,
            ServerConstants.WebProcessNames,
            isWindows: false));
        Assert.True(SystemServerProcessController.ProcessMatchesTargetName(
            "dotnet",
            executablePath: "/opt/ncf/NightCodeForge.Web",
            ServerConstants.WebProcessNames,
            isWindows: false));
        Assert.False(SystemServerProcessController.ProcessMatchesTargetName(
            "nightcodeforge-",
            executablePath: null,
            ServerConstants.LauncherProcessNames,
            isWindows: true));
        Assert.False(SystemServerProcessController.ProcessMatchesTargetName(
            "something-else",
            executablePath: "/usr/bin/something-else",
            ServerConstants.WebProcessNames,
            isWindows: false));
    }

    [Fact]
    public async Task ServerCommand_Stop_GracefulTimeoutFallsBackToLauncherFirstTermination()
    {
        var root = CreateInstallRoot("srv-stop-timeout");
        WriteLifecycleState(root, InstanceLifecycleStatus.Running, pid: 222, listeningUrls: ["http://127.0.0.1:5270"]);

        var time = new ManualTimeProvider(new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero));
        var health = new FakeHealthClient
        {
            DefaultProbeResult = new(true, true, new ServerHealthResponse(true, "Active", "b1"), null),
            ShutdownResult = true,
            OnProbe = () => time.Advance(TimeSpan.FromSeconds(3))
        };
        var procs = new FakeProcessController();
        procs.Launchers.Add(new ServerProcessInfo(111, "ncf-web", Path.Combine(root, "bin", "ncf-web")));
        procs.WebProcesses.Add(new ServerProcessInfo(222, "NightCodeForge.Web", Path.Combine(root, "NightCodeForge.Web")));

        var cmd = new ServerCommand(new StubLivenessChecker(p => p == 222 && procs.WebProcesses.Any(w => w.ProcessId == 222)), health, procs, new ServerLogTailer(), time, _ => null, root, null);
        var stdout = new List<string>();
        var stderr = new List<string>();

        var exit = await cmd.ExecuteAsync(new ServerOptions { Subcommand = ServerSubcommand.Stop, InstallDir = root, TimeoutSeconds = 2 }, stdout.Add, stderr.Add, CancellationToken.None);
        Assert.Equal(0, exit);
        Assert.Single(health.ShutdownUrls);
        Assert.Equal([111, 222], procs.StopCalls.Select(c => c.Pid).ToArray());
    }

    [Fact]
    public async Task ServerCommand_Start_WaitsForExistingLiveInstanceInsteadOfSpawningDuplicate()
    {
        var root = CreateInstallRoot("srv-start-live");
        File.WriteAllText(Path.Combine(root, "NightCodeForge.Web.dll"), "stub");
        WriteLifecycleState(root, InstanceLifecycleStatus.Running, pid: 777, listeningUrls: ["http://localhost:5270"]);

        var time = new ManualTimeProvider(new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero));
        var health = new FakeHealthClient();
        health.ProbeQueue.Enqueue(new(false, false, null, "still booting"));
        health.ProbeQueue.Enqueue(new(false, false, null, "still booting"));
        health.ProbeQueue.Enqueue(new(true, true, new ServerHealthResponse(true, "Active", "b-live"), null));

        var procs = new FakeProcessController();
        var cmd = new ServerCommand(new StubLivenessChecker(p => p == 777), health, procs, new ServerLogTailer(), time, _ => null, root, null);
        var stdout = new List<string>();
        var stderr = new List<string>();

        var exit = await cmd.ExecuteAsync(new ServerOptions { Subcommand = ServerSubcommand.Start, InstallDir = root, TimeoutSeconds = 10 }, stdout.Add, stderr.Add, CancellationToken.None);
        Assert.Equal(0, exit);
        Assert.Empty(procs.DetachedCalls);
        Assert.Contains(stdout, l => l.Contains("Waiting for existing NightCodeForge instance", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ServerLogTailer_LauncherConfOverrideAndPartialLineBuffering()
    {
        var root = CreateInstallRoot("srv-launcher-logs");
        var customLogsDir = Path.Combine(_tempDir, "custom-launcher-logs");
        File.WriteAllText(Path.Combine(root, "launcher.conf"), $"logs_dir={customLogsDir}\n");
        Directory.CreateDirectory(customLogsDir);
        var launcherLog = Path.Combine(customLogsDir, "launcher.log");

        using var instance = CliInstanceResolver.Resolve(root, _ => null, _tempDir);
        var tailer = new ServerLogTailer();

        // Missing file error reports the effective customLogsDir (not default installRoot/logs)
        var cmd = new ServerCommand(new StubLivenessChecker(_ => false), new FakeHealthClient(), new FakeProcessController(), tailer, TimeProvider.System, _ => null, root, null);
        var stderr = new List<string>();
        Assert.Equal(1, await cmd.ExecuteAsync(new ServerOptions { Subcommand = ServerSubcommand.Logs, InstallDir = root, Launcher = true }, _ => { }, stderr.Add, CancellationToken.None));
        Assert.Contains(stderr, l => l.Contains(customLogsDir, StringComparison.Ordinal));

        // Partial line buffering without duplication or splitting (including multi-byte UTF-8)
        await File.WriteAllBytesAsync(launcherLog, Encoding.UTF8.GetBytes("complete-1\npart-"));
        var emitted = new List<string>();
        using var cts = new CancellationTokenSource();
        var followTask = tailer.FollowAsync(
            instance,
            isLauncher: true,
            tailCount: 5,
            line =>
            {
                lock (emitted)
                {
                    emitted.Add(line);
                }
            },
            _ => { },
            TimeSpan.FromMilliseconds(30),
            cts.Token);

        await Task.Delay(120);
        lock (emitted)
        {
            Assert.Equal(["complete-1"], emitted);
        }

        // Complete the partial line with multi-byte UTF-8 char
        using (var fs = new FileStream(launcherLog, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            var chunk = Encoding.UTF8.GetBytes("café\n");
            await fs.WriteAsync(chunk);
        }

        await Task.Delay(150);
        cts.Cancel();
        await followTask;

        lock (emitted)
        {
            Assert.Equal(["complete-1", "part-café"], emitted);
        }
    }

    [Fact]
    public void WorkspaceContextDetector_FailsOpenOnUnmigratedDbAndCorruptBindings()
    {
        var root = CreateInstallRoot("unmigrated-db");
        var repoDir = Path.Combine(_tempDir, "repo-unmigrated");
        Directory.CreateDirectory(Path.Combine(repoDir, ".git"));
        File.WriteAllText(Path.Combine(root, "config", "machine-bindings.json"), "{ not valid json");

        var dbPath = Path.Combine(root, "nightcodeforge.db");
        var connStr = new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ConnectionString;
        using (var conn = new SqliteConnection(connStr))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TABLE SomeOtherTable (Id INTEGER PRIMARY KEY);";
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();

        using var resolved = CliInstanceResolver.Resolve(root, _ => null, repoDir);
        Assert.Null(WorkspaceContextDetector.TryDetectWorkspaceId(resolved, repoDir));
    }

    [Fact]
    public async Task WebCommand_PrintUrlWithAutoStart_KeepsStdoutStrictlyEqualToUrl()
    {
        var root = CreateInstallRoot("web-print-url-clean");
        File.WriteAllText(Path.Combine(root, "NightCodeForge.Web.dll"), "stub");
        var health = new FakeHealthClient();
        health.ProbeQueue.Enqueue(new(false, false, null, "down")); // WebCommand initial
        health.ProbeQueue.Enqueue(new(false, false, null, "down")); // ServerCommand initial
        health.ProbeQueue.Enqueue(new(true, true, new ServerHealthResponse(true, "Active", "b-auto"), null));

        var procs = new FakeProcessController();
        var serverCmd = new ServerCommand(new StubLivenessChecker(_ => false), health, procs, new ServerLogTailer(), TimeProvider.System, _ => null, root, null);
        var browser = new FakeBrowserLauncher();
        var webCmd = new WebCommand(new StubLivenessChecker(_ => false), health, serverCmd, browser, _ => null, _tempDir, null);

        var stdout = new List<string>();
        var stderr = new List<string>();
        Assert.Equal(0, await webCmd.ExecuteAsync(new WebOptions { InstallDir = root, Page = "review", NoOpen = true }, stdout.Add, stderr.Add, CancellationToken.None));

        Assert.Single(stdout);
        Assert.Equal("http://localhost:5270/review", stdout[0]);
        Assert.Contains(stderr, l => l.Contains("running and healthy", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(browser.OpenedUrls);
    }

    [Fact]
    public void ProgramParsers_NegativeNumericValuesReturnIntendedValidationError()
    {
        Assert.Null(Program.ParseServerOptions(["start", "--timeout", "-1"], out var startTimeoutErr));
        Assert.Contains("positive integer", startTimeoutErr, StringComparison.OrdinalIgnoreCase);

        Assert.Null(Program.ParseServerOptions(["logs", "--tail", "-1"], out var logsTailErr));
        Assert.Contains("non-negative integer", logsTailErr, StringComparison.OrdinalIgnoreCase);

        Assert.Null(Program.ParseWebOptions(["--timeout", "-5"], out var webTimeoutErr));
        Assert.Contains("positive integer", webTimeoutErr, StringComparison.OrdinalIgnoreCase);

        // Verify ncf installer -- --help forwards --help instead of printing ncf help
        var instOpts = Program.ParseInstallerOptions(["--install-dir", _tempDir, "--", "--help"], out var instErr);
        Assert.Null(instErr);
        Assert.True(InstallerCommand.IsCliModeInvocation(instOpts!.ForwardedArgs));
    }

    [Fact]
    public async Task Program_InstallerDoubleDashHelp_ForwardsInsteadOfPrintingNcfHelp()
    {
        var emptyDir = Path.Combine(_tempDir, "no-installer-here");
        Directory.CreateDirectory(emptyDir);
        var exitCode = await Program.Main(["installer", "--install-dir", emptyDir, "--", "--help"]);
        // Fails locating the installer executable (exit 1) rather than intercepting --help for ncf (exit 0).
        Assert.Equal(1, exitCode);
    }
}
