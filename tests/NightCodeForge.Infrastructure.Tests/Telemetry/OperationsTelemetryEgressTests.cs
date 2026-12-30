using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Security;
using NightCodeForge.Infrastructure.Hubs;
using NightCodeForge.Infrastructure.Telemetry;
using Xunit;

namespace NightCodeForge.Infrastructure.Tests.Telemetry;

public sealed class OperationsTelemetryEgressTests
{
    [Fact]
    public void InMemoryOperationsTelemetryService_RecordsBoundedEgressBlockedEventsNewestFirst()
    {
        var sut = new InMemoryOperationsTelemetryService(
            NullLogger<InMemoryOperationsTelemetryService>.Instance,
            maxLlmCalls: 10,
            maxShellCommands: 10,
            maxEgressBlockedEvents: 3);

        var raised = new List<EgressBlockedEvent>();
        sut.OnEgressBlocked += evt => raised.Add(evt);

        for (var i = 1; i <= 5; i++)
        {
            sut.RecordEgressBlocked(new EgressBlockedEvent(
                EventId: $"evt-{i}",
                Timestamp: DateTimeOffset.UtcNow.AddSeconds(i),
                Protocol: "TLS",
                Sni: $"blocked-{i}.example",
                Destination: "198.51.100.42:443",
                DisplayTarget: $"blocked-{i}.example:443",
                Message: $"⚠️ Blocked outbound connection from sandbox: Attempted to reach 'blocked-{i}.example:443' (not in allowed whitelist).",
                WorkspaceId: 1,
                TaskId: i));
        }

        var recent = sut.GetRecentEgressBlockedEvents(10);
        Assert.Equal(3, recent.Count);
        Assert.Equal(["evt-5", "evt-4", "evt-3"], recent.Select(e => e.EventId));
        Assert.Equal(5, raised.Count);
    }

    [Fact]
    public async Task OperationsTelemetryService_BroadcastsReceiveEgressBlockedOverSignalR()
    {
        var clientMock = new Mock<IOrchestratorHubClient>();
        var receivedTcs = new TaskCompletionSource<EgressBlockedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        clientMock.Setup(c => c.ReceiveEgressBlocked(It.IsAny<EgressBlockedEvent>()))
            .Callback<EgressBlockedEvent>(e => receivedTcs.TrySetResult(e))
            .Returns(Task.CompletedTask);

        var clientsMock = new Mock<IHubClients<IOrchestratorHubClient>>();
        clientsMock.SetupGet(c => c.All).Returns(clientMock.Object);

        var hubContextMock = new Mock<IHubContext<OrchestratorHub, IOrchestratorHubClient>>();
        hubContextMock.SetupGet(h => h.Clients).Returns(clientsMock.Object);

        var sut = new OperationsTelemetryService(
            hubContextMock.Object,
            NullLogger<OperationsTelemetryService>.Instance);

        var expected = new EgressBlockedEvent(
            EventId: "evt-signalr-1",
            Timestamp: DateTimeOffset.UtcNow,
            Protocol: "TLS",
            Sni: "malicious-domain.com",
            Destination: "198.51.100.42:443",
            DisplayTarget: "malicious-domain.com:443",
            Message: "⚠️ Blocked outbound connection from sandbox: Attempted to reach 'malicious-domain.com:443' (not in allowed whitelist).",
            WorkspaceId: 3,
            TaskId: 99,
            SidecarContainerName: "ncf-envoy-task99");

        sut.RecordEgressBlocked(expected);

        var actual = await receivedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(expected.EventId, actual.EventId);
        Assert.Equal(expected.Message, actual.Message);
    }
}
