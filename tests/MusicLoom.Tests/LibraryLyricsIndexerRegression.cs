using Microsoft.Data.Sqlite;
using MusicLoom.App;
using MusicLoom.Core.Lyrics;
using MusicLoom.Core.Scanning;
using MusicLoom.Core.State;

internal static class LibraryLyricsIndexerRegression
{
    public static void Run() =>
        RunAsync().GetAwaiter().GetResult();

    private static async Task RunAsync()
    {
        string root = Path.Combine(
            Path.GetTempPath(),
            "musicloom-lyrics-index-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        try
        {
            string sourcePath = Path.Combine(root, "source", "song.flac");
            string destinationPath =
                Path.Combine(root, "destination", "song.flac");
            Directory.CreateDirectory(
                Path.GetDirectoryName(sourcePath)!);
            Directory.CreateDirectory(
                Path.GetDirectoryName(destinationPath)!);
            await File.WriteAllBytesAsync(sourcePath, [1, 2, 3]);
            await File.WriteAllBytesAsync(destinationPath, [1, 2, 3]);

            string database = Path.Combine(root, "musicloom.db");
            SqliteLyricsCache cache = new(database);
            await cache.SaveAsync(
                sourcePath, 42,
                LrcDocument.Parse("[00:01.000]NetEase candidate"));

            // A provider write must atomically update the actual Lyrics
            // tab source before another full scanner pass occurs.
            LibraryLyricsRecord first =
                await GetCanonicalAsync(cache, sourcePath);
            Equal(LibraryLyricsOrigin.Netease, first.Origin);
            Equal("[00:01.000]NetEase candidate", first.Text);

            await cache.SaveAsync(
                sourcePath, 88,
                LrcDocument.Parse("[00:02.000]Updated match lyric"));
            LibraryLyricsRecord updatedMatch =
                await new SqliteLyricsCache(database)
                    .GetLibraryAsync(sourcePath)
                ?? throw new InvalidOperationException("Missing updated lyrics.");
            Equal(88L, updatedMatch.SongId ?? -1);
            Equal("[00:02.000]Updated match lyric", updatedMatch.Text);

            // Continue with the original match for the remaining cases.
            await cache.SaveAsync(
                sourcePath, 42,
                LrcDocument.Parse("[00:01.000]NetEase candidate"));

            StateDocument state = new();
            state.Tracks[sourcePath] = new TrackState
            {
                SourcePath = sourcePath,
                DestinationPath = destinationPath,
                NeteaseSongId = 42,
                Recognition = RecognitionState.Matched,
            };
            LibraryPlan plan = new([
                new PlanEntry(
                    sourcePath,
                    destinationPath,
                    PlanEntryStatus.Unchanged,
                    new TrackMetadata(
                        Artist: "Singer",
                        AlbumArtist: "Singer",
                        Album: "Album",
                        HasEmbeddedArt: false)),
            ]);

            string? embedded = "[00:01.000]Embedded is highest priority";
            int embeddedReads = 0;
            LibraryLyricsIndexer indexer = new(
                cache,
                readEmbedded: _ =>
                {
                    embeddedReads++;
                    return embedded;
                });

            await indexer.RefreshAsync(plan, state);
            LibraryLyricsRecord indexed =
                await GetCanonicalAsync(cache, sourcePath);
            Equal(LibraryLyricsOrigin.Embedded, indexed.Origin);
            Equal(embedded, indexed.Text);

            // Online refresh must never overwrite higher-priority source
            // tags, even when the same song receives fresh LRC content.
            await cache.SaveAsync(
                sourcePath, 42,
                LrcDocument.Parse("[00:03.000]Remote replacement"));
            indexed = await GetCanonicalAsync(cache, sourcePath);
            Equal(LibraryLyricsOrigin.Embedded, indexed.Origin);
            Equal(embedded, indexed.Text);
            await cache.SaveAsync(
                sourcePath, 42,
                LrcDocument.Parse("[00:01.000]NetEase candidate"));

            // A provider update changed the indexed remote signature,
            // so the next pass rechecks local priority once. A second
            // identical warm pass must not reopen source audio again.
            await indexer.RefreshAsync(plan, state);
            Equal(2, embeddedReads);
            await indexer.RefreshAsync(plan, state);
            Equal(2, embeddedReads);

            embedded = null;
            await File.AppendAllTextAsync(sourcePath, "newtag");
            File.SetLastWriteTimeUtc(
                sourcePath, DateTime.UtcNow.AddSeconds(2));

            string localLrc =
                SidecarLrcLyricsWriter.GetSidecarPath(sourcePath);
            await File.WriteAllTextAsync(
                localLrc,
                "[00:01.000]Local sidecar outranks NetEase");
            await indexer.RefreshAsync(plan, state);
            indexed = await GetCanonicalAsync(cache, sourcePath);
            Equal(LibraryLyricsOrigin.Sidecar, indexed.Origin);
            Equal(
                "[00:01.000]Local sidecar outranks NetEase",
                indexed.Text);

            File.Delete(localLrc);
            await indexer.RefreshAsync(plan, state);
            indexed = await GetCanonicalAsync(cache, sourcePath);
            Equal(LibraryLyricsOrigin.Netease, indexed.Origin);
            Equal(
                "[00:01.000]NetEase candidate",
                indexed.Text);

            // Clearing a NetEase match cannot resurrect the previously
            // linked remote lyric; a local source remains independent.
            state.Tracks[sourcePath] =
                state.Tracks[sourcePath] with
                {
                    NeteaseSongId = null,
                    NeteaseMatchSuppressed = true,
                };
            await indexer.RefreshAsync(plan, state);
            indexed = await GetCanonicalAsync(cache, sourcePath);
            Equal(LibraryLyricsOrigin.None, indexed.Origin);
            True(indexed.Text is null);

            // A new provider match cannot reuse an old cached song.
            state.Tracks[sourcePath] =
                state.Tracks[sourcePath] with
                {
                    NeteaseSongId = 88,
                    NeteaseMatchSuppressed = false,
                };
            await indexer.RefreshAsync(plan, state);
            indexed = await GetCanonicalAsync(cache, sourcePath);
            Equal(LibraryLyricsOrigin.None, indexed.Origin);
            True(indexed.Text is null);

            // The target LRC is a generated artifact, never a canonical
            // source even when it differs from a cached provider document.
            string destinationLrc =
                SidecarLrcLyricsWriter.GetSidecarPath(destinationPath);
            await File.WriteAllTextAsync(
                destinationLrc, "[00:01.000]Older target LRC");
            state.Tracks[sourcePath] = state.Tracks[sourcePath] with
            {
                NeteaseSongId = 42,
                LyricsFingerprint = null,
            };
            await indexer.RefreshAsync(plan, state);
            indexed = await GetCanonicalAsync(cache, sourcePath);
            Equal(LibraryLyricsOrigin.Netease, indexed.Origin);
            Equal("[00:01.000]NetEase candidate", indexed.Text);

            await File.WriteAllTextAsync(
                destinationLrc, "[00:01.000]Changed target output");
            await indexer.RefreshAsync(plan, state);
            indexed = await GetCanonicalAsync(cache, sourcePath);
            Equal(LibraryLyricsOrigin.Netease, indexed.Origin);
            Equal("[00:01.000]NetEase candidate", indexed.Text);

            // A checked no-lyrics response must be canonical and persist
            // through a new cache object/reopen.
            File.Delete(destinationLrc);
            await cache.SaveAsync(sourcePath, 42, null);
            await indexer.RefreshAsync(plan, state);
            indexed = await new SqliteLyricsCache(database)
                .GetLibraryAsync(sourcePath)
                ?? throw new InvalidOperationException(
                    "Canonical row was not persisted.");
            Equal(LibraryLyricsOrigin.Netease, indexed.Origin);
            True(!indexed.HasLyrics);

            // Regression: a manually chosen cover (e.g. 冬の花) must
            // replace the displayed lyric despite an existing embedded
            // or local LRC, and survive repeated scans/restarts.
            string explicitLyrics =
                "[00:01.000]Selected cover from NetEase";
            await cache.SaveExplicitAsync(
                sourcePath, 42, LrcDocument.Parse(explicitLyrics));
            indexed = await new SqliteLyricsCache(database)
                .GetLibraryAsync(sourcePath)
                ?? throw new InvalidOperationException("Manual lyric missing.");
            Equal(LibraryLyricsOrigin.ManualNetease, indexed.Origin);
            Equal(explicitLyrics, indexed.Text);
            await File.WriteAllTextAsync(
                localLrc, "[00:01.000]Old local lyrics");
            await indexer.RefreshAsync(plan, state);
            indexed = await GetCanonicalAsync(cache, sourcePath);
            Equal(LibraryLyricsOrigin.ManualNetease, indexed.Origin);
            Equal(explicitLyrics, indexed.Text);
            await indexer.RefreshAsync(plan, state);
            indexed = await GetCanonicalAsync(cache, sourcePath);
            Equal(LibraryLyricsOrigin.ManualNetease, indexed.Origin);
            Equal(explicitLyrics, indexed.Text);

            // Background provider refresh must not undo explicit intent.
            await cache.SaveAsync(
                sourcePath, 42,
                LrcDocument.Parse("[00:03.000]New provider version"));
            await indexer.RefreshAsync(plan, state);
            indexed = await GetCanonicalAsync(cache, sourcePath);
            Equal(LibraryLyricsOrigin.ManualNetease, indexed.Origin);
            Equal("[00:03.000]New provider version", indexed.Text);

            // Clearing the NetEase match restores the local source
            // according to ordinary automatic precedence.
            state.Tracks[sourcePath] =
                state.Tracks[sourcePath] with
                {
                    NeteaseSongId = null,
                    NeteaseMatchSuppressed = true,
                };
            await indexer.RefreshAsync(plan, state);
            indexed = await GetCanonicalAsync(cache, sourcePath);
            Equal(LibraryLyricsOrigin.Sidecar, indexed.Origin);
            Equal("[00:01.000]Old local lyrics", indexed.Text);

            // Upgrade an existing confirmed match from an older database.
            // No delete/reimport or manual repeat selection is needed.
            await cache.SaveAsync(
                sourcePath, 42,
                LrcDocument.Parse("[00:04.000]Previously confirmed cover"));
            state.Tracks[sourcePath] =
                state.Tracks[sourcePath] with
                {
                    NeteaseSongId = 42,
                    NeteaseMatchSuppressed = false,
                    NeteaseMatchConfirmed = true,
                };
            await indexer.RefreshAsync(plan, state);
            indexed = await GetCanonicalAsync(cache, sourcePath);
            Equal(LibraryLyricsOrigin.ManualNetease, indexed.Origin);
            Equal("[00:04.000]Previously confirmed cover", indexed.Text);

            // An automatic QQ/KuGou metadata match must not be promoted
            // into durable ManualEdited intent. It survives warm scans
            // while no local source exists, but gives way to local lyrics.
            state.Tracks[sourcePath] = state.Tracks[sourcePath] with
            {
                NeteaseSongId = null,
                NeteaseMatchSuppressed = true,
                NeteaseMatchConfirmed = false,
            };
            File.Delete(localLrc);
            await cache.SaveLibraryAsync(new LibraryLyricsRecord(
                sourcePath, LibraryLyricsOrigin.AutoKugou,
                "[00:08.000]KuGou automatic candidate", null,
                "auto-kugou:123", DateTimeOffset.UtcNow));
            await indexer.RefreshAsync(plan, state);
            indexed = await GetCanonicalAsync(cache, sourcePath);
            Equal(LibraryLyricsOrigin.AutoKugou, indexed.Origin);
            Equal("[00:08.000]KuGou automatic candidate", indexed.Text);
            await cache.SaveAsync(sourcePath, 99, null);
            Equal(LibraryLyricsOrigin.AutoKugou, (await GetCanonicalAsync(cache, sourcePath)).Origin);
            True(ProviderMatchReviewPolicy.OwnsLyrics(indexed,
                MusicLoom.LyricsProviders.CloudLyricsSource.KugouMusic));
            True(!ProviderMatchReviewPolicy.OwnsLyrics(indexed,
                MusicLoom.LyricsProviders.CloudLyricsSource.QqMusic));
            await indexer.RefreshAsync(plan, state);
            indexed = await GetCanonicalAsync(cache, sourcePath);
            Equal(LibraryLyricsOrigin.AutoKugou, indexed.Origin);

            await File.WriteAllTextAsync(localLrc,
                "[00:09.000]User local lyrics override automatic sources");
            LibraryPlan updatedPlan = await indexer.RefreshAsync(plan, state);
            Equal(1, updatedPlan.EnrichmentOnlyCount);
            indexed = await GetCanonicalAsync(cache, sourcePath);
            Equal(LibraryLyricsOrigin.Sidecar, indexed.Origin);
            // Dismissing confirmation and reopening still leaves the edit due.
            Equal(1, (await indexer.RefreshAsync(plan, state)).EnrichmentOnlyCount);
            state.Tracks[sourcePath] = state.Tracks[sourcePath] with
            {
                LyricsCheckedAt = indexed.UpdatedAt,
                Lyrics = LyricsState.Written,
            };
            Equal(0, (await indexer.RefreshAsync(plan, state)).PendingCount);
            File.SetLastWriteTimeUtc(localLrc, File.GetLastWriteTimeUtc(localLrc).AddSeconds(10));
            Equal(0, (await indexer.RefreshAsync(plan, state)).PendingCount);

            await cache.SaveLibraryAsync(new LibraryLyricsRecord(
                sourcePath, LibraryLyricsOrigin.ManualEdited,
                "[00:10.000]Explicitly edited", null, "manual-edited",
                DateTimeOffset.UtcNow));
            await indexer.RefreshAsync(plan, state);
            indexed = await GetCanonicalAsync(cache, sourcePath);
            Equal(LibraryLyricsOrigin.ManualEdited, indexed.Origin);
            Equal("[00:10.000]Explicitly edited", indexed.Text);
        }
        finally
        {
            // A disposed SqliteConnection can remain pooled on Windows;
            // release the underlying file handles before removing the DB.
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<LibraryLyricsRecord> GetCanonicalAsync(
        SqliteLyricsCache cache,
        string sourcePath)
    {
        return await cache.GetLibraryAsync(sourcePath)
            ?? throw new InvalidOperationException(
                "Expected canonical library lyrics row.");
    }

    private static void True(bool condition)
    {
        if (!condition)
        {
            throw new InvalidOperationException(
                "Condition was not true.");
        }
    }

    private static void Equal<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new InvalidOperationException(
                $"Expected {expected}, got {actual}");
        }
    }
}
