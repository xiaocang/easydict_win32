using Easydict.TranslationCache;
using Easydict.TranslationService.Models;

namespace Easydict.WinUI.Services;

/// <summary>
/// WinUI-facing translation cache facade. Existing callers keep the legacy raw-hash
/// methods; new callers can supply model- and context-scoped cache keys.
/// </summary>
public sealed class TranslationCacheService : IDisposable
{
    private readonly SqliteTranslationCache _cache;

    public TranslationCacheService()
        : this(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Easydict",
            "translation_cache.db"))
    {
    }

    /// <summary>Test constructor that accepts a custom database path.</summary>
    internal TranslationCacheService(string dbPath)
        : this(dbPath, SqliteTranslationCache.DefaultMaxEntries)
    {
    }

    internal TranslationCacheService(string dbPath, int maxEntries)
    {
        _cache = new SqliteTranslationCache(dbPath, maxEntries);
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await _cache.GetEntryCountAsync(ct).ConfigureAwait(false);
    }

    public Task<string?> TryGetAsync(
        string serviceId,
        Language from,
        Language to,
        string sourceTextHash,
        CancellationToken ct = default) =>
        _cache.TryGetLegacyAsync(serviceId, from.ToString(), to.ToString(), sourceTextHash, ct);

    public Task SetAsync(
        string serviceId,
        Language from,
        Language to,
        string sourceTextHash,
        string sourceText,
        string translatedText,
        CancellationToken ct = default) =>
        _cache.SetLegacyAsync(
            serviceId,
            from.ToString(),
            to.ToString(),
            sourceTextHash,
            sourceText,
            translatedText,
            ct);

    public Task<string?> TryGetAsync(TranslationCacheKey key, CancellationToken ct = default) =>
        _cache.TryGetAsync(key, ct);

    public Task SetAsync(TranslationCacheEntry entry, CancellationToken ct = default) =>
        _cache.SetAsync(entry, ct);

    public Task SetBatchAsync(
        IReadOnlyCollection<TranslationCacheEntry> entries,
        CancellationToken ct = default) =>
        _cache.SetBatchAsync(entries, ct);

    public Task<long> GetEntryCountAsync(CancellationToken ct = default) =>
        _cache.GetEntryCountAsync(ct);

    public Task ClearAsync(CancellationToken ct = default) => _cache.ClearAsync(ct);

    public static string ComputeHash(string text) => TranslationCacheFingerprint.ComputeSourceHash(text);

    public void Dispose() => _cache.Dispose();
}
