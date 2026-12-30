using Easydict.Testing;
using Easydict.TranslationCache;
using Easydict.TranslationService.Models;
using Easydict.WinUI.Services;
using FluentAssertions;
using Xunit;
using Xunit.Abstractions;

namespace Easydict.WinUI.Tests.Services;

public class TranslationCacheServiceTests : IDisposable
{
    private readonly string _dbPath;
    private readonly TranslationCacheService _service;
    private readonly ITestOutputHelper _output;

    public TranslationCacheServiceTests(ITestOutputHelper output)
    {
        _output = output;
        _dbPath = Path.Combine(Path.GetTempPath(), $"easydict_test_cache_{Guid.NewGuid():N}.db");
        _service = new TranslationCacheService(_dbPath);
    }

    [Fact]
    public async Task TryGet_ReturnsNull_WhenEmpty()
    {
        var result = await _service.TryGetAsync("google", Language.English, Language.SimplifiedChinese, "abc123");
        result.Should().BeNull();
    }

    [Fact]
    public async Task Set_ThenGet_ReturnsTranslation()
    {
        var hash = TranslationCacheService.ComputeHash("Hello world");
        await _service.SetAsync("google", Language.English, Language.SimplifiedChinese, hash, "Hello world", "你好世界");

        var result = await _service.TryGetAsync("google", Language.English, Language.SimplifiedChinese, hash);
        result.Should().Be("你好世界");
        TractEvidenceObservation.WriteFingerprint(
            _output,
            "translation.cache.entry_written",
            "translated_text_fingerprint",
            FingerprintTranslation("你好世界"));
        TractEvidenceObservation.WriteFingerprint(
            _output,
            "translation.cache.entry_read",
            "translated_text_fingerprint",
            FingerprintTranslation(result!));
    }

