namespace NightCodeForge.Agents.Tests.Fixtures;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Agents.Acp;
using NightCodeForge.Agents.Context;
using NightCodeForge.Agents.ExternalProcess;
using NightCodeForge.Agents.Mcp;
using NightCodeForge.Agents.Memory;
using NightCodeForge.Agents.Tools.EditorConfig;
using NightCodeForge.Agents.Transcripts;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Streaming;

public class TestAcpHarnessBuilder
{
    public IOptions<AcpHarnessOptions> Options { get; set; } = Microsoft.Extensions.Options.Options.Create(new AcpHarnessOptions());
    public IExecutionEnvironmentProvider EnvProvider { get; set; } = new SingleExecutionEnvironmentProvider(new Mock<IExecutionEnvironment>().Object);
    public IMcpClientManager McpManager { get; set; } = new Mock<IMcpClientManager>().Object;
    public IEditorConfigService EditorConfigService { get; set; } = new EditorConfigService(Microsoft.Extensions.Logging.Abstractions.NullLogger<NightCodeForge.Agents.Tools.EditorConfig.EditorConfigService>.Instance);
    public IEditorConfigFileApplier EditorConfigFileApplier { get; set; } = new EditorConfigFileApplier();
    public AgentsMdService AgentsMdService { get; set; } = new();
    public ISecretRedactor SecretRedactor { get; set; } = Core.Security.SecretRedactor.CreatePatternOnly();
    public IAgentActivityStreamer ActivityStreamer { get; set; } = new InMemoryAgentActivityStreamer(Core.Security.SecretRedactor.CreatePatternOnly());
    public SessionTranscriptService TranscriptService { get; set; } = new(Core.Security.SecretRedactor.CreatePatternOnly());
    public ITaskRepository TaskRepository { get; set; } = new InMemoryTaskRepository();
    public IWorkspacePathResolver PathResolver { get; set; } = new Mock<IWorkspacePathResolver>().Object;
    public IProcessRunner ProcessRunner { get; set; } = new Mock<IProcessRunner>().Object;
    public IAcpHostRpcHandler? HostRpcHandler { get; set; }
    public IAcpProcessLauncher? ProcessLauncher { get; set; }
    public IHarnessActivityRecorder? ActivityRecorder { get; set; }
    public ILogger<AcpAgentHarness> Logger { get; set; } = NullLogger<AcpAgentHarness>.Instance;
    public NoopAgentMemoryTurnTracker MemoryTracker { get; set; } = new();
    public IAgentMemoryWriteNotifier MemoryNotifier { get; set; } = new Moq.Mock<IAgentMemoryWriteNotifier>().Object;

    public AcpAgentHarness Build()
    {
        var handler = HostRpcHandler ?? new AcpHostRpcHandler(
            EnvProvider,
            EditorConfigService,
            EditorConfigFileApplier,
            PathResolver,
            MemoryNotifier,
            NullLogger<AcpHostRpcHandler>.Instance);
        var launcher = ProcessLauncher ?? new AcpProcessLauncher(
            EnvProvider,
            PathResolver,
            NullLogger<AcpProcessLauncher>.Instance);
        var recorder = ActivityRecorder ?? new HarnessActivityRecorder(
            ActivityStreamer,
            TranscriptService,
            TaskRepository,
            SecretRedactor,
            NullLogger<HarnessActivityRecorder>.Instance);
        return new AcpAgentHarness(
            Options,
            McpManager,
            handler,
            launcher,
            recorder,
            AgentsMdService,
            PathResolver,
            ProcessRunner,
            MemoryTracker,
            Logger);
    }
}
