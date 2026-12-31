using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Concurrency;
using NightCodeForge.Core.Inference;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Web.Services;

namespace NightCodeForge.Web.Tests;

/// <summary>
/// Test helper to create WorkerStateService instances with mock or stub options.
/// </summary>
public static class WorkerStateTestHelper
{
    public static WorkerStateService Create(
        IOperationsTelemetryService telemetryService,
        IOptions<LlmProviderOptions>? llmOptions = null,
        ILlmWorkerConcurrencyManager? concurrencyManager = null)
    {
        return new WorkerStateService(
            telemetryService,
            new StaticOptionsMonitor<LlmProviderOptions>(llmOptions?.Value ?? new LlmProviderOptions()),
            concurrencyManager ?? Mock.Of<ILlmWorkerConcurrencyManager>());
    }

    public static WorkerStateService Create(
        IOperationsTelemetryService telemetryService,
        int maxConcurrentTasks,
        ILlmWorkerConcurrencyManager? concurrencyManager = null)
    {
        return new WorkerStateService(
            telemetryService,
            new StaticOptionsMonitor<LlmProviderOptions>(new LlmProviderOptions { MaxConcurrentInferenceTasks = maxConcurrentTasks }),
            concurrencyManager ?? Mock.Of<ILlmWorkerConcurrencyManager>());
    }
}

