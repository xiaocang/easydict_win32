using System.Diagnostics;
using Easydict.TranslationCache;
using Easydict.TranslationService;
using Easydict.TranslationService.LongDocument;
using Easydict.TranslationService.Models;

namespace Easydict.WinUI.Services;

internal sealed class LongDocumentBlockCache : ILongDocumentTranslationCache, IDisposable
{
    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Easydict", "translation_cache.db");

    private readonly SqliteTranslationCache _cache;
    private readonly Func<(string Model, string Settings)?> _getIdentity;
    private readonly (string Model, string Settings) _identity;
    private readonly string _serviceId;
    private readonly string _from;
    private readonly string _to;

    private LongDocumentBlockCache(
        string path, string serviceId, Language from, Language to,
        Func<(string Model, string Settings)?> getIdentity, (string Model, string Settings) identity)
    {
        _cache = new SqliteTranslationCache(path);
        _serviceId = serviceId;
        _from = from.ToString();
        _to = to.ToString();
        _getIdentity = getIdentity;
        _identity = identity;
    }

    public static LongDocumentBlockCache? Open(
        string? path, TranslationManager manager, string serviceId, Language from, Language to)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            return null;

        (string Model, string Settings)? GetIdentity() => manager.GetDocumentCacheIdentity(serviceId, from, to);
        return GetIdentity() is { } identity
            ? new LongDocumentBlockCache(path, serviceId, from, to, GetIdentity, identity)
            : null;
    }

    public async Task<string?> ReadAsync(LongDocumentCacheInput input, CancellationToken cancellationToken)
    {
        try
        {
            if (_getIdentity() == _identity)
                return await _cache.TryGetAsync(Key(input), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Debug.WriteLine($"[LongDoc] Block cache read failed: {ex.Message}");
        }
        return null;
    }

    public async Task WriteAsync(IReadOnlyCollection<LongDocumentCacheEntry> entries, CancellationToken cancellationToken)
    {
        try
        {
            if (_getIdentity() == _identity)
            {
                var batch = entries.Select(entry => new TranslationCacheEntry(
                    Key(entry.Input), entry.Input.SourceText, entry.TranslatedText)).ToArray();
                await _cache.SetBatchAsync(batch, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Debug.WriteLine($"[LongDoc] Block cache write failed: {ex.Message}");
        }
    }

    private TranslationCacheKey Key(LongDocumentCacheInput input)
    {
        var contextHash = TranslationCacheFingerprint.ComputeContextHash(_identity.Model,
            new Dictionary<string, string?> { ["provider"] = _identity.Settings, ["document"] = input.Context });
        return new TranslationCacheKey(_serviceId, _from, _to,
            TranslationCacheFingerprint.ComputeSourceHash(input.SourceText), _identity.Model, contextHash);
    }

    public void Dispose() => _cache.Dispose();
}
