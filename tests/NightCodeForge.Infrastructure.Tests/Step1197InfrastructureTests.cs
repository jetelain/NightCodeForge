using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services;
using NightCodeForge.Infrastructure.Execution;
using NightCodeForge.Infrastructure.Git;
using NightCodeForge.Infrastructure.Resilience;

namespace NightCodeForge.Infrastructure.Tests;

[Collection("WslEnvironment")]
public class Step1197InfrastructureTests : IDisposable
{
    private readonly string _tempDir;

    public Step1197InfrastructureTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "NCF_1197_InfraTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best-effort temp cleanup.
        }
    }

    [Fact]
    public void WslMetadataService_ProbeEnvironment_AlwaysProbesRealDistros_WarnsOnMissingConfiguredDistro_AndFailsWhenEmpty()
    {
        var runner = new Mock<IProcessRunner>();
        var listOutput = "  NAME            STATE    VERSION\n* Ubuntu-24.04    Running  2\n  Debian          Stopped  2\n  docker-desktop  Running  2\n";
        runner.Setup(r => r.Run(It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.SequenceEqual(new[] { "--list", "--verbose" }))))
            .Returns(() => new ProcessExecutionResult(0, listOutput, string.Empty));

        // 1. Configured distro present -> selects it and returns all real distros without warning.
        var sutConfiguredPresent = new WslMetadataService(
            runner.Object,
            Options.Create(new ExecutionEnvironmentProviderOptions { DefaultWslDistribution = "Debian" }),
            isWindowsOverride: true,
            NullLogger<WslMetadataService>.Instance);

        var presentResult = sutConfiguredPresent.ProbeEnvironment();
        Assert.True(presentResult.IsAvailable);
        Assert.Equal("Debian", presentResult.DefaultDistribution);
        Assert.Equal(["Ubuntu-24.04", "Debian"], presentResult.AvailableDistributions);
        Assert.Null(presentResult.ErrorMessage);

        // 2. Configured distro missing -> falls back to real WSL default with warning message.
        var sutConfiguredMissing = new WslMetadataService(
            runner.Object,
            Options.Create(new ExecutionEnvironmentProviderOptions { DefaultWslDistribution = "ArchMissing" }),
            isWindowsOverride: true,
            NullLogger<WslMetadataService>.Instance);

        var missingResult = sutConfiguredMissing.ProbeEnvironment();
        Assert.True(missingResult.IsAvailable);
        Assert.Equal("Ubuntu-24.04", missingResult.DefaultDistribution);
        Assert.Equal(["Ubuntu-24.04", "Debian"], missingResult.AvailableDistributions);
        Assert.NotNull(missingResult.ErrorMessage);
        Assert.Contains("ArchMissing", missingResult.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("Ubuntu-24.04", missingResult.ErrorMessage, StringComparison.Ordinal);

        // 3. No valid distributions (only docker-desktop) -> IsAvailable = false even when DefaultWslDistribution is set.
        listOutput = "  NAME            STATE    VERSION\n* docker-desktop  Running  2\n";
        var emptyResult = sutConfiguredMissing.ProbeEnvironment();
        Assert.False(emptyResult.IsAvailable);
        Assert.Empty(emptyResult.AvailableDistributions);
    }

    [Theory]
    [InlineData("John Doe", "johndoe")]
    [InlineData("  Alice_123  ", "alice_123")]
    [InlineData("123user", "user")]
    [InlineData("root", "user")]
    [InlineData("   ", "user")]
    public void WslMetadataService_ResolveFallbackUserName_SanitizesUnsafeUsernames(string raw, string expected)
    {
        Assert.Equal(expected, WslMetadataService.ResolveFallbackUserName(raw));
    }

    [Theory]
    [InlineData("# leading comment\necho ok")]
    [InlineData("false; echo second")]
    [InlineData("false || echo fallback")]
    [InlineData("cat <<'EOF'\nhello world\nEOF")]
    public void ExecutionEnvironments_UseNewlineSeparatedCdOrExitFraming(string command)
    {
        var wslSpec = WslExecutionEnvironment.BuildProcessStartSpec(
            command,
            "/tmp/repo",
            "Ubuntu",
            timeoutSeconds: 30,
            environmentVariables: null,
            isWindows: true);
        var wslScript = wslSpec.ArgumentList!.Last();
        Assert.StartsWith("cd '/tmp/repo' || exit $?\n", wslScript, StringComparison.Ordinal);
        Assert.Contains($"\n{command.Replace("\r\n", "\n")}", wslScript, StringComparison.Ordinal);
        Assert.DoesNotContain("&& #", wslScript, StringComparison.Ordinal);

        var bareSpec = BareHostExecutionEnvironment.BuildProcessStartSpec(
            command,
            "/tmp/repo",
            timeoutSeconds: 30,
            environmentVariables: null,
            isWindows: false);
        var bareScript = bareSpec.ArgumentList!.Last();
        Assert.Equal($"cd '/tmp/repo' || exit $?\n{command.Replace("\r\n", "\n")}", bareScript);
    }

    [Fact]
    public void WslPathConverter_And_WorkspacePathResolver_HandleMountRootsUncVariantsAndEmptyMetadata()
    {
        // WslPathConverter bare /mnt/c, \\wsl\<distro>, and //wsl.localhost/...
        Assert.True(WslPathConverter.IsWslMountPath("/mnt/c"));
        Assert.False(WslPathConverter.IsWslMountPath("/mnt/custom"));
        Assert.Equal(@"C:\", WslPathConverter.ToWindowsPath("/mnt/c"));

        Assert.True(WslPathConverter.TryExtractWslUnc(@"\\wsl\Ubuntu\home\dev\repo", out var wslDistro, out var wslPath));
        Assert.Equal("Ubuntu", wslDistro);
        Assert.Equal("/home/dev/repo", wslPath);
        Assert.Equal("/home/dev/repo", WslPathConverter.ToWslPath(@"\\wsl\Ubuntu\home\dev\repo"));
        Assert.Equal("/home/dev/repo", WslPathConverter.ToWslPath("//wsl.localhost/Ubuntu/home/dev/repo"));
        Assert.Equal(@"\\wsl.localhost\Ubuntu\home\dev\repo", WslPathConverter.ToWslUncPath("//wsl.localhost/Ubuntu/home/dev/repo", "Other", "u"));
        Assert.Equal(@"\\wsl.localhost\Ubuntu\home\dev\repo", WslPathConverter.ToWslUncPath(@"\\wsl\Ubuntu\home\dev\repo", "Other", "u"));

        var wslMetaMock = new Mock<IWslMetadataService>();
        wslMetaMock.Setup(w => w.GetDefaultDistributionName()).Returns("Ubuntu");
        wslMetaMock.Setup(w => w.GetDefaultUserName(It.IsAny<string?>())).Returns("dev");
        var resolver = new WorkspacePathResolver(
            wslMetaMock.Object,
            Options.Create(new ExecutionEnvironmentProviderOptions()),
            isWindowsOverride: true,
            distributionOverride: null,
            userOverride: null);

        // Both ResolveCruciblePath overloads handle /mnt/c/... and //server/share UNC paths
        Assert.Equal(@"C:\", resolver.ResolveCruciblePath(1, "/mnt/c"));
        Assert.Equal(@"C:\repo\app.cs", resolver.ResolveCruciblePath(1, "/mnt/c/repo/app.cs"));
        Assert.Equal(@"C:\repo\app.cs", resolver.ResolveCruciblePath("/mnt/c/repo", "app.cs"));
        Assert.Equal(@"C:\repo\app.cs", resolver.ResolveCruciblePath("/mnt/c/repo/sub", "../app.cs"));
        Assert.Equal(@"C:\repo\app.cs", WorkspacePathResolver.NormalizeWindowsDrivePath("C:/repo/sub/../app.cs"));
        Assert.Equal(@"C:\", WorkspacePathResolver.NormalizeWindowsDrivePath("C:/"));
        Assert.Equal(@"\\wsl.localhost\Ubuntu\home\dev\file.cs", resolver.ResolveCruciblePath(1, "//wsl.localhost/Ubuntu/home/dev/file.cs"));
        Assert.Equal(@"\\fileserver\share\repo\file.cs", resolver.ResolveCruciblePath(@"\\fileserver\share\repo", "//fileserver/share/repo/file.cs"));

        // Empty WSL metadata guards match ToHostPath instead of throwing or producing \\wsl.localhost\\home\\
        var emptyMetaMock = new Mock<IWslMetadataService>();
        emptyMetaMock.Setup(w => w.GetDefaultDistributionName()).Returns(string.Empty);
        emptyMetaMock.Setup(w => w.GetDefaultUserName(It.IsAny<string?>())).Returns(string.Empty);
        var emptyResolver = new WorkspacePathResolver(
            emptyMetaMock.Object,
            Options.Create(new ExecutionEnvironmentProviderOptions()),
            isWindowsOverride: true,
            distributionOverride: null,
            userOverride: null);

        var resolvedWithEmptyMeta = emptyResolver.ResolveCruciblePath(7, "/workspace/src/File.cs");
        Assert.DoesNotContain(@"\\wsl.localhost\\", resolvedWithEmptyMeta, StringComparison.Ordinal);
        var resolvedMemoryWithEmptyMeta = emptyResolver.ResolveCruciblePath(7, "/workspace/memory/notes.md");
        Assert.DoesNotContain(@"\\wsl.localhost\\", resolvedMemoryWithEmptyMeta, StringComparison.Ordinal);
        Assert.Equal("~/.nightcodeforge/wks/7/memory/notes.md", resolvedMemoryWithEmptyMeta);
        Assert.Equal("/home/dev/repo/src/File.cs", emptyResolver.ResolveCruciblePath("/home/dev/repo", "src/File.cs"));
    }

    [Fact]
    public void BindConfigurationSectionAsDefault_RegistersChangeTokenSource_HandlesNullConfig_AndDeduplicatesPerSection()
    {
        // 1. Null IConfiguration uses NullChangeToken.Singleton cleanly.
        var nullConfigServices = new ServiceCollection();
        nullConfigServices.BindConfigurationSectionAsDefault<TestReloadableOptions>("TestSection");
        using var nullProvider = nullConfigServices.BuildServiceProvider();
        var tokenSource = nullProvider.GetRequiredService<IOptionsChangeTokenSource<TestReloadableOptions>>();
        Assert.Same(NullChangeToken.Singleton, tokenSource.GetChangeToken());

        // 2. Deduplication per (TOptions, sectionName) and live reload via IOptionsMonitor.
        var configValues = new Dictionary<string, string?> { ["TestSection:Flag"] = "initial" };
        var reloadableSource = new ReloadableMemoryConfigSource(configValues);
        var config = new ConfigurationBuilder().Add(reloadableSource).Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.BindConfigurationSectionAsDefault<TestReloadableOptions>("TestSection");
        services.BindConfigurationSectionAsDefault<TestReloadableOptions>("TestSection"); // duplicate
        services.BindConfigurationSectionAsDefault<TestReloadableOptions>("OtherSection"); // distinct section

        Assert.Equal(2, services.Count(d => d.ServiceType == typeof(IOptionsChangeTokenSource<TestReloadableOptions>)));
        Assert.Equal(2, services.Count(d => d.ServiceType == typeof(IConfigureOptions<TestReloadableOptions>)));

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<TestReloadableOptions>>();
        Assert.Equal("initial", monitor.CurrentValue.Flag);

        configValues["TestSection:Flag"] = "reloaded";
        reloadableSource.Reload();
        Assert.Equal("reloaded", monitor.CurrentValue.Flag);
    }

    [Fact]
    public async Task GitCliRunner_InjectsUtf8EnglishLocale_AndFallsBackToTestDForColdStoppedWsl()
    {
        var capturedSpecs = new List<ProcessStartSpec>();
        var runnerMock = new Mock<IProcessRunner>();
        runnerMock.Setup(r => r.Run(It.IsAny<ProcessStartSpec>()))
            .Returns((ProcessStartSpec spec) =>
            {
                capturedSpecs.Add(spec);
                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });
        runnerMock.Setup(r => r.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                capturedSpecs.Add(spec);
                return new ProcessExecutionResult(0, "ok\n", string.Empty);
            });

        var wslMeta = new Mock<IWslMetadataService>();
        wslMeta.Setup(w => w.GetDefaultDistributionName()).Returns("ColdStopped-Ubuntu");
        wslMeta.Setup(w => w.GetDefaultUserName(It.IsAny<string?>())).Returns("dev");
        var pathResolver = new WorkspacePathResolver(wslMeta.Object, Options.Create(new ExecutionEnvironmentProviderOptions()), isWindowsOverride: true, null, null);

        var gitRunner = new GitCliRunner(runnerMock.Object, pathResolver, wslMeta.Object, NullLogger<GitCliRunner>.Instance)
        {
            IsWindowsOverride = true,
            SkipDirectoryValidation = false
        };

        // Cold-stopped UNC path triggers wsl.exe -d ColdStopped-Ubuntu -- test -d /home/dev/repo, then executes git with LC_ALL=C.UTF-8
        await gitRunner.ExecuteAsync(@"\\wsl.localhost\ColdStopped-Ubuntu\home\dev\repo", ["status"]);
        Assert.Contains(capturedSpecs, s => s.FileName == "wsl.exe" && s.ArgumentList!.SequenceEqual(["-d", "ColdStopped-Ubuntu", "--", "test", "-d", "/home/dev/repo"]));
        var gitSpec = capturedSpecs.Last();
        Assert.Equal("C.UTF-8", gitSpec.EnvironmentVariables!["LC_ALL"]);
        Assert.Equal("C", gitSpec.EnvironmentVariables["LC_MESSAGES"]);
        Assert.Equal("en", gitSpec.EnvironmentVariables["LANGUAGE"]);
        Assert.Contains("LC_ALL=C.UTF-8", gitSpec.ArgumentList!);

        // Cold-stopped POSIX path also triggers test -d fallback
        capturedSpecs.Clear();
        await gitRunner.ExecuteAsync("/home/dev/other-repo", ["status"]);
        Assert.Contains(capturedSpecs, s => s.FileName == "wsl.exe" && s.ArgumentList!.SequenceEqual(["-d", "ColdStopped-Ubuntu", "--", "test", "-d", "/home/dev/other-repo"]));
    }

    [Fact]
    public async Task GitMirrorSyncService_ProtectsWrongBranchOnReset_PropagatesCancelAndTransientErrors_AndWipesStaleWslViaRmRf()
    {
        var cliMock = new Mock<IGitCliRunner>();
        var executedGitCommands = new List<IReadOnlyList<string>>();
        cliMock.Setup(c => c.ExecuteAsync(It.IsAny<string>(), It.IsAny<IEnumerable<string>>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, IEnumerable<string> args, int? _, CancellationToken _) =>
            {
                var list = args.ToList();
                executedGitCommands.Add(list);
                if (list.SequenceEqual(["checkout", "main"]))
                {
                    throw new GitCommandException(_tempDir, list, 1, string.Empty, "error: Your local changes would be overwritten");
                }
                if (list.SequenceEqual(["rev-parse", "--abbrev-ref", "HEAD"]))
                {
                    return new GitCommandResult(0, "feature/task-42\n", string.Empty, TimeSpan.Zero);
                }
                return new GitCommandResult(0, string.Empty, string.Empty, TimeSpan.Zero);
            });

        var processRunnerMock = new Mock<IProcessRunner>();
        var wslMeta = new Mock<IWslMetadataService>();
        wslMeta.Setup(w => w.GetDefaultDistributionName()).Returns("ColdStopped-Ubuntu");
        wslMeta.Setup(w => w.GetDefaultUserName(It.IsAny<string?>())).Returns("dev");
        var pathResolver = new WorkspacePathResolver(wslMeta.Object, Options.Create(new ExecutionEnvironmentProviderOptions()), isWindowsOverride: true, null, null);

        var sut = new GitMirrorSyncService(
            cliMock.Object,
            Mock.Of<IGitAlertNotifier>(),
            pathResolver,
            wslMeta.Object,
            Options.Create(new GitMirrorOptions()),
            Mock.Of<IOptionsMonitor<SecurityOptions>>(m => m.CurrentValue == new SecurityOptions()),
            processRunnerMock.Object,
            NullLogger<GitMirrorSyncService>.Instance)
        {
            IsWindowsOverride = true
        };

        // 1. PullFromHostAsync must NOT reset --hard when HEAD is on feature/task-42 instead of main!
        await sut.PullFromHostAsync(_tempDir, "main");
        Assert.DoesNotContain(executedGitCommands, a => a.Contains("reset") && a.Contains("--hard"));

        // 2. PullFromHostAsync must propagate OperationCanceledException rather than swallowing it.
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        cliMock.Setup(c => c.ExecuteAsync(It.IsAny<string>(), It.Is<IEnumerable<string>>(a => a.Contains("fetch")), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitCommandResult(0, string.Empty, string.Empty, TimeSpan.Zero));
        cliMock.Setup(c => c.ExecuteAsync(It.IsAny<string>(), It.Is<IEnumerable<string>>(a => a.Contains("checkout")), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException(cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sut.PullFromHostAsync(_tempDir, "main", cts.Token));

        // 3. InitializeMirrorAsync: cold-stopped test -d sees mirror exists; transient TimeoutException does NOT wipe it!
        var hostRepo = Path.Combine(_tempDir, "host-repo");
        Directory.CreateDirectory(hostRepo);
        var wslWorkspace = new Workspace
        {
            Id = 55,
            Name = "WslMirror",
            RepositoryPath = hostRepo,
            WslDistribution = "ColdStopped-Ubuntu"
        };

        processRunnerMock.Setup(r => r.RunAsync(
                It.Is<ProcessStartSpec>(s => s.FileName == "wsl.exe" && s.ArgumentList!.Contains("test")),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, string.Empty, string.Empty));
        processRunnerMock.Setup(r => r.RunAsync(
                It.Is<ProcessStartSpec>(s => s.FileName == "wsl.exe" && s.ArgumentList!.Contains("rm")),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, string.Empty, string.Empty));
        processRunnerMock.Setup(r => r.RunAsync(
                It.Is<ProcessStartSpec>(s => s.FileName == "wsl.exe" && s.ArgumentList!.Contains("mkdir")),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, string.Empty, string.Empty));

        cliMock.Setup(c => c.ExecuteAsync(It.IsAny<string>(), It.IsAny<IEnumerable<string>>(), It.IsAny<int?>(), It.IsAny<IReadOnlyDictionary<string, string>?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitCommandResult(0, string.Empty, string.Empty, TimeSpan.Zero));
        cliMock.Setup(c => c.ExecuteAsync(It.IsAny<string>(), It.Is<IEnumerable<string>>(a => a.Contains("rev-parse")), It.IsAny<int?>(), It.IsAny<IReadOnlyDictionary<string, string>?>(), "ColdStopped-Ubuntu", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException("WSL cold-start timeout"));

        await Assert.ThrowsAsync<TimeoutException>(() => sut.InitializeMirrorAsync(wslWorkspace, "/home/dev/.nightcodeforge/wks/55/clone"));
        processRunnerMock.Verify(r => r.RunAsync(
            It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains("rm")),
            It.IsAny<CancellationToken>()), Times.Never);

        // 4. InitializeMirrorAsync: unrecoverable "not a git repository" DOES wipe via wsl.exe -d ColdStopped-Ubuntu -u root -- rm -rf!
        cliMock.Setup(c => c.ExecuteAsync(It.IsAny<string>(), It.Is<IEnumerable<string>>(a => a.Contains("rev-parse")), It.IsAny<int?>(), It.IsAny<IReadOnlyDictionary<string, string>?>(), "ColdStopped-Ubuntu", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new GitCommandException("/home/dev/.nightcodeforge/wks/55/clone", ["rev-parse"], 128, string.Empty, "fatal: not a git repository"));
        cliMock.Setup(c => c.ExecuteAsync(It.IsAny<string>(), It.Is<IEnumerable<string>>(a => a.Contains("clone") || a.Contains("remote") || a.Contains("config")), It.IsAny<int?>(), It.IsAny<IReadOnlyDictionary<string, string>?>(), "ColdStopped-Ubuntu", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitCommandResult(0, string.Empty, string.Empty, TimeSpan.Zero));

        await sut.InitializeMirrorAsync(wslWorkspace, "/home/dev/.nightcodeforge/wks/55/clone");
        processRunnerMock.Verify(r => r.RunAsync(
            It.Is<ProcessStartSpec>(s =>
                s.FileName == "wsl.exe" &&
                s.ArgumentList!.SequenceEqual(new[] { "-d", "ColdStopped-Ubuntu", "-u", "root", "--", "rm", "-rf", "/home/dev/.nightcodeforge/wks/55/clone" })),
            It.IsAny<CancellationToken>()), Times.Once);
        processRunnerMock.Verify(r => r.RunAsync(
            It.Is<ProcessStartSpec>(s =>
                s.FileName == "wsl.exe" &&
                s.ArgumentList!.SequenceEqual(new[] { "-d", "ColdStopped-Ubuntu", "--", "mkdir", "-p", "/home/dev/.nightcodeforge/wks/55", "/home/dev/.nightcodeforge/wks/55/tmp" })),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task GitWorkspaceManager_GetCanonicalWorkingPath_FallsBackToWslTestDForColdStoppedPosixAndUncMirrors()
    {
        var runnerMock = new Mock<IProcessRunner>();
        runnerMock.Setup(r => r.Run(It.Is<ProcessStartSpec>(s => s.FileName == "wsl.exe" && s.ArgumentList!.Contains("test"))))
            .Returns(new ProcessExecutionResult(0, string.Empty, string.Empty));

        var gitCliMock = new Mock<IGitCliRunner>();
        gitCliMock.Setup(g => g.ExecuteAsync(It.IsAny<string>(), It.IsAny<IEnumerable<string>>(), It.IsAny<int?>(), It.IsAny<IReadOnlyDictionary<string, string>?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitCommandResult(0, "main\n", string.Empty, TimeSpan.Zero));

        var wslMeta = new Mock<IWslMetadataService>();
        wslMeta.Setup(w => w.GetDefaultDistributionName()).Returns("ColdStopped-Ubuntu");
        wslMeta.Setup(w => w.GetDefaultUserName(It.IsAny<string?>())).Returns("dev");
        var pathResolver = new WorkspacePathResolver(wslMeta.Object, Options.Create(new ExecutionEnvironmentProviderOptions()), isWindowsOverride: true, null, null);

        var manager = new GitWorkspaceManager(
            gitCliMock.Object,
            pathResolver,
            wslMeta.Object,
            Mock.Of<IGitMirrorSyncService>(),
            Mock.Of<IWorkspaceLockProvider>(),
            runnerMock.Object,
            NullLogger<GitWorkspaceManager>.Instance)
        {
            IsWindowsOverride = true
        };

        var posixWs = new Workspace
        {
            Id = 10,
            ExecutionMode = ExecutionMode.WslDirect,
            WslDistribution = "ColdStopped-Ubuntu",
            Ext4MirrorPath = "/home/dev/.nightcodeforge/wks/10/clone",
            RepositoryPath = Path.Combine(_tempDir, "missing-host")
        };

        await manager.ResolveEffectiveBaseBranchAsync(posixWs, 1, "main");
        runnerMock.Verify(r => r.Run(It.Is<ProcessStartSpec>(s =>
            s.ArgumentList!.SequenceEqual(new[] { "-d", "ColdStopped-Ubuntu", "--", "test", "-d", "/home/dev/.nightcodeforge/wks/10/clone" }))), Times.Once);

        var uncWs = new Workspace
        {
            Id = 11,
            ExecutionMode = ExecutionMode.WslDirect,
            WslDistribution = "ColdStopped-Debian",
            Ext4MirrorPath = @"\\wsl.localhost\ColdStopped-Debian\home\dev\.nightcodeforge\wks\11\clone",
            RepositoryPath = Path.Combine(_tempDir, "missing-host")
        };

        await manager.ResolveEffectiveBaseBranchAsync(uncWs, 2, "main");
        runnerMock.Verify(r => r.Run(It.Is<ProcessStartSpec>(s =>
            s.ArgumentList!.SequenceEqual(new[] { "-d", "ColdStopped-Debian", "--", "test", "-d", "/home/dev/.nightcodeforge/wks/11/clone" }))), Times.Once);
    }

    private sealed class TestReloadableOptions
    {
        public string Flag { get; set; } = string.Empty;
    }

    private sealed class ReloadableMemoryConfigSource(IDictionary<string, string?> initialData) : IConfigurationSource
    {
        private ReloadableMemoryConfigProvider? _provider;

        public IConfigurationProvider Build(IConfigurationBuilder builder)
        {
            _provider = new ReloadableMemoryConfigProvider(initialData);
            return _provider;
        }

        public void Reload() => _provider?.TriggerReload();
    }

    private sealed class ReloadableMemoryConfigProvider(IDictionary<string, string?> data) : ConfigurationProvider
    {
        public override void Load()
        {
            Data = new Dictionary<string, string?>(data, StringComparer.OrdinalIgnoreCase);
        }

        public void TriggerReload()
        {
            Load();
            OnReload();
        }
    }
}
