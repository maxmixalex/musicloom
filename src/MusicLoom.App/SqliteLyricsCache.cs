using System.Globalization;
using Microsoft.Data.Sqlite;
using MusicLoom.Core.Lyrics;

namespace MusicLoom.App;

// Indexing, filtering and bulk matching only need provenance and freshness.
// Keep lyric bodies in SQLite until a track actually needs one.
internal sealed record LibraryLyricsHeader(
    LibraryLyricsOrigin Origin, bool HasLyrics, long? SongId, string SourceSignature, string StoredTimestamp)
{
    // Keep the exact SQLite token for conditional writes, including older UTC formats.
    public DateTimeOffset UpdatedAt => DateTimeOffset.Parse(
        StoredTimestamp, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    public static LibraryLyricsHeader From(LibraryLyricsRecord record) =>
        new(record.Origin, record.HasLyrics, record.SongId, record.SourceSignature,
            record.UpdatedAt.ToString("O", CultureInfo.InvariantCulture));
}

internal sealed record RemoteLyricsHeader(long SongId, bool HasLyrics, DateTimeOffset FetchedAt, int MergeVersion);
internal readonly record struct IndexedLyricsUpdate(LibraryLyricsRecord Record, LibraryLyricsHeader? Expected);

/// <summary>
/// Canonical remote lyrics survive checkpoints of sync_tracks, even when
/// the destination is absent.
/// </summary>
internal sealed class SqliteLyricsCache :
    ITrackLyricsCache, ILibraryLyricsCache, ILyricsOffsetStore
{
    private readonly string _databasePath;
    private readonly string _connectionString;
    private long _schemaVersion = -1;

    // SQLite GLOB can stop at the first non-whitespace character. Match
    // String.IsNullOrWhiteSpace, including Unicode spacing used in LRCs.
    private const string NonBlank = "*[^\t-\r \u0085\u00a0\u1680\u2000-\u200a\u2028\u2029\u202f\u205f\u3000]*";

    public SqliteLyricsCache(string databasePath)
    {
        _databasePath = databasePath;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Default,
        }.ToString();
    }

    public async Task<CachedTrackLyrics?> GetAsync(
        string sourcePath,
        long songId,
        CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection =
            await OpenAsync(cancellationToken);

        await using SqliteCommand command =
            connection.CreateCommand();
        command.CommandText =
            """
            SELECT song_id, lrc, fetched_at, merge_version
              FROM sync_lyrics
             WHERE source_path = $source
               AND song_id = $songId;
            """;
        command.Parameters.AddWithValue("$source", sourcePath);
        command.Parameters.AddWithValue("$songId", songId);

        await using SqliteDataReader reader =
            await command.ExecuteReaderAsync(cancellationToken);

        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new CachedTrackLyrics(
            sourcePath,
            reader.GetInt64(0),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            DateTimeOffset.Parse(
                reader.GetString(2),
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind),
            reader.GetInt32(3));
    }

    public Task SaveAsync(
        string sourcePath,
        long songId,
        LrcDocument? lyrics,
        CancellationToken cancellationToken = default) =>
        SaveCoreAsync(
            sourcePath, songId, lyrics,
            explicitSelection: false, cancellationToken);

    // Only a deliberate "Use selected" / "Update lyrics" action may
    // override locally indexed lyrics. Auto-matching never calls this.
    public Task SaveExplicitAsync(
        string sourcePath,
        long songId,
        LrcDocument? lyrics,
        CancellationToken cancellationToken = default) =>
        SaveCoreAsync(
            sourcePath, songId, lyrics,
            explicitSelection: true, cancellationToken);

    private async Task SaveCoreAsync(
        string sourcePath,
        long songId,
        LrcDocument? lyrics,
        bool explicitSelection,
        CancellationToken cancellationToken)
    {
        await using SqliteConnection connection =
            await OpenAsync(cancellationToken);

        // Both tables describe one logical lyric update. Never publish
        // a new remote cache while leaving the Lyrics tab on an old
        // NetEase song or lyric document.
        using SqliteTransaction transaction =
            connection.BeginTransaction();
        string? document = lyrics is { Lines.Count: > 0 }
            ? lyrics.ToString()
            : null;
        string stamp = DateTimeOffset.UtcNow.ToString(
            "O", CultureInfo.InvariantCulture);

        try
        {
            await using (SqliteCommand remote = connection.CreateCommand())
            {
                remote.Transaction = transaction;
                remote.CommandText =
                    """
                    INSERT INTO sync_lyrics (
                        source_path, song_id, lrc, fetched_at, merge_version
                    ) VALUES (
                        $source, $songId, $lrc, $fetched, $mergeVersion
                    )
                    ON CONFLICT(source_path) DO UPDATE SET
                        song_id = excluded.song_id,
                        lrc = excluded.lrc,
                        fetched_at = excluded.fetched_at,
                        merge_version = excluded.merge_version;
                    """;
                remote.Parameters.AddWithValue("$source", sourcePath);
                remote.Parameters.AddWithValue("$songId", songId);
                remote.Parameters.AddWithValue(
                    "$lrc", document is null ? DBNull.Value : document);
                remote.Parameters.AddWithValue("$fetched", stamp);
                remote.Parameters.AddWithValue(
                    "$mergeVersion", LrcDocument.MergeAlgorithmVersion);
                await remote.ExecuteNonQueryAsync(cancellationToken);
            }

            // Passive recognition preserves local lyrics. An explicit
            // selection changes provenance to ManualNetease atomically,
            // so later scans know the user's preference is intentional.
            await using (SqliteCommand canonical =
                connection.CreateCommand())
            {
                canonical.Transaction = transaction;
                canonical.CommandText =
                    """
                    INSERT INTO library_lyrics (
                        source_path, origin, lrc, song_id,
                        source_signature, updated_at
                    ) VALUES (
                        $source, $origin, $lrc, $songId,
                        $signature, $updatedAt
                    )
                    ON CONFLICT(source_path) DO UPDATE SET
                        origin = excluded.origin,
                        lrc = excluded.lrc,
                        song_id = excluded.song_id,
                        source_signature = excluded.source_signature,
                        updated_at = excluded.updated_at
                    WHERE $explicit = 1
                       OR (library_lyrics.origin NOT IN (
                               $embedded, $sidecar, $manual, $edited, $empty)
                           AND (excluded.lrc IS NOT NULL OR library_lyrics.origin NOT IN (
                               $qq, $kugou, $migu)));
                    """;
                canonical.Parameters.AddWithValue("$source", sourcePath);
                canonical.Parameters.AddWithValue(
                    "$origin", (int)(explicitSelection
                        ? LibraryLyricsOrigin.ManualNetease
                        : LibraryLyricsOrigin.Netease));
                canonical.Parameters.AddWithValue(
                    "$lrc", document is null ? DBNull.Value : document);
                canonical.Parameters.AddWithValue("$songId", songId);
                canonical.Parameters.AddWithValue(
                    "$signature",
                    (explicitSelection ? "manual-provider:" : "provider:")
                    + stamp);
                canonical.Parameters.AddWithValue("$updatedAt", stamp);
                canonical.Parameters.AddWithValue(
                    "$embedded", (int)LibraryLyricsOrigin.Embedded);
                canonical.Parameters.AddWithValue(
                    "$sidecar", (int)LibraryLyricsOrigin.Sidecar);
                canonical.Parameters.AddWithValue(
                    "$manual", (int)LibraryLyricsOrigin.ManualNetease);
                canonical.Parameters.AddWithValue(
                    "$edited", (int)LibraryLyricsOrigin.ManualEdited);
                canonical.Parameters.AddWithValue(
                    "$empty", (int)LibraryLyricsOrigin.ManualEmpty);
                // A negative provider response must not destroy the only
                // fallback lyrics just before LibraryLyricsIndexer runs.
                canonical.Parameters.AddWithValue("$qq", (int)LibraryLyricsOrigin.AutoQq);
                canonical.Parameters.AddWithValue("$kugou", (int)LibraryLyricsOrigin.AutoKugou);
                canonical.Parameters.AddWithValue("$migu", (int)LibraryLyricsOrigin.AutoMigu);
                canonical.Parameters.AddWithValue(
                    "$explicit", explicitSelection ? 1 : 0);
                await canonical.ExecuteNonQueryAsync(cancellationToken);
            }

            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    public async Task<int?> GetOffsetMillisecondsAsync(
        string sourcePath, CancellationToken cancellationToken = default)
    {
        await using SqliteConnection db = await OpenAsync(cancellationToken);
        await using SqliteCommand command = db.CreateCommand();
        command.CommandText =
            "SELECT offset_ms FROM lyrics_adjustments WHERE source_path = $source;";
        command.Parameters.AddWithValue("$source", sourcePath);
        object? scalar = await command.ExecuteScalarAsync(cancellationToken);
        return scalar is long amount ? checked((int)amount) : null;
    }

    public async Task SetOffsetMillisecondsAsync(
        string sourcePath, int offsetMilliseconds,
        CancellationToken cancellationToken = default)
    {
        await using SqliteConnection db = await OpenAsync(cancellationToken);
        await using SqliteCommand command = db.CreateCommand();
        command.CommandText = """
            INSERT INTO lyrics_adjustments(source_path, offset_ms)
            VALUES ($source, $amount)
            ON CONFLICT(source_path) DO UPDATE SET offset_ms = excluded.offset_ms;
            """;
        command.Parameters.AddWithValue("$source", sourcePath);
        command.Parameters.AddWithValue("$amount", offsetMilliseconds);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<LibraryLyricsRecord?> GetLibraryAsync(
        string sourcePath,
        CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection =
            await OpenAsync(cancellationToken);

        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT origin, lrc, song_id, source_signature, updated_at
              FROM library_lyrics
             WHERE source_path = $source;
            """;
        command.Parameters.AddWithValue("$source", sourcePath);

        await using SqliteDataReader reader =
            await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new LibraryLyricsRecord(
            sourcePath,
            (LibraryLyricsOrigin)reader.GetInt32(0),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetInt64(2),
            reader.GetString(3),
            DateTimeOffset.Parse(
                reader.GetString(4),
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind));
    }

    public async Task SaveLibraryAsync(
        LibraryLyricsRecord record,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        await using SqliteConnection connection =
            await OpenAsync(cancellationToken);

        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO library_lyrics (
                source_path, origin, lrc, song_id,
                source_signature, updated_at
            ) VALUES (
                $source, $origin, $lrc, $songId,
                $signature, $updatedAt
            )
            ON CONFLICT(source_path) DO UPDATE SET
                origin = excluded.origin,
                lrc = excluded.lrc,
                song_id = excluded.song_id,
                source_signature = excluded.source_signature,
                updated_at = excluded.updated_at;
            """;
        command.Parameters.AddWithValue("$source", record.SourcePath);
        command.Parameters.AddWithValue("$origin", (int)record.Origin);
        command.Parameters.AddWithValue(
            "$lrc", record.Text is null ? DBNull.Value : record.Text);
        command.Parameters.AddWithValue(
            "$songId", record.SongId is long id ? id : DBNull.Value);
        command.Parameters.AddWithValue(
            "$signature", record.SourceSignature);
        command.Parameters.AddWithValue(
            "$updatedAt",
            record.UpdatedAt.ToString("O", CultureInfo.InvariantCulture));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public Task<Dictionary<string, LibraryLyricsHeader>> LoadLibraryIndexAsync(
        CancellationToken cancellationToken = default, string? sourcePath = null) =>
        LoadIndexAsync(
            """
            SELECT source_path, origin, coalesce(lrc GLOB $nonBlank, 0), song_id,
                   source_signature, updated_at FROM library_lyrics
            """,
            static row => new LibraryLyricsHeader(
                (LibraryLyricsOrigin)row.GetInt32(1), row.GetBoolean(2),
                row.IsDBNull(3) ? null : row.GetInt64(3), row.GetString(4), row.GetString(5)),
            sourcePath, cancellationToken);

    public Task<Dictionary<string, RemoteLyricsHeader>> LoadRemoteIndexAsync(
        CancellationToken cancellationToken = default, string? sourcePath = null) =>
        LoadIndexAsync(
            """
            SELECT source_path, song_id, coalesce(lrc GLOB $nonBlank, 0),
                   fetched_at, merge_version FROM sync_lyrics
            """,
            static row => new RemoteLyricsHeader(
                row.GetInt64(1), row.GetBoolean(2),
                DateTimeOffset.Parse(row.GetString(3), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                row.GetInt32(4)),
            sourcePath, cancellationToken);

    private async Task<Dictionary<string, T>> LoadIndexAsync<T>(
        string sql, Func<SqliteDataReader, T> read, string? sourcePath,
        CancellationToken cancellationToken)
    {
        Dictionary<string, T> entries = new(StringComparer.OrdinalIgnoreCase);
        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sourcePath is null ? sql : sql + " WHERE source_path = $source";
        command.Parameters.AddWithValue("$nonBlank", NonBlank);
        if (sourcePath is not null) command.Parameters.AddWithValue("$source", sourcePath);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            entries[reader.GetString(0)] = read(reader);
        return entries;
    }

    // A scan or network lookup can finish after a manual edit, clear, or
    // provider selection. Apply only to the exact row seen at scan time.
    public async Task<int> SaveLibraryBatchAsync(
        IReadOnlyCollection<IndexedLyricsUpdate> updates,
        CancellationToken cancellationToken = default)
    {
        if (updates.Count == 0) return 0;
        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        using SqliteTransaction transaction = connection.BeginTransaction();
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            INSERT INTO library_lyrics (source_path, origin, lrc, song_id, source_signature, updated_at)
            SELECT $source, $origin, $lrc, $songId, $signature, $updatedAt
            WHERE $prior IS NULL OR EXISTS (SELECT 1 FROM library_lyrics WHERE source_path = $source)
            ON CONFLICT(source_path) DO UPDATE SET
                origin = excluded.origin, lrc = excluded.lrc, song_id = excluded.song_id,
                source_signature = excluded.source_signature, updated_at = excluded.updated_at
            WHERE library_lyrics.source_signature = $prior
              AND library_lyrics.origin = $priorOrigin
              AND library_lyrics.updated_at = $priorTime
              AND library_lyrics.song_id IS $priorId;
            """;
        var source = command.Parameters.Add("$source", SqliteType.Text);
        var origin = command.Parameters.Add("$origin", SqliteType.Integer);
        var text = command.Parameters.Add("$lrc", SqliteType.Text);
        var songId = command.Parameters.Add("$songId", SqliteType.Integer);
        var signature = command.Parameters.Add("$signature", SqliteType.Text);
        var updated = command.Parameters.Add("$updatedAt", SqliteType.Text);
        var prior = command.Parameters.Add("$prior", SqliteType.Text);
        var priorOrigin = command.Parameters.Add("$priorOrigin", SqliteType.Integer);
        var priorTime = command.Parameters.Add("$priorTime", SqliteType.Text);
        var priorId = command.Parameters.Add("$priorId", SqliteType.Integer);
        int count = 0;
        foreach (var (record, expected) in updates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            source.Value = record.SourcePath;
            origin.Value = (int)record.Origin;
            text.Value = (object?)record.Text ?? DBNull.Value;
            songId.Value = (object?)record.SongId ?? DBNull.Value;
            signature.Value = record.SourceSignature;
            updated.Value = record.UpdatedAt.ToString("O", CultureInfo.InvariantCulture);
            prior.Value = (object?)expected?.SourceSignature ?? DBNull.Value;
            priorOrigin.Value = expected is null ? DBNull.Value : (int)expected.Origin;
            priorTime.Value = (object?)expected?.StoredTimestamp ?? DBNull.Value;
            priorId.Value = (object?)expected?.SongId ?? DBNull.Value;
            count += await command.ExecuteNonQueryAsync(cancellationToken);
        }
        cancellationToken.ThrowIfCancellationRequested();
        transaction.Commit();
        return count;
    }

    private async Task<SqliteConnection> OpenAsync(
        CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _schemaVersion) < 0
            && Path.GetDirectoryName(_databasePath) is { Length: > 0 } directory)
            Directory.CreateDirectory(directory);

        SqliteConnection connection = new(_connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);

            await using SqliteCommand init =
                connection.CreateCommand();
            init.CommandText = "PRAGMA busy_timeout = 5000;";
            await init.ExecuteNonQueryAsync(cancellationToken);
            init.CommandText = "PRAGMA schema_version;";
            long version = (long)(await init.ExecuteScalarAsync(cancellationToken))!;
            if (version == Volatile.Read(ref _schemaVersion)) return connection;

            init.CommandText =
                """
                PRAGMA journal_mode = WAL;
                CREATE TABLE IF NOT EXISTS sync_lyrics (
                    source_path TEXT PRIMARY KEY COLLATE NOCASE,
                    song_id INTEGER NOT NULL,
                    lrc TEXT NULL,
                    fetched_at TEXT NOT NULL,
                    merge_version INTEGER NOT NULL DEFAULT 1
                );

                -- Only library_lyrics is authoritative for the Lyrics tab.
                -- sync_lyrics stores a NetEase provider candidate.
                CREATE TABLE IF NOT EXISTS library_lyrics (
                    source_path TEXT PRIMARY KEY COLLATE NOCASE,
                    origin INTEGER NOT NULL,
                    lrc TEXT NULL,
                    song_id INTEGER NULL,
                    source_signature TEXT NOT NULL,
                    updated_at TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS lyrics_adjustments (
                    source_path TEXT PRIMARY KEY COLLATE NOCASE,
                    offset_ms INTEGER NOT NULL DEFAULT 0
                );

                """;
            await init.ExecuteNonQueryAsync(cancellationToken);

            // Installed databases predate the merge-version marker. Keep
            // their cached lyrics and mark them as v1 for lazy re-fetch.
            bool hasMergeVersion = false;
            await using (SqliteCommand inspect = connection.CreateCommand())
            {
                inspect.CommandText = "PRAGMA table_info(sync_lyrics);";
                await using SqliteDataReader reader =
                    await inspect.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    if (string.Equals(
                        reader.GetString(1),
                        "merge_version",
                        StringComparison.OrdinalIgnoreCase))
                    {
                        hasMergeVersion = true;
                        break;
                    }
                }
            }

            if (!hasMergeVersion)
            {
                await using SqliteCommand migrate =
                    connection.CreateCommand();
                migrate.CommandText =
                    "ALTER TABLE sync_lyrics " +
                    "ADD COLUMN merge_version INTEGER NOT NULL DEFAULT 1;";
                await migrate.ExecuteNonQueryAsync(cancellationToken);
            }

            init.CommandText = "PRAGMA schema_version;";
            Volatile.Write(ref _schemaVersion, (long)(await init.ExecuteScalarAsync(cancellationToken))!);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }
}
