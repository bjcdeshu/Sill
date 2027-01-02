#nullable enable
using System;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Sill.Contracts;
using Sill.Core.Lyrics.Parsers;

namespace Sill.Core.Lyrics.Storage;

/// <summary>
/// Sub-millisecond (&lt; 5ms SLA) WAL-mode SQLite lyrics cache backed by <c>Microsoft.Data.Sqlite</c>.
/// Stores canonical <see cref="LyricDocument"/> payloads indexed by normalized track keys and provider source IDs.
/// </summary>
public sealed class SqliteLyricsCache : IDisposable
{
    public const int CurrentSchemaVersion = 4;
    private static readonly JsonSerializerOptions JsonOptions = JsonSerializerOptions.Web;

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
                    SELECT CASE WHEN b.native_provider IS NULL THEN s.doc_json ELSE (
                        SELECT a.aligned_doc_json FROM valid_alignments a
                        WHERE a.native_provider = b.native_provider AND a.native_source_id = b.native_source_id
                          AND a.foreign_provider = b.provider AND a.foreign_source_id = b.source_id
                          AND a.algo_version = $version
                    ) END
                    FROM track_bindings b
                    INNER JOIN source_lyrics s ON s.provider = b.provider AND s.source_id = b.source_id
                    WHERE b.lookup_key = $key
                    LIMIT 1;
                    """;
                cmd.Parameters.AddWithValue("$key", key);
                cmd.Parameters.AddWithValue("$version", CrossSourceLyricAligner.AlignmentAlgorithmVersion);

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

    public Task<LyricDocument?> TryGetAlignedByNativeAsync(SourceRef nativeSource, int algoVersion, CancellationToken cancel) =>
        GetAlignedAsync(nativeSource, null, algoVersion, cancel);

    public Task<LyricDocument?> TryGetAlignedPairAsync(
        SourceRef nativeSource, SourceRef foreignSource, int algoVersion, CancellationToken cancel) =>
        GetAlignedAsync(nativeSource, foreignSource, algoVersion, cancel);

    private async Task<LyricDocument?> GetAlignedAsync(
        SourceRef nativeSource, SourceRef? foreignSource, int algoVersion, CancellationToken cancel)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!File.Exists(_dbPath)) return null;
        await _gate.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            using SqliteCommand cmd = EnsureOpenConnection().CreateCommand();
            cmd.CommandText = """
                SELECT aligned_doc_json FROM valid_alignments
                WHERE native_provider = $np AND native_source_id = $nid AND algo_version = $version
                  AND ($fp IS NULL OR (foreign_provider = $fp AND foreign_source_id = $fid))
                ORDER BY updated_utc_ms DESC, row_id DESC LIMIT 1;
                """;
            cmd.Parameters.AddWithValue("$np", (int)nativeSource.Provider);
            cmd.Parameters.AddWithValue("$nid", nativeSource.Id);
            cmd.Parameters.AddWithValue("$fp", foreignSource is null ? DBNull.Value : (int)foreignSource.Provider);
            cmd.Parameters.AddWithValue("$fid", (object?)foreignSource?.Id ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$version", algoVersion);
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

    public Task PutAsync(ReadOnlyMemory<string> lookupKeys, LyricDocument document, double matchScore, CancellationToken cancel) =>
        PutCoreAsync(lookupKeys, document, matchScore, null, null, cancel);

    public Task PutAlignedAsync(
        LyricDocument nativeReference, LyricDocument foreignCandidate, LyricAlignmentResult alignment,
        CancellationToken cancel, ReadOnlyMemory<string> lookupKeys = default, double matchScore = 1.0)
    {
        ArgumentNullException.ThrowIfNull(nativeReference);
        ArgumentNullException.ThrowIfNull(foreignCandidate);
        ArgumentNullException.ThrowIfNull(alignment);
        if (!alignment.Accepted || alignment.AlignedDocument?.Source != foreignCandidate.Source)
            throw new ArgumentException("Expected an accepted alignment of the foreign candidate.", nameof(alignment));
        return PutCoreAsync(lookupKeys, foreignCandidate, matchScore, nativeReference, alignment, cancel);
    }

    private async Task PutCoreAsync(
        ReadOnlyMemory<string> lookupKeys, LyricDocument document, double matchScore,
        LyricDocument? nativeReference, LyricAlignmentResult? alignment, CancellationToken cancel)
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
            // Store both originals atomically with the derived document. Manual bindings must
            // never read shifted provider timestamps, even when two masters use the same KRC.
            PutSource(tx, document.Source, serialized, nowUnixMs);
            if (nativeReference is not null && alignment is not null)
            {
                string nativeJson = JsonSerializer.Serialize(nativeReference, JsonOptions);
                PutSource(tx, nativeReference.Source, nativeJson, nowUnixMs);
                using SqliteCommand cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT OR REPLACE INTO aligned_lyrics
                        (native_provider, native_source_id, foreign_provider, foreign_source_id,
                         native_hash, foreign_hash, algo_version, shift_ms, mad_ms, aligned_doc_json, updated_utc_ms)
                    VALUES ($np, $nid, $fp, $fid, $nh, $fh, $version, $shift, $mad, $json, $now);
                    """;
                cmd.Parameters.AddWithValue("$np", (int)nativeReference.Source.Provider);
                cmd.Parameters.AddWithValue("$nid", nativeReference.Source.Id);
                cmd.Parameters.AddWithValue("$fp", (int)document.Source.Provider);
                cmd.Parameters.AddWithValue("$fid", document.Source.Id);
                cmd.Parameters.AddWithValue("$nh", CrossSourceLyricAligner.HashJson(nativeJson));
                cmd.Parameters.AddWithValue("$fh", CrossSourceLyricAligner.HashJson(serialized));
                cmd.Parameters.AddWithValue("$version", CrossSourceLyricAligner.AlignmentAlgorithmVersion);
                cmd.Parameters.AddWithValue("$shift", alignment.ShiftMs);
                cmd.Parameters.AddWithValue("$mad", alignment.MadMs);
                cmd.Parameters.AddWithValue("$json", JsonSerializer.Serialize(alignment.AlignedDocument, JsonOptions));
                cmd.Parameters.AddWithValue("$now", nowUnixMs);
                cmd.ExecuteNonQuery();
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
                    INSERT INTO track_bindings (lookup_key, provider, source_id, match_score, updated_utc_ms, native_provider, native_source_id)
                    VALUES ($key, $provider, $id, $score, $now, $np, $nid)
                    ON CONFLICT(lookup_key) DO UPDATE SET
                        provider = excluded.provider,
                        source_id = excluded.source_id,
                        native_provider = excluded.native_provider,
                        native_source_id = excluded.native_source_id,
                        match_score = excluded.match_score,
                        updated_utc_ms = excluded.updated_utc_ms;
                    """;
                upsertBind.Parameters.AddWithValue("$key", key);
                upsertBind.Parameters.AddWithValue("$provider", (int)document.Source.Provider);
                upsertBind.Parameters.AddWithValue("$id", document.Source.Id);
                upsertBind.Parameters.AddWithValue("$np", nativeReference is null ? DBNull.Value : (int)nativeReference.Source.Provider);
                upsertBind.Parameters.AddWithValue("$nid", (object?)nativeReference?.Source.Id ?? DBNull.Value);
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

    private static void PutSource(SqliteTransaction tx, SourceRef source, string json, long now)
    {
        using SqliteCommand cmd = tx.Connection!.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO source_lyrics (provider, source_id, doc_json, updated_utc_ms)
            VALUES ($provider, $id, $json, $now)
            ON CONFLICT(provider, source_id) DO UPDATE SET
                doc_json = excluded.doc_json, updated_utc_ms = excluded.updated_utc_ms;
            """;
        cmd.Parameters.AddWithValue("$provider", (int)source.Provider);
        cmd.Parameters.AddWithValue("$id", source.Id);
        cmd.Parameters.AddWithValue("$json", json);
        cmd.Parameters.AddWithValue("$now", now);
        cmd.ExecuteNonQuery();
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

