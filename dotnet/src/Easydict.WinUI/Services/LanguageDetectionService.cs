using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Easydict.TranslationService;
using Easydict.TranslationService.Models;
using Microsoft.Extensions.Caching.Memory;

namespace Easydict.WinUI.Services;

/// <summary>
/// Service for language detection and intelligent target language selection.
/// Implements macOS-style dual-language preference algorithm.
/// </summary>
public sealed class LanguageDetectionService : IDisposable
{
    private readonly SettingsService _settings;
    private readonly Func<string, CancellationToken, Action?, Task<Language>> _detectLanguage;
    private static readonly string[] DetectionServiceIds = ["google", "bing"];
    private static readonly string[] DomesticDetectionServiceIds = ["bing"];
    private static readonly HashSet<string> StrongEnglishWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "about", "because", "could", "does", "from", "have", "their", "there", "these",
        "they", "this", "those", "through", "what", "when", "where", "which", "while",
        "with", "would", "your"
    };
    private static readonly HashSet<string> DanishSharedEnglishWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "from", "have"
    };

    /// <summary>
    /// Shared across windows so one window learning that a provider is unreachable spares
    /// the others the same timeout.
    /// </summary>
    private static readonly DetectionProviderHealth SharedProviderHealth = new();

    /// <summary>
    /// Per-provider deadline. Detection is a small request; when it does not answer quickly
    /// the network or proxy is unhealthy, and waiting longer only delays the translation
    /// that follows (detection failure degrades to Language.Auto, not to an error).
    /// </summary>
    private static readonly TimeSpan DetectionAttemptTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan GoogleDetectionTimeout = TimeSpan.FromMilliseconds(550);

    /// <summary>
    /// Deadline for the whole fallback chain, so an unreachable network cannot cost the
    /// sum of every provider's timeout before the query starts translating.
    /// </summary>
    private static readonly TimeSpan DetectionTotalTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Memory cache for detection results.
    /// Uses IMemoryCache interface for consistency with TranslationManager.
    /// Cast to MemoryCache when calling Compact() in ClearCache().
    /// </summary>
    private readonly IMemoryCache _cache;
    private readonly MemoryCacheEntryOptions _cacheOptions;
    private int _disposed;

    public LanguageDetectionService(SettingsService settings)
        : this(settings, (text, cancellationToken, onRateLimited) =>
            DetectWithSharedServicesAsync(text, cancellationToken, onRateLimited, settings.EnableInternationalServices))
    {
    }

    internal LanguageDetectionService(
        SettingsService settings,
        Func<string, CancellationToken, Task<Language>> detectLanguage)
        : this(settings, (text, ct, _) => detectLanguage(text, ct))
    {
        ArgumentNullException.ThrowIfNull(detectLanguage);
    }

    internal LanguageDetectionService(
        SettingsService settings,
        Func<string, CancellationToken, Action?, Task<Language>> detectLanguage)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _detectLanguage = detectLanguage ?? throw new ArgumentNullException(nameof(detectLanguage));

        _cache = new MemoryCache(new MemoryCacheOptions
        {
            SizeLimit = 500 // Max 500 detection results
        });

        _cacheOptions = new MemoryCacheEntryOptions()
            .SetSize(1)
            .SetSlidingExpiration(TimeSpan.FromMinutes(5))
            .SetAbsoluteExpiration(TimeSpan.FromHours(1));
    }

    /// <summary>
    /// Detect the language of the given text with caching.
    /// </summary>
    /// <param name="text">Text to detect.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Detected language, or Language.Auto if detection fails.</returns>
    public async Task<Language> DetectAsync(
        string text,
        CancellationToken cancellationToken = default,
        Action? onRateLimited = null)
    {
        if (IsDisposed())
        {
            return Language.Auto;
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return Language.Auto;
        }

        // Don't detect very short text (unreliable)
        // CJK characters carry more meaning per character, so use lower threshold
        var minLength = ContainsCjk(text) ? 2 : 4;
        if (text.Length < minLength)
        {
            Debug.WriteLine($"[Detection] Text too short ({text.Length} chars, min={minLength}), skipping detection");
            return Language.Auto;
        }

        cancellationToken.ThrowIfCancellationRequested();

        // Script detection reads the language pair. It has to run before the text-only
        // cache: Han text cached while the pair was ambiguous (Japanese/English) must not
        // keep hiding the Chinese reading after the user switches to Chinese/English.
        var local = DetectByScript(
            text,
            LanguageExtensions.FromCode(_settings.FirstLanguage),
            LanguageExtensions.FromCode(_settings.SecondLanguage));
        if (local is { } localLanguage)
        {
            Debug.WriteLine($"[Detection] Detected locally by script: {localLanguage}");
            return localLanguage;
        }

        // Check cache (guard against disposed cache)
        var cacheKey = GetCacheKey(text);
        try
        {
            if (_cache.TryGetValue(cacheKey, out Language cached))
            {
                Debug.WriteLine($"[Detection] Cache hit: {cached}");
                return cached;
            }
        }
        catch (ObjectDisposedException)
        {
            return Language.Auto;
        }

        try
        {
            var detected = await _detectLanguage(text, cancellationToken, onRateLimited);
            cancellationToken.ThrowIfCancellationRequested();

            // Unknown results can be transient. Let the next query retry detection.
            if (detected == Language.Auto)
                return Language.Auto;

            // Cache the result (ignore if cache was disposed)
            try
            {
                _cache.Set(cacheKey, detected, _cacheOptions);
            }
            catch (ObjectDisposedException)
            {
                // Swallow; service is being disposed
            }

            Debug.WriteLine($"[Detection] Detected language: {detected.GetDisplayName()}");
            return detected;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Debug.WriteLine("[Detection] Canceled");
            throw;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Detection] Failed: {ex.Message}");
            return Language.Auto; // Graceful degradation
        }
    }

    /// <summary>Resolve script or cached results without starting a network request.</summary>
    public Language? TryDetectLocally(string text)
    {
        if (IsDisposed() || string.IsNullOrWhiteSpace(text))
            return null;

        var local = DetectByScript(text,
            LanguageExtensions.FromCode(_settings.FirstLanguage),
            LanguageExtensions.FromCode(_settings.SecondLanguage));
        if (local is not null)
            return local;

        try
        {
            if (_cache.TryGetValue(GetCacheKey(text), out Language cached))
            {
                return cached;
            }
        }
        catch (ObjectDisposedException)
        {
            return null;
        }

        // Latin text is shared by English and many other languages. Even when English is
        // one of the configured languages, leave it to the detector unless a cached result
        // or script-specific signal already identifies the language.
        return null;
    }

    private static async Task<Language> DetectWithSharedServicesAsync(
        string text, CancellationToken cancellationToken, Action? onRateLimited, bool enableInternationalServices)
    {
#if WINUI_TEST
        // Deterministic UI regression coverage; excluded from production builds.
        var scenario = Environment.GetEnvironmentVariable("EASYDICT_TEST_DETECTION");
        if (scenario is "rate-limited-recovered" or "rate-limited-failed")
        {
            onRateLimited?.Invoke();
            await Task.Delay(50, cancellationToken);
            return scenario == "rate-limited-recovered" ? Language.English : Language.Auto;
        }
#endif
        // Keep both providers alive if proxy settings change during detection.
        using var handle = TranslationManagerService.Instance.AcquireHandle();
        return await DetectWithFallbackAsync(
            text,
            handle.Manager.Services,
            cancellationToken,
            onRateLimited,
            health: SharedProviderHealth,
            providerIds: enableInternationalServices ? DetectionServiceIds : DomesticDetectionServiceIds);
    }

    /// <summary>
    /// Cheap script-based detection for text whose script settles the language:
    /// kana → Japanese, Hangul → Korean, and Han text → the Chinese variant in the user's
    /// language pair when the pair leaves no other Han-script reading (no Japanese, only
    /// one Chinese variant). A quoted character does not settle a Latin sentence: kana,
    /// Hangul, and Han each have to outnumber the Latin letters by about one character
    /// per three letters. Returns null whenever the script is ambiguous — notably for
    /// Latin text, which could be any of dozens of languages — so the online chain decides.
    /// </summary>
    internal static Language? DetectByScript(string text, Language firstLanguage, Language secondLanguage)
    {
        int han = 0, kana = 0, hangul = 0, latin = 0, other = 0;
        foreach (var c in text)
        {
            if (c is (>= '\u3040' and <= '\u309F') or (>= '\u30A0' and <= '\u30FF') or (>= '\u31F0' and <= '\u31FF'))
                kana++;
            else if (c is (>= '\uAC00' and <= '\uD7AF') or (>= '\u1100' and <= '\u11FF') or (>= '\u3130' and <= '\u318F'))
                hangul++;
            else if (c is (>= '\u4E00' and <= '\u9FFF') or (>= '\u3400' and <= '\u4DBF') or (>= '\uF900' and <= '\uFAFF'))
                han++;
            else if (char.IsLetter(c))
            {
                if (c < '\u0250')
                    latin++;
                else
                    other++;
            }
        }

        // Another script (Cyrillic, Arabic, Thai, ...) means mixed or unfamiliar text.
        if (other > 0)
            return null;

        // One kana or Hangul character carries roughly a word. "What does あ mean?"
        // must stay ambiguous so online detection can call the sentence English.
        if (kana > 0 && hangul == 0)
            return kana * 3 >= latin ? Language.Japanese : null;

        if (hangul > 0 && kana == 0 && han == 0)
            return hangul * 3 >= latin ? Language.Korean : null;

        // Han text often embeds Latin terms ("我用 Python 写代码"), but a Han word quoted in
        // a Latin sentence must not flip the sentence to Chinese. One Han character carries
        // roughly a word, a Latin word averages a few letters.
        if (han > 0 && hangul == 0 && han * 3 >= latin)
        {
            static bool IsChinese(Language l) => l is Language.SimplifiedChinese or Language.TraditionalChinese;
            static bool IsOtherHan(Language l) => l is Language.Japanese or Language.ClassicalChinese;

            if (!IsOtherHan(firstLanguage) && !IsOtherHan(secondLanguage))
            {
                var firstIsChinese = IsChinese(firstLanguage);
                var secondIsChinese = IsChinese(secondLanguage);
                if (firstIsChinese != secondIsChinese)
                {
                    return firstIsChinese ? firstLanguage : secondLanguage;
                }
            }
        }

        // Do not let a quoted English phrase override a sentence that is mostly Han text.
        if (latin >= 12
            && (firstLanguage == Language.English || secondLanguage == Language.English)
            && ContainsStrongEnglishPattern(text, firstLanguage, secondLanguage))
        {
            return Language.English;
        }

        return null;
    }

    private static bool ContainsStrongEnglishPattern(string text, Language firstLanguage, Language secondLanguage)
    {
        var hasDanish = firstLanguage == Language.Danish || secondLanguage == Language.Danish;
        var matches = 0;
        string? firstMatch = null;
        var wordStart = -1;
        for (var index = 0; index <= text.Length; index++)
        {
            var isAsciiLetter = index < text.Length
                && (text[index] is >= 'A' and <= 'Z' or >= 'a' and <= 'z');
            if (isAsciiLetter)
            {
                wordStart = wordStart < 0 ? index : wordStart;
                continue;
            }

            if (wordStart >= 0)
            {
                var word = text[wordStart..index];
                if (StrongEnglishWords.Contains(word)
                    && !(hasDanish && DanishSharedEnglishWords.Contains(word)))
                {
                    if (!hasDanish && ++matches >= 2)
                    {
                        return true;
                    }
                    if (hasDanish && firstMatch is null)
                    {
                        firstMatch = word;
                    }
                    else if (hasDanish && !string.Equals(firstMatch, word, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }

                wordStart = -1;
            }
        }

        return false;
    }

    /// <summary>
    /// Try each detection provider in order until one returns a language.
    /// <paramref name="attemptTimeout"/> and <paramref name="totalTimeout"/> default to
    /// <see cref="DetectionAttemptTimeout"/> and <see cref="DetectionTotalTimeout"/>;
    /// they are overridable so tests do not have to wait out the real deadlines.
    /// <paramref name="health"/>, when given, moves providers that failed recently to the end
    /// of the chain and records each attempt's outcome.
    /// </summary>
    internal static async Task<Language> DetectWithFallbackAsync(
        string text,
        IReadOnlyDictionary<string, ITranslationService> services,
        CancellationToken cancellationToken,
        Action? onRateLimited = null,
        TimeSpan? attemptTimeout = null,
        TimeSpan? totalTimeout = null,
        DetectionProviderHealth? health = null,
        IReadOnlyList<string>? providerIds = null)
    {
        // Bound the whole chain, not just each attempt: with every provider unreachable the
        // per-attempt timeouts otherwise add up in front of the translation.
        using var budgetCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budgetCts.CancelAfter(totalTimeout ?? DetectionTotalTimeout);

        var configuredProviders = providerIds ?? DetectionServiceIds;
        var serviceIds = health?.Order(configuredProviders) ?? configuredProviders;
        foreach (var serviceId in serviceIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (budgetCts.IsCancellationRequested)
            {
                CrashDiagnostics.Log("[Detection] Budget exhausted; continuing without a detected language.");
                break;
            }

            if (!services.TryGetValue(serviceId, out var service) || !service.IsConfigured)
                continue;

            // Bound each attempt so an unreachable primary can reach the fallback.
            // A window's shorter deadline or user cancellation still takes precedence.
            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(budgetCts.Token);
            attemptCts.CancelAfter(attemptTimeout
                ?? (string.Equals(serviceId, "google", StringComparison.Ordinal)
                    ? GoogleDetectionTimeout
                    : DetectionAttemptTimeout));
            try
            {
                var detected = await service.DetectLanguageAsync(text, attemptCts.Token);
                cancellationToken.ThrowIfCancellationRequested();
                // An answer, even "unknown", proves the provider is reachable.
                health?.ReportSuccess(serviceId);
                if (detected != Language.Auto)
                    return detected;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                health?.ReportFailure(serviceId);
                if (IsRateLimited(ex))
                    onRateLimited?.Invoke();

                // Do not log exception messages: provider URLs can include the input text.
                var reason = ex is HttpRequestException http
                    ? $"HTTP {http.StatusCode?.ToString() ?? "network error"}"
                    : ex.GetType().Name;
                CrashDiagnostics.Log($"[Detection] {serviceId} failed ({reason}); trying next provider.");
            }
        }

        return Language.Auto;
    }

    private static bool IsRateLimited(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is HttpRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests }
                or TranslationException { ErrorCode: TranslationErrorCode.RateLimited })
                return true;
        }
        return false;
    }

    /// <summary>
    /// Get target language based on detected source language using macOS algorithm.
    /// </summary>
    /// <param name="detectedSource">The detected source language.</param>
    /// <returns>Recommended target language.</returns>
    public Language GetTargetLanguage(Language detectedSource)
    {
        var firstLang = LanguageExtensions.FromCode(_settings.FirstLanguage);
        var secondLang = LanguageExtensions.FromCode(_settings.SecondLanguage);

        Debug.WriteLine($"[Detection] GetTargetLanguage: detected={detectedSource}, first={firstLang}, second={secondLang}");

        // Default target is first language
        var targetLang = firstLang;

        // If detected source matches first language, use second language as target
        if (detectedSource == firstLang)
        {
            targetLang = secondLang;
            Debug.WriteLine($"[Detection] Detected matches first language, using second language: {targetLang}");
        }

        // Prevent translating to same language (fallback to English ↔ Chinese)
        if (targetLang == detectedSource)
        {
            targetLang = GetFallbackLanguage(detectedSource);
            Debug.WriteLine($"[Detection] Target equals source, using fallback: {targetLang}");
        }

        return targetLang;
    }

    /// <summary>
    /// Get fallback target language when source and target are the same.
    /// Implements macOS default: English ↔ Chinese toggle.
    /// </summary>
    private static Language GetFallbackLanguage(Language source)
    {
        return source == Language.English
            ? Language.SimplifiedChinese
            : Language.English;
    }

    /// <summary>
    /// Clear the detection cache.
    /// </summary>
    public void ClearCache()
    {
        if (IsDisposed())
        {
            return;
        }

        try
        {
            (_cache as MemoryCache)?.Compact(1.0); // Remove all entries (100% compaction)
            Debug.WriteLine("[Detection] Cache cleared");
        }
        catch (ObjectDisposedException)
        {
            // Ignore if cache is already disposed
        }
    }

    /// <summary>
    /// Generate cache key for text (SHA256 hash).
    /// </summary>
    private static string GetCacheKey(string text)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(bytes);
    }

    /// <summary>
    /// Check if text contains CJK (Chinese, Japanese, Korean) characters.
    /// CJK characters carry more meaning per character, allowing shorter detection thresholds.
    /// </summary>
    private static bool ContainsCjk(string text)
    {
        foreach (var c in text)
        {
            // CJK Unified Ideographs: U+4E00 - U+9FFF
            // CJK Extension A: U+3400 - U+4DBF
            // Hiragana: U+3040 - U+309F
            // Katakana: U+30A0 - U+30FF
            // Hangul Syllables: U+AC00 - U+D7AF
            if ((c >= '\u4E00' && c <= '\u9FFF') ||  // CJK Unified Ideographs
                (c >= '\u3400' && c <= '\u4DBF') ||  // CJK Extension A
                (c >= '\u3040' && c <= '\u309F') ||  // Hiragana
                (c >= '\u30A0' && c <= '\u30FF') ||  // Katakana
                (c >= '\uAC00' && c <= '\uD7AF'))    // Hangul
            {
                return true;
            }
        }
        return false;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        _cache.Dispose();
    }

    private bool IsDisposed() => Interlocked.CompareExchange(ref _disposed, 0, 0) == 1;
}
