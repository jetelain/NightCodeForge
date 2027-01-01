using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure.Execution;
using Xunit;

namespace NightCodeForge.Infrastructure.Tests.Execution;

public class DiffGuardEndpointResolverTests
{
    private sealed class MutableOptionsMonitor<T> : IOptionsMonitor<T>
    {
        public MutableOptionsMonitor(T currentValue) => CurrentValue = currentValue;
        public T CurrentValue { get; set; }
        public T Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private static DiffGuardEndpointResolver CreateResolver(
        LlmProviderOptions providerOptions,
        Mock<IApiKeySecretStore>? secretStoreMock = null,
        Mock<ILlmModelCatalogService>? catalogMock = null,
        Mock<ITaskRepository>? taskRepoMock = null,
        Mock<IProcessRunner>? processRunnerMock = null,
        IOptionsMonitor<SecurityOptions>? securityOptions = null)
    {
        return new DiffGuardEndpointResolver(
            new MutableOptionsMonitor<LlmProviderOptions>(providerOptions),
            securityOptions ?? new MutableOptionsMonitor<SecurityOptions>(new SecurityOptions()),
            (secretStoreMock ?? new Mock<IApiKeySecretStore>()).Object,
            (catalogMock ?? new Mock<ILlmModelCatalogService>()).Object,
            (taskRepoMock ?? new Mock<ITaskRepository>()).Object,
            (processRunnerMock ?? new Mock<IProcessRunner>()).Object,
            NullLogger<DiffGuardEndpointResolver>.Instance);
    }

    [Fact]
    public async Task ResolveAsync_OllamaWithWslLoopback_TranslatesHostIpViaIpRoute()
    {
        var catalogMock = new Mock<ILlmModelCatalogService>();
        catalogMock
            .Setup(c => c.GetAvailableModelsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new AvailableModelInfo("jetelain/Flint:latest", "Flint")]);

        var processMock = new Mock<IProcessRunner>();
        processMock
            .Setup(p => p.RunAsync(
                It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Any(a => a.Contains("/dev/tcp/127.0.0.1/"))),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(1, string.Empty, "connection refused"));
        processMock
            .Setup(p => p.RunAsync(
                It.Is<ProcessStartSpec>(s =>
                    s.FileName == "wsl.exe" &&
                    s.ArgumentList != null &&
                    s.ArgumentList.Any(a => a.Contains("ip route"))),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "172.24.16.1\n", string.Empty));

        var taskRepoMock = new Mock<ITaskRepository>();
        taskRepoMock
            .Setup(r => r.GetConversationsAsync(7, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Conversation { Id = 1, StageId = StandardStageIds.Implementation, ModelName = "qwen3.8-27b:latest", AttemptIndex = 1 }]);

        var resolver = CreateResolver(
            new LlmProviderOptions { ProviderType = LlmProviderType.OllamaRouter, Endpoint = "http://localhost:11434" },
            catalogMock: catalogMock,
            taskRepoMock: taskRepoMock,
            processRunnerMock: processMock);

        var res = await resolver.ResolveAsync(new DiffGuardEndpointResolutionRequest(
            new SecurityGuardrailOptions { EnableLlmJudge = true, PreferredJudgeModels = ["jetelain/Flint", "jetelain/Gemma-4-26B-A4B"] },
            TaskId: 7,
            UseWsl: true,
            WslDistribution: "Ubuntu"));

        Assert.True(res.UseLlmJudge);
        Assert.Equal("ollama", res.LlmProvider);
        Assert.Equal("jetelain/Flint:latest", res.LlmModel);
        Assert.Equal("http://172.24.16.1:11434", res.LlmEndpoint);
        Assert.Null(res.ApiKey);
        Assert.False(res.JudgeModelUnavailable);
        Assert.Null(res.ModelFamilyWarningNotice);
    }

