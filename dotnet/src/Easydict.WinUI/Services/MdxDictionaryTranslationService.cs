using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Easydict.TranslationService;
using Easydict.TranslationService.Models;
using Microsoft.Extensions.Caching.Memory;
using MDict.Csharp.Models;

namespace Easydict.WinUI.Services;

/// <summary>
/// Local MDict (*.mdx) backed dictionary service.
/// Supports both plain and type-2 encrypted (Salsa20/8) dictionaries.
/// </summary>
public sealed class MdxDictionaryTranslationService : ITranslationService, IServiceOriginProvider
{
    /// <summary>Imported dictionaries are marked distinctly from built-in services in the UI.</summary>
    public ServiceOrigin Origin { get; } = new(ServiceOriginKind.ImportedDictionary, "MDX");

    private const long MddResourceCacheLimitBytes = 16 * 1024 * 1024;
    private static readonly Regex LinkRedirectRegex = new(@"^@@@LINK=(.+)", RegexOptions.Compiled, TimeSpan.FromSeconds(1));
    private readonly object _loadLock = new();
    private readonly MemoryCache _mddResourceCache = new(new MemoryCacheOptions
    {
        SizeLimit = MddResourceCacheLimitBytes
    });
    private Func<string, (string KeyText, string? Definition)>? _lookup;
    private Func<IEnumerable<string>>? _enumerateKeys;
    private readonly List<MddDict> _mddDicts = [];
    private readonly List<string> _pendingMddPaths = [];
    private readonly HashSet<string> _registeredMddPaths = new(StringComparer.OrdinalIgnoreCase);
    private bool _mddLoadAttempted;
    private string? _regcode;
    private string? _email;
    private bool _isEncrypted;
    private bool _loadAttempted;
    private bool _loadedEventRaised;

    internal event Action<MdxDictionaryTranslationService>? DictionaryLoaded;

    /// <summary>
    /// Creates a service for an MDX dictionary file.
    /// If the dictionary is encrypted and no credentials are provided, the service is created
    /// in an unconfigured state — queries will return a "needs credentials" message.
    /// </summary>
    public MdxDictionaryTranslationService(
        string serviceId,
        string displayName,
        string filePath,
        string? regcode = null,
        string? email = null,
        bool deferLoad = true,
        bool? isEncryptedHint = null)
    {
        if (!File.Exists(filePath))
        {
            throw new FileNotFoundException("MDX dictionary file not found.", filePath);
        }

        ServiceId = serviceId;
        DisplayName = displayName;
        FilePath = filePath;
        _regcode = regcode;
        _email = email;
        _isEncrypted = isEncryptedHint == true;

        if (!deferLoad)
        {
            EnsureLoaded();
        }
    }

    internal MdxDictionaryTranslationService(
        string serviceId,
        string displayName,
        string filePath,
        Func<string, (string KeyText, string? Definition)> lookup,
        Func<IEnumerable<string>>? enumerateKeys = null)
    {
        ServiceId = serviceId;
        DisplayName = displayName;
        FilePath = filePath;
        _lookup = lookup ?? throw new ArgumentNullException(nameof(lookup));
        _enumerateKeys = enumerateKeys;
        _loadAttempted = true;
    }

    /// <summary>
    /// For testing: create an encrypted-but-unconfigured service.
    /// </summary>
    internal MdxDictionaryTranslationService(
        string serviceId,
        string displayName,
        string filePath,
        bool isEncrypted)
    {
        ServiceId = serviceId;
        DisplayName = displayName;
        FilePath = filePath;
        _isEncrypted = isEncrypted;
        _loadAttempted = true;
        _lookup = isEncrypted ? null : throw new ArgumentException("Use other constructor for non-encrypted dicts");
        _enumerateKeys = null;
    }

    public string FilePath { get; }

    public string ServiceId { get; }

    public string DisplayName { get; }

    public bool SupportsAutomaticLanguageDirection => false;

    /// <summary>
    /// True if the underlying MDX file uses type-2 encryption (Salsa20/8).
    /// </summary>
    public bool IsEncrypted
    {
        get
        {
            lock (_loadLock)
            {
                return _isEncrypted;
            }
        }
    }

    public bool RequiresApiKey => IsEncrypted;

    public bool IsConfigured
    {
        get
        {
            lock (_loadLock)
            {
                return _lookup != null || !_isEncrypted || HasCredentials;
            }
        }
    }

    public bool CanEnumerateKeys
    {
        get
        {
            lock (_loadLock)
            {
                return _enumerateKeys != null;
            }
        }
    }

    internal bool HasAttemptedLoad
    {
        get
        {
            lock (_loadLock)
            {
                return _loadAttempted;
            }
        }
    }

