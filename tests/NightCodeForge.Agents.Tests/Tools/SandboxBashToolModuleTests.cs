using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Agents.Tests.Fixtures;
using NightCodeForge.Agents.Tools;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Core.Workflow.Filtering;
using Xunit;

namespace NightCodeForge.Agents.Tests;

public sealed class SandboxBashToolModuleTests : IDisposable
{
    private readonly string _workspaceRoot;
    private readonly ISandboxPathResolver _pathResolver;

    public SandboxBashToolModuleTests()
    {
        _workspaceRoot = Path.Combine(Path.GetTempPath(), $"ncf-bashmodule-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_workspaceRoot);
        var scope = new CanonicalToolScope(_workspaceRoot);
        _pathResolver = new WorkspacePathResolverSandboxAdapter(scope, TestPathResolver.Create(), NullLogger.Instance);
    }

    public void Dispose()
    {
        if (Directory.Exists(_workspaceRoot))
        {
            Directory.Delete(_workspaceRoot, recursive: true);
        }
    }

    [Fact]
    public void Constructor_WithNullArguments_ThrowsArgumentNullException()
    {
        var scope = new CanonicalToolScope(_workspaceRoot);
        var execEnv = new Mock<IExecutionEnvironment>().Object;
        var redactor = SecretRedactor.CreatePatternOnly();

        Assert.Throws<ArgumentNullException>(() => new SandboxBashToolModule(null!, _pathResolver, execEnv, CliOutputFilterRegistry.Default, redactor, NullLogger.Instance));
        Assert.Throws<ArgumentNullException>(() => new SandboxBashToolModule(scope, null!, execEnv, CliOutputFilterRegistry.Default, redactor, NullLogger.Instance));
        Assert.Throws<ArgumentNullException>(() => new SandboxBashToolModule(scope, _pathResolver, null!, CliOutputFilterRegistry.Default, redactor, NullLogger.Instance));
        Assert.Throws<ArgumentNullException>(() => new SandboxBashToolModule(scope, _pathResolver, execEnv, null!, redactor, NullLogger.Instance));
        Assert.Throws<ArgumentNullException>(() => new SandboxBashToolModule(scope, _pathResolver, execEnv, CliOutputFilterRegistry.Default, null!, NullLogger.Instance));
        Assert.Throws<ArgumentNullException>(() => new SandboxBashToolModule(scope, _pathResolver, execEnv, CliOutputFilterRegistry.Default, redactor, null!));
    }

    [Fact]
    public async Task CreateFunctions_WhenSchemaOnly_ThrowsMissingModuleInstanceMessage()
    {
        var functions = SandboxBashToolModule.CreateFunctions(null);
        var bashFn = Assert.Single(functions);
        Assert.Equal(CanonicalToolNames.Bash, bashFn.Name);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            bashFn.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?>
            {
                ["command"] = "echo hi"
            })).AsTask());

        Assert.Equal(SandboxBashToolModule.MissingModuleInstanceMessage, ex.Message);
    }

    [Fact]
    public async Task CreateFunctions_BoundToModule_InvokesBashAsync()
    {
        var execEnv = new Mock<IExecutionEnvironment>(MockBehavior.Strict);
        execEnv.SetupGet(e => e.Tier).Returns(ExecutionTier.BareHost);
        execEnv
            .Setup(e => e.ExecuteAsync("echo ok", _workspaceRoot, It.IsAny<int?>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommandResult(0, "ok\n", string.Empty, TimeSpan.FromMilliseconds(5)));

        var module = new SandboxBashToolModule(new CanonicalToolScope(_workspaceRoot), _pathResolver, execEnv.Object, CliOutputFilterRegistry.Default, SecretRedactor.CreatePatternOnly(), NullLogger.Instance);
        var bashFn = Assert.Single(module.CreateFunctions());

        var result = await bashFn.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?>
        {
            ["command"] = "echo ok"
        }));

        Assert.Equal("Exit Code: 0\nok", result?.ToString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task BashAsync_WithEmptyCommand_ReturnsEmptyBashCommandMarker(string command)
    {
        var execEnv = new Mock<IExecutionEnvironment>(MockBehavior.Strict);
        var module = new SandboxBashToolModule(new CanonicalToolScope(_workspaceRoot), _pathResolver, execEnv.Object, CliOutputFilterRegistry.Default, SecretRedactor.CreatePatternOnly(), NullLogger.Instance);

        var result = await module.BashAsync(command);

        Assert.Equal("[Empty bash command]", result);
    }

    [Fact]
    public async Task BashAsync_WhenReadOnlyOnScopeOrSandbox_BlocksDestructiveCommands()
    {
        var execEnv = new Mock<IExecutionEnvironment>(MockBehavior.Strict);

        var scopeReadOnlyModule = new SandboxBashToolModule(
            new CanonicalToolScope(_workspaceRoot, IsReadOnly: true),
            _pathResolver,
            execEnv.Object,
            CliOutputFilterRegistry.Default,
            SecretRedactor.CreatePatternOnly(),
            NullLogger.Instance);

        var violation1 = await scopeReadOnlyModule.BashAsync("git commit -m 'bad'");
        Assert.StartsWith("[READ-ONLY VIOLATION]:", violation1);

        var roResolver = new WorkspacePathResolverSandboxAdapter(
            new CanonicalToolScope(_workspaceRoot, IsReadOnly: true),
            TestPathResolver.Create(),
            NullLogger.Instance);
        var sandboxReadOnlyModule = new SandboxBashToolModule(
            new CanonicalToolScope(_workspaceRoot, IsReadOnly: false),
            roResolver,
            execEnv.Object,
            CliOutputFilterRegistry.Default,
            SecretRedactor.CreatePatternOnly(),
            NullLogger.Instance);

        var violation2 = await sandboxReadOnlyModule.BashAsync("rm -rf src");
        Assert.StartsWith("[READ-ONLY VIOLATION]:", violation2);
    }

    [Fact]
    public async Task BashAsync_WhenWorkingDirectoryEscapesSandbox_ReturnsError()
    {
        var execEnv = new Mock<IExecutionEnvironment>(MockBehavior.Strict);
        execEnv.SetupGet(e => e.Tier).Returns(ExecutionTier.BareHost);

        var module = new SandboxBashToolModule(new CanonicalToolScope(_workspaceRoot), _pathResolver, execEnv.Object, CliOutputFilterRegistry.Default, SecretRedactor.CreatePatternOnly(), NullLogger.Instance);

        var result = await module.BashAsync("ls", workingDirectory: "../../outside");

        Assert.StartsWith("Error:", result);
    }

    [Fact]
    public async Task BashAsync_UsesCombinedSuiteTimeoutByDefault_AndHonorsExplicitTimeouts()
    {
        var capturedTimeouts = new List<int?>();
        var execEnv = new Mock<IExecutionEnvironment>(MockBehavior.Strict);
        execEnv.SetupGet(e => e.Tier).Returns(ExecutionTier.BareHost);
        execEnv
            .Setup(e => e.ExecuteAsync(It.IsAny<string>(), _workspaceRoot, It.IsAny<int?>(), null, It.IsAny<CancellationToken>()))
            .Callback<string, string?, int?, IReadOnlyDictionary<string, string>?, CancellationToken>((_, _, t, _, _) => capturedTimeouts.Add(t))
            .ReturnsAsync(new CommandResult(0, "done", string.Empty, TimeSpan.FromMilliseconds(5)));

        var scope = new CanonicalToolScope(_workspaceRoot, BuildTimeoutSeconds: 400, TestTimeoutSeconds: 500);
        var module = new SandboxBashToolModule(scope, _pathResolver, execEnv.Object, CliOutputFilterRegistry.Default, SecretRedactor.CreatePatternOnly(), NullLogger.Instance);

        await module.BashAsync("echo omitted");
        await module.BashAsync("echo zero", timeout: 0);
        await module.BashAsync("echo negative", timeout: -10);
        await module.BashAsync("echo tiny", timeout: 1);
        await module.BashAsync("echo min", timeout: WorkflowDefaults.MinimumExplicitBashToolTimeoutSeconds);
        await module.BashAsync("echo short", timeout: 60);
        await module.BashAsync("echo long", timeout: 1200);

        Assert.Equal(
            [
                900,
                900,
                900,
                WorkflowDefaults.MinimumExplicitBashToolTimeoutSeconds,
                WorkflowDefaults.MinimumExplicitBashToolTimeoutSeconds,
                60,
                1200
            ],
            capturedTimeouts);
    }

    [Fact]
    public async Task BashAsync_HandlesTimeoutException_TimeoutExitCode_AndTruncatedTimeoutBuffer()
    {
        var execEnv = new Mock<IExecutionEnvironment>(MockBehavior.Strict);
        execEnv.SetupGet(e => e.Tier).Returns(ExecutionTier.BareHost);

        execEnv
            .Setup(e => e.ExecuteAsync("cmd-throw", _workspaceRoot, It.IsAny<int?>(), null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException("Timed out"));

        execEnv
            .Setup(e => e.ExecuteAsync("cmd-exitcode", _workspaceRoot, It.IsAny<int?>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommandResult(WorkflowDefaults.ProcessTimeoutExitCode, string.Empty, "process killed", TimeSpan.FromSeconds(1)));

        execEnv
            .Setup(e => e.ExecuteAsync("cmd-buffer", _workspaceRoot, It.IsAny<int?>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommandResult(1, "Operation timed out while waiting", string.Empty, TimeSpan.FromSeconds(1), Truncated: true));

        var module = new SandboxBashToolModule(new CanonicalToolScope(_workspaceRoot), _pathResolver, execEnv.Object, CliOutputFilterRegistry.Default, SecretRedactor.CreatePatternOnly(), NullLogger.Instance);

        var res1 = await module.BashAsync("cmd-throw");
        var res2 = await module.BashAsync("cmd-exitcode");
        var res3 = await module.BashAsync("cmd-buffer");

        Assert.Contains($"Exit Code: {WorkflowDefaults.ProcessTimeoutExitCode}\n[TIMEOUT]:", res1);
        Assert.Contains($"Exit Code: {WorkflowDefaults.ProcessTimeoutExitCode}\n[TIMEOUT]:", res2);
        Assert.Contains($"Exit Code: {WorkflowDefaults.ProcessTimeoutExitCode}\n[TIMEOUT]:", res3);
    }

    [Fact]
    public async Task BashAsync_PropagatesCancellation_AndFormatsGeneralExecutionException()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var execEnv = new Mock<IExecutionEnvironment>(MockBehavior.Strict);
        execEnv.SetupGet(e => e.Tier).Returns(ExecutionTier.BareHost);
        execEnv
            .Setup(e => e.ExecuteAsync("cancel-me", _workspaceRoot, It.IsAny<int?>(), null, cts.Token))
            .ThrowsAsync(new OperationCanceledException(cts.Token));
        execEnv
            .Setup(e => e.ExecuteAsync("boom", _workspaceRoot, It.IsAny<int?>(), null, CancellationToken.None))
            .ThrowsAsync(new InvalidOperationException("Failed to start process"));

        var module = new SandboxBashToolModule(new CanonicalToolScope(_workspaceRoot), _pathResolver, execEnv.Object, CliOutputFilterRegistry.Default, SecretRedactor.CreatePatternOnly(), NullLogger.Instance);

        await Assert.ThrowsAsync<OperationCanceledException>(() => module.BashAsync("cancel-me", cancellationToken: cts.Token));

        var errResult = await module.BashAsync("boom");
        Assert.Equal("Error: Command execution failed: Failed to start process", errResult);
    }

    [Fact]
    public async Task BashAsync_CombinesStdoutAndStderr_AppliesSmartCliFilter_SupportsDisableFilter_AndTruncatesHugeOutput()
    {
        var compilerErrorOutput = "src/Foo.cs(12,5): error CS1002: ; expected [c:/repo/Demo.csproj]";
        var hugeOutput = new string('A', WorkflowDefaults.MaxToolInlineChars + 5000);

        var execEnv = new Mock<IExecutionEnvironment>(MockBehavior.Strict);
        execEnv.SetupGet(e => e.Tier).Returns(ExecutionTier.BareHost);
        execEnv
            .Setup(e => e.ExecuteAsync("dotnet build", _workspaceRoot, It.IsAny<int?>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommandResult(1, compilerErrorOutput, "Build failed warning", TimeSpan.FromMilliseconds(10)));
        execEnv
            .Setup(e => e.ExecuteAsync("echo huge", _workspaceRoot, It.IsAny<int?>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommandResult(0, hugeOutput, string.Empty, TimeSpan.FromMilliseconds(10)));

        var module = new SandboxBashToolModule(new CanonicalToolScope(_workspaceRoot), _pathResolver, execEnv.Object, CliOutputFilterRegistry.Default, SecretRedactor.CreatePatternOnly(), NullLogger.Instance);

        var filteredResult = await module.BashAsync("dotnet build");
        Assert.Contains("Exit Code: 1", filteredResult);
        Assert.Contains(CliOutputFilterConstants.SimplifiedOutputHeader, filteredResult);
        Assert.Contains("CS1002", filteredResult);

        var rawResult = await module.BashAsync("dotnet build", timeout: null, workingDirectory: null, disableFilter: true);
        Assert.Contains("Exit Code: 1", rawResult);
        Assert.Contains("[STDERR]\nBuild failed warning", rawResult);
        Assert.DoesNotContain(CliOutputFilterConstants.SimplifiedOutputHeader, rawResult);

        var hugeResult = await module.BashAsync("echo huge");
        Assert.True(hugeResult.Length <= WorkflowDefaults.MaxToolInlineChars);
        Assert.Contains("... additional ", hugeResult);
    }

    [Fact]
    public async Task ExecuteStructuredAsync_BinaryOutput_CannotBeBypassed_SkipsFilter_PreservesTmp_AndSanitizesAuditAndLogs()
    {
        var tmpDir = Path.Combine(_workspaceRoot, "tmp-offload");
        Directory.CreateDirectory(tmpDir);

        var mountTable = SandboxMountTable.ForWorkspace(
            hostWorkingDirectory: _workspaceRoot,
            isReadOnly: false,
            hostTmpDirectory: tmpDir);
        var scopeDescriptor = SandboxScopeDescriptor.ForWorkspace(
            new Workspace { Id = 1, Name = "BinaryBashWS", RepositoryPath = _workspaceRoot },
            SandboxSecurityTier.Standard,
            taskId: null,
            mountTable: mountTable,
            hostWorkspacePath: _workspaceRoot);
        var resolver = new SandboxPathResolver(scopeDescriptor);

        // .coverage-style output emitted via a command matching DotNetCliOutputFilter ("dotnet test")
        var binaryPayload = "COV\0\x01\x02\x03" + new string('\uFFFD', 120) + "RAW_SECRET_PAYLOAD_MARKER";
        var execEnv = new Mock<IExecutionEnvironment>(MockBehavior.Strict);
        execEnv.SetupGet(e => e.Tier).Returns(ExecutionTier.ContainerSandbox);
        execEnv
            .Setup(e => e.ExecuteAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<int?>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommandResult(1, binaryPayload, string.Empty, TimeSpan.FromMilliseconds(12)));

        var strictFilterRegistry = new Mock<ICliOutputFilterRegistry>(MockBehavior.Strict);
        var logger = new RecordingLogger();
        BashExecutionAuditEntry? capturedAudit = null;

        var toolScope = new CanonicalToolScope(
            _workspaceRoot,
            SandboxScope: scopeDescriptor) with
        {
            OnBashExecutionAudited = entry => capturedAudit = entry
        };

        var module = new SandboxBashToolModule(
            toolScope,
            resolver,
            execEnv.Object,
            strictFilterRegistry.Object,
            SecretRedactor.CreatePatternOnly(),
            logger);

        // Both smart-filter-enabled and disable_filter=true must trigger binary guard without calling CLI filter registry
        var resDefault = await module.ExecuteStructuredAsync("dotnet test --no-build");
        var resDisableFilter = await module.ExecuteStructuredAsync("dotnet test --no-build", disableFilter: true);

        foreach (var res in new[] { resDefault, resDisableFilter })
        {
            Assert.True(res.IsTruncated);
            Assert.StartsWith("Exit Code: 1\n", res.FormattedOutput);
            Assert.Contains(BinaryContentDetector.BinaryOutputNoticePrefix, res.FormattedOutput);
            Assert.Contains("Full output saved to /tmp/bash-", res.FormattedOutput);
            Assert.Contains(BinaryContentDetector.BinaryOutputActionableHint, res.FormattedOutput);
            Assert.DoesNotContain("RAW_SECRET_PAYLOAD_MARKER", res.FormattedOutput, StringComparison.Ordinal);
            Assert.DoesNotContain("\0", res.FormattedOutput, StringComparison.Ordinal);
        }

        Assert.NotNull(capturedAudit);
        Assert.Equal(binaryPayload.Length, capturedAudit.RawChars);
        Assert.Equal(resDisableFilter.FormattedOutput.Length, capturedAudit.FilteredChars);
        Assert.False(capturedAudit.WasSmartFiltered);
        Assert.True(capturedAudit.WasTruncated);
        Assert.NotNull(capturedAudit.VirtualTmpPath);
        Assert.StartsWith(BinaryContentDetector.BinaryAuditPlaceholderPrefix, capturedAudit.RawOutput);
        Assert.DoesNotContain("RAW_SECRET_PAYLOAD_MARKER", capturedAudit.RawOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("\0", capturedAudit.RawOutput, StringComparison.Ordinal);

        var hostTmpFile = resolver.ResolveHostPath(capturedAudit.VirtualTmpPath!, forWrite: false);
        Assert.True(File.Exists(hostTmpFile));
        Assert.Equal(binaryPayload, File.ReadAllText(hostTmpFile));

        // Logs must record warning without dumping raw binary payload
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("Binary output detected", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Entries, e => e.Message.Contains("RAW_SECRET_PAYLOAD_MARKER", StringComparison.Ordinal));
        strictFilterRegistry.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ExecuteStructuredAsync_BinaryOutput_WithoutTmpMount_OmitsTmpPath_AndSanitizesBinaryStderr()
    {
        var execEnv = new Mock<IExecutionEnvironment>(MockBehavior.Strict);
        execEnv.SetupGet(e => e.Tier).Returns(ExecutionTier.BareHost);

        var largeCleanStdout = new string('L', 40_000);
        var binaryStderr = "\x01\x02\x03\x04\x05" + new string('\uFFFD', 60) + "STDERR_BINARY_MARKER";

        execEnv
            .Setup(e => e.ExecuteAsync("run-bin-stderr", _workspaceRoot, It.IsAny<int?>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommandResult(2, largeCleanStdout, binaryStderr, TimeSpan.FromMilliseconds(10)));

        execEnv
            .Setup(e => e.ExecuteAsync("run-bin-timeout", _workspaceRoot, It.IsAny<int?>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommandResult(WorkflowDefaults.ProcessTimeoutExitCode, string.Empty, binaryStderr, TimeSpan.FromSeconds(5)));

        // SandboxPathResolver with hostTmpDirectory: null causes TrySaveRawOutputToTmp to return null
        var mountTableWithoutTmp = SandboxMountTable.ForWorkspace(
            hostWorkingDirectory: _workspaceRoot,
            isReadOnly: false,
            hostTmpDirectory: null);
        var scopeWithoutTmp = SandboxScopeDescriptor.ForWorkspace(
            new Workspace { Id = 2, Name = "NoTmpWS", RepositoryPath = _workspaceRoot },
            SandboxSecurityTier.Standard,
            taskId: null,
            mountTable: mountTableWithoutTmp,
            hostWorkspacePath: _workspaceRoot);
        var resolverWithoutTmp = new SandboxPathResolver(scopeWithoutTmp);

        var module = new SandboxBashToolModule(
            new CanonicalToolScope(_workspaceRoot, SandboxScope: scopeWithoutTmp),
            resolverWithoutTmp,
            execEnv.Object,
            CliOutputFilterRegistry.Default,
            SecretRedactor.CreatePatternOnly(),
            NullLogger.Instance);

        var stderrResult = await module.ExecuteStructuredAsync("run-bin-stderr");
        Assert.True(stderrResult.IsTruncated);
        Assert.StartsWith("Exit Code: 2\n", stderrResult.FormattedOutput);
        Assert.Contains(BinaryContentDetector.BinaryOutputNoticePrefix, stderrResult.FormattedOutput);
        Assert.DoesNotContain("/tmp/bash-", stderrResult.FormattedOutput);
        Assert.StartsWith(BinaryContentDetector.BinaryStderrNoticePrefix, stderrResult.Error);
        Assert.DoesNotContain("STDERR_BINARY_MARKER", stderrResult.Error);

        var timeoutResult = await module.ExecuteStructuredAsync("run-bin-timeout");
        Assert.True(timeoutResult.IsTruncated);
        Assert.StartsWith(BinaryContentDetector.BinaryStderrNoticePrefix, timeoutResult.Error);
        Assert.DoesNotContain("STDERR_BINARY_MARKER", timeoutResult.Error);
    }

    [Fact]
    public async Task ExecuteStructuredAsync_DilutionResistant_CatchesBinaryBeforeLargeTrailingOutput()
    {
        var execEnv = new Mock<IExecutionEnvironment>(MockBehavior.Strict);
        execEnv.SetupGet(e => e.Tier).Returns(ExecutionTier.BareHost);

        var binaryThenHugeTail = new string('\uFFFD', 60) + "BIN_PREFIX\n" + new string('T', WorkflowDefaults.MaxToolInlineChars + 8_000);
        execEnv
            .Setup(e => e.ExecuteAsync("cat mixed.bin", _workspaceRoot, It.IsAny<int?>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommandResult(0, binaryThenHugeTail, string.Empty, TimeSpan.FromMilliseconds(5)));

        var module = new SandboxBashToolModule(
            new CanonicalToolScope(_workspaceRoot),
            _pathResolver,
            execEnv.Object,
            CliOutputFilterRegistry.Default,
            SecretRedactor.CreatePatternOnly(),
            NullLogger.Instance);

        var result = await module.ExecuteStructuredAsync("cat mixed.bin");
        Assert.True(result.IsTruncated);
        Assert.Contains(BinaryContentDetector.BinaryOutputNoticePrefix, result.FormattedOutput);
        Assert.DoesNotContain("BIN_PREFIX", result.FormattedOutput);
    }

    [Fact]
    public async Task ExecuteStructuredAsync_WhenSmartFilterLiftsBinaryBeyondInlineWindow_BlocksPreservesTmpAndSanitizesAudit()
    {
        var tmpDir = Path.Combine(_workspaceRoot, "tmp-postfilter");
        Directory.CreateDirectory(tmpDir);

        var mountTable = SandboxMountTable.ForWorkspace(
            hostWorkingDirectory: _workspaceRoot,
            isReadOnly: false,
            hostTmpDirectory: tmpDir);
        var scopeDescriptor = SandboxScopeDescriptor.ForWorkspace(
            new Workspace { Id = 3, Name = "PostFilterWS", RepositoryPath = _workspaceRoot },
            SandboxSecurityTier.Standard,
            taskId: null,
            mountTable: mountTable,
            hostWorkspacePath: _workspaceRoot);
        var resolver = new SandboxPathResolver(scopeDescriptor);

        var liftedBinary = new string('\uFFFD', 80) + "LIFTED_BINARY_SECRET";
        var fullPayload = new string('C', WorkflowDefaults.MaxToolInlineChars + 500) + "\n" + liftedBinary;

        var execEnv = new Mock<IExecutionEnvironment>(MockBehavior.Strict);
        execEnv.SetupGet(e => e.Tier).Returns(ExecutionTier.ContainerSandbox);
        execEnv
            .Setup(e => e.ExecuteAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<int?>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommandResult(0, fullPayload, string.Empty, TimeSpan.FromMilliseconds(15)));

        var mockFilter = new Mock<ICliOutputFilter>(MockBehavior.Strict);
        mockFilter
            .Setup(f => f.FilterOutput(fullPayload, _workspaceRoot, It.IsAny<CommandFilterOptions>()))
            .Returns(liftedBinary);

        var mockRegistry = new Mock<ICliOutputFilterRegistry>(MockBehavior.Strict);
        mockRegistry
            .Setup(r => r.GetFilter("dotnet test"))
            .Returns(mockFilter.Object);

        var logger = new RecordingLogger();
        BashExecutionAuditEntry? capturedAudit = null;
        var toolScope = new CanonicalToolScope(_workspaceRoot, SandboxScope: scopeDescriptor) with
        {
            OnBashExecutionAudited = entry => capturedAudit = entry
        };

        var module = new SandboxBashToolModule(toolScope, resolver, execEnv.Object, mockRegistry.Object, SecretRedactor.CreatePatternOnly(), logger);

        var result = await module.ExecuteStructuredAsync("dotnet test");

        Assert.True(result.IsTruncated);
        Assert.StartsWith("Exit Code: 0\n", result.FormattedOutput);
        Assert.Contains(BinaryContentDetector.BinaryOutputNoticePrefix, result.FormattedOutput);
        Assert.Contains("Full output saved to /tmp/bash-", result.FormattedOutput);
        Assert.DoesNotContain("LIFTED_BINARY_SECRET", result.FormattedOutput, StringComparison.Ordinal);

        Assert.NotNull(capturedAudit);
        Assert.False(capturedAudit.WasSmartFiltered);
        Assert.True(capturedAudit.WasTruncated);
        Assert.NotNull(capturedAudit.VirtualTmpPath);
        Assert.StartsWith(BinaryContentDetector.BinaryAuditPlaceholderPrefix, capturedAudit.RawOutput);
        Assert.DoesNotContain("LIFTED_BINARY_SECRET", capturedAudit.RawOutput, StringComparison.Ordinal);

        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("Binary output detected", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Entries, e => e.Message.Contains("LIFTED_BINARY_SECRET", StringComparison.Ordinal));
    }

    private sealed class RecordingLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Add((logLevel, formatter(state, exception)));
        }
    }
}
