using Easydict.SidecarClient.Protocol;
using FluentAssertions;
using Xunit;

namespace Easydict.WinUI.Tests.Services.Workers;

public sealed class ProxyEndpointFormatTests
{
    [Theory]
    [InlineData("http://127.0.0.1:7890", "PROXY 127.0.0.1:7890")]
    [InlineData("https://127.0.0.1:7890", "HTTPS 127.0.0.1:7890")]
    [InlineData("socks5://127.0.0.1:1080", "SOCKS5 127.0.0.1:1080")]
    [InlineData("socks5h://127.0.0.1:1080", "SOCKS5 127.0.0.1:1080")]
    [InlineData("socks://127.0.0.1:1080", "SOCKS5 127.0.0.1:1080")]
    public void BuildProxyEndpoint_PreservesTheProxyScheme(string proxyUri, string expected)
    {
        ProxyEndpointFormat.BuildProxyEndpoint(new Uri(proxyUri)).Should().Be(expected);
    }
}
