using System.Globalization;
using Microsoft.Data.Sqlite;
using MusicLoom.Core.State;

namespace MusicLoom.App;

internal sealed class SqliteStateStore : StateStore
{
    private const int DatabaseSchemaVersion = 5;
    private readonly string? _legacyJsonPath;

    // TrackState is immutable. Keep a shallow copy, since the caller updates
    // the same dictionary between checkpoints. A second store may have saved
    // a different snapshot since then, even in the same application.
    private sealed record Snapshot(string Revision, string Recipe, Dictionary<string, TrackState> Tracks);
    private Snapshot? _saved;
    private const string RevisionKey = "sync_tracks_revision";

    public SqliteStateStore(
        string databasePath,
        string? legacyJsonPath = null)
        : base(databasePath)
    {
        _legacyJsonPath = legacyJsonPath;
    }

    public override async Task<StateDocument> LoadAsync(
        CancellationToken cancellationToken = default)
    {
        RecoveryWarning = null;
        await InitializeAsync(
            cancellationToken);

        if (!await HasStateAsync(
                cancellationToken)
            && !string.IsNullOrWhiteSpace(
                _legacyJsonPath)
            && File.Exists(
                _legacyJsonPath))
        {
            StateStore legacy =
                new(_legacyJsonPath);

            StateDocument imported =
                await legacy.LoadAsync(
                    cancellationToken);

            await SaveAsync(
                imported,
                cancellationToken);

            RecoveryWarning =
                "Migrated legacy JSON synchronization state into the local database.";

            TryDelete(
                _legacyJsonPath);
            TryDelete(
                _legacyJsonPath + ".bak");

            return imported;
        }

        await using SqliteConnection connection =
            new(BuildConnectionString());
        await connection.OpenAsync(
            cancellationToken);

        string? revision = await ReadMetaAsync(connection, RevisionKey, cancellationToken);
        string recipe =
            await ReadMetaAsync(
                connection,
                "recipe_version",
                cancellationToken)
            ?? SyncRecipe.CurrentVersion;

        StateDocument state =
            new()
            {
                RecipeVersion = recipe,
            };

        await using SqliteCommand command =
            connection.CreateCommand();
        command.CommandText =
            """
            SELECT
                source_path,
                source_size,
                source_last_write_utc_ticks,
                quick_hash,
                recipe_version,
                destination_path,
                destination_size,
                destination_last_write_utc_ticks,
                recognition,
                recognition_checked_at,
                netease_song_id,
                netease_track_name,
                netease_track_artist,
                netease_track_album,
                lyrics,
                lyrics_checked_at,
                lyrics_fingerprint,
                metadata_captured,
                metadata_schema_version,
                title_captured,
                title,
                artist,
                album_artist,
                album,
                has_embedded_art,
                processed_at,
                netease_cover_url,
                netease_match_suppressed,
                netease_match_confirmed
            FROM sync_tracks;
            """;

        await using SqliteDataReader reader =
            await command.ExecuteReaderAsync(
                cancellationToken);

        while (await reader.ReadAsync(
            cancellationToken))
        {
            string sourcePath =
                reader.GetString(0);

            TrackState track =
                new()
                {
                    SourcePath =
                        sourcePath,
                    SourceSize =
                        reader.GetInt64(1),
                    SourceLastWriteUtcTicks =
                        reader.GetInt64(2),
                    QuickHash =
                        ulong.TryParse(
                            reader.GetString(3),
                            NumberStyles.None,
                            CultureInfo.InvariantCulture,
                            out ulong quickHash)
                            ? quickHash
                            : 0,
                    RecipeVersion =
                        reader.GetString(4),
                    DestinationPath =
                        ReadString(
                            reader,
                            5),
                    DestinationSize =
                        ReadInt64(
                            reader,
                            6),
                    DestinationLastWriteUtcTicks =
                        ReadInt64(
                            reader,
                            7),
                    Recognition =
                        (RecognitionState)
                            reader.GetInt32(8),
                    RecognitionCheckedAt =
                        ReadDateTimeOffset(
                            reader,
                            9),
                    NeteaseSongId =
                        ReadInt64(
                            reader,
                            10),
                    NeteaseTrackName =
                        ReadString(
                            reader,
                            11),
                    NeteaseTrackArtist =
                        ReadString(
                            reader,
                            12),
                    NeteaseTrackAlbum =
                        ReadString(
                            reader,
                            13),
                    Lyrics =
                        (LyricsState)
                            reader.GetInt32(14),
                    LyricsCheckedAt =
                        ReadDateTimeOffset(
                            reader,
                            15),
                    LyricsFingerprint =
                        ReadString(
                            reader,
                            16),
                    MetadataCaptured =
                        reader.GetInt32(17)
                            != 0,
                    MetadataSchemaVersion =
                        reader.GetInt32(18),
                    TitleCaptured =
                        reader.GetInt32(19)
                            != 0,
                    Title =
                        ReadString(
                            reader,
                            20),
                    Artist =
                        ReadString(
                            reader,
                            21),
                    AlbumArtist =
                        ReadString(
                            reader,
                            22),
                    Album =
                        ReadString(
                            reader,
                            23),
                    HasEmbeddedArt =
                        reader.GetInt32(24)
                            != 0,
                    ProcessedAt =
                        ReadDateTimeOffset(
                            reader,
                            25)
                        ?? DateTimeOffset.MinValue,
                    NeteaseCoverUrl =
                        ReadString(
                            reader,
                            26),
                    NeteaseMatchSuppressed =
                        reader.GetInt32(27)
                            != 0,
                    NeteaseMatchConfirmed =
                        reader.GetInt32(28)
                            != 0,
                };

            state.Tracks[sourcePath] =
                track;
        }

        if (!string.IsNullOrWhiteSpace(
                _legacyJsonPath))
        {
            TryDelete(
                _legacyJsonPath);
            TryDelete(
                _legacyJsonPath + ".bak");
        }

        _saved = revision is null ? null : new Snapshot(revision, state.RecipeVersion, SnapshotTracks(state));
        return state;
    }

