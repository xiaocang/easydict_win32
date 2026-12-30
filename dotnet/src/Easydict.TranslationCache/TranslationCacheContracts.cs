using System.Security.Cryptography;
using System.Text;

namespace Easydict.TranslationCache;

/// <summary>
/// Identifies a translation result. <see cref="ContextHash"/> must cover every
/// effective, non-secret setting that can change output; <see cref="ModelId"/>
/// is explicit so switching models cannot reuse an older result.
/// </summary>
public readonly record struct TranslationCacheKey(
    string ServiceId,
    string FromLanguage,
    string ToLanguage,
    string SourceHash,
    string ModelId,
    string ContextHash);

public readonly record struct TranslationCacheEntry(
    TranslationCacheKey Key,
    string SourceText,
    string TranslatedText);

public interface ITranslationCache : IDisposable
{
    Task<string?> TryGetAsync(TranslationCacheKey key, CancellationToken cancellationToken = default);

    Task SetAsync(TranslationCacheEntry entry, CancellationToken cancellationToken = default);

    Task SetBatchAsync(
        IReadOnlyCollection<TranslationCacheEntry> entries,
        CancellationToken cancellationToken = default);
}

/// <summary>Stable hashes used to build translation-cache keys.</summary>
public static class TranslationCacheFingerprint
{
    public static string ComputeSourceHash(string sourceText)
    {
        ArgumentNullException.ThrowIfNull(sourceText);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sourceText)));
    }

    /// <summary>
    /// Hashes the selected model and output-affecting settings in stable key order.
    /// Callers must omit credentials and other secrets from <paramref name="settings"/>.
    /// </summary>
    public static string ComputeContextHash(
        string modelId,
        IEnumerable<KeyValuePair<string, string?>> settings)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        ArgumentNullException.ThrowIfNull(settings);

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendField(hash, modelId);
        foreach (var (key, value) in settings.OrderBy(item => item.Key, StringComparer.Ordinal))
        {
            AppendField(hash, key);
            AppendField(hash, value ?? string.Empty);
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    internal static string ComputeStorageHash(TranslationCacheKey key)
    {
        ValidateKey(key);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendField(hash, key.ModelId);
        AppendField(hash, key.ContextHash);
        AppendField(hash, key.SourceHash);
        return "v2:" + Convert.ToHexString(hash.GetHashAndReset());
    }

    internal static void ValidateKey(TranslationCacheKey key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key.ServiceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(key.FromLanguage);
        ArgumentException.ThrowIfNullOrWhiteSpace(key.ToLanguage);
        ArgumentException.ThrowIfNullOrWhiteSpace(key.SourceHash);
        ArgumentException.ThrowIfNullOrWhiteSpace(key.ModelId);
        ArgumentException.ThrowIfNullOrWhiteSpace(key.ContextHash);
    }

    private static void AppendField(IncrementalHash hash, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        Span<byte> length = stackalloc byte[sizeof(int)];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
        hash.AppendData(length);
        hash.AppendData(bytes);
    }
}