    internal bool HasAttemptedMddLoad
    {
        get
        {
            lock (_loadLock)
            {
                return _mddLoadAttempted;
            }
        }
    }

    public IReadOnlyList<Language> SupportedLanguages { get; } = Enum.GetValues<Language>();

    public bool SupportsLanguagePair(Language from, Language to) => true;

    /// <summary>
    /// Whether any MDD resource files are loaded.
    /// </summary>
    public bool HasMddResources
    {
        get
        {
            lock (_loadLock)
            {
                return _mddDicts.Count > 0 || _pendingMddPaths.Any(File.Exists);
            }
        }
    }

    /// <summary>
    /// Directory containing the MDX file (used for virtual host mapping of loose resources).
    /// </summary>
    public string DictionaryDirectory => Path.GetDirectoryName(FilePath) ?? string.Empty;

    /// <summary>
    /// Discovers companion MDD files for an MDX dictionary.
    /// Scans same directory for {baseName}.mdd, {baseName}.1.mdd, {baseName}.2.mdd, etc.
    /// </summary>
    internal static List<string> DiscoverMddFiles(string mdxFilePath)
    {
        var result = new List<string>();
        var dir = Path.GetDirectoryName(mdxFilePath);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
            return result;

        var baseName = Path.GetFileNameWithoutExtension(mdxFilePath);

        // Check unnumbered: {baseName}.mdd
        var unnumbered = Path.Combine(dir, $"{baseName}.mdd");
        if (File.Exists(unnumbered))
            result.Add(unnumbered);

        // Check numbered: {baseName}.1.mdd, {baseName}.2.mdd, ...
        for (int i = 1; i <= 99; i++)
        {
            var numbered = Path.Combine(dir, $"{baseName}.{i}.mdd");
            if (File.Exists(numbered))
                result.Add(numbered);
            else
                break;
        }

        return result;
    }

    /// <summary>
    /// Loads MDD resource files. Tolerates individual load failures.
    /// </summary>
    public void LoadMddFiles(IReadOnlyList<string> mddPaths)
    {
        lock (_loadLock)
        {
            var addedPath = false;
            foreach (var path in mddPaths)
            {
                if (!string.IsNullOrWhiteSpace(path) && _registeredMddPaths.Add(path))
                {
                    _pendingMddPaths.Add(path);
                    addedPath = true;
                }
            }

            if (addedPath)
            {
                _mddLoadAttempted = false;
                _mddResourceCache.Compact(1.0);
            }
        }
    }

