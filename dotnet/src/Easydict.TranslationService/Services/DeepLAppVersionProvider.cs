using System.Text.Json;
using System.Text.RegularExpressions;

namespace Easydict.TranslationService.Services;

internal sealed class DeepLAppVersionProvider
{
    private const string LookupUrl = "https://itunes.apple.com/lookup?id=1552407475&country=us";
    private const string ExpectedBundleId = "com.linguee.DeepLMobileTranslator";
    private const string ExpectedSeller = "DeepL SE";
    private const string FallbackVersion = "26.58";
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromHours(24);
    private static readonly TimeSpan RetryBackoff = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan LookupTimeout = TimeSpan.FromSeconds(3);

    private readonly HttpClient? _httpClient;
    private readonly string? _fixedVersion;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private string? _cachedVersion;
    private DateTimeOffset _fetchedAt;
    private DateTimeOffset _lastAttemptAt;

    internal DeepLAppVersionProvider(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    internal DeepLAppVersionProvider(string fixedVersion)
    {
        _fixedVersion = fixedVersion;
    }

    internal Task<string> GetCurrentVersionAsync(CancellationToken cancellationToken)
    {
        if (_fixedVersion is { } fixedVersion)
        {
            return Task.FromResult(fixedVersion);
        }

        var now = DateTimeOffset.UtcNow;
        if (_cachedVersion is { } cachedVersion && now - _fetchedAt < CacheLifetime)
        {
            return Task.FromResult(cachedVersion);
        }

        _ = Task.Run(() => RefreshAsync(CancellationToken.None));
        return Task.FromResult(_cachedVersion ?? FallbackVersion);
    }

    internal async Task<string> RefreshAfterRejectionAsync(CancellationToken cancellationToken)
    {
        if (_fixedVersion is not null)
        {
            return _fixedVersion;
        }

        await RefreshAsync(cancellationToken, force: true);
        return _cachedVersion ?? FallbackVersion;
    }

    private async Task RefreshAsync(CancellationToken cancellationToken, bool force = false)
    {
        if (!await _refreshLock.WaitAsync(0, cancellationToken))
        {
            if (!force)
            {
                return;
            }

            await _refreshLock.WaitAsync(cancellationToken);
        }

        try
        {
            var now = DateTimeOffset.UtcNow;
            if (_cachedVersion is not null && now - _fetchedAt < CacheLifetime)
            {
                if (!force)
                {
                    return;
                }
            }

            if (_lastAttemptAt != default && now - _lastAttemptAt < RetryBackoff)
            {
                if (!force)
                {
                    return;
                }
            }

            _lastAttemptAt = now;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(LookupTimeout);

            using var response = await _httpClient!.GetAsync(LookupUrl, timeout.Token);
            response.EnsureSuccessStatusCode();
            await using var content = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var document = await JsonDocument.ParseAsync(content, cancellationToken: timeout.Token);

            var root = document.RootElement;
            if (!root.TryGetProperty("resultCount", out var countElement) ||
                !countElement.TryGetInt32(out var resultCount) ||
                resultCount != 1 ||
                !root.TryGetProperty("results", out var results) ||
                results.ValueKind != JsonValueKind.Array ||
                results.GetArrayLength() != 1)
            {
                return;
            }

            var app = results[0];
            if (!app.TryGetProperty("trackId", out var trackId) ||
                !trackId.TryGetInt64(out var appTrackId) ||
                appTrackId != 1552407475 ||
                !string.Equals(ReadString(app, "bundleId"), ExpectedBundleId, StringComparison.Ordinal) ||
                !string.Equals(ReadString(app, "artistName"), ExpectedSeller, StringComparison.Ordinal))
            {
                return;
            }

            var version = ReadString(app, "version");
            if (version is null || !Regex.IsMatch(version, @"^\d+(?:\.\d+){1,3}$", RegexOptions.CultureInvariant))
            {
                return;
            }

            _cachedVersion = version;
            _fetchedAt = DateTimeOffset.UtcNow;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or JsonException)
        {
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private static string? ReadString(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
