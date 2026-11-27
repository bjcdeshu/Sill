#nullable enable
using System;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Sill.Contracts;

namespace Sill.Core.Lyrics.Storage;

/// <summary>
/// Sub-millisecond (&lt; 5ms SLA) WAL-mode SQLite lyrics cache backed by <c>Microsoft.Data.Sqlite</c>.
/// Stores canonical <see cref="LyricDocument"/> payloads indexed by normalized track keys and provider source IDs.
/// </summary>
public sealed class SqliteLyricsCache : IDisposable
{
    public const int CurrentSchemaVersion = 3;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    private readonly string _dbPath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private SqliteConnection? _connection;
    private bool _disposed;

    public SqliteLyricsCache(string dbPath)
    {
        if (string.IsNullOrWhiteSpace(dbPath))
        {
            throw new ArgumentException("Database path must not be empty.", nameof(dbPath));
        }

        _dbPath = Path.GetFullPath(dbPath);
    }

    public string DatabasePath => _dbPath;

    public async Task<LyricDocument?> TryGetByTrackKeysAsync(
        ReadOnlyMemory<string> lookupKeys,
        CancellationToken cancel)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (lookupKeys.IsEmpty || !File.Exists(_dbPath))
        {
            return null;
        }

        await _gate.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            SqliteConnection conn = EnsureOpenConnection();
            ReadOnlySpan<string> keys = lookupKeys.Span;
            for (int i = 0; i < keys.Length; i++)
            {
                string key = keys[i];
                if (string.IsNullOrWhiteSpace(key))
                {
                    continue;
                }

                using SqliteCommand cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT s.doc_json
                    FROM track_bindings b
                    INNER JOIN source_lyrics s
                        ON s.provider = b.provider AND s.source_id = b.source_id
                    WHERE b.lookup_key = $key
                    LIMIT 1;
                    """;
                cmd.Parameters.AddWithValue("$key", key);

                if (cmd.ExecuteScalar() is string json && DeserializeDocument(json) is { } doc)
                {
                    return doc;
                }
            }

            return null;
        }
        catch (SqliteException)
        {
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<LyricDocument?> TryGetBySourceAsync(SourceRef source, CancellationToken cancel)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(source.Id) || !File.Exists(_dbPath))
        {
            return null;
        }

        await _gate.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            SqliteConnection conn = EnsureOpenConnection();
            using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT doc_json
                FROM source_lyrics
                WHERE provider = $provider AND source_id = $id
                LIMIT 1;
                """;
            cmd.Parameters.AddWithValue("$provider", (int)source.Provider);
            cmd.Parameters.AddWithValue("$id", source.Id);

            return cmd.ExecuteScalar() is string json ? DeserializeDocument(json) : null;
        }
        catch (SqliteException)
        {
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task PutAsync(
        ReadOnlyMemory<string> lookupKeys,
        LyricDocument document,
        double matchScore,
        CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(document);
        ObjectDisposedException.ThrowIf(_disposed, this);

        string serialized = JsonSerializer.Serialize(document, JsonOptions);
        long nowUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        await _gate.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            SqliteConnection conn = EnsureOpenConnection();
            using SqliteTransaction tx = conn.BeginTransaction();

            using (SqliteCommand upsertDoc = conn.CreateCommand())
            {
                upsertDoc.Transaction = tx;
                upsertDoc.CommandText = """
                    INSERT INTO source_lyrics (provider, source_id, doc_json, updated_utc_ms)
                    VALUES ($provider, $id, $json, $now)
                    ON CONFLICT(provider, source_id) DO UPDATE SET
                        doc_json = excluded.doc_json,
                        updated_utc_ms = excluded.updated_utc_ms;
                    """;
                upsertDoc.Parameters.AddWithValue("$provider", (int)document.Source.Provider);
                upsertDoc.Parameters.AddWithValue("$id", document.Source.Id);
                upsertDoc.Parameters.AddWithValue("$json", serialized);
                upsertDoc.Parameters.AddWithValue("$now", nowUnixMs);
                upsertDoc.ExecuteNonQuery();
            }

            ReadOnlySpan<string> keys = lookupKeys.Span;
            for (int i = 0; i < keys.Length; i++)
            {
                string key = keys[i];
                if (string.IsNullOrWhiteSpace(key))
                {
                    continue;
                }

                using SqliteCommand upsertBind = conn.CreateCommand();
                upsertBind.Transaction = tx;
                upsertBind.CommandText = """
                    INSERT INTO track_bindings (lookup_key, provider, source_id, match_score, updated_utc_ms)
                    VALUES ($key, $provider, $id, $score, $now)
                    ON CONFLICT(lookup_key) DO UPDATE SET
                        provider = excluded.provider,
                        source_id = excluded.source_id,
                        match_score = excluded.match_score,
                        updated_utc_ms = excluded.updated_utc_ms;
                    """;
                upsertBind.Parameters.AddWithValue("$key", key);
                upsertBind.Parameters.AddWithValue("$provider", (int)document.Source.Provider);
                upsertBind.Parameters.AddWithValue("$id", document.Source.Id);
                upsertBind.Parameters.AddWithValue("$score", matchScore);
                upsertBind.Parameters.AddWithValue("$now", nowUnixMs);
                upsertBind.ExecuteNonQuery();
            }

            tx.Commit();
        }
        finally
        {
            _gate.Release();
        }
    }

