using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Streaming;
using NightCodeForge.Infrastructure.Inference;
using Xunit;

namespace NightCodeForge.Infrastructure.Tests.Inference;

public class OllamaModelPreloadServicePauseTests
{
    private const int ExpectedMaxErrorDetailLength = 256;

    private class FakeHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;

        public FakeHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(_handler(request));
        }
    }

    [Fact]
    public async Task PreloadModelAsync_WhenOperationsPaused_ThrowsOperationsPausedException()
    {
        var opsMock = new Mock<IOperationsControlService>();
        opsMock.Setup(o => o.IsPaused).Returns(true);
        var streamerMock = new Mock<IAgentActivityStreamer>();
        var telemetryMock = new Mock<IOperationsTelemetryService>();

        bool httpCalled = false;
        var httpClient = new HttpClient(new FakeHttpMessageHandler(req =>
        {
            httpCalled = true;
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));

        var options = new NightCodeForge.Core.Inference.StaticOptionsMonitor<LlmEndpointOptions>(new LlmEndpointOptions { Endpoint = "http://localhost:11434" });
        var service = new OllamaModelPreloadService(
            httpClient,
            opsMock.Object,
            streamerMock.Object,
            telemetryMock.Object,
            options,
            NullLogger<OllamaModelPreloadService>.Instance);

        await Assert.ThrowsAsync<OperationsPausedException>(() =>
            service.PreloadModelAsync("qwen2.5-coder:32b"));

        Assert.False(httpCalled);
    }

    [Fact]
    public async Task PreloadModelAsync_WhenOperationsNotPaused_SendsPostRequest()
    {
        var opsMock = new Mock<IOperationsControlService>();
        opsMock.Setup(o => o.IsPaused).Returns(false);
        var streamerMock = new Mock<IAgentActivityStreamer>();
        var telemetryMock = new Mock<IOperationsTelemetryService>();

        bool httpCalled = false;
        var httpClient = new HttpClient(new FakeHttpMessageHandler(req =>
        {
            httpCalled = true;
            Assert.Contains("api/generate", req.RequestUri!.ToString());
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));

        var options = new NightCodeForge.Core.Inference.StaticOptionsMonitor<LlmEndpointOptions>(new LlmEndpointOptions { Endpoint = "http://localhost:11434" });
        var service = new OllamaModelPreloadService(
            httpClient,
            opsMock.Object,
            streamerMock.Object,
            telemetryMock.Object,
            options,
            NullLogger<OllamaModelPreloadService>.Instance);

        var result = await service.PreloadModelAsync("qwen2.5-coder:32b");

        Assert.True(result.Success);
        Assert.True(result.LoadAccepted);
        Assert.True(httpCalled);
    }

    [Theory]
    [InlineData(null, JsonValueKind.String, "15m", null)]
    [InlineData(0, JsonValueKind.String, "15m", null)]
    [InlineData(-1, JsonValueKind.Number, "-1", -1)]
    [InlineData(-5, JsonValueKind.Number, "-1", -1)]
    [InlineData(900, JsonValueKind.String, "900s", 900)]
    public async Task PreloadModelAsync_FormatsKeepAliveAccordingToOptions(
        int? keepAliveSeconds,
        JsonValueKind expectedKind,
        string expectedDisplay,
        int? expectedEffectiveKeepAliveSeconds)
    {
        var opsMock = new Mock<IOperationsControlService>();
        opsMock.Setup(o => o.IsPaused).Returns(false);
        var streamerMock = new Mock<IAgentActivityStreamer>();
        var telemetryMock = new Mock<IOperationsTelemetryService>();

        string? capturedBody = null;
        var httpClient = new HttpClient(new FakeHttpMessageHandler(req =>
        {
            capturedBody = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));

        var options = new NightCodeForge.Core.Inference.StaticOptionsMonitor<LlmEndpointOptions>(new LlmEndpointOptions { Endpoint = "http://localhost:11434" });
        var service = new OllamaModelPreloadService(
            httpClient,
            opsMock.Object,
            streamerMock.Object,
            telemetryMock.Object,
            options,
            NullLogger<OllamaModelPreloadService>.Instance);

        var result = await service.PreloadModelAsync("qwen2.5-coder:32b", new ModelPreloadOptions(KeepAliveSeconds: keepAliveSeconds, TaskId: 7));

        Assert.True(result.Success);
        Assert.Equal(expectedEffectiveKeepAliveSeconds, result.KeepAliveSeconds);
        Assert.NotNull(capturedBody);

        using var doc = JsonDocument.Parse(capturedBody);
        var keepAliveProp = doc.RootElement.GetProperty("keep_alive");
        Assert.Equal(expectedKind, keepAliveProp.ValueKind);

        if (expectedKind == JsonValueKind.Number)
        {
            Assert.Equal(-1, keepAliveProp.GetInt32());
            Assert.Contains("\"keep_alive\":-1", capturedBody);
            Assert.DoesNotContain("\"keep_alive\":\"-1\"", capturedBody);
        }
        else
        {
            Assert.Equal(expectedDisplay, keepAliveProp.GetString());
            Assert.Contains($"\"keep_alive\":\"{expectedDisplay}\"", capturedBody);
        }

        telemetryMock.Verify(t => t.RecordModelPreload(It.Is<ModelPreloadTelemetryRecord>(r =>
            r.IsActive &&
            !r.Success &&
            r.KeepAliveSeconds == expectedEffectiveKeepAliveSeconds)), Times.Once);

        telemetryMock.Verify(t => t.RecordModelPreload(It.Is<ModelPreloadTelemetryRecord>(r =>
            !r.IsActive &&
            r.Success &&
            r.KeepAliveSeconds == expectedEffectiveKeepAliveSeconds)), Times.Once);

        streamerMock.Verify(s => s.BroadcastAsync(It.Is<AgentActivityEvent>(e =>
            e.Kind == AgentActivityKind.OptimizationAction &&
            e.TaskId == 7 &&
            e.Metadata != null &&
            Equals(e.Metadata[AgentActivityMetadataKeys.ActionType], AgentActivityMetadataKeys.ActionTypeJitModelPreload) &&
            Equals(e.Metadata[AgentActivityMetadataKeys.KeepAlive], expectedDisplay)), default), Times.Once);
    }

    [Fact]
    public async Task PreloadModelAsync_WhenNonSuccessStatus_RecordsFailureAndBroadcastsNotice()
    {
        var opsMock = new Mock<IOperationsControlService>();
        opsMock.Setup(o => o.IsPaused).Returns(false);
        var streamerMock = new Mock<IAgentActivityStreamer>();
        var telemetryMock = new Mock<IOperationsTelemetryService>();

        var httpClient = new HttpClient(new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError)));
        var options = new NightCodeForge.Core.Inference.StaticOptionsMonitor<LlmEndpointOptions>(new LlmEndpointOptions { Endpoint = "http://localhost:11434" });
        var service = new OllamaModelPreloadService(
            httpClient,
            opsMock.Object,
            streamerMock.Object,
            telemetryMock.Object,
            options,
            NullLogger<OllamaModelPreloadService>.Instance);

        var result = await service.PreloadModelAsync("qwen2.5-coder:32b");

        Assert.False(result.Success);
        Assert.False(result.LoadAccepted ?? true);
        Assert.Equal("Generate returned HTTP InternalServerError", result.Reason);
        telemetryMock.Verify(t => t.RecordModelPreload(It.Is<ModelPreloadTelemetryRecord>(r =>
            !r.Success && !r.IsActive && r.Model == "qwen2.5-coder:32b")), Times.Once);
        streamerMock.Verify(s => s.BroadcastAsync(It.Is<AgentActivityEvent>(e =>
            e.Kind == AgentActivityKind.Notice && e.Content.Contains("JIT Model Preload Warning")), default), Times.Once);
    }

    [Fact]
    public async Task PreloadModelAsync_WhenNonSuccessStatusContainsOllamaErrorJson_SurfacesErrorDetailInReason()
    {
        var opsMock = new Mock<IOperationsControlService>();
        opsMock.Setup(o => o.IsPaused).Returns(false);
        var streamerMock = new Mock<IAgentActivityStreamer>();
        var telemetryMock = new Mock<IOperationsTelemetryService>();

        const string ollamaErrorBody = "{\"error\":\"time: missing unit in duration \\\"-1\\\"\"}";
        var httpClient = new HttpClient(new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent(ollamaErrorBody, Encoding.UTF8, "application/json")
        }));
        var options = new NightCodeForge.Core.Inference.StaticOptionsMonitor<LlmEndpointOptions>(new LlmEndpointOptions { Endpoint = "http://localhost:11434" });
        var service = new OllamaModelPreloadService(
            httpClient,
            opsMock.Object,
            streamerMock.Object,
            telemetryMock.Object,
            options,
            NullLogger<OllamaModelPreloadService>.Instance);

        var result = await service.PreloadModelAsync("qwen2.5-coder:32b");

        const string expectedReason = "Generate returned HTTP BadRequest: time: missing unit in duration \"-1\"";
        Assert.False(result.Success);
        Assert.False(result.LoadAccepted ?? true);
        Assert.Equal(expectedReason, result.Reason);

        telemetryMock.Verify(t => t.RecordModelPreload(It.Is<ModelPreloadTelemetryRecord>(r =>
            !r.Success && !r.IsActive && r.Reason != null && r.Reason.Contains(expectedReason))), Times.Once);

        streamerMock.Verify(s => s.BroadcastAsync(It.Is<AgentActivityEvent>(e =>
            e.Kind == AgentActivityKind.Notice &&
            e.Content.Contains(expectedReason) &&
            e.Metadata != null &&
            Equals(e.Metadata[AgentActivityMetadataKeys.Reason], expectedReason)), default), Times.Once);
    }

    [Fact]
    public async Task PreloadModelAsync_WhenNonSuccessStatusContainsPlainTextError_NormalizesAndTruncatesReason()
    {
        var opsMock = new Mock<IOperationsControlService>();
        opsMock.Setup(o => o.IsPaused).Returns(false);
        var streamerMock = new Mock<IAgentActivityStreamer>();
        var telemetryMock = new Mock<IOperationsTelemetryService>();

        var longRawBody = $"line1\r\nline2\n{new string('x', 300)}";
        var httpClient = new HttpClient(new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.BadGateway)
        {
            Content = new StringContent(longRawBody, Encoding.UTF8, "text/plain")
        }));
        var options = new NightCodeForge.Core.Inference.StaticOptionsMonitor<LlmEndpointOptions>(new LlmEndpointOptions { Endpoint = "http://localhost:11434" });
        var service = new OllamaModelPreloadService(
            httpClient,
            opsMock.Object,
            streamerMock.Object,
            telemetryMock.Object,
            options,
            NullLogger<OllamaModelPreloadService>.Instance);

        var result = await service.PreloadModelAsync("qwen2.5-coder:32b");

        const string prefix = "Generate returned HTTP BadGateway: ";
        Assert.False(result.Success);
        Assert.NotNull(result.Reason);
        Assert.StartsWith(prefix, result.Reason);

        var detail = result.Reason[prefix.Length..];
        Assert.DoesNotContain('\r', detail);
        Assert.DoesNotContain('\n', detail);
        Assert.StartsWith("line1 line2 ", detail);
        Assert.EndsWith("...", detail);
        Assert.Equal(ExpectedMaxErrorDetailLength, detail.Length);
    }

    [Fact]
    public async Task PreloadModelAsync_WhenNonSuccessStatusContainsWhitespaceBody_OmitsEmptyDetail()
    {
        var service = CreateService(_ => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("   \r\n\t  ", Encoding.UTF8, "text/plain")
        });

        var result = await service.PreloadModelAsync("qwen2.5-coder:32b");

        Assert.False(result.Success);
        Assert.Equal("Generate returned HTTP BadRequest", result.Reason);
    }

    [Fact]
    public async Task PreloadModelAsync_WhenNonSuccessStatusContainsEmptyErrorJson_OmitsEmptyDetail()
    {
        var service = CreateService(_ => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("{\"error\":\"   \"}", Encoding.UTF8, "application/json")
        });

        var result = await service.PreloadModelAsync("qwen2.5-coder:32b");

        Assert.False(result.Success);
        Assert.Equal("Generate returned HTTP BadRequest", result.Reason);
    }

    [Fact]
    public async Task PreloadModelAsync_WhenNonSuccessStatusContainsEmptyErrorJsonWithOtherFields_PreservesNormalizedBody()
    {
        var service = CreateService(_ => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("{\"error\":\"\",\"detail\":\"out of memory\"}", Encoding.UTF8, "application/json")
        });

        var result = await service.PreloadModelAsync("qwen2.5-coder:32b");

        Assert.False(result.Success);
        Assert.NotNull(result.Reason);
        Assert.Contains("out of memory", result.Reason);
    }

    [Fact]
    public async Task PreloadModelAsync_WhenNonSuccessStatusContainsMalformedJsonObject_FallsBackToNormalizedRawText()
    {
        var service = CreateService(_ => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("{not valid json\nline2", Encoding.UTF8, "application/json")
        });

        var result = await service.PreloadModelAsync("qwen2.5-coder:32b");

        Assert.False(result.Success);
        Assert.Equal("Generate returned HTTP BadRequest: {not valid json line2", result.Reason);
    }

    [Fact]
    public async Task PreloadModelAsync_WhenNonSuccessStatusContainsJsonErrorWithWhitespaceAndExcessLength_ExtractsNormalizesAndTruncates()
    {
        var errorPayload = JsonSerializer.Serialize(new { error = $"part1\r\n\t   part2  {new string('e', 300)}" });
        var service = CreateService(_ => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent(errorPayload, Encoding.UTF8, "application/json")
        });

        var result = await service.PreloadModelAsync("qwen2.5-coder:32b");

        const string prefix = "Generate returned HTTP BadRequest: ";
        Assert.False(result.Success);
        Assert.NotNull(result.Reason);
        Assert.StartsWith(prefix, result.Reason);

        var detail = result.Reason[prefix.Length..];
        Assert.StartsWith("part1 part2 ", detail);
        Assert.EndsWith("...", detail);
        Assert.True(detail.Length <= ExpectedMaxErrorDetailLength);
        Assert.DoesNotContain('\r', detail);
        Assert.DoesNotContain('\n', detail);
        Assert.DoesNotContain('\t', detail);
    }

    [Fact]
    public async Task PreloadModelAsync_WhenNonSuccessStatusBodyHasExactMaxLengthPlusTrailingWhitespace_DoesNotTruncate()
    {
        var exactContent = new string('a', ExpectedMaxErrorDetailLength);
        var service = CreateService(_ => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent($"{exactContent}   \r\n", Encoding.UTF8, "text/plain")
        });

        var result = await service.PreloadModelAsync("qwen2.5-coder:32b");

        Assert.False(result.Success);
        Assert.Equal($"Generate returned HTTP BadRequest: {exactContent}", result.Reason);
    }

    [Fact]
    public async Task PreloadModelAsync_WhenNonSuccessStatusBodyHasSurrogatePairAtTruncationBoundary_DoesNotSplitSurrogatePair()
    {
        var body = $"{new string('a', 252)}😀tail";
        var service = CreateService(_ => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent(body, Encoding.UTF8, "text/plain")
        });

        var result = await service.PreloadModelAsync("qwen2.5-coder:32b");

        const string prefix = "Generate returned HTTP BadRequest: ";
        Assert.False(result.Success);
        Assert.NotNull(result.Reason);
        Assert.StartsWith(prefix, result.Reason);

        var detail = result.Reason[prefix.Length..];
        Assert.EndsWith("...", detail);
        Assert.True(detail.Length <= ExpectedMaxErrorDetailLength);
        Assert.False(char.IsHighSurrogate(detail[detail.Length - 4]));
        Assert.All(detail, ch => Assert.False(char.IsSurrogate(ch)));
    }

    [Fact]
    public async Task PreloadModelAsync_WhenNonSuccessStatusBodyIsOversized_ReadsBoundedPrefixOnly()
    {
        var oversizedBytes = Encoding.UTF8.GetBytes(new string('z', 128 * 1024));
        var trackingStream = new TrackingReadStream(oversizedBytes);
        var service = CreateService(_ => new HttpResponseMessage(HttpStatusCode.BadGateway)
        {
            Content = new NonBufferingStreamContent(trackingStream, "text/plain")
        });

        var result = await service.PreloadModelAsync("qwen2.5-coder:32b");

        const string prefix = "Generate returned HTTP BadGateway: ";
        Assert.False(result.Success);
        Assert.NotNull(result.Reason);
        Assert.StartsWith(prefix, result.Reason);

        var detail = result.Reason[prefix.Length..];
        Assert.EndsWith("...", detail);
        Assert.Equal(ExpectedMaxErrorDetailLength, detail.Length);
        Assert.True(trackingStream.TotalBytesRead < 16 * 1024, $"Expected bounded read < 16KB, got {trackingStream.TotalBytesRead} bytes.");
    }

    [Fact]
    public async Task PreloadModelAsync_WhenReadingErrorBodyThrowsIOException_FallsBackToStatusReason()
    {
        var telemetryMock = new Mock<IOperationsTelemetryService>();
        var service = CreateService(
            _ => new HttpResponseMessage(HttpStatusCode.BadGateway)
            {
                Content = new NonBufferingStreamContent(new ThrowingStream(new IOException("broken pipe")), "text/plain")
            },
            telemetryMock: telemetryMock);

        var result = await service.PreloadModelAsync("qwen2.5-coder:32b");

        Assert.False(result.Success);
        Assert.Equal("Generate returned HTTP BadGateway", result.Reason);
        telemetryMock.Verify(t => t.RecordModelPreload(It.Is<ModelPreloadTelemetryRecord>(r =>
            !r.Success && !r.IsActive && r.Model == "qwen2.5-coder:32b")), Times.Once);
    }

    [Fact]
    public async Task PreloadModelAsync_WhenCallerTokenCancelledDuringErrorBodyRead_ClearsActiveTelemetryAndRethrows()
    {
        var telemetryMock = new Mock<IOperationsTelemetryService>();
        using var cts = new CancellationTokenSource();
        var service = CreateService(
            _ => new HttpResponseMessage(HttpStatusCode.BadGateway)
            {
                Content = new NonBufferingStreamContent(new CancellingOnReadStream(cts), "text/plain")
            },
            telemetryMock: telemetryMock);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.PreloadModelAsync("qwen2.5-coder:32b", cancellationToken: cts.Token));

        telemetryMock.Verify(t => t.RecordModelPreload(It.Is<ModelPreloadTelemetryRecord>(r =>
            !r.Success && !r.IsActive && r.Model == "qwen2.5-coder:32b")), Times.Once);
    }

    [Fact]
    public async Task PreloadModelAsync_WhenNonSuccessStatusHasInvalidCharsetHeader_FallsBackToUtf8()
    {
        var content = new ByteArrayContent(Encoding.UTF8.GetBytes("proxy failure"));
        content.Headers.TryAddWithoutValidation("Content-Type", "text/plain; charset=invalid-charset");

        var service = CreateService(_ => new HttpResponseMessage(HttpStatusCode.BadGateway)
        {
            Content = content
        });

        var result = await service.PreloadModelAsync("qwen2.5-coder:32b");

        Assert.False(result.Success);
        Assert.Equal("Generate returned HTTP BadGateway: proxy failure", result.Reason);
    }

    [Fact]
    public async Task PreloadModelAsync_WhenCallerTokenCancelled_ClearsActiveTelemetryAndRethrows()
    {
        var opsMock = new Mock<IOperationsControlService>();
        opsMock.Setup(o => o.IsPaused).Returns(false);
        var streamerMock = new Mock<IAgentActivityStreamer>();
        var telemetryMock = new Mock<IOperationsTelemetryService>();

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var httpClient = new HttpClient(new FakeHttpMessageHandler(_ => throw new OperationCanceledException(cts.Token)));
        var options = new NightCodeForge.Core.Inference.StaticOptionsMonitor<LlmEndpointOptions>(new LlmEndpointOptions { Endpoint = "http://localhost:11434" });
        var service = new OllamaModelPreloadService(
            httpClient,
            opsMock.Object,
            streamerMock.Object,
            telemetryMock.Object,
            options,
            NullLogger<OllamaModelPreloadService>.Instance);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.PreloadModelAsync("qwen2.5-coder:32b", cancellationToken: cts.Token));

        telemetryMock.Verify(t => t.RecordModelPreload(It.Is<ModelPreloadTelemetryRecord>(r =>
            !r.Success && !r.IsActive && r.Model == "qwen2.5-coder:32b")), Times.Once);
    }

    [Fact]
    public async Task PreloadModelAsync_OnHttpTimeout_ReturnsFailSoftResultAndClearsActiveTelemetry()
    {
        var opsMock = new Mock<IOperationsControlService>();
        opsMock.Setup(o => o.IsPaused).Returns(false);
        var streamerMock = new Mock<IAgentActivityStreamer>();
        var telemetryMock = new Mock<IOperationsTelemetryService>();

        var httpClient = new HttpClient(new FakeHttpMessageHandler(_ => throw new TaskCanceledException("HttpClient.Timeout elapsed")));
        var options = new NightCodeForge.Core.Inference.StaticOptionsMonitor<LlmEndpointOptions>(new LlmEndpointOptions { Endpoint = "http://localhost:11434" });
        var service = new OllamaModelPreloadService(
            httpClient,
            opsMock.Object,
            streamerMock.Object,
            telemetryMock.Object,
            options,
            NullLogger<OllamaModelPreloadService>.Instance);

        var result = await service.PreloadModelAsync("qwen2.5-coder:32b");

        Assert.False(result.Success);
        Assert.False(result.LoadAccepted ?? true);
        Assert.Contains("HttpClient.Timeout", result.Reason);

        telemetryMock.Verify(t => t.RecordModelPreload(It.Is<ModelPreloadTelemetryRecord>(r =>
            !r.Success && !r.IsActive && r.Model == "qwen2.5-coder:32b")), Times.Once);
    }

    [Fact]
    public async Task PreloadModelAsync_OnTimeoutException_ReturnsFailSoftResultAndClearsActiveTelemetry()
    {
        var opsMock = new Mock<IOperationsControlService>();
        opsMock.Setup(o => o.IsPaused).Returns(false);
        var streamerMock = new Mock<IAgentActivityStreamer>();
        var telemetryMock = new Mock<IOperationsTelemetryService>();

        var httpClient = new HttpClient(new FakeHttpMessageHandler(_ => throw new TimeoutException("The request timed out after 600 seconds (1 attempt(s) exhausted).")));
        var options = new NightCodeForge.Core.Inference.StaticOptionsMonitor<LlmEndpointOptions>(new LlmEndpointOptions { Endpoint = "http://localhost:11434" });
        var service = new OllamaModelPreloadService(
            httpClient,
            opsMock.Object,
            streamerMock.Object,
            telemetryMock.Object,
            options,
            NullLogger<OllamaModelPreloadService>.Instance);

        var result = await service.PreloadModelAsync("qwen2.5-coder:32b");

        Assert.False(result.Success);
        Assert.False(result.LoadAccepted ?? true);
        Assert.Contains("timed out", result.Reason);

        telemetryMock.Verify(t => t.RecordModelPreload(It.Is<ModelPreloadTelemetryRecord>(r =>
            !r.Success && !r.IsActive && r.Model == "qwen2.5-coder:32b")), Times.Once);
    }

    private static OllamaModelPreloadService CreateService(
        Func<HttpRequestMessage, HttpResponseMessage> handler,
        Mock<IOperationsTelemetryService>? telemetryMock = null)
    {
        var opsMock = new Mock<IOperationsControlService>();
        opsMock.Setup(o => o.IsPaused).Returns(false);
        var streamerMock = new Mock<IAgentActivityStreamer>();
        telemetryMock ??= new Mock<IOperationsTelemetryService>();

        var httpClient = new HttpClient(new FakeHttpMessageHandler(handler));
        var options = new NightCodeForge.Core.Inference.StaticOptionsMonitor<LlmEndpointOptions>(new LlmEndpointOptions { Endpoint = "http://localhost:11434" });
        return new OllamaModelPreloadService(
            httpClient,
            opsMock.Object,
            streamerMock.Object,
            telemetryMock.Object,
            options,
            NullLogger<OllamaModelPreloadService>.Instance);
    }

    private sealed class NonBufferingStreamContent : HttpContent
    {
        private readonly Stream _stream;

        public NonBufferingStreamContent(Stream stream, string mediaType)
        {
            _stream = stream;
            Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(mediaType);
        }

        protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult(_stream);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            _stream.CopyToAsync(stream);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class TrackingReadStream : Stream
    {
        private readonly byte[] _data;
        private int _position;

        public TrackingReadStream(byte[] data)
        {
            _data = data;
        }

        public int TotalBytesRead { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _data.Length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            var available = Math.Min(count, _data.Length - _position);
            if (available <= 0)
            {
                return 0;
            }

            Buffer.BlockCopy(_data, _position, buffer, offset, available);
            _position += available;
            TotalBytesRead += available;
            return available;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var available = Math.Min(buffer.Length, _data.Length - _position);
            if (available <= 0)
            {
                return ValueTask.FromResult(0);
            }

            _data.AsSpan(_position, available).CopyTo(buffer.Span);
            _position += available;
            TotalBytesRead += available;
            return ValueTask.FromResult(available);
        }
    }

    private sealed class ThrowingStream : Stream
    {
        private readonly Exception _exception;

        public ThrowingStream(Exception exception)
        {
            _exception = exception;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw _exception;
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => Task.FromException<int>(_exception);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.FromException<int>(_exception);
    }

    private sealed class CancellingOnReadStream : Stream
    {
        private readonly CancellationTokenSource _cts;

        public CancellingOnReadStream(CancellationTokenSource cts)
        {
            _cts = cts;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            _cts.Cancel();
            throw new OperationCanceledException(_cts.Token);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _cts.Cancel();
            throw new OperationCanceledException(_cts.Token);
        }
    }
}
