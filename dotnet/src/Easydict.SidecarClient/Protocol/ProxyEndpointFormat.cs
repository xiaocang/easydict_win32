namespace Easydict.SidecarClient.Protocol;

/// <summary>
/// Formats a proxy URI as the PAC-style proxy string a worker's network runtime expects.
/// Keeps the proxy scheme intact: an HTTP proxy must not be replayed as if it were a SOCKS one.
/// </summary>
public static class ProxyEndpointFormat
{
    public static string BuildProxyEndpoint(Uri proxyUri) =>
        $"{GetSchemeKeyword(proxyUri.Scheme)} {proxyUri.Host}:{proxyUri.Port}";

    public static string GetSchemeKeyword(string scheme) => scheme.ToLowerInvariant() switch
    {
        "https" => "HTTPS",
        "socks" or "socks5" or "socks5h" => "SOCKS5",
        _ => "PROXY"
    };
}
