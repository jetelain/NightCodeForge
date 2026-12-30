using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services.Security;
using Xunit;

namespace NightCodeForge.Core.Tests.Security;

public sealed class EnvoyEgressAuditServiceTests
{
    private readonly Mock<IOperationsTelemetryService> _telemetryMock = new();
    private readonly EnvoyEgressAuditService _sut;

    public EnvoyEgressAuditServiceTests()
    {
        _sut = new EnvoyEgressAuditService(_telemetryMock.Object, NullLogger<EnvoyEgressAuditService>.Instance);
    }

    [Fact]
    public void IngestLogLine_BlockedTlsEntry_FormatsExactAlertMessageAndDispatchesTelemetry()
    {
        const string json =
            """{"timestamp":"2026-10-31T15:00:00Z","protocol":"TLS","sni":"malicious-domain.com","destination":"198.51.100.42:443","action":"BLOCKED"}""";

        EgressConnectionLogEntry? recorded = null;
        EgressBlockedEvent? blocked = null;
        _sut.OnEntryRecorded += e => recorded = e;
        _sut.OnBlockedConnectionDetected += b => blocked = b;

        var entry = _sut.IngestLogLine(json, workspaceId: 7, taskId: 42, sidecarContainerName: "ncf-envoy-task42");

        Assert.NotNull(entry);
        Assert.NotNull(recorded);
        Assert.NotNull(blocked);
        Assert.Equal("TLS", entry.Protocol);
        Assert.Equal("malicious-domain.com", entry.Sni);
        Assert.Equal("198.51.100.42:443", entry.Destination);
        Assert.Equal(ContainerEgressConstants.ActionBlocked, entry.Action);
        Assert.Equal(7, entry.WorkspaceId);
        Assert.Equal(42, entry.TaskId);
        Assert.Equal("ncf-envoy-task42", entry.SidecarContainerName);
        Assert.Equal("malicious-domain.com:443", blocked.DisplayTarget);
        Assert.Equal(
            "⚠️ Blocked outbound connection from sandbox: Attempted to reach 'malicious-domain.com:443' (not in allowed whitelist).",
            blocked.Message);

        _telemetryMock.Verify(t => t.RecordEgressBlocked(It.Is<EgressBlockedEvent>(e =>
            e.DisplayTarget == "malicious-domain.com:443" &&
            e.TaskId == 42 &&
            e.WorkspaceId == 7 &&
            e.Message == blocked.Message)), Times.Once);
    }

    [Fact]
    public void IngestLogLine_AllowedEntry_RecordsInBufferWithoutBlockedAlert()
    {
        const string json =
            """{"timestamp":"2026-10-31T15:00:01Z","protocol":"TLS","sni":"api.nuget.org","destination":"104.18.0.1:443","action":"ALLOWED"}""";

        var blockedRaised = false;
        _sut.OnBlockedConnectionDetected += _ => blockedRaised = true;

        var entry = _sut.IngestLogLine(json, workspaceId: 1, taskId: 2, sidecarContainerName: "ncf-envoy-w1");

        Assert.NotNull(entry);
        Assert.Equal(ContainerEgressConstants.ActionAllowed, entry.Action);
        Assert.False(blockedRaised);
        _telemetryMock.Verify(t => t.RecordEgressBlocked(It.IsAny<EgressBlockedEvent>()), Times.Never);
    }

    [Theory]
    [InlineData("api.nuget.org:443", "104.18.0.1:443", "api.nuget.org:443")]
    [InlineData("malicious-domain.com", "198.51.100.42:443", "malicious-domain.com:443")]
    [InlineData("malicious-domain.com", "[2001:db8::1]:8443", "malicious-domain.com:8443")]
    [InlineData("[2001:db8::1]:443", "[2001:db8::2]:8443", "[2001:db8::1]:443")]
    [InlineData("[2001:db8::1]", "[2001:db8::2]:8443", "[2001:db8::1]:8443")]
    [InlineData(null, "198.51.100.42:443", "198.51.100.42:443")]
    [InlineData("-", "198.51.100.42:443", "198.51.100.42:443")]
    [InlineData("2001:db8::1", "198.51.100.42:443", "[2001:db8::1]:443")]
    [InlineData("evil.example", "2001:db8::1", "evil.example")]
    public void FormatDisplayTarget_HandlesPortsIpv6AndMissingSniCleanly(
        string? sni,
        string destination,
        string expected)
    {
        var normalizedSni = sni == "-" ? null : sni;
        Assert.Equal(expected, EnvoyEgressAuditService.FormatDisplayTarget(normalizedSni, destination));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("[2026-10-31 15:00:00.000][1][info][main] initializing epoch 0")]
    [InlineData("{\"timestamp\":\"2026-10-31T15:00:00Z\",\"protocol\":\"TLS\"")]
    [InlineData("[1,2,3]")]
    [InlineData("{\"timestamp\":\"2026-10-31T15:00:00Z\",\"action\":\"UNKNOWN\",\"destination\":\"1.2.3.4:443\"}")]
    [InlineData("{\"timestamp\":\"2026-10-31T15:00:00Z\",\"action\":\"BLOCKED\",\"sni\":\"-\",\"destination\":\"\"}")]
    public void ParseLogLine_SkipsBlankNonJsonPartialOrUnrelatedLines(string rawLine)
    {
        var result = _sut.ParseLogLine(rawLine, workspaceId: 1, taskId: 1, sidecarContainerName: "ncf-envoy-t1");

        Assert.Null(result);
        Assert.Empty(_sut.GetRecentEntries());
    }