    [Fact]
    public async Task ResolveAsync_WslLoopback_FallsBackToResolvConfThenHostDockerInternal()
    {
        var catalogMock = new Mock<ILlmModelCatalogService>();
        catalogMock
            .Setup(c => c.GetAvailableModelsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new AvailableModelInfo("jetelain/Flint", "Flint")]);

        var processMock = new Mock<IProcessRunner>();
        processMock
            .Setup(p => p.RunAsync(
                It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Any(a => a.Contains("/dev/tcp/127.0.0.1/"))),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(1, string.Empty, "connection refused"));
        processMock
            .Setup(p => p.RunAsync(
                It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Any(a => a.Contains("ip route"))),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(1, string.Empty, "no route"));
        processMock
            .Setup(p => p.RunAsync(
                It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Any(a => a.Contains("/etc/resolv.conf"))),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "10.255.255.254\n", string.Empty));

        var resolver = CreateResolver(
            new LlmProviderOptions { ProviderType = LlmProviderType.Ollama, Endpoint = "http://127.0.0.1:11434" },
            catalogMock: catalogMock,
            processRunnerMock: processMock);

        var resFromResolv = await resolver.ResolveAsync(new DiffGuardEndpointResolutionRequest(
            new SecurityGuardrailOptions { EnableLlmJudge = true, PreferredJudgeModels = ["jetelain/Flint"] },
            TaskId: 0,
            UseWsl: true,
            WslDistribution: null));
        Assert.Equal("http://10.255.255.254:11434", resFromResolv.LlmEndpoint);

        processMock
            .Setup(p => p.RunAsync(
                It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Any(a => a.Contains("/etc/resolv.conf"))),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "127.0.0.1\n", string.Empty));

        var resFallback = await resolver.ResolveAsync(new DiffGuardEndpointResolutionRequest(
            new SecurityGuardrailOptions { EnableLlmJudge = true, PreferredJudgeModels = ["jetelain/Flint"] },
            TaskId: 0,
            UseWsl: true,
            WslDistribution: null));
        Assert.Equal("http://host.docker.internal:11434", resFallback.LlmEndpoint);
    }

    [Fact]
    public async Task ResolveAsync_OpenAiCompatible_ResolvesSecretFromKeyStore_AndMonitorsHotSwap()
    {
        var monitor = new MutableOptionsMonitor<LlmProviderOptions>(new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            OpenAiCompatible = new OpenAiCompatibleOptions { Endpoint = "https://api.example.com/v1" }
        });

        var secretMock = new Mock<IApiKeySecretStore>();
        secretMock.Setup(s => s.ResolveEffectiveOpenAiApiKey("https://api.example.com/v1")).Returns("sk-secret-1");
        secretMock.Setup(s => s.ResolveEffectiveOpenAiApiKey("https://api2.example.com/v1")).Returns("sk-secret-2");

        var resolver = new DiffGuardEndpointResolver(
            monitor,
            new MutableOptionsMonitor<SecurityOptions>(new SecurityOptions()),
            secretMock.Object,
            new Mock<ILlmModelCatalogService>().Object,
            new Mock<ITaskRepository>().Object,
            new Mock<IProcessRunner>().Object,
            NullLogger<DiffGuardEndpointResolver>.Instance);

        var opts = new SecurityGuardrailOptions { EnableLlmJudge = true, ExplicitJudgeModelId = "gpt-4.1" };
        var res1 = await resolver.ResolveAsync(new DiffGuardEndpointResolutionRequest(opts, 0, UseWsl: false, null));
        Assert.Equal("openai", res1.LlmProvider);
        Assert.Equal("https://api.example.com/v1", res1.LlmEndpoint);
        Assert.Equal("sk-secret-1", res1.ApiKey);

        monitor.CurrentValue = new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            OpenAiCompatible = new OpenAiCompatibleOptions { Endpoint = "https://api2.example.com/v1" }
        };

        var res2 = await resolver.ResolveAsync(new DiffGuardEndpointResolutionRequest(opts, 0, UseWsl: true, "Ubuntu"));
        Assert.Equal("https://api2.example.com/v1", res2.LlmEndpoint);
        Assert.Equal("sk-secret-2", res2.ApiKey);
    }

    [Fact]
    public async Task ResolveAsync_WhenNoPreferredJudgeAvailable_ReturnsJudgeModelUnavailable()
    {
        var catalogMock = new Mock<ILlmModelCatalogService>();
        catalogMock
            .Setup(c => c.GetAvailableModelsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new AvailableModelInfo("qwen3.8-27b:latest", "Qwen 3.8")]);

        var resolver = CreateResolver(
            new LlmProviderOptions { ProviderType = LlmProviderType.Ollama, Endpoint = "http://192.168.1.50:11434" },
            catalogMock: catalogMock);

        var res = await resolver.ResolveAsync(new DiffGuardEndpointResolutionRequest(
            new SecurityGuardrailOptions { EnableLlmJudge = true, PreferredJudgeModels = ["security-judge:latest"] },
            TaskId: 1,
            UseWsl: false,
            null));

        Assert.False(res.UseLlmJudge);
        Assert.True(res.JudgeModelUnavailable);
        Assert.Null(res.LlmModel);
    }

    [Fact]
    public async Task ResolveAsync_DetectsSameModelFamilyBetweenJudgeAndImplementationConversation()
    {
        var catalogMock = new Mock<ILlmModelCatalogService>();
        catalogMock
            .Setup(c => c.GetAvailableModelsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new AvailableModelInfo("jetelain/Gemma-4-26B-A4B", "Gemma 4")]);

        var taskRepoMock = new Mock<ITaskRepository>();
        taskRepoMock
            .Setup(r => r.GetConversationsAsync(9, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Conversation { Id = 4, StageId = StandardStageIds.Implementation, ModelName = "gemma3:27b", AttemptIndex = 2 }]);

        var resolver = CreateResolver(
            new LlmProviderOptions { ProviderType = LlmProviderType.Ollama, Endpoint = "http://192.168.1.50:11434" },
            catalogMock: catalogMock,
            taskRepoMock: taskRepoMock);

        var res = await resolver.ResolveAsync(new DiffGuardEndpointResolutionRequest(
            new SecurityGuardrailOptions { EnableLlmJudge = true, PreferredJudgeModels = ["jetelain/Flint", "jetelain/Gemma-4-26B-A4B"] },
            TaskId: 9,
            UseWsl: false,
            null));

        Assert.True(res.UseLlmJudge);
        Assert.Equal("jetelain/Gemma-4-26B-A4B", res.LlmModel);
        Assert.NotNull(res.ModelFamilyWarningNotice);
        Assert.Contains("gemma", res.ModelFamilyWarningNotice, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Guardrail.ExplicitJudgeModelId", res.ModelFamilyWarningNotice, StringComparison.Ordinal);
        Assert.Contains("Guardrail.PreferredJudgeModels", res.ModelFamilyWarningNotice, StringComparison.Ordinal);
        Assert.Contains(StandardStageIds.Implementation, res.ModelFamilyWarningNotice, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ResolveAsync_WslMirroredNetworking_PreservesLoopbackEndpointWithoutInvokingIpRoute()
    {
        var catalogMock = new Mock<ILlmModelCatalogService>();
        catalogMock
            .Setup(c => c.GetAvailableModelsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new AvailableModelInfo("Flint:latest", "Flint")]);

        var processMock = new Mock<IProcessRunner>();
        processMock
            .Setup(p => p.RunAsync(
                It.Is<ProcessStartSpec>(s =>
                    s.FileName == "wsl.exe" &&
                    s.ArgumentList != null &&
                    s.ArgumentList.Any(a => a.Contains("/dev/tcp/127.0.0.1/11434"))),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, string.Empty, string.Empty));

        var resolver = CreateResolver(
            new LlmProviderOptions { ProviderType = LlmProviderType.OllamaRouter, Endpoint = "http://localhost:11434" },
            catalogMock: catalogMock,
            processRunnerMock: processMock);

        var res = await resolver.ResolveAsync(new DiffGuardEndpointResolutionRequest(
            new SecurityGuardrailOptions { EnableLlmJudge = true, PreferredJudgeModels = ["jetelain/Flint"] },
            TaskId: 0,
            UseWsl: true,
            WslDistribution: "Ubuntu"));

        Assert.True(res.UseLlmJudge);
        Assert.Equal("Flint:latest", res.LlmModel);
        Assert.Equal("http://localhost:11434", res.LlmEndpoint);
        processMock.Verify(
            p => p.RunAsync(
                It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Any(a => a.Contains("ip route"))),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ResolveAsync_MatchesShortOllamaRouterAliasWithoutNamespacePrefix()
    {
        var catalogMock = new Mock<ILlmModelCatalogService>();
        catalogMock
            .Setup(c => c.GetAvailableModelsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new AvailableModelInfo("Qwen3.8-27B:latest", "Qwen 3.8"),
                new AvailableModelInfo("Flint:q4", "Flint Q4"),
                new AvailableModelInfo("Flint:latest", "Flint Latest")
            ]);

        var resolver = CreateResolver(
            new LlmProviderOptions { ProviderType = LlmProviderType.OllamaRouter, Endpoint = "http://192.168.1.50:11434" },
            catalogMock: catalogMock);

        var res = await resolver.ResolveAsync(new DiffGuardEndpointResolutionRequest(
            new SecurityGuardrailOptions { EnableLlmJudge = true, PreferredJudgeModels = ["jetelain/Flint", "jetelain/Gemma-4-26B-A4B"] },
            TaskId: 0,
            UseWsl: false,
            null));

        Assert.True(res.UseLlmJudge);
        Assert.Equal("Flint:latest", res.LlmModel);
    }

    [Fact]
    public async Task ResolveAsync_OpenAiWhenJudgeUnavailable_DoesNotReadSecretOrInvokeWslProbes()
    {
        var catalogMock = new Mock<ILlmModelCatalogService>();
        catalogMock
            .Setup(c => c.GetAvailableModelsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new AvailableModelInfo("unrelated-model", "Unrelated")]);

        var secretMock = new Mock<IApiKeySecretStore>(MockBehavior.Strict);
        var processMock = new Mock<IProcessRunner>(MockBehavior.Strict);

        var resolver = CreateResolver(
            new LlmProviderOptions
            {
                ProviderType = LlmProviderType.OpenAiCompatible,
                OpenAiCompatible = new OpenAiCompatibleOptions { Endpoint = "https://api.example.com/v1" }
            },
            secretStoreMock: secretMock,
            catalogMock: catalogMock,
            processRunnerMock: processMock);

        var res = await resolver.ResolveAsync(new DiffGuardEndpointResolutionRequest(
            new SecurityGuardrailOptions { EnableLlmJudge = true, PreferredJudgeModels = ["security-judge"] },
            TaskId: 12,
            UseWsl: true,
            WslDistribution: "Ubuntu"));

        Assert.False(res.UseLlmJudge);
        Assert.True(res.JudgeModelUnavailable);
        Assert.Equal("openai", res.LlmProvider);
        Assert.Null(res.LlmModel);
        Assert.Null(res.LlmEndpoint);
        Assert.Null(res.ApiKey);
        secretMock.Verify(s => s.ResolveEffectiveOpenAiApiKey(It.IsAny<string>()), Times.Never);
        processMock.Verify(p => p.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ResolveAsync_WslIpv6Loopback_TranslatesUnderNatAndPreservesWhenMirrored()
    {
        var catalogMock = new Mock<ILlmModelCatalogService>();
        catalogMock
            .Setup(c => c.GetAvailableModelsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new AvailableModelInfo("  jetelain/Flint:latest  ", "Flint")]);

        var natProcessMock = new Mock<IProcessRunner>();
        natProcessMock
            .Setup(p => p.RunAsync(
                It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Any(a => a.Contains("/dev/tcp/::1/11434"))),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(1, string.Empty, "connection refused"));
        natProcessMock
            .Setup(p => p.RunAsync(
                It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Any(a => a.Contains("ip route"))),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "172.24.16.1\n", string.Empty));

        var natResolver = CreateResolver(
            new LlmProviderOptions { ProviderType = LlmProviderType.Ollama, Endpoint = "http://[::1]:11434" },
            catalogMock: catalogMock,
            processRunnerMock: natProcessMock);

        var natResult = await natResolver.ResolveAsync(new DiffGuardEndpointResolutionRequest(
            new SecurityGuardrailOptions { EnableLlmJudge = true, PreferredJudgeModels = ["jetelain/Flint"] },
            TaskId: 0,
            UseWsl: true,
            WslDistribution: "Ubuntu"));

        Assert.Equal("jetelain/Flint:latest", natResult.LlmModel);
        Assert.Equal("http://172.24.16.1:11434", natResult.LlmEndpoint);

        var mirroredProcessMock = new Mock<IProcessRunner>();
        mirroredProcessMock
            .Setup(p => p.RunAsync(
                It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Any(a => a.Contains("/dev/tcp/::1/11434"))),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, string.Empty, string.Empty));

        var mirroredResolver = CreateResolver(
            new LlmProviderOptions { ProviderType = LlmProviderType.Ollama, Endpoint = "http://[::1]:11434" },
            catalogMock: catalogMock,
            processRunnerMock: mirroredProcessMock);

        var mirroredResult = await mirroredResolver.ResolveAsync(new DiffGuardEndpointResolutionRequest(
            new SecurityGuardrailOptions { EnableLlmJudge = true, PreferredJudgeModels = ["jetelain/Flint"] },
            TaskId: 0,
            UseWsl: true,
            WslDistribution: "Ubuntu"));

        Assert.Equal("http://[::1]:11434", mirroredResult.LlmEndpoint);
    }

    [Fact]
    public async Task ResolveAsync_WslGatewayResolution_SkipsNonIpLinesAndLoopbackResolvConf_AndPreservesUrlPath()
    {
        var catalogMock = new Mock<ILlmModelCatalogService>();
        catalogMock
            .Setup(c => c.GetAvailableModelsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new AvailableModelInfo("hf.co/jetelain/Flint:latest", "Flint")]);

        var processMock = new Mock<IProcessRunner>();
        processMock
            .Setup(p => p.RunAsync(
                It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Any(a => a.Contains("/dev/tcp/127.0.0.1/8080"))),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(1, string.Empty, "refused"));
        processMock
            .Setup(p => p.RunAsync(
                It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Any(a => a.Contains("ip route"))),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "fe80::1%eth0\n172.29.32.1\n", string.Empty));

        var resolver = CreateResolver(
            new LlmProviderOptions
            {
                ProviderType = LlmProviderType.OpenAiCompatible,
                OpenAiCompatible = new OpenAiCompatibleOptions { Endpoint = "http://localhost:8080/v1" }
            },
            catalogMock: catalogMock,
            processRunnerMock: processMock);

        var res = await resolver.ResolveAsync(new DiffGuardEndpointResolutionRequest(
            new SecurityGuardrailOptions { EnableLlmJudge = true, PreferredJudgeModels = ["jetelain/Flint"] },
            TaskId: 0,
            UseWsl: true,
            WslDistribution: "Ubuntu"));

        Assert.Equal("hf.co/jetelain/Flint:latest", res.LlmModel);
        Assert.Equal("http://172.29.32.1:8080/v1", res.LlmEndpoint);

        // Also verify /etc/resolv.conf fallback skips 127.0.0.53 and picks next nameserver
        var resolvProcessMock = new Mock<IProcessRunner>();
        resolvProcessMock
            .Setup(p => p.RunAsync(
                It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Any(a => a.Contains("/dev/tcp/"))),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(1, string.Empty, "refused"));
        resolvProcessMock
            .Setup(p => p.RunAsync(
                It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Any(a => a.Contains("ip route"))),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, string.Empty, string.Empty));
        resolvProcessMock
            .Setup(p => p.RunAsync(
                It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Any(a => a.Contains("/etc/resolv.conf"))),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "127.0.0.53\n10.255.255.254\n", string.Empty));

        var resolvResolver = CreateResolver(
            new LlmProviderOptions { ProviderType = LlmProviderType.Ollama, Endpoint = "http://127.0.0.1:11434" },
            catalogMock: catalogMock,
            processRunnerMock: resolvProcessMock);

        var resolvRes = await resolvResolver.ResolveAsync(new DiffGuardEndpointResolutionRequest(
            new SecurityGuardrailOptions { EnableLlmJudge = true, PreferredJudgeModels = ["jetelain/Flint"] },
            TaskId: 0,
            UseWsl: true,
            WslDistribution: "Ubuntu"));

        Assert.Equal("http://10.255.255.254:11434", resolvRes.LlmEndpoint);
    }

    [Fact]
    public async Task ResolveAsync_CatalogThrowsAndCoderModelFallback_HandlesGracefullyAndDetectsFamily()
    {
        var catalogMock = new Mock<ILlmModelCatalogService>();
        catalogMock
            .Setup(c => c.GetAvailableModelsAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Ollama unreachable"));

        var catalogErrResolver = CreateResolver(
            new LlmProviderOptions { ProviderType = LlmProviderType.Ollama },
            catalogMock: catalogMock);

        var errRes = await catalogErrResolver.ResolveAsync(new DiffGuardEndpointResolutionRequest(
            new SecurityGuardrailOptions { EnableLlmJudge = true, PreferredJudgeModels = ["security-judge"] },
            TaskId: 0,
            UseWsl: false,
            WslDistribution: null));

        Assert.False(errRes.UseLlmJudge);
        Assert.True(errRes.JudgeModelUnavailable);

        // CoderModelId fallback when no Implementation conversation exists
        var taskRepoMock = new Mock<ITaskRepository>();
        taskRepoMock
            .Setup(r => r.GetConversationsAsync(44, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var familyResolver = CreateResolver(
            new LlmProviderOptions
            {
                ProviderType = LlmProviderType.Ollama,
                CoderModelId = "gemma3:27b"
            },
            taskRepoMock: taskRepoMock);

        var familyRes = await familyResolver.ResolveAsync(new DiffGuardEndpointResolutionRequest(
            new SecurityGuardrailOptions { EnableLlmJudge = true, ExplicitJudgeModelId = "jetelain/Gemma-4-26B-A4B" },
            TaskId: 44,
            UseWsl: false,
            WslDistribution: null));

        Assert.Equal("gemma3:27b", familyRes.ImplementationModelId);
        Assert.NotNull(familyRes.ModelFamilyWarningNotice);
        Assert.Contains("gemma", familyRes.ModelFamilyWarningNotice!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ResolveAsync_DefaultOptions_DisablesLlmJudgeWithoutMarkingUnavailable()
    {
        var catalogMock = new Mock<ILlmModelCatalogService>(MockBehavior.Strict);
        var secretMock = new Mock<IApiKeySecretStore>(MockBehavior.Strict);
        var processMock = new Mock<IProcessRunner>(MockBehavior.Strict);

        var resolver = CreateResolver(
            new LlmProviderOptions { ProviderType = LlmProviderType.OllamaRouter, Endpoint = "http://localhost:11434" },
            secretStoreMock: secretMock,
            catalogMock: catalogMock,
            processRunnerMock: processMock);

        var res = await resolver.ResolveAsync(new DiffGuardEndpointResolutionRequest(
            new SecurityGuardrailOptions(),
            TaskId: 5,
            UseWsl: true,
            WslDistribution: "Ubuntu"));

        Assert.False(res.UseLlmJudge);
        Assert.False(res.JudgeModelUnavailable);
        Assert.Null(res.LlmProvider);
        Assert.Null(res.LlmModel);
        Assert.Null(res.LlmEndpoint);
        Assert.Null(res.ApiKey);
    }

    [Fact]
    public async Task ResolveAsync_WhenLlmJudgeExplicitlyEnabledWithEmptyPreferredList_ReturnsJudgeModelUnavailable()
    {
        var catalogMock = new Mock<ILlmModelCatalogService>(MockBehavior.Strict);

        var resolver = CreateResolver(
            new LlmProviderOptions { ProviderType = LlmProviderType.OllamaRouter, Endpoint = "http://192.168.1.50:11434" },
            catalogMock: catalogMock);

        var res = await resolver.ResolveAsync(new DiffGuardEndpointResolutionRequest(
            new SecurityGuardrailOptions { EnableLlmJudge = true },
            TaskId: 5,
            UseWsl: false,
            WslDistribution: null));

        Assert.False(res.UseLlmJudge);
        Assert.True(res.JudgeModelUnavailable);
        Assert.Null(res.LlmModel);
    }

    [Theory]
    [InlineData("https://proxy.corp/llm/v1/chat/completions", "https://proxy.corp/llm/v1")]
    [InlineData("http://192.168.1.50:1234/v1/models", "http://192.168.1.50:1234/v1")]
    [InlineData("http://192.168.1.50:8000", "http://192.168.1.50:8000")]
    public async Task ResolveAsync_OpenAiCompatible_StripsOperationSuffixesWithoutBlindlyAppendingV1(
        string configuredEndpoint,
        string expectedEndpoint)
    {
        var taskRepoMock = new Mock<ITaskRepository>();
        taskRepoMock
            .Setup(r => r.GetConversationsAsync(12, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Conversation { Id = 1, StageId = StandardStageIds.Implementation, ModelName = "gpt-4o", AttemptIndex = 1 }]);

        var secretStoreMock = new Mock<IApiKeySecretStore>();
        secretStoreMock.Setup(s => s.ResolveEffectiveOpenAiApiKey(expectedEndpoint)).Returns("sk-test");

        var resolver = CreateResolver(
            new LlmProviderOptions
            {
                ProviderType = LlmProviderType.OpenAiCompatible,
                OpenAiCompatible = new OpenAiCompatibleOptions { Endpoint = configuredEndpoint }
            },
            secretStoreMock: secretStoreMock,
            taskRepoMock: taskRepoMock);

        var res = await resolver.ResolveAsync(new DiffGuardEndpointResolutionRequest(
            new SecurityGuardrailOptions { EnableLlmJudge = true, ExplicitJudgeModelId = "gpt-4o-mini" },
            TaskId: 12,
            UseWsl: false,
            WslDistribution: null));

        Assert.True(res.UseLlmJudge);
        Assert.Equal("openai", res.LlmProvider);
        Assert.Equal(expectedEndpoint, res.LlmEndpoint);
        Assert.Equal("sk-test", res.ApiKey);
    }

    [Fact]
    public async Task ResolveAsync_WhenAirGappedModeBlocksNonLoopbackEndpointWithExplicitJudgeModel_DegradesCleanlyToStaticOnly()
    {
        var catalogMock = new Mock<ILlmModelCatalogService>(MockBehavior.Strict);
        var processMock = new Mock<IProcessRunner>(MockBehavior.Strict);

        var resolver = CreateResolver(
            new LlmProviderOptions
            {
                ProviderType = LlmProviderType.OpenAiCompatible,
                OpenAiCompatible = new OpenAiCompatibleOptions { Endpoint = "https://openrouter.ai/api/v1" }
            },
            catalogMock: catalogMock,
            processRunnerMock: processMock,
            securityOptions: new MutableOptionsMonitor<SecurityOptions>(new SecurityOptions { AirGappedMode = true }));

        var res = await resolver.ResolveAsync(new DiffGuardEndpointResolutionRequest(
            new SecurityGuardrailOptions { EnableLlmJudge = true, ExplicitJudgeModelId = "openai/gpt-4o-mini" },
            TaskId: 99,
            UseWsl: true,
            WslDistribution: "Ubuntu",
            ImplementationModelId: "qwen3:32b"));

        Assert.False(res.UseLlmJudge);
        Assert.True(res.JudgeModelUnavailable);
        Assert.Null(res.LlmModel);
        Assert.Null(res.LlmEndpoint);
        Assert.Null(res.ApiKey);
        catalogMock.VerifyNoOtherCalls();
        processMock.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ResolveAsync_WhenAirGappedModeWithWslLoopbackEndpoint_ValidatesBeforeTranslationAndTranslatesToWslGatewayIp()
    {
        var catalogMock = new Mock<ILlmModelCatalogService>();
        catalogMock
            .Setup(c => c.GetAvailableModelsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new AvailableModelInfo("qwen3-judge:latest", "Judge")]);

        var processMock = new Mock<IProcessRunner>();
        processMock
            .Setup(p => p.RunAsync(
                It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Any(a => a.Contains("/dev/tcp/127.0.0.1/"))),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(1, string.Empty, "connection refused"));
        processMock
            .Setup(p => p.RunAsync(
                It.Is<ProcessStartSpec>(s => s.FileName == "wsl.exe" && s.ArgumentList != null && s.ArgumentList.Any(a => a.Contains("ip route"))),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "172.24.16.1\n", string.Empty));

        var resolver = CreateResolver(
            new LlmProviderOptions { ProviderType = LlmProviderType.Ollama, Endpoint = "http://localhost:11434" },
            catalogMock: catalogMock,
            processRunnerMock: processMock,
            securityOptions: new MutableOptionsMonitor<SecurityOptions>(new SecurityOptions { AirGappedMode = true }));

        var res = await resolver.ResolveAsync(new DiffGuardEndpointResolutionRequest(
            new SecurityGuardrailOptions { EnableLlmJudge = true, ExplicitJudgeModelId = "qwen3-judge:latest" },
            TaskId: 100,
            UseWsl: true,
            WslDistribution: "Ubuntu"));

        Assert.True(res.UseLlmJudge);
        Assert.False(res.JudgeModelUnavailable);
        Assert.Equal("http://172.24.16.1:11434", res.LlmEndpoint);
    }

    [Fact]
    public async Task ResolveAsync_WhenAirGappedModeBlocksNonLoopbackOllamaRouterEndpoint_DegradesCleanlyToStaticOnly()
    {
        var catalogMock = new Mock<ILlmModelCatalogService>(MockBehavior.Strict);
        var processMock = new Mock<IProcessRunner>(MockBehavior.Strict);

        var resolver = CreateResolver(
            new LlmProviderOptions
            {
                ProviderType = LlmProviderType.OllamaRouter,
                Endpoint = "http://192.168.1.50:11434"
            },
            catalogMock: catalogMock,
            processRunnerMock: processMock,
            securityOptions: new MutableOptionsMonitor<SecurityOptions>(new SecurityOptions { AirGappedMode = true }));

        var res = await resolver.ResolveAsync(new DiffGuardEndpointResolutionRequest(
            new SecurityGuardrailOptions { EnableLlmJudge = true, ExplicitJudgeModelId = "qwen3-judge:latest" },
            TaskId: 101,
            UseWsl: true,
            WslDistribution: "Ubuntu",
            ImplementationModelId: "qwen3:32b"));

        Assert.False(res.UseLlmJudge);
        Assert.True(res.JudgeModelUnavailable);
        Assert.Null(res.LlmModel);
        Assert.Null(res.LlmEndpoint);
        Assert.Null(res.ApiKey);
        catalogMock.VerifyNoOtherCalls();
        processMock.VerifyNoOtherCalls();
    }
}