    private static string FingerprintTranslation(string value)
        => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)));

    [Fact]
    public async Task DifferentService_DifferentCacheEntry()
    {
        var hash = TranslationCacheService.ComputeHash("Hello");
        await _service.SetAsync("google", Language.English, Language.SimplifiedChinese, hash, "Hello", "你好(Google)");
        await _service.SetAsync("deepl", Language.English, Language.SimplifiedChinese, hash, "Hello", "你好(DeepL)");

        var googleResult = await _service.TryGetAsync("google", Language.English, Language.SimplifiedChinese, hash);
        var deeplResult = await _service.TryGetAsync("deepl", Language.English, Language.SimplifiedChinese, hash);

        googleResult.Should().Be("你好(Google)");
        deeplResult.Should().Be("你好(DeepL)");
    }

    [Fact]
    public async Task DifferentLanguagePair_DifferentCacheEntry()
    {
        var hash = TranslationCacheService.ComputeHash("Hello");
        await _service.SetAsync("google", Language.English, Language.SimplifiedChinese, hash, "Hello", "你好");
        await _service.SetAsync("google", Language.English, Language.Japanese, hash, "Hello", "こんにちは");

        var zhResult = await _service.TryGetAsync("google", Language.English, Language.SimplifiedChinese, hash);
        var jaResult = await _service.TryGetAsync("google", Language.English, Language.Japanese, hash);

        zhResult.Should().Be("你好");
        jaResult.Should().Be("こんにちは");
    }

    [Fact]
    public async Task Clear_RemovesAllEntries()
    {
        var hash = TranslationCacheService.ComputeHash("Hello");
        await _service.SetAsync("google", Language.English, Language.SimplifiedChinese, hash, "Hello", "你好");

        var countBefore = await _service.GetEntryCountAsync();
        countBefore.Should().Be(1);

        await _service.ClearAsync();

        var countAfter = await _service.GetEntryCountAsync();
        countAfter.Should().Be(0);
    }

    [Fact]
    public async Task GetEntryCount_ReturnsCorrectCount()
    {
        await _service.SetAsync("google", Language.English, Language.SimplifiedChinese,
            TranslationCacheService.ComputeHash("A"), "A", "甲");
        await _service.SetAsync("google", Language.English, Language.SimplifiedChinese,
            TranslationCacheService.ComputeHash("B"), "B", "乙");
        await _service.SetAsync("deepl", Language.English, Language.SimplifiedChinese,
            TranslationCacheService.ComputeHash("A"), "A", "甲");

        var count = await _service.GetEntryCountAsync();
        count.Should().Be(3);
    }

    [Fact]
    public async Task Set_Upsert_UpdatesExistingEntry()
    {
        var hash = TranslationCacheService.ComputeHash("Hello");
        await _service.SetAsync("google", Language.English, Language.SimplifiedChinese, hash, "Hello", "你好v1");
        await _service.SetAsync("google", Language.English, Language.SimplifiedChinese, hash, "Hello", "你好v2");

        var result = await _service.TryGetAsync("google", Language.English, Language.SimplifiedChinese, hash);
        result.Should().Be("你好v2");

        var count = await _service.GetEntryCountAsync();
        count.Should().Be(1);
    }

    [Fact]
    public void ComputeHash_IsDeterministic()
    {
        var h1 = TranslationCacheService.ComputeHash("test string");
        var h2 = TranslationCacheService.ComputeHash("test string");
        h1.Should().Be(h2);
    }

    [Fact]
    public void ComputeHash_DifferentInputs_DifferentHashes()
    {
        var h1 = TranslationCacheService.ComputeHash("Hello");
        var h2 = TranslationCacheService.ComputeHash("World");
        h1.Should().NotBe(h2);
    }

    [Fact]
    public async Task ScopedEntries_IsolateModelAndContext_WhileLegacyEntryRemainsReadable()
    {
        var source = "Hello";
        var sourceHash = TranslationCacheService.ComputeHash(source);
        var modelA = CreateKey(sourceHash, "model-a", "context-a");
        var modelB = CreateKey(sourceHash, "model-b", "context-a");
        var contextB = CreateKey(sourceHash, "model-a", "context-b");

        await _service.SetAsync(new TranslationCacheEntry(modelA, source, "模型甲"));
        await _service.SetAsync(new TranslationCacheEntry(modelB, source, "模型乙"));
        await _service.SetAsync(new TranslationCacheEntry(contextB, source, "上下文乙"));
        await _service.SetAsync("google", Language.English, Language.SimplifiedChinese, sourceHash, source, "旧版条目");

        (await _service.TryGetAsync(modelA)).Should().Be("模型甲");
        (await _service.TryGetAsync(modelB)).Should().Be("模型乙");
        (await _service.TryGetAsync(contextB)).Should().Be("上下文乙");
        (await _service.TryGetAsync("google", Language.English, Language.SimplifiedChinese, sourceHash))
            .Should().Be("旧版条目");
        (await _service.GetEntryCountAsync()).Should().Be(4);
    }

    [Fact]
    public async Task BatchWrite_IsVisibleAcrossCacheInstances()
    {
        using var secondService = new TranslationCacheService(_dbPath);
        var entries = Enumerable.Range(0, 10)
            .Select(index =>
            {
                var source = $"source {index}";
                var key = CreateKey(TranslationCacheService.ComputeHash(source), "model", "context");
                return new TranslationCacheEntry(key, source, $"translated {index}");
            })
            .ToArray();

        await _service.SetBatchAsync(entries);

        foreach (var entry in entries)
        {
            (await secondService.TryGetAsync(entry.Key)).Should().Be(entry.TranslatedText);
        }
    }

    [Fact]
    public async Task ConcurrentInstances_CanReadAndWriteSameDatabase()
    {
        using var secondService = new TranslationCacheService(_dbPath);
        var entries = Enumerable.Range(0, 40)
            .Select(index =>
            {
                var source = $"concurrent source {index}";
                return new TranslationCacheEntry(
                    CreateKey(TranslationCacheService.ComputeHash(source), "model", "context"),
                    source,
                    $"translation {index}");
            })
            .ToArray();

        await Task.WhenAll(
            _service.SetBatchAsync(entries.Take(20).ToArray()),
            secondService.SetBatchAsync(entries.Skip(20).ToArray()));

        (await _service.GetEntryCountAsync()).Should().Be(40);
        foreach (var entry in entries)
        {
            (await secondService.TryGetAsync(entry.Key)).Should().Be(entry.TranslatedText);
        }
    }

    private static TranslationCacheKey CreateKey(string sourceHash, string model, string context) =>
        new("google", "English", "SimplifiedChinese", sourceHash, model, context);

    public void Dispose()
    {
        _service.Dispose();
        try { File.Delete(_dbPath); } catch { }
    }
}