    // SQLite uses binary comparison for the sync_tracks primary key. A
    // case-only rename must remove the old spelling as well.
    private static Dictionary<string, TrackState> SnapshotTracks(StateDocument state) =>
        state.Tracks.Values.ToDictionary(static track => track.SourcePath, StringComparer.Ordinal);

    public override async Task SaveAsync(
        StateDocument state,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(
            state);

        await InitializeAsync(
            cancellationToken);

        await using SqliteConnection connection =
            new(BuildConnectionString());
        await connection.OpenAsync(
            cancellationToken);

        using SqliteTransaction transaction = connection.BeginTransaction();
        try
        {
            Snapshot? saved = _saved;
            if (saved is not null && saved.Revision != await ReadMetaAsync(
                    connection, RevisionKey, cancellationToken, transaction))
            {
                // Another store committed. Preserve SaveAsync's full snapshot
                // semantics instead of applying a delta to unrelated rows.
                saved = null;
            }

            if (saved is not null && saved.Recipe == state.RecipeVersion
                && saved.Tracks.Count == state.Tracks.Count
                && state.Tracks.Values.All(track =>
                    saved.Tracks.TryGetValue(track.SourcePath, out var old) && old == track))
            {
                cancellationToken.ThrowIfCancellationRequested();
                transaction.Commit();
                RecoveryWarning = null;
                return;
            }
            Dictionary<string, TrackState> next = SnapshotTracks(state);
            string revision = Guid.NewGuid().ToString("N");
            await using (SqliteCommand remove = connection.CreateCommand())
            {
                remove.Transaction = transaction;
                if (saved is null)
                {
                    remove.CommandText = "DELETE FROM sync_tracks;";
                    await remove.ExecuteNonQueryAsync(cancellationToken);
                }
                else
                {
                    remove.CommandText = "DELETE FROM sync_tracks WHERE source_path = $path;";
                    SqliteParameter key = remove.Parameters.Add("$path", SqliteType.Text);
                    foreach (string path in saved.Tracks.Keys)
                    {
                        if (next.ContainsKey(path)) continue;
                        key.Value = path;
                        await remove.ExecuteNonQueryAsync(cancellationToken);
                    }
                }
            }

            await using SqliteCommand insert =
                connection.CreateCommand();
            insert.Transaction =
                transaction;
            insert.CommandText =
                """
                INSERT OR REPLACE INTO sync_tracks (
                    source_path,
                    source_size,
                    source_last_write_utc_ticks,
                    quick_hash,
                    recipe_version,
                    destination_path,
                    destination_size,
                    destination_last_write_utc_ticks,
                    recognition,
                    recognition_checked_at,
                    netease_song_id,
                    netease_track_name,
                    netease_track_artist,
                    netease_track_album,
                    lyrics,
                    lyrics_checked_at,
                    lyrics_fingerprint,
                    metadata_captured,
                    metadata_schema_version,
                    title_captured,
                    title,
                    artist,
                    album_artist,
                    album,
                    has_embedded_art,
                    processed_at,
                    netease_cover_url,
                    netease_match_suppressed,
                    netease_match_confirmed
                ) VALUES (
                    $source,
                    $sourceSize,
                    $sourceWrite,
                    $quickHash,
                    $recipe,
                    $destination,
                    $destinationSize,
                    $destinationWrite,
                    $recognition,
                    $recognitionChecked,
                    $neteaseId,
                    $neteaseName,
                    $neteaseArtist,
                    $neteaseAlbum,
                    $lyrics,
                    $lyricsChecked,
                    $lyricsFingerprint,
                    $metadataCaptured,
                    $metadataSchema,
                    $titleCaptured,
                    $title,
                    $artist,
                    $albumArtist,
                    $album,
                    $embeddedArt,
                    $processedAt,
                    $neteaseCoverUrl,
                    $neteaseSuppressed,
                    $neteaseConfirmed
                );
                """;

            foreach ((string path, TrackState track) in next)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (saved is not null && saved.Tracks.TryGetValue(path, out TrackState? previous)
                    && previous == track)
                {
                    continue;
                }

                Bind("$source", track.SourcePath);
                Bind("$sourceSize", track.SourceSize);
                Bind("$sourceWrite", track.SourceLastWriteUtcTicks);
                Bind("$quickHash", track.QuickHash.ToString(CultureInfo.InvariantCulture));
                Bind("$recipe", track.RecipeVersion);
                Bind("$destination", DbValue(track.DestinationPath));
                Bind("$destinationSize", DbValue(track.DestinationSize));
                Bind("$destinationWrite", DbValue(track.DestinationLastWriteUtcTicks));
                Bind("$recognition", (int)track.Recognition);
                Bind("$recognitionChecked", DbValue(track.RecognitionCheckedAt));
                Bind("$neteaseId", DbValue(track.NeteaseSongId));
                Bind("$neteaseName", DbValue(track.NeteaseTrackName));
                Bind("$neteaseArtist", DbValue(track.NeteaseTrackArtist));
                Bind("$neteaseAlbum", DbValue(track.NeteaseTrackAlbum));
                Bind("$lyrics", (int)track.Lyrics);
                Bind("$lyricsChecked", DbValue(track.LyricsCheckedAt));
                Bind("$lyricsFingerprint", DbValue(track.LyricsFingerprint));
                Bind("$metadataCaptured", track.MetadataCaptured ? 1 : 0);
                Bind("$metadataSchema", track.MetadataSchemaVersion);
                Bind("$titleCaptured", track.TitleCaptured ? 1 : 0);
                Bind("$title", DbValue(track.Title));
                Bind("$artist", DbValue(track.Artist));
                Bind("$albumArtist", DbValue(track.AlbumArtist));
                Bind("$album", DbValue(track.Album));
                Bind("$embeddedArt", track.HasEmbeddedArt ? 1 : 0);
                Bind("$processedAt", track.ProcessedAt.ToString("O", CultureInfo.InvariantCulture));
                Bind("$neteaseCoverUrl", DbValue(track.NeteaseCoverUrl));
                Bind("$neteaseSuppressed", track.NeteaseMatchSuppressed ? 1 : 0);
                Bind("$neteaseConfirmed", track.NeteaseMatchConfirmed ? 1 : 0);

                await insert.ExecuteNonQueryAsync(
                    cancellationToken);
            }

            // Reuse one prepared statement and its bindings for the batch.
            void Bind(string name, object value)
            {
                int index = insert.Parameters.IndexOf(name);
                if (index < 0) insert.Parameters.AddWithValue(name, value);
                else insert.Parameters[index].Value = value;
            }

            await WriteMetaAsync(connection, transaction, RevisionKey, revision, cancellationToken);
            await WriteMetaAsync(
                connection,
                transaction,
                "state_schema_version",
                DatabaseSchemaVersion.ToString(
                    CultureInfo.InvariantCulture),
                cancellationToken);
            await WriteMetaAsync(
                connection,
                transaction,
                "recipe_version",
                state.RecipeVersion,
                cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();
            transaction.Commit();
            _saved = new Snapshot(revision, state.RecipeVersion, next);
            RecoveryWarning = null;
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    private async Task InitializeAsync(
        CancellationToken cancellationToken)
    {
        string? directory =
            System.IO.Path
                .GetDirectoryName(
                    Path);

        if (!string.IsNullOrWhiteSpace(
                directory))
        {
            Directory.CreateDirectory(
                directory);
        }

        await using SqliteConnection connection =
            new(BuildConnectionString());
        await connection.OpenAsync(
            cancellationToken);

        await using SqliteCommand command =
            connection.CreateCommand();
        command.CommandText =
            """
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;
            PRAGMA busy_timeout = 5000;

            CREATE TABLE IF NOT EXISTS sync_meta (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS sync_tracks (
                source_path TEXT PRIMARY KEY,
                source_size INTEGER NOT NULL,
                source_last_write_utc_ticks INTEGER NOT NULL,
                quick_hash TEXT NOT NULL,
                recipe_version TEXT NOT NULL,
                destination_path TEXT NULL,
                destination_size INTEGER NULL,
                destination_last_write_utc_ticks INTEGER NULL,
                recognition INTEGER NOT NULL,
                recognition_checked_at TEXT NULL,
                netease_song_id INTEGER NULL,
                netease_track_name TEXT NULL,
                netease_track_artist TEXT NULL,
                netease_track_album TEXT NULL,
                lyrics INTEGER NOT NULL,
                lyrics_checked_at TEXT NULL,
                lyrics_fingerprint TEXT NULL,
                metadata_captured INTEGER NOT NULL,
                metadata_schema_version INTEGER NOT NULL,
                title_captured INTEGER NOT NULL,
                title TEXT NULL,
                artist TEXT NULL,
                album_artist TEXT NULL,
                album TEXT NULL,
                has_embedded_art INTEGER NOT NULL,
                processed_at TEXT NOT NULL,
                netease_cover_url TEXT NULL,
                netease_match_suppressed INTEGER NOT NULL DEFAULT 0,
                netease_match_confirmed INTEGER NOT NULL DEFAULT 0
            );

            CREATE INDEX IF NOT EXISTS idx_sync_tracks_netease
                ON sync_tracks(netease_song_id);

            -- Lyrics are authoritative here, not in the output audio or
            -- sidecar. This independent table is not cleared by StateStore
            -- checkpoints or a full sync_tracks rewrite.
            CREATE TABLE IF NOT EXISTS sync_lyrics (
                source_path TEXT PRIMARY KEY COLLATE NOCASE,
                song_id INTEGER NOT NULL,
                lrc TEXT NULL,
                fetched_at TEXT NOT NULL,
                merge_version INTEGER NOT NULL DEFAULT 1
            );

            -- Canonical, scan-resolved lyrics for the library. The provider
            -- cache above is an input, never a second display truth.
            CREATE TABLE IF NOT EXISTS library_lyrics (
                source_path TEXT PRIMARY KEY COLLATE NOCASE,
                origin INTEGER NOT NULL,
                lrc TEXT NULL,
                song_id INTEGER NULL,
                source_signature TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );
            """;

        await command.ExecuteNonQueryAsync(
            cancellationToken);

        // CREATE TABLE IF NOT EXISTS does not evolve an existing v1 table.
        // Add v2 columns lazily so installed databases keep their state.
        await EnsureColumnAsync(
            connection,
            "netease_cover_url",
            "TEXT NULL",
            cancellationToken);
        await EnsureColumnAsync(
            connection,
            "netease_match_suppressed",
            "INTEGER NOT NULL DEFAULT 0",
            cancellationToken);
        await EnsureColumnAsync(
            connection,
            "netease_match_confirmed",
            "INTEGER NOT NULL DEFAULT 0",
            cancellationToken);
    }

    private static async Task EnsureColumnAsync(
        SqliteConnection connection,
        string columnName,
        string definition,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand inspect =
            connection.CreateCommand();
        inspect.CommandText =
            "PRAGMA table_info(sync_tracks);";

        await using SqliteDataReader reader =
            await inspect.ExecuteReaderAsync(
                cancellationToken);

        bool exists = false;
        while (await reader.ReadAsync(
            cancellationToken))
        {
            if (string.Equals(
                    reader.GetString(1),
                    columnName,
                    StringComparison.OrdinalIgnoreCase))
            {
                exists = true;
                break;
            }
        }

        await reader.DisposeAsync();

        if (exists)
        {
            return;
        }

        await using SqliteCommand alter =
            connection.CreateCommand();
        alter.CommandText =
            $"ALTER TABLE sync_tracks ADD COLUMN {columnName} {definition};";
        await alter.ExecuteNonQueryAsync(
            cancellationToken);
    }

    private async Task<bool> HasStateAsync(
        CancellationToken cancellationToken)
    {
        await using SqliteConnection connection =
            new(BuildConnectionString());
        await connection.OpenAsync(
            cancellationToken);

        string? value =
            await ReadMetaAsync(
                connection,
                "state_schema_version",
                cancellationToken);

        return value is not null;
    }

    private string BuildConnectionString()
    {
        SqliteConnectionStringBuilder builder =
            new()
            {
                DataSource = Path,
                Mode =
                    SqliteOpenMode
                        .ReadWriteCreate,
                Cache =
                    SqliteCacheMode.Shared,
            };

        return builder.ToString();
    }

    private static async Task<string?>
        ReadMetaAsync(
            SqliteConnection connection,
            string key,
            CancellationToken cancellationToken,
            SqliteTransaction? transaction = null)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            SELECT value
            FROM sync_meta
            WHERE key = $key;
            """;
        command.Parameters.AddWithValue(
            "$key",
            key);

        object? value =
            await command.ExecuteScalarAsync(
                cancellationToken);

        return value as string;
    }

    private static async Task WriteMetaAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string key,
        string value,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command =
            connection.CreateCommand();
        command.Transaction =
            transaction;
        command.CommandText =
            """
            INSERT INTO sync_meta(key, value)
            VALUES ($key, $value)
            ON CONFLICT(key)
            DO UPDATE SET value = excluded.value;
            """;
        command.Parameters.AddWithValue(
            "$key",
            key);
        command.Parameters.AddWithValue(
            "$value",
            value);

        await command.ExecuteNonQueryAsync(
            cancellationToken);
    }

    private static string? ReadString(
        SqliteDataReader reader,
        int ordinal) =>
        reader.IsDBNull(ordinal)
            ? null
            : reader.GetString(
                ordinal);

    private static long? ReadInt64(
        SqliteDataReader reader,
        int ordinal) =>
        reader.IsDBNull(ordinal)
            ? null
            : reader.GetInt64(
                ordinal);

    private static DateTimeOffset?
        ReadDateTimeOffset(
            SqliteDataReader reader,
            int ordinal)
    {
        string? value =
            ReadString(
                reader,
                ordinal);

        return DateTimeOffset.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind,
            out DateTimeOffset result)
                ? result
                : null;
    }

    private static object DbValue(
        object? value) =>
        value switch
        {
            null => DBNull.Value,
            DateTimeOffset timestamp =>
                timestamp.ToString(
                    "O",
                    CultureInfo.InvariantCulture),
            _ => value,
        };

    private static void TryDelete(
        string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // A successful database migration must not be rolled back
            // merely because an obsolete JSON file could not be removed.
        }
    }
}