    [Fact]
    public void IngestLogLine_EnforcesRingBufferCapacity_AndSupportsWorkspaceTaskFilteringAndClear()
    {
        for (var i = 0; i < ContainerEgressConstants.DefaultAuditRingBufferCapacity + 15; i++)
        {
            var ws = i % 2 == 0 ? 1 : 2;
            var task = i % 3 == 0 ? 10 : 20;
            var line =
                $$"""{"timestamp":"2026-10-31T15:00:00Z","protocol":"HTTP","sni":"host-{{i}}.example","destination":"10.0.0.1:80","action":"ALLOWED"}""";
            _sut.IngestLogLine(line, ws, task, $"ncf-envoy-{ws}");
        }

        var all = _sut.GetRecentEntries();
        Assert.Equal(ContainerEgressConstants.DefaultAuditRingBufferCapacity, all.Count);
        Assert.StartsWith("host-214.example", all[0].Sni, StringComparison.Ordinal);

        var ws1Entries = _sut.GetRecentEntries(workspaceId: 1);
        Assert.All(ws1Entries, e => Assert.Equal(1, e.WorkspaceId));

        var task10Entries = _sut.GetRecentEntries(workspaceId: 1, taskId: 10, count: 5);
        Assert.True(task10Entries.Count <= 5);
        Assert.All(task10Entries, e =>
        {
            Assert.Equal(1, e.WorkspaceId);
            Assert.Equal(10, e.TaskId);
        });

        _sut.Clear(workspaceId: 1, taskId: 10);
        Assert.Empty(_sut.GetRecentEntries(workspaceId: 1, taskId: 10));
        Assert.NotEmpty(_sut.GetRecentEntries(workspaceId: 2));

        _sut.Clear();
        Assert.Empty(_sut.GetRecentEntries());
    }

    [Fact]
    public void ParseLogLine_OversizedLineExceedingCap_IsSkippedSafely()
    {
        var oversizedPayload = new string('a', 65_537);
        var line =
            $$"""{"timestamp":"2026-10-31T15:00:00Z","protocol":"TLS","sni":"{{oversizedPayload}}","destination":"1.2.3.4:443","action":"BLOCKED"}""";

        var result = _sut.ParseLogLine(line, workspaceId: 1, taskId: 1, sidecarContainerName: "ncf-envoy-t1");

        Assert.Null(result);
        _telemetryMock.Verify(t => t.RecordEgressBlocked(It.IsAny<EgressBlockedEvent>()), Times.Never);
    }

    [Fact]
    public void IngestLogLine_WhenSubscriberThrows_StillDispatchesTelemetryFirstAndInvokesOtherSubscribers()
    {
        const string json =
            """{"timestamp":"2026-10-31T15:00:00Z","protocol":"TLS","sni":"malicious-domain.com","destination":"198.51.100.42:443","action":"BLOCKED"}""";

        var callOrder = new List<string>();
        _telemetryMock
            .Setup(t => t.RecordEgressBlocked(It.IsAny<EgressBlockedEvent>()))
            .Callback(() => callOrder.Add("telemetry"));

        _sut.OnEntryRecorded += _ => throw new InvalidOperationException("broken entry subscriber");
        _sut.OnEntryRecorded += _ => callOrder.Add("entry-2");
        _sut.OnBlockedConnectionDetected += _ => throw new InvalidOperationException("broken blocked subscriber");
        _sut.OnBlockedConnectionDetected += _ => callOrder.Add("blocked-2");

        var entry = _sut.IngestLogLine(json, workspaceId: 1, taskId: 9, sidecarContainerName: "ncf-envoy-t9");

        Assert.NotNull(entry);
        Assert.Equal(["telemetry", "entry-2", "blocked-2"], callOrder);
        _telemetryMock.Verify(t => t.RecordEgressBlocked(It.IsAny<EgressBlockedEvent>()), Times.Once);
    }
}
