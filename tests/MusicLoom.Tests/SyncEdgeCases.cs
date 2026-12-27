using Microsoft.Data.Sqlite;
using MusicLoom.App;
using MusicLoom.Core.Configuration;
using MusicLoom.Core.Lyrics;
using MusicLoom.Core.Scanning;
using MusicLoom.Core.State;
using MusicLoom.Core.Synchronization;

internal static class SyncEdgeCases
{
    public static void LyricsHeaders() => Run(async library =>
    {
        string db = Path.Combine(library.Root, "index.db");
        var cache = new SqliteLyricsCache(db);
        string?[] values = [null, "", " \t\r\n\u00a0\u3000", "\u2028\u2005", "\u3000A", "[00:01.000]a", "🎵"];
        for (int i = 0; i < values.Length; i++)
        {
            await cache.SaveLibraryAsync(new LibraryLyricsRecord(library.Track + i,
                LibraryLyricsOrigin.Sidecar, values[i], null, "probe", DateTimeOffset.UnixEpoch));
        }
        using (var connection = new SqliteConnection($"Data Source={db};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE library_lyrics SET updated_at='1970-01-01T00:00:00Z'";
            command.ExecuteNonQuery();
        }
        var index = await cache.LoadLibraryIndexAsync();
        for (int i = 0; i < values.Length; i++)
            Check(index[library.Track + i].HasLyrics == !string.IsNullOrWhiteSpace(values[i]),
                "Header and lyrics body disagree on blank text.");
        string path = library.Track + 1;
        var fresh = new LibraryLyricsRecord(path, LibraryLyricsOrigin.Sidecar, "[00:01.000]new",
            null, "updated", DateTimeOffset.UtcNow);
        Check(await cache.SaveLibraryBatchAsync([new(fresh, null)]) == 0,
            "An insert overwrote an intervening row.");
        Check(await cache.SaveLibraryBatchAsync([new(fresh, index[path])]) == 1,
            "A valid legacy timestamp prevented a refresh.");
        Check(await cache.SaveLibraryBatchAsync([new(fresh, index[path])]) == 0,
            "A stale token was accepted twice.");
    });

    public static void ConcurrentLyrics() => Run(async library =>
    {
        string db = Path.Combine(library.Root, "library.db");
        var cache = new SqliteLyricsCache(db);
        foreach (var origin in new[] { LibraryLyricsOrigin.ManualEdited, LibraryLyricsOrigin.ManualEmpty })
        {
            await cache.SaveLibraryAsync(new LibraryLyricsRecord(library.Track,
                LibraryLyricsOrigin.None, null, null, "old", DateTimeOffset.UnixEpoch));
            var edited = new LibraryLyricsRecord(library.Track, origin,
                origin == LibraryLyricsOrigin.ManualEmpty ? null : "[00:01.000]mine",
                null, "manual", DateTimeOffset.UtcNow);
            var indexer = new LibraryLyricsIndexer(cache, _ =>
            {
                new SqliteLyricsCache(db).SaveLibraryAsync(edited).GetAwaiter().GetResult();
                return "[00:01.000]old scan";
            }, (_, ex) => throw ex);
            await indexer.RefreshAsync(await library.Scan(), library.State);
            Check(await cache.GetLibraryAsync(library.Track) == edited, "Scan erased a concurrent edit.");
        }
    });

    public static void StalePlan() => Run(async library =>
    {
        var plan = await library.Scan();
        string path = plan.Entries.Single().DestinationPath!;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        async Task ApplyStale(LibraryPlan pending)
        {
            try
            {
                var result = await new LocalLibraryMaterializer().ApplyAsync(library.Settings, pending);
                Check(result.Errors.Count > 0, "The stale plan was accepted.");
            }
            catch (InvalidDataException) { }
            catch (IOException) { }
        }
        File.WriteAllText(path, "other program");
        await ApplyStale(plan);
        Check(File.ReadAllText(path) == "other program", "Overwrote a newly created file.");
        plan = await library.Scan();
        File.AppendAllText(library.Track, " different artist");
        await ApplyStale(plan);
        Check(File.ReadAllText(path) == "other program", "Wrote audio to an outdated path.");
        File.Delete(path);
        await library.Seed();
        plan = await library.Scan();
        Check(plan.EnrichmentOnlyCount == 1, "Expected an LRC-only repair.");
        File.AppendAllText(path, " new external tags");
        await ApplyStale(plan);
    });

    public static void UiSnapshot() => Run(async library =>
    {
        string db = Path.Combine(library.Root, "snapshot.db");
        string dest = library.Settings.Path.DestinationDirectory;
        var entry = (await library.Scan()).Entries.Single();
        Task Save(params PlanEntry[] entries) =>
            LibraryDatabase.SavePlanAsync(db, library.Source, dest, new LibraryPlan(entries));
        var second = entry with { SourcePath = "second", Detail = "old" };
        await Save(entry, second, entry with { SourcePath = "gone" });
        using var connection = new SqliteConnection($"Data Source={db}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TRIGGER untouched_delete BEFORE DELETE ON tracks WHEN old.source_path LIKE '%.mp3'
            BEGIN SELECT RAISE(ABORT, 'Deleted untouched song'); END;
            CREATE TRIGGER untouched_update BEFORE UPDATE ON tracks WHEN old.source_path LIKE '%.mp3'
            BEGIN SELECT RAISE(ABORT, 'Updated untouched song'); END;
            CREATE TRIGGER failed_song BEFORE INSERT ON tracks WHEN new.source_path='fail'
            BEGIN SELECT RAISE(ABORT, 'Injected write failure'); END;
            """;
        command.ExecuteNonQuery();
        try
        {
            await Save(entry, second with { Detail = "changed" }, entry with { SourcePath = "fail" });
            throw new InvalidOperationException("Expected a failed insert.");
        }
        catch (SqliteException ex) when (ex.Message.Contains("Injected write failure")) { }
        try
        {
            await Save(second with { Detail = "changed" }, entry, entry);
            throw new InvalidOperationException("Duplicate rows were silently collapsed.");
        }
        catch (InvalidDataException) { }
        var plan = (await LibraryDatabase.LoadPlanAsync(db, library.Source, dest))!;
        Check(plan.TotalCount == 3 && plan.Entries.Single(e => e.SourcePath == "second").Detail == "old",
            "Partial changes survived rollback.");
        await Save(entry, second with { Detail = "changed" });
        plan = (await LibraryDatabase.LoadPlanAsync(db, library.Source, dest))!;
        Check(plan.TotalCount == 2 && plan.Entries.Single(e => e.SourcePath == "second").Detail == "changed",
            "Snapshot update lost a change.");
    });

    public static void HashBoundaries() => Run(library =>
    {
        const int block = 32 * 1024;
        Random random = new(587);
        foreach (int length in new[] { 0, 1, block-1, block, block+1, 42000,
            block*2-1, block*2, block*2+1, block*4 })
        {
            byte[] data = new byte[length];
            random.NextBytes(data);
            File.WriteAllBytes(library.Track, data);
            byte[] expected = length <= block ? data : [..data[..block], ..data[^block..]];
            Check(System.IO.Hashing.XxHash3.HashToUInt64(expected) == QuickFileHash.Compute(library.Track),
                $"Legacy probe changed at {length} bytes.");
        }
        return Task.CompletedTask;
    });

    public static void Paths() => Run(async library =>
    {
        LibraryPlan plan = await library.Scan();
        async Task ExpectBlocked(string path)
        {
            try
            {
                await new LocalLibraryMaterializer().ApplyAsync(library.Settings,
                    new LibraryPlan([plan.Entries[0] with { DestinationPath = path }]));
            }
            catch (InvalidDataException) { return; }
            throw new InvalidOperationException("Unexpected write outside the output tree.");
        }
        await ExpectBlocked(Path.Combine(library.Source, "direct.mp3"));
        if (!OperatingSystem.IsWindows())
        {
            string target = library.Settings.Path.DestinationDirectory;
            Directory.CreateDirectory(target);
            Directory.CreateSymbolicLink(Path.Combine(target, "link"), library.Source);
            await ExpectBlocked(Path.Combine(target, "link", "indirect.mp3"));
            Directory.Delete(Path.Combine(target, "link"));
            Directory.Delete(target);
            Directory.CreateSymbolicLink(target, library.Source);
            await ExpectBlocked(Path.Combine(target, "root-alias.mp3"));
            Directory.Delete(target);
        }
        Check(Directory.GetFiles(library.Source).Length == 1, "Wrote to the source.");
    });

    public static void Collisions() => Run(async library =>
    {
        string second = Path.Combine(library.Source, "other", "track.mp3");
        Directory.CreateDirectory(Path.GetDirectoryName(second)!);
        File.WriteAllText(second, "different");
        LibraryPlan plan = await library.Scan();
        Check(plan.ErrorCount == 2 && plan.AudioCopyCount == 0,
            "Both owners of an audio path must be reported.");
        File.Move(second, Path.ChangeExtension(second, ".flac"));
        Check((await library.Scan()).ErrorCount == 2,
            "Different audio extensions can still claim the same .lrc.");
        library.Lyrics = library.Lyrics with { StorageMode = LyricsStorageModes.Embedded };
        Check((await library.Scan()).ErrorCount == 0, "Distinct embedded outputs should work.");
    });

    public static void Sidecars() => Run(async library =>
    {
        var plan = await library.Seed();
        var path = Path.ChangeExtension(plan.Entries[0].DestinationPath!, ".lrc");
        File.WriteAllText(path, "[00:01.000]line");
        Check((await library.Scan()).UnchangedCount == 1, "Warm scan unexpectedly pending.");
        File.WriteAllText(path, string.Empty);
        Check((await library.Scan()).EnrichmentOnlyCount == 1, "Truncated .lrc was ignored.");
        File.Delete(path);
        var repair = await library.Scan();
        Check(repair.EnrichmentOnlyCount == 1, "Missing .lrc was silently ignored.");
        Check(CachedPlanReconciler.Reconcile(plan, library.State, library.Settings)
            .EnrichmentOnlyCount == 1, "Startup view hid a missing .lrc.");
        File.WriteAllText(path, "[00:01.000]line");
        library.Lyrics = library.Lyrics with { IncludeRomanization = true };
        Check((await library.Scan()).EnrichmentOnlyCount == 1, "Romanization switch was ignored.");
    });

    public static void TagEdits() => Run(async library =>
    {
        await library.Seed();
        DateTime stamp = File.GetLastWriteTimeUtc(library.Track);
        SqliteLyricsCache cache = new(Path.Combine(library.Root, "lyrics.db"));
        int reads = 0;
        LibraryLyricsIndexer indexer = new(cache, path =>
        {
            reads++;
            return "[00:01.000]" + File.ReadAllText(path);
        });

        async Task Verify(string expected, int expectedReads)
        {
            await indexer.RefreshAsync(await library.Scan(), library.State);
            var row = await cache.GetLibraryAsync(library.Track);
            Check(row?.Text == "[00:01.000]" + expected, "Stale lyrics after equal-length edit.");
            Check(reads == expectedReads, "Unexpected number of tag reads.");
        }

        void Edit(string value)
        {
            File.WriteAllText(library.Track, value);
            File.SetLastWriteTimeUtc(library.Track, stamp);
        }

        await Verify("original", 1);
        Edit("replaced");
        var restarted = CachedPlanReconciler.Reconcile(await library.Scan(), library.State, library.Settings);
        Check(restarted.AudioCopyCount == 1 && restarted.Entries[0].ChangedSourceHash.HasValue,
            "A pending same-stamp edit disappeared at restart.");
        await Verify("replaced", 2);
        await Verify("replaced", 2);
        // Confirmation was dismissed. Restore the original bytes before
        // the next scan, without ever committing the intermediate state.
        Edit("original");
        await Verify("original", 3);
        Edit("replaced");
        await Verify("replaced", 4);
        library.State.Tracks[library.Track] = library.State.Tracks[library.Track] with
            { QuickHash = QuickFileHash.Compute(library.Track) };
        await Verify("replaced", 4);
    });

    public static void Playlists() => Run(async library =>
    {
        var empty = await library.Scan();
        File.WriteAllText(Path.Combine(library.Playlists, "list.m3u"),
            "#EXTM3U\n..\\music\\track.mp3\n#EXTINF:3,title\n../music/./track.mp3\n");
        var applied = await new LocalLibraryMaterializer().ApplyAsync(library.Settings, empty);
        Check(applied.WrittenPlaylists == 0, "A playlist appeared after the initial plan.");
        var list = (await library.Scan()).Playlists.Single();
        Check(list.Content == "/phone/track.mp3\n/phone/track.mp3",
            "Relative paths were dropped or resolved against the process working directory.");
    });

    public static void Checkpoints() => Run(async library =>
    {
        string database = Path.Combine(library.Root, "state.db");
        var store = new SqliteStateStore(database);
        var state = library.State;
        state.Tracks["a"] = new TrackState { SourcePath = "a", Title = "old" };
        state.Tracks["b"] = new TrackState { SourcePath = "b" };
        await store.SaveAsync(state);
        using var db = new SqliteConnection($"Data Source={database}");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            CREATE TRIGGER untouched BEFORE DELETE ON sync_tracks WHEN old.source_path='b'
            BEGIN SELECT RAISE(ABORT, 'Rewrote untouched track'); END;
            CREATE TRIGGER fail_insert BEFORE INSERT ON sync_tracks WHEN new.title='fail'
            BEGIN SELECT RAISE(ABORT, 'Injected write failure'); END;
            """;
        cmd.ExecuteNonQuery();
        state.Tracks["a"] = state.Tracks["a"] with { Title = "fail" };
        try
        {
            await store.SaveAsync(state);
            throw new InvalidOperationException("Write failure was swallowed.");
        }
        catch (SqliteException ex) when (ex.Message.Contains("Injected write failure")) { }
        var persisted = await new SqliteStateStore(database).LoadAsync();
        Check(persisted.Tracks["a"].Title == "old", "Checkpoint did not roll back.");
        state.Tracks["a"] = state.Tracks["a"] with { Title = "new" };
        await store.SaveAsync(state);
        Check((await new SqliteStateStore(database).LoadAsync()).Tracks["a"].Title == "new",
            "Checkpoint retry did not persist the changed track.");
        state.Tracks.Remove("a");
        await store.SaveAsync(state);
        Check((await new SqliteStateStore(database).LoadAsync()).Tracks.Count == 1,
            "Track removal did not survive reload.");
    });

    public static void Cancellation() => Run(async library =>
    {
        await library.Seed();
        library.State.Tracks[library.Track] = library.State.Tracks[library.Track] with
            { MetadataSchemaVersion = 0 };
        library.CancelRead = true;
        try
        {
            await library.Scan();
            throw new InvalidOperationException("Metadata migration swallowed cancellation.");
        }
        catch (OperationCanceledException) { }
        library.CancelRead = false;
        using var locked = File.Open(library.Track, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Check((await library.Scan()).ErrorCount == 1, "Locked source was not isolated.");
    });

    private static void Run(Func<Library, Task> test)
    {
        using Library library = new();
        test(library).GetAwaiter().GetResult();
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private sealed class Library : ITrackMetadataReader, IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("musicloom-").FullName;
        public string Source => Path.Combine(Root, "music");
        public string Playlists => Path.Combine(Root, "playlists");
        public string Track => Path.Combine(Source, "track.mp3");
        public StateDocument State { get; } = new();
        public bool CancelRead { get; set; }
        public LyricsSettings Lyrics { get; set; } = new()
            { StorageMode = LyricsStorageModes.Sidecar, OverrideExisting = true };
        public MusicLoomSettings Settings => new()
        {
            Path = new PathSettings
            {
                SourceDirectory = Source,
                DestinationDirectory = Path.Combine(Root, "destination"),
                SourcePlaylistDirectory = Playlists,
                DestinationPlaylistBase = "/phone/",
            },
            Organizer = new OrganizerSettings { Lyrics = Lyrics },
        };

        public Library()
        {
            Directory.CreateDirectory(Source);
            Directory.CreateDirectory(Playlists);
            File.WriteAllText(Track, "original");
        }

        public Task<LibraryPlan> Scan() => new LibraryScanner(this).BuildPlanAsync(Settings, State);
        public async Task<LibraryPlan> Seed()
        {
            var plan = await Scan();
            await new LocalLibraryMaterializer().ApplyAsync(Settings, plan);
            var file = new FileInfo(Track);
            State.Tracks[Track] = new TrackState
            {
                SourcePath = Track, SourceSize = file.Length,
                SourceLastWriteUtcTicks = file.LastWriteTimeUtc.Ticks,
                QuickHash = QuickFileHash.Compute(Track),
                DestinationPath = plan.Entries[0].DestinationPath,
                RecipeVersion = SyncRecipe.For(Settings),
                Lyrics = LyricsState.Written, LyricsFingerprint = "known",
                MetadataCaptured = true, TitleCaptured = true,
                MetadataSchemaVersion = TrackMetadata.CurrentSchemaVersion,
            };
            return plan;
        }

        public ValueTask<TrackMetadata> ReadAsync(string path, CancellationToken cancellationToken)
        {
            if (CancelRead) throw new OperationCanceledException();
            return ValueTask.FromResult(new TrackMetadata(null, null, null, false));
        }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(Root, recursive: true);
        }
    }
}
