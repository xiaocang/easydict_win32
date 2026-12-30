using System.Diagnostics;
using Easydict.TranslationCache;
using Microsoft.Data.Sqlite;

const int operationCount = 1_000;
var workDirectory = Path.Combine(Path.GetTempPath(), $"easydict-cache-benchmark-{Guid.NewGuid():N}");
Directory.CreateDirectory(workDirectory);
var legacyPath = Path.Combine(workDirectory, "legacy.db");
var currentPath = Path.Combine(workDirectory, "current.db");

try
{
    var inputs = Enumerable.Range(0, operationCount)
        .Select(index =>
        {
            var source = $"benchmark source {index}";
            var sourceHash = TranslationCacheFingerprint.ComputeSourceHash(source);
            var model = "benchmark-model";
            var context = TranslationCacheFingerprint.ComputeContextHash(model, []);
            var key = new TranslationCacheKey("benchmark", "English", "SimplifiedChinese", sourceHash, model, context);
            return (Key: key, Source: source, Translation: $"翻译结果 {index}");
        })
        .ToArray();

    using (var legacy = new LegacyCache(legacyPath))
    {
        var legacyWrite = Stopwatch.StartNew();
        foreach (var input in inputs)
        {
            await legacy.SetAsync(input.Key, input.Source, input.Translation);
        }
        legacyWrite.Stop();

        var legacyRead = Stopwatch.StartNew();
        foreach (var input in inputs)
        {
            _ = await legacy.TryGetAsync(input.Key);
        }
        legacyRead.Stop();

        Console.WriteLine($"legacy per-row upsert x{operationCount}: {legacyWrite.Elapsed.TotalMilliseconds:F1} ms");
        Console.WriteLine($"legacy UPDATE-returning reads x{operationCount}: {legacyRead.Elapsed.TotalMilliseconds:F1} ms");
    }

    using (var current = new SqliteTranslationCache(currentPath))
    {
        var batch = inputs.Select(input => new TranslationCacheEntry(input.Key, input.Source, input.Translation)).ToArray();
        var batchWrite = Stopwatch.StartNew();
        await current.SetBatchAsync(batch);
        batchWrite.Stop();

        var currentRead = Stopwatch.StartNew();
        foreach (var input in inputs)
        {
            _ = await current.TryGetAsync(input.Key);
        }
        currentRead.Stop();

        Console.WriteLine($"shared transaction batch writes x{operationCount}: {batchWrite.Elapsed.TotalMilliseconds:F1} ms");
        Console.WriteLine($"shared SELECT reads x{operationCount}: {currentRead.Elapsed.TotalMilliseconds:F1} ms");
    }
}
finally
{
    SqliteConnection.ClearAllPools();
    Directory.Delete(workDirectory, recursive: true);
}

internal sealed class LegacyCache : IDisposable
{
    private readonly SqliteConnection _connection;

    public LegacyCache(string path)
    {
        _connection = new SqliteConnection($"Data Source={path}");
        _connection.Open();
        using var command = _connection.CreateCommand();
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
        command.ExecuteNonQuery();
    }

    public async Task SetAsync(TranslationCacheKey key, string source, string translation)
    {
        await using var command = _connection.CreateCommand();
        command.CommandText = """
            INSERT INTO translation_cache (
                service_id, from_lang, to_lang, source_hash, source_text,
                translated_text, created_utc, last_used_utc, hit_count)
            VALUES (@sid, @from, @to, @hash, @source, @translated, @now, @now, 0)
            ON CONFLICT(service_id, from_lang, to_lang, source_hash)
            DO UPDATE SET translated_text = @translated, last_used_utc = @now, hit_count = hit_count + 1
            """;
        AddKey(command, key);
        command.Parameters.AddWithValue("@source", source);
        command.Parameters.AddWithValue("@translated", translation);
        command.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync();
    }

    public async Task<string?> TryGetAsync(TranslationCacheKey key)
    {
        await using var command = _connection.CreateCommand();
        command.CommandText = """
            UPDATE translation_cache
            SET hit_count = hit_count + 1, last_used_utc = @now
            WHERE service_id = @sid AND from_lang = @from AND to_lang = @to AND source_hash = @hash
            RETURNING translated_text
            """;
        AddKey(command, key);
        command.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("O"));
        return await command.ExecuteScalarAsync() as string;
    }

    public void Dispose() => _connection.Dispose();

    private static void AddKey(SqliteCommand command, TranslationCacheKey key)
    {
        command.Parameters.AddWithValue("@sid", key.ServiceId);
        command.Parameters.AddWithValue("@from", key.FromLanguage);
        command.Parameters.AddWithValue("@to", key.ToLanguage);
        command.Parameters.AddWithValue("@hash", key.SourceHash);
    }
}
