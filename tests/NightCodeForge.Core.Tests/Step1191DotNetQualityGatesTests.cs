using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Streaming;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Core.Workflow.Configuration;
using NightCodeForge.Core.Workflow.Stages;
using Xunit;

namespace NightCodeForge.Core.Tests;

public sealed class Step1191DotNetQualityGatesTests : IDisposable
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
        var path = Path.Combine(Path.GetTempPath(), $"ncf-step1191-core-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        _tempDirs.Add(path);
        return path;
    }

    private static IExecutionEnvironmentProvider CreateMockEnvProvider(
        Func<string, string, int?, CommandResult> onExecute,
        List<(string Command, string WorkDir, int? TimeoutSeconds)>? recordedCalls = null)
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
                recordedCalls?.Add((cmd, wd, timeout));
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

    private static IWorkspacePathResolver CreateTranslatingPathResolver(string wslWorkDir, string hostWorkDir, string? wslRepo = null, string? hostRepo = null)
    {
        var resolver = new Mock<IWorkspacePathResolver> { CallBase = true };
        resolver.Setup(r => r.ToHostPath(It.IsAny<string>(), It.IsAny<string?>()))
            .Returns((string p, string? _) =>
            {
                if (string.Equals(p, wslWorkDir, StringComparison.Ordinal)) return hostWorkDir;
                if (wslRepo != null && hostRepo != null && string.Equals(p, wslRepo, StringComparison.Ordinal)) return hostRepo;
                return p;
            });
        return resolver.Object;
    }

    [Fact]
    public async Task DeterministicTestStage_TranslatesWslWorkDirToHostPath_ForTrxAndCoverageParsing()
    {
        var hostWorkDir = CreateTempDir();
        var resultsDir = Path.Combine(hostWorkDir, "TestResults");
        Directory.CreateDirectory(resultsDir);

        await File.WriteAllTextAsync(
            Path.Combine(resultsDir, "run.trx"),
            """
            <?xml version="1.0" encoding="utf-8"?>
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
              <ResultSummary outcome="Completed">
                <Counters total="12" executed="12" passed="11" failed="1" error="0" timeout="0" aborted="0" />
              </ResultSummary>
              <Results>
                <UnitTestResult testName="FailingSpec" outcome="Failed" />
              </Results>
            </TestRun>
            """);

        await File.WriteAllTextAsync(
            Path.Combine(resultsDir, "coverage.cobertura.xml"),
            """
            <?xml version="1.0" encoding="utf-8"?>
            <coverage lines-covered="75" lines-valid="100" line-rate="0.75" version="1.9" timestamp="1700000000">
              <packages />
            </coverage>
            """);

        const string wslWorkDir = "/home/agent/.nightcodeforge/wks/1/task-42";
        var pathResolver = CreateTranslatingPathResolver(wslWorkDir, hostWorkDir);
        var envProvider = CreateMockEnvProvider((_, _, _) => new CommandResult(1, "Run completed", string.Empty, TimeSpan.FromMilliseconds(50)));

        var stage = new DeterministicTestStage(envProvider, pathResolver, NullLogger<DeterministicTestStage>.Instance)
        {
            CollectCoverage = true
        };

        var workspace = new Workspace { Id = 1, Name = "Repo", RepositoryPath = @"C:\repo", WslDistribution = "Ubuntu" };
        var task = new ForgeTask { Id = 42, WorkspaceId = 1 };
        var ctx = new PipelineContext(task, workspace) { WorkingDirectory = wslWorkDir };

        var result = await stage.ExecuteAsync(ctx);

        Assert.False(result.IsSuccess);
        Assert.Equal(12, ctx.DataBag.Get<int>(PipelineDataBagKeys.TestsCurrentTotal));
        Assert.Equal(11, ctx.DataBag.Get<int>(PipelineDataBagKeys.TestsCurrentPassed));
        Assert.Equal(1, ctx.DataBag.Get<int>(PipelineDataBagKeys.TestsCurrentFailed));
        Assert.Equal(0.75, ctx.DataBag.Get<double>(PipelineDataBagKeys.CoverageCurrentLineRate), precision: 3);
    }

    [Fact]
    public async Task DeterministicTestWithCoverageGate_TranslatesWslWorkDirToHostPath_WhenRunningSuite()
    {
        var hostWorkDir = CreateTempDir();
        var resultsDir = Path.Combine(hostWorkDir, "TestResults");
        Directory.CreateDirectory(resultsDir);

        await File.WriteAllTextAsync(
            Path.Combine(resultsDir, "suite.trx"),
            """
            <?xml version="1.0" encoding="utf-8"?>
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
              <ResultSummary outcome="Completed">
                <Counters total="8" executed="8" passed="8" failed="0" error="0" timeout="0" aborted="0" />
              </ResultSummary>
            </TestRun>
            """);

        await File.WriteAllTextAsync(
            Path.Combine(resultsDir, "coverage.cobertura.xml"),
            """
            <?xml version="1.0" encoding="utf-8"?>
            <coverage lines-covered="90" lines-valid="100" line-rate="0.90" version="1.9" timestamp="1700000000">
              <packages />
            </coverage>
            """);

        const string wslWorkDir = "/home/agent/.nightcodeforge/wks/5/task-99";
        var pathResolver = CreateTranslatingPathResolver(wslWorkDir, hostWorkDir);
        var envProvider = CreateMockEnvProvider((_, _, _) => new CommandResult(0, string.Empty, string.Empty, TimeSpan.FromMilliseconds(25)));

        var gate = new DeterministicTestWithCoverageGate(envProvider, pathResolver, NullLogger<DeterministicTestWithCoverageGate>.Instance);
        var workspace = new Workspace { Id = 5, Name = "Repo", RepositoryPath = @"C:\repo", WslDistribution = "Ubuntu" };
        var task = new ForgeTask { Id = 99, WorkspaceId = 5 };
        var ctx = new PipelineContext(task, workspace) { WorkingDirectory = wslWorkDir };

        var result = await gate.ExecuteAsync(ctx);

        Assert.True(result.IsSuccess);
        Assert.Equal(8, ctx.DataBag.Get<int>(PipelineDataBagKeys.TestsCurrentTotal));
        Assert.Equal(0.90, ctx.DataBag.Get<double>(PipelineDataBagKeys.CoverageCurrentLineRate), precision: 3);
    }

    [Fact]
    public void CodeStackPresets_ResolveConfig_DerivesCoverageCommandFromCustomDotNetTest_BeforePresetFallback()
    {
        var repoDir = CreateTempDir();
        Directory.CreateDirectory(Path.Combine(repoDir, ".nightcodeforge"));
        File.WriteAllText(Path.Combine(repoDir, "App.slnx"), "");
        File.WriteAllText(
            Path.Combine(repoDir, ".nightcodeforge", "config.json"),
            """
            {
              "stack": "dotnet",
              "testCommand": "dotnet test App.slnx --filter Category!=E2E --logger trx"
            }
            """);

        var resolved = CodeStackPresets.ResolveConfig(repoDir);

        Assert.NotNull(resolved.CoverageCommand);
        Assert.Equal(
            "dotnet test App.slnx --filter Category!=E2E --logger trx --collect:\"XPlat Code Coverage\"",
            resolved.CoverageCommand);
    }

    [Fact]
    public void CodeStackPresets_ResolveConfig_DerivesCoverageCommandBeforeDoubleDashSeparator_FromDataBag()
    {
        var repoDir = CreateTempDir();
        File.WriteAllText(Path.Combine(repoDir, "App.slnx"), "");

        var bag = new PipelineDataBag();
        bag.Set(PipelineDataBagKeys.TestCommand, "dotnet test --filter Category!=Slow -- DataCollectionRunSettings.DataCollectors.DataCollector.Configuration.Format=cobertura");

        var resolved = CodeStackPresets.ResolveConfig(repoDir, bag);

        Assert.NotNull(resolved.CoverageCommand);
        var idxCollect = resolved.CoverageCommand!.IndexOf("--collect:\"XPlat Code Coverage\"", StringComparison.Ordinal);
        var idxLogger = resolved.CoverageCommand.IndexOf("--logger trx", StringComparison.Ordinal);
        var idxSep = resolved.CoverageCommand.IndexOf(" -- ", StringComparison.Ordinal);
        Assert.True(idxCollect > 0 && idxLogger > 0 && idxSep > idxLogger, resolved.CoverageCommand);
    }

    [Fact]
    public void CodeStackPresets_ResolveConfig_DoesNotMutateCoverageCommand_ForNonDotNetStacks()
    {
        var repoDir = CreateTempDir();
        File.WriteAllText(Path.Combine(repoDir, "package.json"), "{}");
        Directory.CreateDirectory(Path.Combine(repoDir, ".nightcodeforge"));
        File.WriteAllText(
            Path.Combine(repoDir, ".nightcodeforge", "config.json"),
            """
            {
              "codeStack": "node",
              "testCommand": "npm test -- --ci"
            }
            """);

        var resolved = CodeStackPresets.ResolveConfig(repoDir);

        Assert.Equal(CodeStackPresets.Node.CoverageCommand, resolved.CoverageCommand);
    }

    [Fact]
    public void CodeStackPresets_Detect_AutoTargetsSingleNestedSolution_AndDetectsMultipleSolutions()
    {
        var singleRoot = CreateTempDir();
        var subDir = Path.Combine(singleRoot, "src");
        Directory.CreateDirectory(subDir);
        File.WriteAllText(Path.Combine(subDir, "My App.slnx"), "");

        var preset = CodeStackPresets.Detect(singleRoot);
        Assert.NotNull(preset);
        Assert.Equal("dotnet", preset!.Name);
        Assert.Contains("\"src/My App.slnx\"", preset.BuildCommand, StringComparison.Ordinal);
        Assert.Contains("\"src/My App.slnx\"", preset.TestCommand, StringComparison.Ordinal);
        Assert.Contains("\"src/My App.slnx\"", preset.CoverageCommand, StringComparison.Ordinal);
        Assert.Contains("\"src/My App.slnx\"", preset.FormatCommand, StringComparison.Ordinal);

        var multiRoot = CreateTempDir();
        Directory.CreateDirectory(Path.Combine(multiRoot, "a"));
        Directory.CreateDirectory(Path.Combine(multiRoot, "b"));
        File.WriteAllText(Path.Combine(multiRoot, "a", "One.sln"), "");
        File.WriteAllText(Path.Combine(multiRoot, "b", "Two.slnx"), "");

        var discovery = CodeStackPresets.DiscoverDotNetSolutions(multiRoot);
        Assert.Empty(discovery.RootSolutions);
        Assert.Equal(2, discovery.NestedSolutions.Count);

        var multiPreset = CodeStackPresets.Detect(multiRoot);
        Assert.NotNull(multiPreset);
        Assert.Equal("dotnet", multiPreset!.Name);
        Assert.Equal(CodeStackPresets.DotNet.BuildCommand, multiPreset.BuildCommand);
    }

    [Fact]
    public async Task DeterministicStages_PreferActiveWorktreeConfigOverBaseRepoConfig()
    {
        var repoDir = CreateTempDir();
        var worktreeDir = CreateTempDir();

        Directory.CreateDirectory(Path.Combine(repoDir, ".nightcodeforge"));
        File.WriteAllText(
            Path.Combine(repoDir, ".nightcodeforge", "config.json"),
            """
            {
              "stack": "dotnet",
              "buildCommand": "dotnet build BaseRepo.sln",
              "testCommand": "dotnet test BaseRepo.sln",
              "formatCommand": "dotnet format BaseRepo.sln --no-restore --include Base.cs"
            }
            """);

        Directory.CreateDirectory(Path.Combine(worktreeDir, ".nightcodeforge"));
        File.WriteAllText(
            Path.Combine(worktreeDir, ".nightcodeforge", "config.json"),
            """
            {
              "stack": "dotnet",
              "buildCommand": "dotnet build WorktreeRepo.sln",
              "testCommand": "dotnet test WorktreeRepo.sln",
              "formatCommand": "dotnet format WorktreeRepo.sln --no-restore --include Worktree.cs"
            }
            """);

        var recorded = new List<(string Command, string WorkDir, int? TimeoutSeconds)>();
        var envProvider = CreateMockEnvProvider(
            (cmd, _, _) => new CommandResult(0, cmd.Contains("test", StringComparison.Ordinal) ? "Passed: 1, Failed: 0, Total: 1" : "Build succeeded.", string.Empty, TimeSpan.FromMilliseconds(10)),
            recorded);
        var pathResolver = new Mock<IWorkspacePathResolver> { CallBase = true }.Object;
        var ws = new Workspace { Id = 10, Name = "Repo", RepositoryPath = repoDir };
        var task = new ForgeTask { Id = 55, WorkspaceId = 10 };

        PipelineContext NewContext() => new(task, ws) { WorkingDirectory = worktreeDir };

        var buildStage = new DeterministicBuildStage(envProvider, pathResolver, null, new Mock<IBackgroundTaskRunner>().Object, NullLogger<DeterministicBuildStage>.Instance);
        await buildStage.ExecuteAsync(NewContext());

        var testStage = new DeterministicTestStage(envProvider, pathResolver, NullLogger<DeterministicTestStage>.Instance);
        await testStage.ExecuteAsync(NewContext());

        var formatStage = new DeterministicFormatStage(envProvider, pathResolver, NullLogger<DeterministicFormatStage>.Instance);
        await formatStage.ExecuteAsync(NewContext());

        Assert.Contains(recorded, c => c.Command == "dotnet build WorktreeRepo.sln");
        Assert.Contains(recorded, c => c.Command == "dotnet test WorktreeRepo.sln");
        Assert.Contains(recorded, c => c.Command == "dotnet format WorktreeRepo.sln --no-restore --include Worktree.cs");

        var repoMock = new Mock<ITaskRepository>();
        repoMock.Setup(r => r.AddConversationTurnAsync(
                It.IsAny<int>(),
                It.IsAny<StageTurnRole>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<long?>(),
                It.IsAny<bool>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConversationTurn());

        var services = new ServiceCollection()
            .AddSingleton(envProvider)
            .AddSingleton(pathResolver)
            .AddSingleton(new Mock<IBackgroundTaskRunner>().Object)
            .AddSingleton(new Mock<IAgentActivityStreamer>().Object)
            .AddSingleton(repoMock.Object)
            .AddSingleton<Microsoft.Extensions.Logging.ILogger<CompositeDeterministicStage>>(NullLogger<CompositeDeterministicStage>.Instance)
            .AddSingleton<IWorkspaceRepository>(new InMemoryWorkspaceRepository())
            .BuildServiceProvider();
        var registry = new WorkflowStageRegistry();
        var composite = new CompositeDeterministicStage(
            StandardStageIds.PostImplementationGates,
            "Gates",
            new DeterministicStageConfig { ExtraParameters = new Dictionary<string, string> { ["Stages"] = "build" } },
            services,
            registry,
            pathResolver);

        recorded.Clear();
        await composite.ExecuteAsync(NewContext());
        Assert.Contains(recorded, c => c.Command == "dotnet build WorktreeRepo.sln");
    }

    [Fact]
    public void DeterministicBuildStage_Constructors_KeepAtMost10Params_AndRequireIWorkspacePathResolver()
    {
        var ctors = typeof(DeterministicBuildStage).GetConstructors(BindingFlags.Public | BindingFlags.Instance);
        Assert.NotEmpty(ctors);

        foreach (var ctor in ctors)
        {
            var parameters = ctor.GetParameters();
            Assert.True(parameters.Length <= 10, $"Constructor has {parameters.Length} params (> 10).");
            var resolverParam = parameters.SingleOrDefault(p => p.ParameterType == typeof(IWorkspacePathResolver));
            Assert.NotNull(resolverParam);
            Assert.False(resolverParam!.HasDefaultValue, "IWorkspacePathResolver must not be optional.");
        }
    }

    [Fact]
    public void DeterministicBuildStage_ParsesWarningsWithoutSummaryDuplicate_AndDeduplicatesErrorsIncludingMsbCodes()
    {
        const string msbuildOutput =
            "src/Program.cs(12,5): warning CS0168: The variable 'x' is declared but never used [src/App.csproj]\n" +
            "  1 Warning(s)\n" +
            "MSBUILD : error MSB1003: Specify a project or solution file. The current working directory does not contain a project or solution file.\n" +
            "MSBUILD : error MSB1011: Specify which project or solution file to use because this folder contains more than one project or solution file.\n" +
            "src/Foo.cs(3,1): error CS1002: ; expected [src/App.csproj]\n" +
            "src/Foo.cs(3,1): error CS1002: ; expected [src/App.csproj]\n";

        var warnings = DeterministicBuildStage.ParseBuildWarnings(msbuildOutput);
        Assert.Single(warnings);
        Assert.Contains("CS0168", warnings[0], StringComparison.Ordinal);

        var errors = DeterministicBuildStage.ParseBuildErrors(msbuildOutput);
        Assert.Equal(3, errors.Count);
        Assert.Contains(errors, e => e.Contains("MSB1003", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("MSB1011", StringComparison.Ordinal));
        Assert.Single(errors, e => e.Contains("CS1002", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DeterministicFormatStage_EnforcesTimeoutFloor_ScopesChangedFiles_AndSkipsWhenClean()
    {
        var repoDir = CreateTempDir();
        Directory.CreateDirectory(Path.Combine(repoDir, "src"));
        await File.WriteAllTextAsync(Path.Combine(repoDir, "src", "My File.cs"), "// spaced");
        await File.WriteAllTextAsync(Path.Combine(repoDir, "src", "Added.cs"), "// added");
        await File.WriteAllTextAsync(Path.Combine(repoDir, "README.md"), "# readme");
        var recorded = new List<(string Command, string WorkDir, int? TimeoutSeconds)>();
        bool cleanGitMode = false;

        var envProvider = CreateMockEnvProvider((cmd, _, _) =>
        {
            if (cmd.StartsWith("git rev-parse", StringComparison.Ordinal))
            {
                return new CommandResult(0, "true\n", string.Empty, TimeSpan.FromMilliseconds(2));
            }
            if (cmd.StartsWith("git -c core.quotepath=false diff", StringComparison.Ordinal))
            {
                return new CommandResult(
                    0,
                    cleanGitMode ? "docs/guide.md\n" : "src/My File.cs\nREADME.md\n",
                    string.Empty,
                    TimeSpan.FromMilliseconds(2));
            }
            if (cmd.StartsWith("git -c core.quotepath=false ls-files", StringComparison.Ordinal))
            {
                return new CommandResult(
                    0,
                    cleanGitMode ? string.Empty : "src/Added.cs\n",
                    string.Empty,
                    TimeSpan.FromMilliseconds(2));
            }
            return new CommandResult(0, string.Empty, string.Empty, TimeSpan.FromMilliseconds(10));
        }, recorded);
        var pathResolver = new Mock<IWorkspacePathResolver> { CallBase = true }.Object;
        var ws1 = new Workspace { Id = 1, Name = "Repo", RepositoryPath = repoDir, BuildTimeoutSeconds = 30 };

        var stage = new DeterministicFormatStage(envProvider, pathResolver, NullLogger<DeterministicFormatStage>.Instance);

        // Run 1: BuildTimeoutSeconds=30 (below 120s floor), git repo with spaces + non-cs file
        var ctx1 = new PipelineContext(new ForgeTask { Id = 1, WorkspaceId = 1 }, ws1) { WorkingDirectory = repoDir };
        var res1 = await stage.ExecuteAsync(ctx1);
        Assert.True(res1.IsSuccess);
        var formatCall1 = recorded.Last();
        Assert.Equal(WorkflowDefaults.DefaultFormatTimeoutSeconds, formatCall1.TimeoutSeconds);
        Assert.True(formatCall1.TimeoutSeconds >= 120);
        Assert.Contains("--no-restore", formatCall1.Command, StringComparison.Ordinal);
        Assert.Contains("--include src/Added.cs \"src/My File.cs\"", formatCall1.Command, StringComparison.Ordinal);
        Assert.DoesNotContain("README.md", formatCall1.Command, StringComparison.Ordinal);

        // Run 2: git repo with 0 changed .cs/.vb files -> skip dotnet format
        cleanGitMode = true;
        recorded.Clear();
        var ws2 = new Workspace { Id = 2, Name = "Repo", RepositoryPath = repoDir, BuildTimeoutSeconds = 240 };
        var ctx2 = new PipelineContext(new ForgeTask { Id = 2, WorkspaceId = 2 }, ws2) { WorkingDirectory = repoDir };
        var res2 = await stage.ExecuteAsync(ctx2);
        Assert.True(res2.IsSuccess);
        Assert.DoesNotContain(recorded, c => c.Command.StartsWith("dotnet format", StringComparison.OrdinalIgnoreCase));

        // Run 3: command already specifies --include -> do not mutate and honor BuildTimeoutSeconds=240
        recorded.Clear();
        var ctx3 = new PipelineContext(new ForgeTask { Id = 3, WorkspaceId = 2 }, ws2) { WorkingDirectory = repoDir };
        ctx3.DataBag.Set(PipelineDataBagKeys.FormatCommand, "dotnet format MyApp.sln --include src/OnlyThis.cs");
        var res3 = await stage.ExecuteAsync(ctx3);
        Assert.True(res3.IsSuccess);
        Assert.Single(recorded);
        Assert.Equal("dotnet format MyApp.sln --include src/OnlyThis.cs", recorded[0].Command);
        Assert.Equal(240, recorded[0].TimeoutSeconds);
    }

    [Fact]
    public void StandardWorkflowDefinitions_PostImplementationGates_UsesRequiredStageOrder()
    {
        var def = StandardWorkflowDefinitions.CreateStandard3AgentWorkflow();
        var postImpl = def.Stages.Single(s => s.StageId == StandardStageIds.PostImplementationGates);

        var config = System.Text.Json.JsonSerializer.Deserialize<DeterministicStageConfig>(postImpl.ConfigurationJson);
        Assert.NotNull(config);
        Assert.True(config!.ExtraParameters.TryGetValue("Stages", out var stages));
        Assert.Equal("build,test-with-coverage,format,sast", stages);
    }

    [Fact]
    public void CodeStackPresets_ResolveConfig_AutoTargetsSingleNestedSolution_WithoutAndWithMinimalConfig()
    {
        var repoNoConfig = CreateTempDir();
        Directory.CreateDirectory(Path.Combine(repoNoConfig, "src"));
        File.WriteAllText(Path.Combine(repoNoConfig, "src", "Nested.slnx"), "");

        var resolvedNoConfig = CodeStackPresets.ResolveConfig(repoNoConfig);
        Assert.Contains("src/Nested.slnx", resolvedNoConfig.BuildCommand, StringComparison.Ordinal);
        Assert.Contains("src/Nested.slnx", resolvedNoConfig.TestCommand, StringComparison.Ordinal);
        Assert.Contains("src/Nested.slnx", resolvedNoConfig.FormatCommand, StringComparison.Ordinal);
        Assert.Contains("src/Nested.slnx", resolvedNoConfig.CoverageCommand, StringComparison.Ordinal);

        var repoMinimalConfig = CreateTempDir();
        Directory.CreateDirectory(Path.Combine(repoMinimalConfig, "sub"));
        File.WriteAllText(Path.Combine(repoMinimalConfig, "sub", "App.sln"), "");
        Directory.CreateDirectory(Path.Combine(repoMinimalConfig, ".nightcodeforge"));
        File.WriteAllText(
            Path.Combine(repoMinimalConfig, ".nightcodeforge", "config.json"),
            """{"codeStack":"dotnet"}""");

        var resolvedMinimal = CodeStackPresets.ResolveConfig(repoMinimalConfig);
        Assert.Contains("sub/App.sln", resolvedMinimal.BuildCommand, StringComparison.Ordinal);
        Assert.Contains("sub/App.sln", resolvedMinimal.TestCommand, StringComparison.Ordinal);
        Assert.Contains("sub/App.sln", resolvedMinimal.FormatCommand, StringComparison.Ordinal);
        Assert.Contains("sub/App.sln", resolvedMinimal.CoverageCommand, StringComparison.Ordinal);
    }

    [Fact]
    public void DotNetCliCommandHelper_ContainsOptionBeforeSeparator_IgnoresQuotedValues_AndFormatPathArgumentQuotesShellChars()
    {
        Assert.False(DotNetCliCommandHelper.ContainsOptionBeforeSeparator("dotnet test --filter \" --nologo \"", "--nologo"));
        Assert.False(DotNetCliCommandHelper.ContainsOptionBeforeSeparator("dotnet test -- --nologo", "--nologo"));
        Assert.True(DotNetCliCommandHelper.ContainsOptionBeforeSeparator("dotnet test --nologo", "--nologo"));
        Assert.True(DotNetCliCommandHelper.ContainsOptionBeforeSeparator("dotnet test --filter=Category!=E2E", "--filter"));
        Assert.True(DotNetCliCommandHelper.ContainsOptionBeforeSeparator("dotnet test --collect:\"XPlat Code Coverage\"", "--collect"));

        Assert.Equal("\"src/Models/Foo(1).cs\"", DotNetCliCommandHelper.FormatPathArgument(@"src\Models\Foo(1).cs"));
        Assert.Equal("\"src/Models/Foo'1'.cs\"", DotNetCliCommandHelper.FormatPathArgument("src/Models/Foo'1'.cs"));
        Assert.Equal("\"src/My File.cs\"", DotNetCliCommandHelper.FormatPathArgument("src/My File.cs"));
        Assert.Equal("src/Added.cs", DotNetCliCommandHelper.FormatPathArgument("src/Added.cs"));
    }

    [Fact]
    public void DeterministicBuildStage_AvoidsDoubleCountInTrailingSummary_IgnoresProse_AndHandlesMultiBuildBlocks()
    {
        const string singleBuildWithSummary =
            "src/Program.cs(12,5): warning CS0168: The variable 'x' is declared but never used [src/App.csproj]\n" +
            "Warning level: 4\n" +
            "Error handling: retrying\n" +
            "file.ts(10,5): warning no-unused-vars: unused 'z'\n" +
            "\n" +
            "Build succeeded.\n" +
            "\n" +
            "src/Program.cs(12,5): warning CS0168: The variable 'x' is declared but never used [src/App.csproj]\n" +
            "    1 Warning(s)\n" +
            "    0 Error(s)\n" +
            "Time Elapsed 00:00:01.10\n";

        var singleWarnings = DeterministicBuildStage.ParseBuildWarnings(singleBuildWithSummary);
        Assert.Equal(2, singleWarnings.Count);
        Assert.Single(singleWarnings, w => w.Contains("CS0168", StringComparison.Ordinal));
        Assert.Single(singleWarnings, w => w.Contains("no-unused-vars", StringComparison.Ordinal));
        Assert.Empty(DeterministicBuildStage.ParseBuildErrors(singleBuildWithSummary));

        const string multiBuildOutput =
            "src/A.cs(1,1): warning CS0168: unused a [src/A.csproj]\n" +
            "Build succeeded.\n" +
            "src/A.cs(1,1): warning CS0168: unused a [src/A.csproj]\n" +
            "    1 Warning(s)\n" +
            "    0 Error(s)\n" +
            "Time Elapsed 00:00:00.50\n" +
            "src/B.cs(2,2): warning CS0219: unused b [src/B.csproj]\n" +
            "Build succeeded.\n" +
            "src/B.cs(2,2): warning CS0219: unused b [src/B.csproj]\n" +
            "    1 Warning(s)\n" +
            "    0 Error(s)\n" +
            "Time Elapsed 00:00:00.60\n";

        var multiWarnings = DeterministicBuildStage.ParseBuildWarnings(multiBuildOutput);
        Assert.Equal(2, multiWarnings.Count);
        Assert.Single(multiWarnings, w => w.Contains("CS0168", StringComparison.Ordinal));
        Assert.Single(multiWarnings, w => w.Contains("CS0219", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DeterministicFormatStage_FormatsStagedFilesOnUnbornHead_AndFallsBackWhenBranchDiffFails()
    {
        var repoDir = CreateTempDir();
        Directory.CreateDirectory(Path.Combine(repoDir, "src"));
        await File.WriteAllTextAsync(Path.Combine(repoDir, "src", "Staged.cs"), "class Staged {}");

        var pathResolver = new Mock<IWorkspacePathResolver> { CallBase = true }.Object;
        var ws = new Workspace { Id = 3, Name = "Repo", RepositoryPath = repoDir };

        // Scenario 1: Unborn HEAD (diff ... HEAD fails with 128), staged file returned by git diff --cached
        var unbornRecorded = new List<(string Command, string WorkDir, int? TimeoutSeconds)>();
        var unbornEnv = CreateMockEnvProvider((cmd, _, _) =>
        {
            if (cmd.StartsWith("git rev-parse", StringComparison.Ordinal))
            {
                return new CommandResult(0, "true\n", string.Empty, TimeSpan.FromMilliseconds(2));
            }
            if (cmd.Contains("...HEAD", StringComparison.Ordinal) || cmd.EndsWith(" HEAD", StringComparison.Ordinal))
            {
                return new CommandResult(128, string.Empty, "fatal: ambiguous argument 'HEAD': unknown revision", TimeSpan.FromMilliseconds(2));
            }
            if (cmd.Contains("diff --cached", StringComparison.Ordinal))
            {
                return new CommandResult(0, "src/Staged.cs\n", string.Empty, TimeSpan.FromMilliseconds(2));
            }
            return new CommandResult(0, string.Empty, string.Empty, TimeSpan.FromMilliseconds(5));
        }, unbornRecorded);

        var unbornStage = new DeterministicFormatStage(unbornEnv, pathResolver, NullLogger<DeterministicFormatStage>.Instance);
        var unbornCtx = new PipelineContext(new ForgeTask { Id = 10, WorkspaceId = 3, BaseBranch = "main" }, ws) { WorkingDirectory = repoDir };
        var unbornResult = await unbornStage.ExecuteAsync(unbornCtx);

        Assert.True(unbornResult.IsSuccess);
        var unbornFormat = unbornRecorded.Last();
        Assert.Contains("dotnet format", unbornFormat.Command, StringComparison.Ordinal);
        Assert.Contains("--no-restore --include src/Staged.cs", unbornFormat.Command, StringComparison.Ordinal);

        // Scenario 2: Both baseBranch...HEAD and origin/baseBranch...HEAD fail with 0 working-tree changes -> fallback to unscoped dotnet format
        var fallbackRecorded = new List<(string Command, string WorkDir, int? TimeoutSeconds)>();
        var fallbackEnv = CreateMockEnvProvider((cmd, _, _) =>
        {
            if (cmd.StartsWith("git rev-parse", StringComparison.Ordinal))
            {
                return new CommandResult(0, "true\n", string.Empty, TimeSpan.FromMilliseconds(2));
            }
            if (cmd.Contains("...HEAD", StringComparison.Ordinal))
            {
                return new CommandResult(128, string.Empty, "fatal: bad revision", TimeSpan.FromMilliseconds(2));
            }
            return new CommandResult(0, string.Empty, string.Empty, TimeSpan.FromMilliseconds(5));
        }, fallbackRecorded);

        var fallbackStage = new DeterministicFormatStage(fallbackEnv, pathResolver, NullLogger<DeterministicFormatStage>.Instance);
        var fallbackCtx = new PipelineContext(new ForgeTask { Id = 11, WorkspaceId = 3, BaseBranch = "main" }, ws) { WorkingDirectory = repoDir };
        var fallbackResult = await fallbackStage.ExecuteAsync(fallbackCtx);

        Assert.True(fallbackResult.IsSuccess);
        Assert.Contains(fallbackRecorded, c => c.Command.Contains("origin/main...HEAD", StringComparison.Ordinal));
        Assert.Equal("dotnet format", fallbackRecorded.Last().Command);
    }
}
