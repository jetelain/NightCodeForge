using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Streaming;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Core.Workflow.Configuration;
using NightCodeForge.Core.Workflow.Stages;
using Xunit;

namespace NightCodeForge.Core.Tests;

public sealed class Step1196DotNetGatesAndCoverageTests : IDisposable
{
    private readonly List<string> _tempDirs = [];

    public void Dispose()
    {
        foreach (var dir in _tempDirs)
        {
            if (Directory.Exists(dir))
            {
                try { Directory.Delete(dir, recursive: true); } catch { }
            }
        }
    }

    private string CreateTempDir()
    {
        var path = Path.Combine(Path.GetTempPath(), $"ncf-step1196-core-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        _tempDirs.Add(path);
        return path;
    }

    private static IExecutionEnvironmentProvider CreateMockEnvProvider(
        Func<string, string, int?, CommandResult> onExecute,
        List<string>? recordedCommands = null)
    {
        var envMock = new Mock<IExecutionEnvironment>();
        envMock.SetupGet(e => e.Tier).Returns(ExecutionTier.BareHost);
        envMock.Setup(e => e.ExecuteAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<int?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((string cmd, string wd, int? timeout, IReadOnlyDictionary<string, string>? _, CancellationToken _) =>
            {
                recordedCommands?.Add(cmd);
                return onExecute(cmd, wd, timeout);
            });

        var providerMock = new Mock<IExecutionEnvironmentProvider>();
        providerMock.Setup(p => p.GetEnvironmentAsync(
                It.IsAny<Workspace>(),
                It.IsAny<SandboxSecurityTier>(),
                It.IsAny<int?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(envMock.Object);
        return providerMock.Object;
    }

    [Theory]
    [InlineData("dotnet test A.csproj && dotnet test B.csproj")]
    [InlineData("ASPNETCORE_ENVIRONMENT=Testing dotnet test")]
    [InlineData("./scripts/test.sh")]
    [InlineData("dotnet test -- --coverage --report-trx")]
    public void CodeStackPresets_ResolveConfig_PreservesDotNetCustomTestCommand_InsteadOfPresetCoverageFallback(string customTestCommand)
    {
        var repoDir = CreateTempDir();
        Directory.CreateDirectory(Path.Combine(repoDir, ".nightcodeforge"));
        File.WriteAllText(Path.Combine(repoDir, "App.slnx"), "");
        File.WriteAllText(
            Path.Combine(repoDir, ".nightcodeforge", "config.json"),
            JsonSerializer.Serialize(new { codeStack = "dotnet", testCommand = customTestCommand }));

        var resolvedFromConfig = CodeStackPresets.ResolveConfig(repoDir);
        Assert.Equal(customTestCommand, resolvedFromConfig.TestCommand);
        Assert.Equal(customTestCommand, resolvedFromConfig.CoverageCommand);

        var bagRepo = CreateTempDir();
        File.WriteAllText(Path.Combine(bagRepo, "App.slnx"), "");
        var bag = new PipelineDataBag();
        bag.Set(PipelineDataBagKeys.TestCommand, customTestCommand);
        var resolvedFromBag = CodeStackPresets.ResolveConfig(bagRepo, bag);
        Assert.Equal(customTestCommand, resolvedFromBag.CoverageCommand);
    }

    [Theory]
    [InlineData("node", "package.json", "npm test -- --ci", "npm test -- --coverage")]
    [InlineData("python", "pyproject.toml", "pytest -q", "pytest --cov")]
    [InlineData("rust", "Cargo.toml", "cargo test --lib", "cargo tarpaulin")]
    [InlineData("go", "go.mod", "go test ./pkg/...", "go test -coverprofile=coverage.out ./...")]
    public void CodeStackPresets_ResolveConfig_KeepsStackCoverageCommand_ForNonDotNetStacks(
        string stack,
        string markerFile,
        string testCommand,
        string expectedCoverageCommand)
    {
        var repoDir = CreateTempDir();
        File.WriteAllText(Path.Combine(repoDir, markerFile), "");
        Directory.CreateDirectory(Path.Combine(repoDir, ".nightcodeforge"));
        File.WriteAllText(
            Path.Combine(repoDir, ".nightcodeforge", "config.json"),
            JsonSerializer.Serialize(new { codeStack = stack, testCommand }));

        var resolved = CodeStackPresets.ResolveConfig(repoDir);
        Assert.Equal(testCommand, resolved.TestCommand);
        Assert.Equal(expectedCoverageCommand, resolved.CoverageCommand);
    }

    [Theory]
    [InlineData("dotnet test -- --coverage", true)]
    [InlineData("dotnet test -- --report-trx", true)]
    [InlineData("dotnet test -- --treenode-filter /MyNs/*", true)]
    [InlineData("dotnet test --coverage --report-trx", true)]
    [InlineData("dotnet test --coverage-output-format cobertura", true)]
    [InlineData("dotnet test --treenode-filter /MyNs/*", true)]
    [InlineData("dotnet test --filter-uid MyId", true)]
    [InlineData("dotnet test --filter-class MyClass", true)]
    [InlineData("dotnet test --filter-namespace MyNs", true)]
    [InlineData("dotnet test --filter-method MyMethod", true)]
    [InlineData("dotnet test --project App.Tests.csproj", true)]
    [InlineData("dotnet test --solution App.slnx", true)]
    [InlineData("dotnet test -- RunConfiguration.DisableAppDomain=true", false)]
    [InlineData("dotnet test App.sln --filter Category!=E2E -- MSTest.Settings=\"-v\"", false)]
    [InlineData("dotnet test App.sln --no-build", false)]
    public void DotNetCliCommandHelper_DistinguishesMtpFromVsTestRunSettings(string command, bool expectedIsMtp)
    {
        Assert.Equal(expectedIsMtp, DotNetCliCommandHelper.IsDotNetMtpTestCommand(command));

        var derived = DotNetCliCommandHelper.TryDeriveDotNetCoverageCommand(command, out var coverageCommand);
        if (expectedIsMtp)
        {
            Assert.False(derived);
            Assert.Equal(string.Empty, coverageCommand);
        }
        else
        {
            Assert.True(derived);
            Assert.Contains("--collect:\"XPlat Code Coverage\"", coverageCommand, StringComparison.Ordinal);
            Assert.Contains("--logger trx", coverageCommand, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task CoverletCoverageParser_AggregateCoverageAsync_DeduplicatesSharedAssemblyLines_AndIgnoresDuplicateMethodsNodes()
    {
        var tempDir = CreateTempDir();
        var startTime = DateTime.UtcNow;

        var projADir = Path.Combine(tempDir, "TestsA", "TestResults", "guidA");
        var projBDir = Path.Combine(tempDir, "TestsB", "TestResults", "guidB");
        Directory.CreateDirectory(projADir);
        Directory.CreateDirectory(projBDir);

        // Both reports cover Core.Service (2 lines) + their own classes, AND include Coverlet's duplicate <methods>/<method>/<lines>.
        // Core.Service: line 10 hit in A (not B), line 11 hit in B (not A) => union is 2/2 covered!
        // UniqueA: line 20 hit (1/1)
        // UniqueB: line 30 missed (0/1)
        // Total unique lines: 4, covered: 3 => 0.75 (naive summing would yield 2/6 = 0.333 or 3/6 = 0.50).
        const string reportA = """
            <?xml version="1.0" encoding="utf-8"?>
            <coverage line-rate="0.50" lines-covered="2" lines-valid="4">
              <packages>
                <package name="MyApp.Core" line-rate="0.50">
                  <classes>
                    <class name="MyApp.Core.Service" filename="src\Core\Service.cs" line-rate="0.50">
                      <methods>
                        <method name="Run" signature="()" line-rate="0.50">
                          <lines>
                            <line number="10" hits="1" />
                            <line number="11" hits="0" />
                          </lines>
                        </method>
                      </methods>
                      <lines>
                        <line number="10" hits="1" />
                        <line number="11" hits="0" />
                      </lines>
                    </class>
                  </classes>
                </package>
                <package name="MyApp.TestsA" line-rate="1.0">
                  <classes>
                    <class name="MyApp.TestsA.UniqueA" filename="src/A/UniqueA.cs" line-rate="1.0">
                      <lines>
                        <line number="20" hits="2" />
                      </lines>
                    </class>
                  </classes>
                </package>
              </packages>
            </coverage>
            """;

        const string reportB = """
            <?xml version="1.0" encoding="utf-8"?>
            <coverage line-rate="0.33" lines-covered="1" lines-valid="3">
              <packages>
                <package name="MyApp.Core" line-rate="0.50">
                  <classes>
                    <class name="MyApp.Core.Service" filename="src/Core/Service.cs" line-rate="0.50">
                      <methods>
                        <method name="Run" signature="()" line-rate="0.50">
                          <lines>
                            <line number="10" hits="0" />
                            <line number="11" hits="3" />
                          </lines>
                        </method>
                      </methods>
                      <lines>
                        <line number="10" hits="0" />
                        <line number="11" hits="3" />
                      </lines>
                    </class>
                  </classes>
                </package>
                <package name="MyApp.TestsB" line-rate="0.0">
                  <classes>
                    <class name="MyApp.TestsB.UniqueB" filename="src/B/UniqueB.cs" line-rate="0.0">
                      <methods>
                        <method name="Check" signature="()" line-rate="0.0">
                          <lines>
                            <line number="30" hits="0" />
                          </lines>
                        </method>
                      </methods>
                    </class>
                  </classes>
                </package>
              </packages>
            </coverage>
            """;

        await File.WriteAllTextAsync(Path.Combine(projADir, "coverage.cobertura.xml"), reportA);
        await File.WriteAllTextAsync(Path.Combine(projBDir, "coverage.cobertura.xml"), reportB);

        var rate = await CoverletCoverageParser.AggregateCoverageAsync(tempDir, startTime, string.Empty);
        Assert.NotNull(rate);
        Assert.Equal(0.75, rate!.Value, precision: 4);
    }

    [Fact]
    public async Task CoverletCoverageParser_And_TestDiagnosticsParser_ExcludeWorkspaceRelativeBin_WithoutExcludingRepoUnderBinParent()
    {
        var hostParentBin = Path.Combine(CreateTempDir(), "bin", "repo-root");
        var validResultsDir = Path.Combine(hostParentBin, "TestResults");
        var staleBinArtifactDir = Path.Combine(hostParentBin, "src", "App", "BIN", "Debug", "net10.0");
        var staleObjArtifactDir = Path.Combine(hostParentBin, "src", "App", "obj", "Debug");
        Directory.CreateDirectory(validResultsDir);
        Directory.CreateDirectory(staleBinArtifactDir);
        Directory.CreateDirectory(staleObjArtifactDir);

        var startTime = DateTime.UtcNow;

        // Valid coverage (80/100) and TRX (5 passed) under repo-root/TestResults
        await File.WriteAllTextAsync(
            Path.Combine(validResultsDir, "coverage.cobertura.xml"),
            """<coverage lines-covered="80" lines-valid="100" line-rate="0.80"><packages /></coverage>""");
        await File.WriteAllTextAsync(
            Path.Combine(validResultsDir, "valid.trx"),
            """
            <?xml version="1.0" encoding="utf-8"?>
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
              <ResultSummary outcome="Completed">
                <Counters total="5" executed="5" passed="5" failed="0" error="0" timeout="0" aborted="0" />
              </ResultSummary>
            </TestRun>
            """);

        // Fixture artifacts inside workspace /BIN/ and /obj/ must be ignored
        await File.WriteAllTextAsync(
            Path.Combine(staleBinArtifactDir, "coverage.cobertura.xml"),
            """<coverage lines-covered="0" lines-valid="1000" line-rate="0.00"><packages /></coverage>""");
        await File.WriteAllTextAsync(
            Path.Combine(staleBinArtifactDir, "fixture.trx"),
            """
            <?xml version="1.0" encoding="utf-8"?>
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
              <ResultSummary outcome="Failed">
                <Counters total="99" executed="99" passed="0" failed="99" error="0" timeout="0" aborted="0" />
              </ResultSummary>
            </TestRun>
            """);
        await File.WriteAllTextAsync(
            Path.Combine(staleObjArtifactDir, "coverage.cobertura.xml"),
            """<coverage lines-covered="0" lines-valid="500" line-rate="0.00"><packages /></coverage>""");

        var rate = await CoverletCoverageParser.AggregateCoverageAsync(hostParentBin, startTime, string.Empty);
        Assert.NotNull(rate);
        Assert.Equal(0.80, rate!.Value, precision: 3);

        var trx = TestDiagnosticsParser.ParseFreshTrxFiles(hostParentBin, startTime);
        Assert.NotNull(trx);
        Assert.Equal(5, trx!.Total);
        Assert.Equal(5, trx.Passed);
        Assert.Equal(0, trx.Failed);
    }

    [Fact]
    public async Task DeterministicSastStage_UsesResolveConfigRoot_ToPickUpHostRepoConfig_WhenWslWorkDirHasNoConfig()
    {
        var hostWorkDir = CreateTempDir();
        var hostRepoDir = CreateTempDir();
        Directory.CreateDirectory(Path.Combine(hostRepoDir, ".nightcodeforge"));
        await File.WriteAllTextAsync(
            Path.Combine(hostRepoDir, ".nightcodeforge", "config.json"),
            """{"sastCommand":"echo host-repo-sast"}""");

        const string wslWorkDir = "/home/agent/wks/1/task-1";
        const string wslRepoDir = "/mnt/c/repo";

        var resolver = new Mock<IWorkspacePathResolver> { CallBase = true };
        resolver.Setup(r => r.ToHostPath(wslWorkDir, It.IsAny<string?>())).Returns(hostWorkDir);
        resolver.Setup(r => r.ToHostPath(wslRepoDir, It.IsAny<string?>())).Returns(hostRepoDir);

        var recorded = new List<string>();
        var envProvider = CreateMockEnvProvider((_, _, _) => new CommandResult(0, "ok", string.Empty, TimeSpan.FromMilliseconds(5)), recorded);

        var settingsMock = new Mock<ISecuritySettingsService>();
        settingsMock
            .Setup(s => s.ResolveEffectiveSastOptions(It.IsAny<int?>(), It.IsAny<WorkspaceProjectConfig?>(), It.IsAny<DeterministicStageConfig?>(), It.IsAny<PipelineDataBag?>(), It.IsAny<string?>()))
            .Returns((int? _, WorkspaceProjectConfig? repoCfg, DeterministicStageConfig? stageCfg, PipelineDataBag? bag, string? cmdOverride) =>
                SecuritySastOptionsResolver.Resolve(new SecuritySastOptions(), null, repoCfg, stageCfg, bag, cmdOverride));

        var stage = new DeterministicSastStage(
            envProvider,
            new Mock<IDevSkimSastRunner>().Object,
            settingsMock.Object,
            resolver.Object,
            new Mock<IAgentActivityStreamer>().Object,
            NullLogger<DeterministicSastStage>.Instance);

        var ctx = new PipelineContext(
            new ForgeTask { Id = 1, WorkspaceId = 1 },
            new Workspace { Id = 1, RepositoryPath = wslRepoDir, WslDistribution = "Ubuntu" })
        {
            WorkingDirectory = wslWorkDir
        };

        var result = await stage.ExecuteAsync(ctx);
        Assert.True(result.IsSuccess);
        Assert.Single(recorded, "echo host-repo-sast");
    }

    [Fact]
    public async Task WorkflowStageRegistry_HonorsNullableDeterministicStageConfigCommand_WithoutShadowingConfigJson()
    {
        var repoDir = CreateTempDir();
        Directory.CreateDirectory(Path.Combine(repoDir, ".nightcodeforge"));
        await File.WriteAllTextAsync(
            Path.Combine(repoDir, ".nightcodeforge", "config.json"),
            """
            {
              "codeStack": "dotnet",
              "buildCommand": "dotnet build RepoConfig.sln",
              "testCommand": "dotnet test RepoConfig.sln && echo done"
            }
            """);

        var recorded = new List<string>();
        var envProvider = CreateMockEnvProvider(
            (cmd, _, _) => new CommandResult(0, cmd.Contains("test", StringComparison.Ordinal) ? "Passed: 2, Failed: 0, Total: 2" : "Build succeeded.", string.Empty, TimeSpan.FromMilliseconds(5)),
            recorded);
        var pathResolver = new Mock<IWorkspacePathResolver> { CallBase = true }.Object;

        var sp = new SimpleServiceProvider();
        sp.Add(envProvider);
        sp.Add(pathResolver);
        sp.Add(new Mock<IBackgroundTaskRunner>().Object);

        var registry = new WorkflowStageRegistry();
        var factory = new WorkflowStageFactory(registry, sp);
        var ws = new Workspace { Id = 1, RepositoryPath = repoDir };
        var task = new ForgeTask { Id = 1, WorkspaceId = 1 };

        // 1. Unconfigured stages (null Command) fall through to config.json
        var buildFromConfig = factory.CreateStage(new StageDefinition
        {
            StageId = "build-default",
            DisplayName = "Build",
            QueueTier = StageQueueTier.Implementation,
            CsharpImplementationType = StageImplementationTypes.DeterministicBuild,
            ConfigurationJson = "{}"
        });
        await buildFromConfig.ExecuteAsync(new PipelineContext(task, ws));

        var testFromConfig = factory.CreateStage(new StageDefinition
        {
            StageId = "test-default",
            DisplayName = "Test",
            QueueTier = StageQueueTier.Implementation,
            CsharpImplementationType = StageImplementationTypes.DeterministicTest,
            ConfigurationJson = "{}"
        });
        await testFromConfig.ExecuteAsync(new PipelineContext(task, ws));

        var covFromConfig = factory.CreateStage(new StageDefinition
        {
            StageId = "cov-default",
            DisplayName = "Coverage",
            QueueTier = StageQueueTier.Implementation,
            CsharpImplementationType = StageImplementationTypes.DeterministicTestWithCoverage,
            ConfigurationJson = "{}"
        });
        await covFromConfig.ExecuteAsync(new PipelineContext(task, ws));

        Assert.Equal("dotnet build RepoConfig.sln", recorded[0]);
        Assert.Equal("dotnet test RepoConfig.sln && echo done", recorded[1]);
        Assert.Equal("dotnet test RepoConfig.sln && echo done", recorded[2]);

        // 2. Non-null DeterministicStageConfig.Command overrides config.json
        recorded.Clear();
        var buildOverride = factory.CreateStage(new StageDefinition
        {
            StageId = "build-override",
            DisplayName = "Build",
            QueueTier = StageQueueTier.Implementation,
            CsharpImplementationType = StageImplementationTypes.DeterministicBuild,
            ConfigurationJson = """{"command":"dotnet build Override.sln"}"""
        });
        await buildOverride.ExecuteAsync(new PipelineContext(task, ws));

        var testOverride = factory.CreateStage(new StageDefinition
        {
            StageId = "test-override",
            DisplayName = "Test",
            QueueTier = StageQueueTier.Implementation,
            CsharpImplementationType = StageImplementationTypes.DeterministicTest,
            ConfigurationJson = """{"command":"dotnet test Override.sln"}"""
        });
        await testOverride.ExecuteAsync(new PipelineContext(task, ws));

        var covOverride = factory.CreateStage(new StageDefinition
        {
            StageId = "cov-override",
            DisplayName = "Coverage",
            QueueTier = StageQueueTier.Implementation,
            CsharpImplementationType = StageImplementationTypes.DeterministicTestWithCoverage,
            ConfigurationJson = """{"command":"dotnet test OverrideCov.sln -- --coverage"}"""
        });
        await covOverride.ExecuteAsync(new PipelineContext(task, ws));

        Assert.Equal("dotnet build Override.sln", recorded[0]);
        Assert.Equal("dotnet test Override.sln", recorded[1]);
        Assert.Equal("dotnet test OverrideCov.sln -- --coverage", recorded[2]);
    }

    [Fact]
    public void CodeStackPresets_ApplyDotNetSolutionTarget_TargetsSingleNestedProject_AndSkipsAmbiguousMultiProjectRepos()
    {
        // 1. Single nested .csproj (2 levels deep), no root solutions/projects, no nested solutions -> targets it
        var singleNestedProjRoot = CreateTempDir();
        var nestedDir = Path.Combine(singleNestedProjRoot, "src", "MyApp");
        Directory.CreateDirectory(nestedDir);
        File.WriteAllText(Path.Combine(nestedDir, "MyApp.csproj"), "<Project />");

        var singlePreset = CodeStackPresets.Detect(singleNestedProjRoot);
        Assert.NotNull(singlePreset);
        Assert.Equal("dotnet build src/MyApp/MyApp.csproj --no-incremental", singlePreset!.BuildCommand);
        Assert.Equal("dotnet test src/MyApp/MyApp.csproj --no-build", singlePreset.TestCommand);
        Assert.Equal("dotnet format src/MyApp/MyApp.csproj", singlePreset.FormatCommand);
        Assert.Equal("dotnet test src/MyApp/MyApp.csproj --no-build --collect:\"XPlat Code Coverage\" --logger trx", singlePreset.CoverageCommand);

        // 2. Multiple nested .csproj files and no .sln -> leaves untouched (does not guess)
        var multiNestedProjRoot = CreateTempDir();
        Directory.CreateDirectory(Path.Combine(multiNestedProjRoot, "src", "App"));
        Directory.CreateDirectory(Path.Combine(multiNestedProjRoot, "tests", "App.Tests"));
        File.WriteAllText(Path.Combine(multiNestedProjRoot, "src", "App", "App.csproj"), "<Project />");
        File.WriteAllText(Path.Combine(multiNestedProjRoot, "tests", "App.Tests", "App.Tests.csproj"), "<Project />");

        var discovery = CodeStackPresets.DiscoverDotNetSolutions(multiNestedProjRoot);
        Assert.Empty(discovery.RootSolutions);
        Assert.Empty(discovery.RootProjects);
        Assert.Empty(discovery.NestedSolutions);
        Assert.Equal(2, discovery.NestedProjects.Count);

        var multiPreset = CodeStackPresets.Detect(multiNestedProjRoot);
        Assert.NotNull(multiPreset);
        Assert.Equal(CodeStackPresets.DotNet.BuildCommand, multiPreset!.BuildCommand);

        // 3. Single nested .fsproj (1 level deep) with no root solution/project and no nested solution -> targets it
        var singleFsProjRoot = CreateTempDir();
        Directory.CreateDirectory(Path.Combine(singleFsProjRoot, "App"));
        File.WriteAllText(Path.Combine(singleFsProjRoot, "App", "App.fsproj"), "<Project />");
        var fsPreset = CodeStackPresets.Detect(singleFsProjRoot);
        Assert.NotNull(fsPreset);
        Assert.Equal("dotnet build App/App.fsproj --no-incremental", fsPreset!.BuildCommand);

        // 4. Root .csproj present alongside a nested .csproj -> leaves untouched (does not target nested project)
        var rootProjRepo = CreateTempDir();
        File.WriteAllText(Path.Combine(rootProjRepo, "Root.csproj"), "<Project />");
        Directory.CreateDirectory(Path.Combine(rootProjRepo, "tools", "Helper"));
        File.WriteAllText(Path.Combine(rootProjRepo, "tools", "Helper", "Helper.csproj"), "<Project />");
        var rootProjPreset = CodeStackPresets.Detect(rootProjRepo);
        Assert.NotNull(rootProjPreset);
        Assert.Equal(CodeStackPresets.DotNet.BuildCommand, rootProjPreset!.BuildCommand);
    }

    private sealed class SimpleServiceProvider : IServiceProvider
    {
        private readonly Dictionary<Type, object> _services = [];
        public void Add<T>(T service) where T : notnull => _services[typeof(T)] = service;
        public object? GetService(Type serviceType) => _services.TryGetValue(serviceType, out var s) ? s : null;
    }
}
