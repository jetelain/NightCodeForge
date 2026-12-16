using System.ClientModel;
using System.ClientModel.Primitives;
using NightCodeForge.Core.Resilience;
using Xunit;

namespace NightCodeForge.Agents.Tests.Inference;

public class ClientResultExceptionUnwrappingTests
{
    private sealed class FakePipelineResponse(int status, string reasonPhrase, string body, bool throwOnContent = false) : PipelineResponse
    {
        public override int Status => status;
        public override string ReasonPhrase => reasonPhrase;
        protected override PipelineResponseHeaders HeadersCore { get; } = new FakeHeaders();
        public override Stream? ContentStream { get; set; } = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(body));
        public override BinaryData Content => throwOnContent
            ? throw new InvalidOperationException("Unbuffered response content.")
            : BinaryData.FromString(body);
        public override BinaryData BufferContent(CancellationToken cancellationToken = default) => Content;
        public override ValueTask<BinaryData> BufferContentAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(Content);
        public override void Dispose() => ContentStream?.Dispose();

        private sealed class FakeHeaders : PipelineResponseHeaders
        {
            public override bool TryGetValue(string name, out string? value) { value = null; return false; }
            public override bool TryGetValues(string name, out IEnumerable<string>? values) { values = null; return false; }
            public override IEnumerator<KeyValuePair<string, string>> GetEnumerator() => Enumerable.Empty<KeyValuePair<string, string>>().GetEnumerator();
        }
    }

    [Fact]
    public void FormatLlmInvocationError_UnwrapsRealSystemClientModelClientResultException()
    {
        using var response = new FakePipelineResponse(
            status: 400,
            reasonPhrase: "Bad Request",
            body: """{"error":{"message":"max_tokens must be <= 8192"}}""");
        var clientEx = new ClientResultException(response);

        var formatted = HttpErrorDetailHelper.FormatLlmInvocationError(clientEx);

        Assert.Equal("HTTP 400 (BadRequest): max_tokens must be <= 8192", formatted);
    }

    [Fact]
    public void FormatLlmInvocationError_UnwrapsNestedAndAggregateRealClientResultException()
    {
        using var response = new FakePipelineResponse(
            status: 400,
            reasonPhrase: "Bad Request",
            body: """{"error":{"message":"context length exceeded"}}""");
        var clientEx = new ClientResultException(response);

        var wrapped = new InvalidOperationException("Outer failure", clientEx);
        Assert.Equal("HTTP 400 (BadRequest): context length exceeded", HttpErrorDetailHelper.FormatLlmInvocationError(wrapped));

        var aggregated = new AggregateException("Batch failure", clientEx);
        Assert.Equal("HTTP 400 (BadRequest): context length exceeded", HttpErrorDetailHelper.FormatLlmInvocationError(aggregated));
    }

    [Fact]
    public void FormatLlmInvocationError_WhenRealClientResultResponseUnbuffered_GracefullyFallsBackWithoutDuplicatePrefix()
    {
        using var response = new FakePipelineResponse(
            status: 400,
            reasonPhrase: "Bad Request",
            body: string.Empty,
            throwOnContent: true);
        var clientEx = new ClientResultException("HTTP 400 (Bad Request: unbuffered)", response);

        var formatted = HttpErrorDetailHelper.FormatLlmInvocationError(clientEx);

        Assert.Equal("HTTP 400 (Bad Request: unbuffered)", formatted);
    }
}
