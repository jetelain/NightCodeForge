using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Security;

namespace NightCodeForge.Core.Tests.Security;

public class AirGappedSecurityTests
{
    [Fact]
    public void AirGappedOperationException_Constructors_SetExpectedProperties()
    {
        var defaultEx = new AirGappedOperationException();
        Assert.NotNull(defaultEx.Message);
        Assert.Contains("Air-Gapped", defaultEx.Message);
        Assert.IsAssignableFrom<InvalidOperationException>(defaultEx);

        var customEx = new AirGappedOperationException("Custom air-gapped message");
        Assert.Equal("Custom air-gapped message", customEx.Message);

        var inner = new Exception("Inner root cause");
        var wrappedEx = new AirGappedOperationException("Wrapped air-gap failure", inner);
        Assert.Equal("Wrapped air-gap failure", wrappedEx.Message);
        Assert.Same(inner, wrappedEx.InnerException);
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("TRUE", true)]
    [InlineData("1", true)]
    [InlineData("yes", true)]
    [InlineData("YES", true)]
    [InlineData("false", false)]
    [InlineData("0", false)]
    [InlineData("no", false)]
    [InlineData(null, false)]
    public void SecurityOptions_AirGappedMode_HonorsEnvironmentVariable(string? envValue, bool expected)
    {
        var originalEnv = Environment.GetEnvironmentVariable(SecurityOptions.AirGappedEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(SecurityOptions.AirGappedEnvironmentVariable, envValue);

            var options = new SecurityOptions { AirGappedMode = false };
            Assert.Equal(expected, options.AirGappedMode);
        }
        finally
        {
            Environment.SetEnvironmentVariable(SecurityOptions.AirGappedEnvironmentVariable, originalEnv);
        }
    }

    [Fact]
    public void SecurityOptions_AirGappedMode_ExplicitTrue_OverridesEvenIfEnvNotSet()
    {
        var originalEnv = Environment.GetEnvironmentVariable(SecurityOptions.AirGappedEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(SecurityOptions.AirGappedEnvironmentVariable, null);

            var options = new SecurityOptions { AirGappedMode = true };
            Assert.True(options.AirGappedMode);
        }
        finally
        {
            Environment.SetEnvironmentVariable(SecurityOptions.AirGappedEnvironmentVariable, originalEnv);
        }
    }

    [Theory]
    [InlineData("http://localhost:1234/v1", true)]
    [InlineData("https://LOCALHOST/v1", true)]
    [InlineData("http://127.0.0.1:8000/v1", true)]
    [InlineData("https://127.0.0.1/v1", true)]
    [InlineData("http://[::1]:1234/v1", true)]
    [InlineData("  http://localhost:1234/v1  ", true)]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("/v1/models", false)]
    [InlineData("not-a-uri", false)]
    [InlineData("https://api.openai.com/v1", false)]
    [InlineData("http://127.0.0.2:1234/v1", false)]
    [InlineData("http://0.0.0.0:1234/v1", false)]
    [InlineData("http://localhost.evil.com/v1", false)]
    [InlineData("http://localhost@evil.com/v1", false)]
    [InlineData("http://[::ffff:127.0.0.1]:1234/v1", false)]
    [InlineData("ws://localhost:1234/ws", false)]
    [InlineData("ftp://localhost/file", false)]
    [InlineData("file:///etc/passwd", false)]
    public void SecurityOptions_IsExplicitLoopbackHttpUrl_AndUri_ValidateStrictly(string? url, bool expected)
    {
        Assert.Equal(expected, SecurityOptions.IsExplicitLoopbackHttpUrl(url));

        Uri? uri = url is not null && Uri.TryCreate(url.Trim(), UriKind.RelativeOrAbsolute, out var parsed)
            ? parsed
            : null;
        Assert.Equal(expected, SecurityOptions.IsExplicitLoopbackHttpUri(uri));
    }

    [Fact]
    public void SecurityOptions_ThrowIfNonLoopbackBlockedByAirGap_AllowsDisabledOrLoopback_AndRedactsSecretsInBlockedMessage()
    {
        // AirGappedMode == false permits remote endpoints
        SecurityOptions.ThrowIfNonLoopbackBlockedByAirGap(false, "https://api.openai.com/v1", "testing");
        SecurityOptions.ThrowIfNonLoopbackBlockedByAirGap(false, new Uri("https://api.openai.com/v1"), "testing");

        // AirGappedMode == true permits explicit loopback
        SecurityOptions.ThrowIfNonLoopbackBlockedByAirGap(true, "http://127.0.0.1:1234/v1", "testing");
        SecurityOptions.ThrowIfNonLoopbackBlockedByAirGap(true, new Uri("http://[::1]:1234/v1"), "testing");

        // AirGappedMode == true blocks non-loopback and empty endpoints
        Assert.Throws<AirGappedOperationException>(() =>
            SecurityOptions.ThrowIfNonLoopbackBlockedByAirGap(true, (string?)null, "testing"));
        Assert.Throws<AirGappedOperationException>(() =>
            SecurityOptions.ThrowIfNonLoopbackBlockedByAirGap(true, "   ", "testing"));
        Assert.Throws<AirGappedOperationException>(() =>
            SecurityOptions.ThrowIfNonLoopbackBlockedByAirGap(true, (Uri?)null, "testing"));

        var ex = Assert.Throws<AirGappedOperationException>(() =>
            SecurityOptions.ThrowIfNonLoopbackBlockedByAirGap(
                true,
                "https://user:secret-pass@api.openai.com/v1?api_key=sk-secret",
                "probing OpenAI-compatible endpoints"));
        Assert.DoesNotContain("secret-pass", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-secret", ex.Message, StringComparison.Ordinal);
        Assert.Contains("https://api.openai.com/v1", ex.Message, StringComparison.Ordinal);

        var uriEx = Assert.Throws<AirGappedOperationException>(() =>
            SecurityOptions.ThrowIfNonLoopbackBlockedByAirGap(
                true,
                new Uri("https://user:secret-pass@api.openai.com/v1?api_key=sk-secret"),
                "probing OpenAI-compatible endpoints"));
        Assert.DoesNotContain("secret-pass", uriEx.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-secret", uriEx.Message, StringComparison.Ordinal);
        Assert.Contains("https://api.openai.com/v1", uriEx.Message, StringComparison.Ordinal);
    }
}