            conn.CreateFunction<string, string>("lyric_hash", CrossSourceLyricAligner.HashJson, isDeterministic: true);
            using SqliteTransaction migration = conn.BeginTransaction();
            int existingVersion;
            using (SqliteCommand verCmd = conn.CreateCommand())
            {
                verCmd.Transaction = migration;
                verCmd.CommandText = "PRAGMA user_version;";
                existingVersion = Convert.ToInt32(verCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
            }

            if (existingVersion is < 3 or > CurrentSchemaVersion)
            {
                using SqliteCommand resetCmd = conn.CreateCommand();
                resetCmd.Transaction = migration;
                resetCmd.CommandText = """
                    DROP TABLE IF EXISTS aligned_lyrics;
                    DROP TABLE IF EXISTS track_bindings;
                    DROP TABLE IF EXISTS source_lyrics;
                    """;
                resetCmd.ExecuteNonQuery();
            }

            using (SqliteCommand schemaCmd = conn.CreateCommand())
            {
                schemaCmd.Transaction = migration;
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
                        updated_utc_ms INTEGER NOT NULL,
                        native_provider INTEGER,
                        native_source_id TEXT
                    );
                    CREATE TABLE IF NOT EXISTS aligned_lyrics (
                        native_provider INTEGER NOT NULL,
                        native_source_id TEXT NOT NULL,
                        foreign_provider INTEGER NOT NULL,
                        foreign_source_id TEXT NOT NULL,
                        native_hash TEXT NOT NULL,
                        foreign_hash TEXT NOT NULL,
                        algo_version INTEGER NOT NULL,
                        shift_ms INTEGER NOT NULL,
                        mad_ms REAL NOT NULL,
                        aligned_doc_json TEXT NOT NULL,
                        updated_utc_ms INTEGER NOT NULL,
                        PRIMARY KEY (native_provider, native_source_id, foreign_provider, foreign_source_id, algo_version)
                    );
                    CREATE TEMP VIEW valid_alignments AS
                        SELECT a.rowid AS row_id, a.* FROM aligned_lyrics a
                        JOIN source_lyrics n ON n.provider = a.native_provider AND n.source_id = a.native_source_id
                        JOIN source_lyrics f ON f.provider = a.foreign_provider AND f.source_id = a.foreign_source_id
                        WHERE lyric_hash(n.doc_json) = a.native_hash AND lyric_hash(f.doc_json) = a.foreign_hash;
                    """;
                schemaCmd.ExecuteNonQuery();
                if (existingVersion == 3)
                {
                    // v3 keeps every raw source, but QQ/Kugou auto-bindings predate the alignment gate.
                    schemaCmd.CommandText = "SELECT 1 FROM pragma_table_info('track_bindings') WHERE name = 'native_provider';";
                    if (schemaCmd.ExecuteScalar() is null)
                    {
                        schemaCmd.CommandText = """
                            ALTER TABLE track_bindings ADD COLUMN native_provider INTEGER;
                            ALTER TABLE track_bindings ADD COLUMN native_source_id TEXT;
                            """;
                        schemaCmd.ExecuteNonQuery();
                    }
                    schemaCmd.CommandText = "DELETE FROM track_bindings WHERE provider IN (2, 3);";
                    schemaCmd.ExecuteNonQuery();
                }
                if (existingVersion != CurrentSchemaVersion)
                {
                    schemaCmd.CommandText = $"PRAGMA user_version = {CurrentSchemaVersion};";
                    schemaCmd.ExecuteNonQuery();
                }
            }
            migration.Commit();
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
