using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Tailscale;
using NightCodeForge.Infrastructure.Tailscale;

namespace NightCodeForge.Infrastructure.Tests.Handoff;

public sealed class TaildropTransferServiceTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"ncf_taildrop_test_{Guid.NewGuid():N}");

    public TaildropTransferServiceTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private const string SampleStatusJson = """
        {
          "BackendState": "Running",
          "Self": {
            "HostName": "desktop-rig",
            "DNSName": "desktop-rig.tail1234.ts.net.",
            "TailscaleIPs": ["100.64.0.1"]
          },
          "Peer": {
            "nodekey:1": {
              "HostName": "laptop-pro",
              "DNSName": "laptop-pro.tail1234.ts.net.",
              "OS": "linux",
              "Online": true,
              "TailscaleIPs": ["100.64.0.2"]
            },
            "nodekey:2": {
              "HostName": "alpha-offline",
              "DNSName": "alpha-offline.tail1234.ts.net.",
              "OS": "windows",
              "Online": false,
              "TailscaleIPs": ["100.64.0.3"]
            }
          }
        }
        """;

    [Fact]
    public void StatusParser_GetPeers_ParsesAndSortsOnlineFirst()
    {
        var peers = TailscaleStatusParser.GetPeers(SampleStatusJson);

        Assert.Equal(2, peers.Count);
        Assert.Equal("laptop-pro", peers[0].HostName);
        Assert.True(peers[0].Online);
        Assert.Equal("laptop-pro.tail1234.ts.net", peers[0].DnsName);
        Assert.Equal("laptop-pro.tail1234.ts.net", peers[0].TargetName);

        Assert.Equal("alpha-offline", peers[1].HostName);
        Assert.False(peers[1].Online);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("-badflag")]
    [InlineData("laptop:22")]
    [InlineData("laptop with space")]
    [InlineData("laptop/path")]
    [InlineData("laptop\\path")]
    [InlineData("laptop\nbad")]
    public void ValidatePeerTarget_RejectsUnsafeTargets(string target)
    {
        var cli = new Mock<ITailscaleCliRunner>();
        var engine = new Mock<IHandoffBundleEngine>();
        var svc = new TaildropTransferService(cli.Object, engine.Object, NullLogger<TaildropTransferService>.Instance);

        Assert.Throws<HandoffSecurityException>(() => svc.ValidatePeerTarget(target));
    }

    [Fact]
    public async Task ProbePeersAsync_WhenDaemonOfflineOrCliMissing_ReturnsActionableOfflineStatus()
    {
        var cli = new Mock<ITailscaleCliRunner>();
        cli.Setup(c => c.RunAsync(It.Is<IReadOnlyList<string>>(a => a.SequenceEqual(new[] { "version" })), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TailscaleCliResult(1, string.Empty, "not installed"));

        var svc = new TaildropTransferService(cli.Object, Mock.Of<IHandoffBundleEngine>(), NullLogger<TaildropTransferService>.Instance);
        var missingCli = await svc.ProbePeersAsync();
        Assert.False(missingCli.IsAvailable);
        Assert.Contains("Local .ncf-handoff file export/import remains available", missingCli.ErrorMessage);

        cli.Setup(c => c.RunAsync(It.Is<IReadOnlyList<string>>(a => a.SequenceEqual(new[] { "version" })), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TailscaleCliResult(0, "1.78.0", string.Empty));
        cli.Setup(c => c.RunAsync(It.Is<IReadOnlyList<string>>(a => a.SequenceEqual(new[] { "status", "--json" })), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TailscaleCliResult(0, """{"BackendState":"NeedsLogin"}""", string.Empty));

        var unauth = await svc.ProbePeersAsync();
        Assert.False(unauth.IsAvailable);
        Assert.Contains("tailscale up", unauth.ErrorMessage);
    }

    [Fact]
    public async Task SendBundleAsync_SendsFileWithTrailingColon_AndSurfacesOperatorPermissionError()
    {
        var bundlePath = Path.Combine(_tempDir, "test.ncf-handoff");
        await File.WriteAllTextAsync(bundlePath, "dummy");

        var recordedArgs = new List<string[]>();
        var cli = new Mock<ITailscaleCliRunner>();
        cli.Setup(c => c.RunAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<string>, int, CancellationToken>((args, _, _) => recordedArgs.Add(args.ToArray()))
            .ReturnsAsync((IReadOnlyList<string> args, int _, CancellationToken _) => args[0] switch
            {
                "version" => new TailscaleCliResult(0, "1.78.0", string.Empty),
                "status" => new TailscaleCliResult(0, SampleStatusJson, string.Empty),
                "file" => new TailscaleCliResult(0, string.Empty, string.Empty),
                _ => new TailscaleCliResult(1, string.Empty, "unexpected")
            });

        var svc = new TaildropTransferService(cli.Object, Mock.Of<IHandoffBundleEngine>(), NullLogger<TaildropTransferService>.Instance);
        await svc.SendBundleAsync(bundlePath, "laptop-pro.tail1234.ts.net");

        Assert.Contains(recordedArgs, a => a.SequenceEqual(["file", "cp", bundlePath, "laptop-pro.tail1234.ts.net:"]));

        // Operator permission failure
        cli.Setup(c => c.RunAsync(It.Is<IReadOnlyList<string>>(a => a[0] == "file"), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TailscaleCliResult(1, string.Empty, "access denied: requires operator permissions"));

        var ex = await Assert.ThrowsAsync<HandoffException>(() => svc.SendBundleAsync(bundlePath, "laptop-pro"));
        Assert.Contains("--operator", ex.Message);
    }

    [Fact]
    public async Task ReceiveBundlesAsync_FiltersNcfHandoffArchives_AndHandlesCorruptArchiveGracefully()
    {
        var incomingDir = Path.Combine(_tempDir, "incoming");
        Directory.CreateDirectory(incomingDir);

        var validBundle = Path.Combine(incomingDir, "good.ncf-handoff");
        var badBundle = Path.Combine(incomingDir, "bad.ncf-handoff");
        var unrelated = Path.Combine(incomingDir, "notes.txt");
        await File.WriteAllTextAsync(validBundle, "zip-ok");
        await File.WriteAllTextAsync(badBundle, "zip-bad");
        await File.WriteAllTextAsync(unrelated, "ignore");

        var cli = new Mock<ITailscaleCliRunner>();
        cli.Setup(c => c.RunAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<string> args, int _, CancellationToken _) => args[0] switch
            {
                "version" => new TailscaleCliResult(0, "1.78.0", string.Empty),
                "status" => new TailscaleCliResult(0, SampleStatusJson, string.Empty),
                "file" => new TailscaleCliResult(0, string.Empty, string.Empty),
                _ => new TailscaleCliResult(1, string.Empty, "unexpected")
            });

        var engine = new Mock<IHandoffBundleEngine>();
        engine.Setup(e => e.InspectBundleAsync(validBundle, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HandoffManifest { BundleId = Guid.NewGuid(), SourceMachineName = "desktop-rig" });
        engine.Setup(e => e.InspectBundleAsync(badBundle, false, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HandoffIntegrityException("Corrupted archive checksum"));

        var svc = new TaildropTransferService(cli.Object, engine.Object, NullLogger<TaildropTransferService>.Instance);
        var received = await svc.ReceiveBundlesAsync(incomingDir);

        Assert.Equal(2, received.Count);
        var goodItem = Assert.Single(received, r => r.FileName == "good.ncf-handoff");
        Assert.NotNull(goodItem.Manifest);
        Assert.Null(goodItem.InspectionError);

        var badItem = Assert.Single(received, r => r.FileName == "bad.ncf-handoff");
        Assert.Null(badItem.Manifest);
        Assert.Contains("Corrupted archive", badItem.InspectionError);
    }

    [Fact]
    public void StatusParser_GetPeers_PrefersIpv4OverIpv6WhenDnsAndHostAreMissing()
    {
        const string json = """
            {
              "BackendState": "Running",
              "Peer": {
                "nodekey:1": {
                  "HostName": "",
                  "DNSName": "",
                  "OS": "linux",
                  "Online": true,
                  "TailscaleIPs": ["fd7a:115c:a1e0::1", "100.64.0.99"]
                }
              }
            }
            """;

        var peers = TailscaleStatusParser.GetPeers(json);
        var peer = Assert.Single(peers);
        Assert.Equal("100.64.0.99", peer.TargetName);

        var svc = new TaildropTransferService(Mock.Of<ITailscaleCliRunner>(), Mock.Of<IHandoffBundleEngine>(), NullLogger<TaildropTransferService>.Instance);
        Assert.Equal("100.64.0.99", svc.ValidatePeerTarget(peer.TargetName));
    }

    [Fact]
    public async Task ReceiveBundlesAsync_WhenInspectThrowsJsonException_PopulatesInspectionErrorWithoutCrashing()
    {
        var incomingDir = Path.Combine(_tempDir, "incoming-json-err");
        Directory.CreateDirectory(incomingDir);
        var corruptJsonZip = Path.Combine(incomingDir, "badjson.ncf-handoff");
        await File.WriteAllTextAsync(corruptJsonZip, "placeholder");

        var cli = new Mock<ITailscaleCliRunner>();
        cli.Setup(c => c.RunAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<string> args, int _, CancellationToken _) => args[0] switch
            {
                "version" => new TailscaleCliResult(0, "1.78.0", string.Empty),
                "status" => new TailscaleCliResult(0, SampleStatusJson, string.Empty),
                "file" => new TailscaleCliResult(0, string.Empty, string.Empty),
                _ => new TailscaleCliResult(1, string.Empty, "unexpected")
            });

        var engine = new Mock<IHandoffBundleEngine>();
        engine.Setup(e => e.InspectBundleAsync(corruptJsonZip, false, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new JsonException("Invalid manifest JSON"));

        var svc = new TaildropTransferService(cli.Object, engine.Object, NullLogger<TaildropTransferService>.Instance);
        var received = await svc.ReceiveBundlesAsync(incomingDir);

        var item = Assert.Single(received);
        Assert.Null(item.Manifest);
        Assert.Contains("Invalid manifest JSON", item.InspectionError);
    }

    [Theory]
    [InlineData("taildrop: target peer not found", "exit code", "disabled")]
    [InlineData("Taildrop is not enabled on this tailnet", "disabled", "not running")]
    [InlineData("tailscale is not running", "offline or unauthenticated", "disabled")]
    [InlineData("access denied: operator required", "operator permissions", "disabled")]
    [InlineData("unknown socket timeout", "exit code", "disabled")]
    public async Task SendBundleAsync_ClassifiesTaildropErrorsAccurately(
        string stderr,
        string expectedSubstring,
        string unexpectedSubstring)
    {
        var bundlePath = Path.Combine(_tempDir, $"err-{Guid.NewGuid():N}.ncf-handoff");
        await File.WriteAllTextAsync(bundlePath, "dummy");

        var cli = new Mock<ITailscaleCliRunner>();
        cli.Setup(c => c.RunAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<string> args, int _, CancellationToken _) => args[0] switch
            {
                "version" => new TailscaleCliResult(0, "1.78.0", string.Empty),
                "status" => new TailscaleCliResult(0, SampleStatusJson, string.Empty),
                "file" => new TailscaleCliResult(1, string.Empty, stderr),
                _ => new TailscaleCliResult(1, string.Empty, "unexpected")
            });

        var svc = new TaildropTransferService(cli.Object, Mock.Of<IHandoffBundleEngine>(), NullLogger<TaildropTransferService>.Instance);
        var ex = await Assert.ThrowsAsync<HandoffException>(() => svc.SendBundleAsync(bundlePath, "laptop-pro"));

        Assert.Contains(expectedSubstring, ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(unexpectedSubstring, ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SendAndReceive_ErrorAndEmptyPaths_BehaveAsExpected()
    {
        var cli = new Mock<ITailscaleCliRunner>();
        cli.Setup(c => c.RunAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TailscaleCliResult(0, "1.78.0", string.Empty));
        cli.Setup(c => c.RunAsync(It.Is<IReadOnlyList<string>>(a => a[0] == "status"), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TailscaleCliResult(0, """{"BackendState":"Stopped"}""", string.Empty));

        var svc = new TaildropTransferService(cli.Object, Mock.Of<IHandoffBundleEngine>(), NullLogger<TaildropTransferService>.Instance);

        await Assert.ThrowsAsync<FileNotFoundException>(() => svc.SendBundleAsync(Path.Combine(_tempDir, "missing.ncf-handoff"), "laptop"));

        var existingBundle = Path.Combine(_tempDir, "present.ncf-handoff");
        await File.WriteAllTextAsync(existingBundle, "data");
        await Assert.ThrowsAsync<HandoffException>(() => svc.SendBundleAsync(existingBundle, "laptop"));

        // Online, empty queue, then CLI failure on receive
        cli.Setup(c => c.RunAsync(It.Is<IReadOnlyList<string>>(a => a[0] == "status"), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TailscaleCliResult(0, SampleStatusJson, string.Empty));
        cli.Setup(c => c.RunAsync(It.Is<IReadOnlyList<string>>(a => a[0] == "file"), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TailscaleCliResult(0, string.Empty, string.Empty));

        var emptyDir = Path.Combine(_tempDir, "empty-incoming");
        Assert.Empty(await svc.ReceiveBundlesAsync(emptyDir));

        cli.Setup(c => c.RunAsync(It.Is<IReadOnlyList<string>>(a => a[0] == "file"), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TailscaleCliResult(1, string.Empty, "tailscale is not running"));
        await Assert.ThrowsAsync<HandoffException>(() => svc.ReceiveBundlesAsync(emptyDir));
    }
}
