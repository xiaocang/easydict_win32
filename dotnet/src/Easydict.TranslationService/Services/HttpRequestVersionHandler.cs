using System.Net;

namespace Easydict.TranslationService.Services;

/// <summary>
/// Applies the manager's protocol preference to every request, including requests
/// created explicitly and sent with HttpClient.SendAsync.
/// </summary>
internal sealed class HttpRequestVersionHandler : DelegatingHandler
{
    private readonly Version _version;
    private readonly HttpVersionPolicy _versionPolicy;

    internal HttpRequestVersionHandler(
        HttpMessageHandler innerHandler,
        Version version,
        HttpVersionPolicy versionPolicy)
        : base(innerHandler)
    {
        _version = version ?? throw new ArgumentNullException(nameof(version));
        _versionPolicy = versionPolicy;
    }

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        request.Version = _version;
        request.VersionPolicy = _versionPolicy;
        return base.SendAsync(request, cancellationToken);
    }
}
