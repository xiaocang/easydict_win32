using Easydict.Testing;
using Easydict.TranslationCache;
using Microsoft.Data.Sqlite;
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

    [Fact]
    public async Task BoundedCache_EvictsOldestCreatedEntryEvenAfterReadHit()
    {
        var path = Path.Combine(Path.GetTempPath(), $"easydict_test_bounded_cache_{Guid.NewGuid():N}.db");
        using var bounded = new TranslationCacheService(path, maxEntries: 2);
        var firstKey = CreateKey(TranslationCacheService.ComputeHash("first"), "model", "context");
        var secondKey = CreateKey(TranslationCacheService.ComputeHash("second"), "model", "context");
        var thirdKey = CreateKey(TranslationCacheService.ComputeHash("third"), "model", "context");

        await bounded.SetAsync(new TranslationCacheEntry(firstKey, "first", "一"));
        await bounded.SetAsync(new TranslationCacheEntry(secondKey, "second", "二"));
        (await bounded.TryGetAsync(firstKey)).Should().Be("一");
        await bounded.SetAsync(new TranslationCacheEntry(thirdKey, "third", "三"));

        (await bounded.GetEntryCountAsync()).Should().Be(2);
        (await bounded.TryGetAsync(firstKey)).Should().BeNull("reads do not refresh created-time eviction order");
        (await bounded.TryGetAsync(secondKey)).Should().Be("二");
        (await bounded.TryGetAsync(thirdKey)).Should().Be("三");

        bounded.Dispose();
        SqliteConnection.ClearAllPools();
        try { File.Delete(path); } catch { }
    }

    [Fact]
    public async Task RowCountTriggers_TrackLegacySqlAndBoundedWritesAcrossReopen()
    {
        var path = Path.Combine(Path.GetTempPath(), $"easydict_test_cache_state_{Guid.NewGuid():N}.db");
        try
        {
            await CreateLegacyCacheDatabaseAsync(path, entryCount: 2);
            var context = TranslationCacheFingerprint.ComputeContextHash("model", []);
            using (var cache = new SqliteTranslationCache(path, maxEntries: 5))
            {
                (await cache.GetEntryCountAsync()).Should().Be(2);
                await AssertCacheCountsAsync(path, expectedCount: 2);

                for (var index = 0; index < 3; index++)
                {
                    var source = $"new write {index}";
                    var key = new TranslationCacheKey(
                        "google", "English", "SimplifiedChinese",
                        TranslationCacheFingerprint.ComputeSourceHash(source), "model", context);
                    await cache.SetAsync(new TranslationCacheEntry(key, source, $"translated {index}"));
                    await AssertCacheCountsAsync(path, expectedCount: index + 3);
                }

                var overflowSource = "near-limit overflow write";
                var overflowKey = new TranslationCacheKey(
                    "google", "English", "SimplifiedChinese",
                    TranslationCacheFingerprint.ComputeSourceHash(overflowSource), "model", context);
                await cache.SetAsync(new TranslationCacheEntry(overflowKey, overflowSource, "overflow"));
                await AssertCacheCountsAsync(path, expectedCount: 5);
            }

            await ExecuteLegacyCacheUpsertAsync(path, "legacy-new", "new legacy source", "new value");
            await AssertCacheCountsAsync(path, expectedCount: 6);
            await ExecuteLegacyCacheUpsertAsync(path, "legacy-new", "new legacy source", "overwritten value");
            await AssertCacheCountsAsync(path, expectedCount: 6);

            using (var reopened = new SqliteTranslationCache(path, maxEntries: 5))
            {
                (await reopened.GetEntryCountAsync()).Should().Be(5, "new-version initialization prunes legacy overflow");
                await AssertCacheCountsAsync(path, expectedCount: 5);
            }

            await ExecuteLegacyCacheClearAsync(path);
            await AssertCacheCountsAsync(path, expectedCount: 0);

            using (var reopened = new SqliteTranslationCache(path, maxEntries: 5))
            {
                (await reopened.GetEntryCountAsync()).Should().Be(0);
                await AssertCacheCountsAsync(path, expectedCount: 0);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { File.Delete(path); } catch { }
        }
    }

    [Fact]
    public async Task Initialize_OmitsRedundantLookupIndexAndAllowsLegacyRollbackToRecreateIt()
    {
        await _service.InitializeAsync();
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = SqliteOpenMode.ReadWrite
        }.ConnectionString);
        await connection.OpenAsync();

        await using var countCommand = connection.CreateCommand();
        countCommand.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = 'idx_cache_lookup'";
        (await countCommand.ExecuteScalarAsync()).Should().Be(0L);

        await using var planCommand = connection.CreateCommand();
        planCommand.CommandText = "EXPLAIN QUERY PLAN SELECT id FROM translation_cache ORDER BY created_utc ASC, id ASC LIMIT 1";
        var planRows = new List<string>();
        await using (var reader = await planCommand.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                planRows.Add(reader.GetString(3));
            }
        }
        string.Join(" | ", planRows).Should().Contain("idx_translation_cache_created_order")
            .And.NotContain("USE TEMP B-TREE");

        // Simulate an existing database from the prior version, then verify the
        // new initializer removes the duplicate and the prior initializer can
        // recreate it after a rollback.
        await using var rollbackCommand = connection.CreateCommand();
        rollbackCommand.CommandText = "CREATE INDEX IF NOT EXISTS idx_cache_lookup ON translation_cache(service_id, from_lang, to_lang, source_hash)";
        await rollbackCommand.ExecuteNonQueryAsync();

        using (var reinitialized = new TranslationCacheService(_dbPath))
        {
            await reinitialized.InitializeAsync();
        }

        await using var existsCommand = connection.CreateCommand();
        existsCommand.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = 'idx_cache_lookup'";
        (await existsCommand.ExecuteScalarAsync()).Should().Be(0L);

        await rollbackCommand.ExecuteNonQueryAsync();
        (await existsCommand.ExecuteScalarAsync()).Should().Be(1L);
    }

    private static async Task CreateLegacyCacheDatabaseAsync(string path, int entryCount)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate
        }.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE translation_cache (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                service_id TEXT NOT NULL,
                from_lang TEXT NOT NULL,
                to_lang TEXT NOT NULL,
                source_hash TEXT NOT NULL,
                source_text TEXT NOT NULL,
                translated_text TEXT NOT NULL,
                created_utc TEXT NOT NULL,
                last_used_utc TEXT NOT NULL,
                hit_count INTEGER DEFAULT 0,
                UNIQUE(service_id, from_lang, to_lang, source_hash)
            );
            """;
        await command.ExecuteNonQueryAsync();

        for (var index = 0; index < entryCount; index++)
        {
            command.CommandText = """
                INSERT INTO translation_cache (
                    service_id, from_lang, to_lang, source_hash, source_text,
                    translated_text, created_utc, last_used_utc, hit_count)
                VALUES ('google', 'English', 'SimplifiedChinese', @hash, @source,
                    @translated, @created, @created, 0)
                """;
            command.Parameters.Clear();
            command.Parameters.AddWithValue("@hash", $"legacy-hash-{index}");
            command.Parameters.AddWithValue("@source", $"legacy source {index}");
            command.Parameters.AddWithValue("@translated", $"legacy value {index}");
            command.Parameters.AddWithValue("@created", $"2020-01-01T00:00:{index:D2}Z");
            await command.ExecuteNonQueryAsync();
        }
    }

    private static async Task ExecuteLegacyCacheUpsertAsync(
        string path,
        string sourceHash,
        string sourceText,
        string translatedText)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWrite
        }.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO translation_cache (
                service_id, from_lang, to_lang, source_hash, source_text,
                translated_text, created_utc, last_used_utc, hit_count)
            VALUES (@sid, @from, @to, @hash, @source, @translated, @now, @now, 0)
            ON CONFLICT(service_id, from_lang, to_lang, source_hash)
            DO UPDATE SET translated_text = @translated, last_used_utc = @now, hit_count = hit_count + 1
            """;
        command.Parameters.AddWithValue("@sid", "google");
        command.Parameters.AddWithValue("@from", "English");
        command.Parameters.AddWithValue("@to", "SimplifiedChinese");
        command.Parameters.AddWithValue("@hash", sourceHash);
        command.Parameters.AddWithValue("@source", sourceText);
        command.Parameters.AddWithValue("@translated", translatedText);
        command.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync();
    }

    private static async Task ExecuteLegacyCacheClearAsync(string path)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWrite
        }.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM translation_cache";
        await command.ExecuteNonQueryAsync();
    }

    private static async Task AssertCacheCountsAsync(string path, long expectedCount)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWrite
        }.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT (SELECT COUNT(*) FROM translation_cache),
                (SELECT entry_count FROM translation_cache_state WHERE singleton = 1)
            """;
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        reader.GetInt64(0).Should().Be(expectedCount);
        reader.GetInt64(1).Should().Be(expectedCount);
    }

    private static TranslationCacheKey CreateKey(string sourceHash, string model, string context) =>
        new("google", "English", "SimplifiedChinese", sourceHash, model, context);

    public void Dispose()
    {
        _service.Dispose();
        try { File.Delete(_dbPath); } catch { }
    }
}
