using NightCodeForge.Core.Security;
using Xunit;

namespace NightCodeForge.Core.Tests.Security;

public class PrivateNetworkEndpointClassifierTests
{
    [Theory]
    [InlineData("http://localhost:1234/v1", true)]
    [InlineData("http://127.0.0.1:8000/v1", true)]
    [InlineData("http://[::1]:1234/v1", true)]
    [InlineData("http://10.0.0.5:1234/v1", true)]
    [InlineData("http://172.16.0.1:8000/v1", true)]
    [InlineData("http://172.31.255.4:8000/v1", true)]
    [InlineData("http://192.168.1.50:1234/v1", true)]
    [InlineData("http://169.254.10.20:1234/v1", true)]
    [InlineData("http://100.64.0.1:1234/v1", true)]
    [InlineData("http://100.127.255.254:1234/v1", true)]
    [InlineData("http://[fe80::1]:1234/v1", true)]
    [InlineData("http://[fd00::1234]:1234/v1", true)]
    [InlineData("http://llm-box.local:1234/v1", true)]
    [InlineData("http://inference.lan:8000/v1", true)]
    [InlineData("http://llm-server:8000/v1", true)]
    [InlineData("http://host.docker.internal:1234/v1", true)]
    [InlineData("https://openrouter.ai/api/v1", false)]
    [InlineData("https://api.openai.com/v1", false)]
    [InlineData("https://172.15.0.1/v1", false)]
    [InlineData("https://100.128.0.1/v1", false)]
    [InlineData("https://8.8.8.8/v1", false)]
    public void IsLoopbackOrPrivateNetworkUri_ClassifiesExpectedEndpoints(string url, bool expectedPrivate)
    {
        Assert.Equal(expectedPrivate, PrivateNetworkEndpointClassifier.IsLoopbackOrPrivateNetworkUri(new Uri(url)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void IsLoopbackOrPrivateNetworkHost_NullOrWhitespace_ReturnsFalse(string? host)
    {
        Assert.False(PrivateNetworkEndpointClassifier.IsLoopbackOrPrivateNetworkHost(host));
    }

    [Fact]
    public void IsLoopbackOrPrivateNetworkUri_NonHttpSchemes_ReturnFalse()
    {
        Assert.False(PrivateNetworkEndpointClassifier.IsLoopbackOrPrivateNetworkUri(null));
        Assert.False(PrivateNetworkEndpointClassifier.IsLoopbackOrPrivateNetworkUri(new Uri("file:///tmp/models")));
        Assert.False(PrivateNetworkEndpointClassifier.IsLoopbackOrPrivateNetworkUri(new Uri("ftp://192.168.1.50/models")));
    }
}
