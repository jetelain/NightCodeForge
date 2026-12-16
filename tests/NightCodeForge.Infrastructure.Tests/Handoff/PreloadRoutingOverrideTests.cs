using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Streaming;
using NightCodeForge.Infrastructure.Inference;

namespace NightCodeForge.Infrastructure.Tests.Handoff;

public class PreloadRoutingOverrideTests
{
    private sealed class CapturingHttpHandler : HttpMessageHandler
    {
        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastBody = request.Content != null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : null;

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"model\":\"m1\",\"loadAccepted\":true,\"selectedTarget\":\"Remote\"}")
            };
        }
    }

    private sealed class FixedOverrideProvider : IMachineRoutingOverrideProvider
    {
        public FixedOverrideProvider(MachineRoutingTargetOverride currentOverride) => CurrentOverride = currentOverride;
        public MachineRoutingTargetOverride CurrentOverride { get; }
        public event Action<MachineRoutingTargetOverride>? RoutingOverrideChanged
        {
            add { }
            remove { }
        }
    }

    [Theory]
    [InlineData("Local", MachineRoutingTargetOverride.RemapLocalToRemote, "Remote")]
    [InlineData(null, MachineRoutingTargetOverride.ForceRemote, "Remote")]
    [InlineData("Local", MachineRoutingTargetOverride.ForceAuto, null)]
    [InlineData("Remote", MachineRoutingTargetOverride.None, "Remote")]
    public async Task OllamaRouterModelPreloadService_AppliesRoutingTargetOverrideToRequestPayload(
        string? inputTarget,
        MachineRoutingTargetOverride overridePolicy,
        string? expectedRequestTarget)
    {
        var handler = new CapturingHttpHandler();
        using var client = new HttpClient(handler);
        var opsMock = new Mock<IOperationsControlService>();
        opsMock.SetupGet(o => o.IsPaused).Returns(false);

        var service = new OllamaRouterModelPreloadService(
            client,
            opsMock.Object,
            new Mock<IAgentActivityStreamer>().Object,
            new Mock<IOperationsTelemetryService>().Object,
            new NightCodeForge.Core.Inference.StaticOptionsMonitor<LlmEndpointOptions>(new LlmEndpointOptions { Endpoint = "http://localhost:11434" }),
            new FixedOverrideProvider(overridePolicy),
            new NightCodeForge.Core.Inference.StaticOptionsMonitor<SecurityOptions>(new SecurityOptions()),
            NullLogger<OllamaRouterModelPreloadService>.Instance);

        await service.PreloadModelAsync("qwen3:32b", new ModelPreloadOptions(Target: inputTarget));

        Assert.NotNull(handler.LastBody);
        using var json = JsonDocument.Parse(handler.LastBody!);
        var targetProp = json.RootElement.GetProperty("target");
        if (expectedRequestTarget == null)
        {
            Assert.Equal(JsonValueKind.Null, targetProp.ValueKind);
        }
        else
        {
            Assert.Equal(expectedRequestTarget, targetProp.GetString());
        }
    }
}