    private SqliteConnection EnsureOpenConnection()
    {
        if (_connection is { State: System.Data.ConnectionState.Open })
        {
            return _connection;
        }

        _connection?.Dispose();
        _connection = null;

        string? parentDir = Path.GetDirectoryName(_dbPath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = false
        };

        var conn = new SqliteConnection(csb.ToString());
        try
        {
            conn.Open();

            using (SqliteCommand pragma = conn.CreateCommand())
            {
                pragma.CommandText = """
                    PRAGMA journal_mode = WAL;
                    PRAGMA synchronous = NORMAL;
                    PRAGMA temp_store = MEMORY;
                    """;
                pragma.ExecuteNonQuery();
            }

            int existingVersion = 0;
            using (SqliteCommand verCmd = conn.CreateCommand())
            {
                verCmd.CommandText = "PRAGMA user_version;";
                existingVersion = Convert.ToInt32(verCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
            }

            if (existingVersion != CurrentSchemaVersion)
            {
                using SqliteCommand resetCmd = conn.CreateCommand();
                resetCmd.CommandText = $"""
                    DROP TABLE IF EXISTS track_bindings;
                    DROP TABLE IF EXISTS source_lyrics;
                    PRAGMA user_version = {CurrentSchemaVersion};
                    """;
                resetCmd.ExecuteNonQuery();
            }

            using (SqliteCommand schemaCmd = conn.CreateCommand())
            {
                schemaCmd.CommandText = """
                    CREATE TABLE IF NOT EXISTS source_lyrics (
                        provider INTEGER NOT NULL,
                        source_id TEXT NOT NULL,
                        doc_json TEXT NOT NULL,
                        updated_utc_ms INTEGER NOT NULL,
                        PRIMARY KEY (provider, source_id)
                    );
                    CREATE TABLE IF NOT EXISTS track_bindings (
                        lookup_key TEXT PRIMARY KEY,
                        provider INTEGER NOT NULL,
                        source_id TEXT NOT NULL,
                        match_score REAL NOT NULL,
                        updated_utc_ms INTEGER NOT NULL
                    );
                    """;
                schemaCmd.ExecuteNonQuery();
            }
        }
        catch
        {
            conn.Dispose();
            throw;
        }

        _connection = conn;
        return conn;
    }

    private static LyricDocument? DeserializeDocument(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<LyricDocument>(json, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _gate.Wait();
        try
        {
            if (_connection is not null)
            {
                _connection.Close();
                _connection.Dispose();
                _connection = null;
            }
        }
        finally
        {
            _gate.Release();
            _gate.Dispose();
        }
    }
}