    /// <summary>
    /// Looks up a resource (CSS, image, audio, etc.) across all MDD files.
    /// Returns raw bytes or null if not found.
    /// </summary>
    public byte[]? LookupResource(string resourceKey)
    {
        if (string.IsNullOrEmpty(resourceKey) || !EnsureLoaded())
            return null;

        // Normalize: MDD keys typically use backslash prefix
        var normalizedKey = resourceKey.Replace('/', '\\');
        if (!normalizedKey.StartsWith('\\'))
            normalizedKey = '\\' + normalizedKey;

        if (_mddResourceCache.TryGetValue<byte[]>(normalizedKey, out var cachedBytes))
            return cachedBytes;

        lock (_loadLock)
        {
            if (_mddResourceCache.TryGetValue<byte[]>(normalizedKey, out cachedBytes))
                return cachedBytes;

            if (!_mddLoadAttempted)
            {
                LoadMddFilesCore(_pendingMddPaths);
                _pendingMddPaths.Clear();
                _mddLoadAttempted = true;
            }

            foreach (var mdd in _mddDicts)
            {
                try
                {
                    var result = mdd.Locate(normalizedKey);
                    if (result.Definition is null)
                        continue;

                    var bytes = Convert.FromBase64String(result.Definition);
                    if (bytes.Length <= MddResourceCacheLimitBytes)
                    {
                        _mddResourceCache.Set(
                            normalizedKey,
                            bytes,
                            new MemoryCacheEntryOptions().SetSize(bytes.Length));
                    }
                    return bytes;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[MdxDictionary] MDD lookup error for '{normalizedKey}': {ex.Message}");
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Re-initialize the dictionary with new credentials.
    /// Called after user enters email + regcode in settings.
    /// </summary>
    public void Configure(string regcode, string email)
    {
        bool loaded;
        lock (_loadLock)
        {
            _regcode = regcode;
            _email = email;
            _loadAttempted = false;
            _lookup = null;
            _enumerateKeys = null;
            _isEncrypted = true;
            loaded = EnsureLoadedCore();
        }

        if (loaded)
        {
            RaiseDictionaryLoaded();
        }
    }

    public IEnumerable<string> EnumerateKeys()
    {
        EnsureLoaded();

        Func<IEnumerable<string>>? enumerateKeys;
        lock (_loadLock)
        {
            enumerateKeys = _enumerateKeys;
        }

        if (enumerateKeys is null)
        {
            throw new InvalidOperationException("Dictionary keys are not available until the dictionary is configured.");
        }

        return enumerateKeys();
    }

    public async Task<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!IsConfigured)
        {
            return new TranslationResult
            {
                OriginalText = request.Text,
                TranslatedText = string.Empty,
                TargetLanguage = request.ToLanguage,
                DetectedLanguage = request.FromLanguage,
                ServiceName = DisplayName,
                ResultKind = TranslationResultKind.NoResult,
                InfoMessage = "🔒 This dictionary is encrypted. Please configure credentials in Settings → Service Configuration."
            };
        }

        var query = request.Text.Trim();
        if (string.IsNullOrWhiteSpace(query))
        {
            throw new TranslationException("Text cannot be empty")
            {
                ErrorCode = TranslationErrorCode.Unknown,
                ServiceId = ServiceId
            };
        }

        return await Task.Run(() =>
        {
            if (!EnsureLoaded())
            {
                return new TranslationResult
                {
                    OriginalText = request.Text,
                    TranslatedText = string.Empty,
                    TargetLanguage = request.ToLanguage,
                    DetectedLanguage = request.FromLanguage,
                    ServiceName = DisplayName,
                    ResultKind = TranslationResultKind.NoResult,
                    InfoMessage = "🔒 This dictionary is encrypted. Please configure credentials in Settings → Service Configuration."
                };
            }

            var definition = ResolveDefinition(query);
            if (string.IsNullOrWhiteSpace(definition))
            {
                return new TranslationResult
                {
                    OriginalText = request.Text,
                    TranslatedText = string.Empty,
                    TargetLanguage = request.ToLanguage,
                    DetectedLanguage = request.FromLanguage,
                    ServiceName = DisplayName,
                    ResultKind = TranslationResultKind.NoResult,
                    InfoMessage = $"No result found in dictionary: {query}"
                };
            }

            var hasMddResources = HasMddResources;
            // Keep plain text available for WebView2 startup/failure fallback and result actions.
            // MDD initialization remains deferred until a resource is actually requested.
            var plainText = ToReadableText(definition);
            var wordResult = new WordResult
            {
                Definitions =
                [
                    new Definition
                    {
                        PartOfSpeech = "dictionary",
                        Meanings = [plainText]
                    }
                ]
            };

            return new TranslationResult
            {
                OriginalText = request.Text,
                TranslatedText = plainText,
                TargetLanguage = request.ToLanguage,
                DetectedLanguage = request.FromLanguage,
                ServiceName = DisplayName,
                WordResult = wordResult,
                RawHtml = hasMddResources ? definition : null
            };
        }, cancellationToken);
    }

    public Task<Language> DetectLanguageAsync(string text, CancellationToken cancellationToken = default)
        => Task.FromResult(Language.Auto);

    /// <summary>
    /// Resolves the definition for a query, following @@@LINK= redirections (up to 5 hops).
    /// </summary>
    private string? ResolveDefinition(string query, int maxHops = 5)
    {
        Func<string, (string KeyText, string? Definition)> lookup;
        lock (_loadLock)
        {
            lookup = _lookup ?? throw new InvalidOperationException("Dictionary is not configured.");
        }

        var current = query;
        for (int i = 0; i < maxHops; i++)
        {
            var entry = lookup(current);
            var definition = entry.Definition;
            if (string.IsNullOrWhiteSpace(definition))
                return null;

            var match = LinkRedirectRegex.Match(definition.Trim());
            if (match.Success)
            {
                current = match.Groups[1].Value.Trim();
                continue;
            }

            return definition;
        }

        Debug.WriteLine($"[MdxDictionary] Too many @@@LINK redirections for '{query}'");
        return null;
    }

    private bool EnsureLoaded()
    {
        bool loaded;
        lock (_loadLock)
        {
            loaded = EnsureLoadedCore();
        }

        if (loaded)
        {
            RaiseDictionaryLoaded();
        }

        return loaded;
    }

    private bool EnsureLoadedCore()
    {
        if (_lookup != null)
        {
            return true;
        }

        if (_loadAttempted && _isEncrypted)
        {
            return false;
        }

        _loadAttempted = true;

        try
        {
            var options = new MDictOptions();
            if (HasCredentials)
            {
                options.Passcode = $"{_regcode}\t{_email}";
            }

            var dict = new MdxDict(FilePath, options);
            _lookup = dict.Lookup;
            _enumerateKeys = dict.EnumerateKeys;
            return true;
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("credentials required", StringComparison.OrdinalIgnoreCase))
        {
            _isEncrypted = true;
            _lookup = null;
            _enumerateKeys = null;
            return false;
        }
        catch (Exception ex) when (
            HasCredentials &&
            (ex is InvalidOperationException || ex is FormatException))
        {
            _isEncrypted = true;
            _lookup = null;
            _enumerateKeys = null;
            return false;
        }
    }

    private bool HasCredentials =>
        !string.IsNullOrEmpty(_regcode) && !string.IsNullOrEmpty(_email);

    private void LoadMddFilesCore(IReadOnlyList<string> mddPaths)
    {
        foreach (var path in mddPaths)
        {
            try
            {
                if (File.Exists(path))
                {
                    _mddDicts.Add(new MddDict(path));
                    Debug.WriteLine($"[MdxDictionary] Loaded MDD: {path}");
                }
                else
                {
                    Debug.WriteLine($"[MdxDictionary] MDD file not found: {path}");
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[MdxDictionary] Failed to load MDD '{path}': {ex.Message}");
            }
        }
    }

    private void RaiseDictionaryLoaded()
    {
        Action<MdxDictionaryTranslationService>? handler;
        lock (_loadLock)
        {
            if (_loadedEventRaised || _enumerateKeys is null)
            {
                return;
            }

            _loadedEventRaised = true;
            handler = DictionaryLoaded;
        }

        handler?.Invoke(this);
    }

    internal static string ToReadableText(string html)
    {
        if (string.IsNullOrEmpty(html))
            return string.Empty;

        var text = new StringBuilder(html.Length);
        for (var index = 0; index < html.Length;)
        {
            if (html[index] != '<')
            {
                text.Append(html[index] == '\r' && index + 1 < html.Length && html[index + 1] == '\n'
                    ? '\n'
                    : html[index]);
                index += html[index] == '\r' && index + 1 < html.Length && html[index + 1] == '\n' ? 2 : 1;
                continue;
            }

            var tagEnd = html.IndexOf('>', index + 1);
            if (tagEnd < 0)
            {
                text.Append(html[index++]);
                continue;
            }

            var tagStart = index + 1;
            while (tagStart < tagEnd && char.IsWhiteSpace(html[tagStart])) tagStart++;
            var isClosing = tagStart < tagEnd && html[tagStart] == '/';
            if (isClosing) tagStart++;
            while (tagStart < tagEnd && char.IsWhiteSpace(html[tagStart])) tagStart++;
            var nameStart = tagStart;
            while (tagStart < tagEnd && char.IsAsciiLetterOrDigit(html[tagStart])) tagStart++;
            var tagName = html.AsSpan(nameStart, tagStart - nameStart);

            if (!isClosing && (tagName.Equals("script", StringComparison.OrdinalIgnoreCase)
                || tagName.Equals("style", StringComparison.OrdinalIgnoreCase)))
            {
                var closeTag = tagName.Equals("script", StringComparison.OrdinalIgnoreCase)
                    ? "</script>"
                    : "</style>";
                var closeStart = html.IndexOf(closeTag, tagEnd + 1, StringComparison.OrdinalIgnoreCase);
                if (closeStart >= 0)
                {
                    index = closeStart + closeTag.Length;
                    continue;
                }
            }

            if (tagName.Equals("br", StringComparison.OrdinalIgnoreCase)
                || isClosing && (tagName.Equals("p", StringComparison.OrdinalIgnoreCase)
                    || tagName.Equals("div", StringComparison.OrdinalIgnoreCase)
                    || tagName.Equals("li", StringComparison.OrdinalIgnoreCase)))
            {
                text.Append('\n');
            }

            index = tagEnd + 1;
        }

        var decoded = WebUtility.HtmlDecode(text.ToString());
        var result = new StringBuilder(decoded.Length);
        var lineStart = 0;
        while (lineStart <= decoded.Length)
        {
            var lineEnd = decoded.IndexOf('\n', lineStart);
            if (lineEnd < 0) lineEnd = decoded.Length;

            var trimmedStart = lineStart;
            var trimmedEnd = lineEnd;
            while (trimmedStart < trimmedEnd && char.IsWhiteSpace(decoded[trimmedStart])) trimmedStart++;
            while (trimmedEnd > trimmedStart && char.IsWhiteSpace(decoded[trimmedEnd - 1])) trimmedEnd--;
            if (trimmedEnd > trimmedStart)
            {
                if (result.Length > 0) result.Append('\n');
                result.Append(decoded, trimmedStart, trimmedEnd - trimmedStart);
            }

            if (lineEnd == decoded.Length) break;
            lineStart = lineEnd + 1;
        }

        return result.ToString();
    }
}
