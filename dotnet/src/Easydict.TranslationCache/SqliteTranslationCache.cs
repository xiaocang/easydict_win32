using Microsoft.Data.Sqlite;

namespace Easydict.TranslationCache;

/// <summary>
/// SQLite translation cache that opens a pooled connection for each operation.
/// Multiple processes may use the same database file.
/// </summary>
public sealed class SqliteTranslationCache : ITranslationCache
{
    private const int BusyTimeoutMilliseconds = 5_000;
    public const int DefaultMaxEntries = 100_000;
    private readonly int _maxEntries;
    private readonly string _databasePath;
    private readonly SqliteConnectionStringBuilder _connectionString;
    private readonly SemaphoreSlim _initializeLock = new(1, 1);
    private bool _initialized;
    private bool _disposed;

    public SqliteTranslationCache(string databasePath, int maxEntries = DefaultMaxEntries)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxEntries);
        _maxEntries = maxEntries;
        _databasePath = Path.GetFullPath(databasePath);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true,
            DefaultTimeout = BusyTimeoutMilliseconds / 1_000
        };
    }

    // Reads intentionally do not mutate hit_count/last_used_utc; read hits stay read-only to avoid a write transaction per hit.
    public async Task<string?> TryGetAsync(
        TranslationCacheKey key,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        TranslationCacheFingerprint.ValidateKey(key);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT translated_text
            FROM translation_cache
            WHERE service_id = @sid AND from_lang = @from AND to_lang = @to AND source_hash = @hash
            """;
        AddKeyParameters(command, key, TranslationCacheFingerprint.ComputeStorageHash(key));
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result as string;
    }

    public async Task SetAsync(
        TranslationCacheEntry entry,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = UpsertSql;
        AddEntryParameters(command, entry, TranslationCacheFingerprint.ComputeStorageHash(entry.Key));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await PruneOldestCreatedEntriesAsync(connection, transaction: null, cancellationToken).ConfigureAwait(false);
    }

    public async Task SetBatchAsync(
        IReadOnlyCollection<TranslationCacheEntry> entries,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ThrowIfDisposed();
        if (entries.Count == 0)
        {
            return;
        }

        foreach (var entry in entries)
        {
            TranslationCacheFingerprint.ValidateKey(entry.Key);
        }

        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection
            .BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = UpsertSql;
        var firstEntry = entries.First();
        AddEntryParameters(command, firstEntry,
            TranslationCacheFingerprint.ComputeStorageHash(firstEntry.Key));

        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            UpdateEntryParameters(command, entry, TranslationCacheFingerprint.ComputeStorageHash(entry.Key));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await PruneOldestCreatedEntriesAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<long> GetEntryCountAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM translation_cache";
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is long count ? count : 0;
    }

    public async Task ClearAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM translation_cache";
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads an entry using the pre-v2 raw source hash format.</summary>
    public async Task<string?> TryGetLegacyAsync(
        string serviceId,
        string fromLanguage,
        string toLanguage,
        string sourceHash,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ValidateLegacyKey(serviceId, fromLanguage, toLanguage, sourceHash);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT translated_text
            FROM translation_cache
            WHERE service_id = @sid AND from_lang = @from AND to_lang = @to AND source_hash = @hash
            """;
        AddKeyParameters(command, serviceId, fromLanguage, toLanguage, sourceHash);
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result as string;
    }

    /// <summary>Writes an entry using the pre-v2 raw source hash format.</summary>
    public async Task SetLegacyAsync(
        string serviceId,
        string fromLanguage,
        string toLanguage,
        string sourceHash,
        string sourceText,
        string translatedText,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ValidateLegacyKey(serviceId, fromLanguage, toLanguage, sourceHash);
        ArgumentNullException.ThrowIfNull(sourceText);
        ArgumentNullException.ThrowIfNull(translatedText);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = UpsertSql;
        AddEntryParameters(command, serviceId, fromLanguage, toLanguage, sourceHash, sourceText, translatedText);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await PruneOldestCreatedEntriesAsync(connection, transaction: null, cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _initializeLock.Dispose();
    }

    private const string PruneOldestCreatedEntriesSql = """
        DELETE FROM translation_cache
        WHERE id IN (
            SELECT id
            FROM translation_cache
            ORDER BY created_utc ASC, id ASC
            LIMIT MAX(
                (SELECT entry_count FROM translation_cache_state WHERE singleton = 1) - @maxEntries,
                0)
        )
        """;

    private async Task PruneOldestCreatedEntriesAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = PruneOldestCreatedEntriesSql;
        command.Parameters.AddWithValue("@maxEntries", _maxEntries);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private const string UpsertSql = """
        INSERT INTO translation_cache (
            service_id, from_lang, to_lang, source_hash, source_text,
            translated_text, created_utc, last_used_utc, hit_count)
        VALUES (@sid, @from, @to, @hash, @source, @translated, @now, @now, 0)
        ON CONFLICT(service_id, from_lang, to_lang, source_hash)
        DO UPDATE SET translated_text = @translated, last_used_utc = @now, hit_count = hit_count + 1
        """;

    private async Task EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        if (_initialized)
        {
            return;
        }

        await _initializeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_initialized)
            {
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(_databasePath)!);
            await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using (var journalCommand = connection.CreateCommand())
            {
                journalCommand.CommandText = "PRAGMA journal_mode=WAL";
                await journalCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using var transaction = (SqliteTransaction)await connection
                .BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = """
                    CREATE TABLE IF NOT EXISTS translation_cache (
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
                    DROP INDEX IF EXISTS idx_cache_lookup;
                    CREATE INDEX IF NOT EXISTS idx_translation_cache_created_order
                        ON translation_cache(created_utc, id);
                    CREATE TABLE IF NOT EXISTS translation_cache_state (
                        singleton INTEGER PRIMARY KEY CHECK (singleton = 1),
                        entry_count INTEGER NOT NULL CHECK (entry_count >= 0)
                    );
                    INSERT OR IGNORE INTO translation_cache_state (singleton, entry_count)
                    SELECT 1, COUNT(*) FROM translation_cache;
                    CREATE TRIGGER IF NOT EXISTS translation_cache_state_after_insert
                    AFTER INSERT ON translation_cache
                    BEGIN
                        UPDATE translation_cache_state
                        SET entry_count = entry_count + 1
                        WHERE singleton = 1;
                    END;
                    CREATE TRIGGER IF NOT EXISTS translation_cache_state_after_delete
                    AFTER DELETE ON translation_cache
                    BEGIN
                        UPDATE translation_cache_state
                        SET entry_count = entry_count - 1
                        WHERE singleton = 1;
                    END;
                    """;
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await PruneOldestCreatedEntriesAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            _initialized = true;
        }
        finally
        {
            _initializeLock.Release();
        }
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString.ConnectionString);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                PRAGMA busy_timeout={BusyTimeoutMilliseconds};
                PRAGMA synchronous=NORMAL;
                PRAGMA temp_store=MEMORY;
                PRAGMA cache_size=-8000;
                """;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static void AddKeyParameters(SqliteCommand command, TranslationCacheKey key, string storageHash) =>
        AddKeyParameters(command, key.ServiceId, key.FromLanguage, key.ToLanguage, storageHash);

    private static void AddKeyParameters(
        SqliteCommand command,
        string serviceId,
        string fromLanguage,
        string toLanguage,
        string sourceHash)
    {
        command.Parameters.AddWithValue("@sid", serviceId);
        command.Parameters.AddWithValue("@from", fromLanguage);
        command.Parameters.AddWithValue("@to", toLanguage);
        command.Parameters.AddWithValue("@hash", sourceHash);
    }

    private static void AddEntryParameters(
        SqliteCommand command,
        TranslationCacheEntry entry,
        string storageHash) =>
        AddEntryParameters(
            command,
            entry.Key.ServiceId,
            entry.Key.FromLanguage,
            entry.Key.ToLanguage,
            storageHash,
            entry.SourceText,
            entry.TranslatedText);

    private static void UpdateEntryParameters(
        SqliteCommand command,
        TranslationCacheEntry entry,
        string storageHash)
    {
        ArgumentNullException.ThrowIfNull(entry.SourceText);
        ArgumentNullException.ThrowIfNull(entry.TranslatedText);
        command.Parameters["@sid"].Value = entry.Key.ServiceId;
        command.Parameters["@from"].Value = entry.Key.FromLanguage;
        command.Parameters["@to"].Value = entry.Key.ToLanguage;
        command.Parameters["@hash"].Value = storageHash;
        command.Parameters["@source"].Value = entry.SourceText;
        command.Parameters["@translated"].Value = entry.TranslatedText;
        command.Parameters["@now"].Value = DateTime.UtcNow.ToString("O");
    }

    private static void AddEntryParameters(
        SqliteCommand command,
        string serviceId,
        string fromLanguage,
        string toLanguage,
        string sourceHash,
        string sourceText,
        string translatedText)
    {
        ArgumentNullException.ThrowIfNull(sourceText);
        ArgumentNullException.ThrowIfNull(translatedText);
        AddKeyParameters(command, serviceId, fromLanguage, toLanguage, sourceHash);
        var now = DateTime.UtcNow.ToString("O");
        command.Parameters.AddWithValue("@source", sourceText);
        command.Parameters.AddWithValue("@translated", translatedText);
        command.Parameters.AddWithValue("@now", now);
    }

    private static void ValidateLegacyKey(
        string serviceId,
        string fromLanguage,
        string toLanguage,
        string sourceHash)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(fromLanguage);
        ArgumentException.ThrowIfNullOrWhiteSpace(toLanguage);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceHash);
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
}
