using System.Text;
using MusicLoom.Core.Configuration;
using MusicLoom.Core.Planning;
using MusicLoom.Core.Scanning;
using MusicLoom.Core.State;
using MusicLoom.Core.Synchronization;

internal static class AncillaryPlanningRegression
{
    public static void Run()
    {
        RunAsync().GetAwaiter().GetResult();
    }

    private static async Task RunAsync()
    {
        string root = Path.Combine(
            Path.GetTempPath(),
            "musicloom-ancillary-" + Guid.NewGuid().ToString("N"));
        string sourceRoot = Path.Combine(root, "source");
        string albumSource = Path.Combine(sourceRoot, "incoming");
        string destinationRoot = Path.Combine(root, "destination");
        string playlistRoot = Path.Combine(root, "playlists");

        Directory.CreateDirectory(albumSource);
        Directory.CreateDirectory(destinationRoot);
        Directory.CreateDirectory(playlistRoot);

        try
        {
            string sourcePath = Path.Combine(albumSource, "track.mp3");
            await File.WriteAllBytesAsync(sourcePath, [1, 2, 3, 4]);

            TrackMetadata metadata = new(
                "Artist",
                "Album Artist",
                "Album",
                HasEmbeddedArt: false);

            MusicFile file = new(
                sourcePath,
                albumSource,
                metadata.Artist,
                metadata.AlbumArtist,
                metadata.Album,
                metadata.HasEmbeddedArt);

            string destinationPath =
                LibraryLayout.GetDestinationPath(
                    file,
                    destinationRoot);
            Directory.CreateDirectory(
                Path.GetDirectoryName(destinationPath)!);
            File.Copy(sourcePath, destinationPath);
            File.SetLastWriteTimeUtc(
                destinationPath,
                File.GetLastWriteTimeUtc(sourcePath));

            string sourceCover = Path.Combine(albumSource, "Cover.jpg");
            await File.WriteAllBytesAsync(sourceCover, [10, 11, 12]);
            string destinationCover = Path.Combine(
                Path.GetDirectoryName(destinationPath)!,
                "Cover.jpg");
            File.Copy(sourceCover, destinationCover);
            File.SetLastWriteTimeUtc(
                destinationCover,
                File.GetLastWriteTimeUtc(sourceCover));

            string playlistPath = Path.Combine(playlistRoot, "main.m3u");
            await File.WriteAllTextAsync(
                playlistPath,
                sourcePath + "\n",
                new UTF8Encoding(false));

            string mappedLine =
                "/storage/emulated/0/Music/"
                + Path.GetRelativePath(
                    destinationRoot,
                    destinationPath)
                    .Replace('\\', '/');
            string destinationPlaylist =
                Path.Combine(destinationRoot, "main.txt");
            await File.WriteAllTextAsync(
                destinationPlaylist,
                mappedLine,
                new UTF8Encoding(false));

            MusicLoomSettings settings = new()
            {
                Path = new PathSettings
                {
                    SourceDirectory = sourceRoot,
                    DestinationDirectory = destinationRoot,
                    SourcePlaylistDirectory = playlistRoot,
                    DestinationPlaylistBase =
                        "/storage/emulated/0/Music/",
                },
                Organizer = new OrganizerSettings
                {
                    Lyrics = new LyricsSettings
                    {
                        Enabled = false,
                    },
                },
            };

            FileInfo source = new(sourcePath);
            StateDocument state = new();
            state.Tracks[sourcePath] = new TrackState
            {
                SourcePath = sourcePath,
                SourceSize = source.Length,
                SourceLastWriteUtcTicks =
                    source.LastWriteTimeUtc.Ticks,
                QuickHash = QuickFileHash.Compute(sourcePath),
                DestinationPath = destinationPath,
                RecipeVersion = SyncRecipe.For(settings),
                MetadataCaptured = true,
            MetadataSchemaVersion = TrackMetadata.CurrentSchemaVersion,
                TitleCaptured = true,
                Artist = metadata.Artist,
                AlbumArtist = metadata.AlbumArtist,
                Album = metadata.Album,
                HasEmbeddedArt = metadata.HasEmbeddedArt,
                ProcessedAt = DateTimeOffset.UtcNow,
            };

            CountingReader initialReader = new();
            LibraryPlan initialPlan =
                await new LibraryScanner(initialReader)
                    .BuildPlanAsync(settings, state);

            Equal(1, initialPlan.UnchangedCount);
            Equal(0, initialPlan.PendingTrackCount);
            Equal(0, initialPlan.CoverWriteCount);
            Equal(0, initialPlan.PlaylistWriteCount);
            Equal(0, initialPlan.PendingCount);
            Equal(0, initialReader.ReadCount);

            await File.WriteAllBytesAsync(
                sourceCover,
                [20, 21, 22, 23]);
            File.SetLastWriteTimeUtc(
                sourceCover,
                File.GetLastWriteTimeUtc(sourceCover)
                    .AddSeconds(2));

            await File.WriteAllTextAsync(
                playlistPath,
                sourcePath + "\n" + sourcePath + "\n",
                new UTF8Encoding(false));

            CountingReader changedReader = new();
            LibraryPlan changedPlan =
                await new LibraryScanner(changedReader)
                    .BuildPlanAsync(settings, state);

            Equal(1, changedPlan.UnchangedCount);
            Equal(0, changedPlan.PendingTrackCount);
            Equal(0, changedPlan.AudioCopyCount);
            Equal(1, changedPlan.CoverWriteCount);
            Equal(1, changedPlan.PlaylistWriteCount);
            Equal(2, changedPlan.PendingCount);
            Equal(0, changedReader.ReadCount);

            LocalMaterializeSummary summary =
                await new LocalLibraryMaterializer()
                    .ApplyAsync(settings, changedPlan);

            Equal(0, summary.CopiedTracks);
            Equal(1, summary.CopiedCovers);
            Equal(1, summary.WrittenPlaylists);

            string wmpDirectory =
                Path.Combine(
                    sourceRoot,
                    "wmp-cache");
            Directory.CreateDirectory(
                wmpDirectory);

            string wmpFolder =
                Path.Combine(
                    wmpDirectory,
                    "Folder.jpg");
            await File.WriteAllBytesAsync(
                Path.Combine(
                    wmpDirectory,
                    "AlbumArt.jpg"),
                [36, 37, 38]);
            await File.WriteAllBytesAsync(
                Path.Combine(
                    wmpDirectory,
                    "AlbumArtSmall.jpg"),
                [33, 34, 35]);
            await File.WriteAllBytesAsync(
                wmpFolder,
                [36, 37, 38]);

            string? wmpResult =
                AlbumArtLocator.Find(
                    wmpDirectory,
                    metadata,
                    onlyExplicit: false);

            if (wmpResult is not null)
            {
                throw new InvalidOperationException(
                    "WMP AlbumArt cache must not promote duplicate Folder.jpg to Cover.jpg.");
            }

            string unrelatedWmpDirectory =
                Path.Combine(
                    sourceRoot,
                    "wmp-unrelated-art");
            Directory.CreateDirectory(
                unrelatedWmpDirectory);
            string unrelatedFolder =
                Path.Combine(
                    unrelatedWmpDirectory,
                    "Folder.jpg");
            string unrelatedAlbumArt =
                Path.Combine(
                    unrelatedWmpDirectory,
                    "AlbumArt.jpg");
            await File.WriteAllBytesAsync(
                unrelatedAlbumArt,
                [60, 61, 62]);
            await File.WriteAllBytesAsync(
                unrelatedFolder,
                [63, 64, 65]);

            DateTime manualTimestamp =
                DateTime.UtcNow
                    .AddHours(-2);
            File.SetLastWriteTimeUtc(
                unrelatedAlbumArt,
                manualTimestamp);
            File.SetLastWriteTimeUtc(
                unrelatedFolder,
                manualTimestamp
                    .AddMinutes(15));

            Equal(
                unrelatedFolder,
                AlbumArtLocator.Find(
                    unrelatedWmpDirectory,
                    metadata,
                    onlyExplicit: false)
                ?? string.Empty);

            string unknownAlbumWmpDirectory =
                Path.Combine(
                    sourceRoot,
                    "wmp-unknown-album");
            Directory.CreateDirectory(
                unknownAlbumWmpDirectory);

            string unknownAlbumArt =
                Path.Combine(
                    unknownAlbumWmpDirectory,
                    "AlbumArt.jpg");
            string unknownFolder =
                Path.Combine(
                    unknownAlbumWmpDirectory,
                    "Folder.jpg");

            await File.WriteAllBytesAsync(
                unknownAlbumArt,
                [66, 67, 68, 69]);
            await File.WriteAllBytesAsync(
                unknownFolder,
                [70, 71, 72]);

            File.SetLastWriteTimeUtc(
                unknownAlbumArt,
                DateTime.UtcNow
                    .AddDays(-40));
            File.SetLastWriteTimeUtc(
                unknownFolder,
                DateTime.UtcNow
                    .AddDays(-2));

            TrackMetadata unknownAlbumMetadata =
                metadata with
                {
                    Album = null,
                };

            if (AlbumArtLocator.Find(
                    unknownAlbumWmpDirectory,
                    unknownAlbumMetadata,
                    onlyExplicit: false)
                is not null)
            {
                throw new InvalidOperationException(
                    "WMP Folder.jpg must not become shared artwork for an unknown album.");
            }

            string resizedWmpDirectory =
                Path.Combine(
                    sourceRoot,
                    "wmp-resized-cache");
            Directory.CreateDirectory(
                resizedWmpDirectory);

            string resizedAlbumArt =
                Path.Combine(
                    resizedWmpDirectory,
                    "AlbumArt.jpg");
            string resizedFolder =
                Path.Combine(
                    resizedWmpDirectory,
                    "Folder.jpg");

            await File.WriteAllBytesAsync(
                resizedAlbumArt,
                [70, 71, 72, 73, 74, 75]);
            await File.WriteAllBytesAsync(
                resizedFolder,
                [80, 81, 82]);

            DateTime clusteredTimestamp =
                DateTime.UtcNow
                    .AddMinutes(-2);
            File.SetLastWriteTimeUtc(
                resizedAlbumArt,
                clusteredTimestamp);
            File.SetLastWriteTimeUtc(
                resizedFolder,
                clusteredTimestamp
                    .AddMilliseconds(450));

            if (AlbumArtLocator.Find(
                    resizedWmpDirectory,
                    metadata,
                    onlyExplicit: false)
                is not null)
            {
                throw new InvalidOperationException(
                    "A resized/re-encoded WMP Folder.jpg cache was treated as intentional artwork.");
            }

            string legacyEmbeddedDirectory =
                Path.Combine(
                    sourceRoot,
                    "wmp-embedded-legacy");
            Directory.CreateDirectory(
                legacyEmbeddedDirectory);

            string legacyEmbeddedAlbumArt =
                Path.Combine(
                    legacyEmbeddedDirectory,
                    "AlbumArt.jpg");
            string legacyEmbeddedFolder =
                Path.Combine(
                    legacyEmbeddedDirectory,
                    "Folder.jpg");

            await File.WriteAllBytesAsync(
                legacyEmbeddedAlbumArt,
                [91, 92, 93, 94, 95]);
            await File.WriteAllBytesAsync(
                legacyEmbeddedFolder,
                [101, 102, 103]);

            // Simulate a library copied between machines where WMP file
            // attributes/timestamps were lost long after the cache was made.
            File.SetLastWriteTimeUtc(
                legacyEmbeddedAlbumArt,
                DateTime.UtcNow
                    .AddDays(-30));
            File.SetLastWriteTimeUtc(
                legacyEmbeddedFolder,
                DateTime.UtcNow
                    .AddDays(-5));

            TrackMetadata embeddedMetadata =
                metadata with
                {
                    HasEmbeddedArt = true,
                };

            if (AlbumArtLocator.Find(
                    legacyEmbeddedDirectory,
                    embeddedMetadata,
                    onlyExplicit: false)
                is not null)
            {
                throw new InvalidOperationException(
                    "Legacy WMP Folder.jpg beside embedded artwork must not be promoted to Cover.jpg.");
            }

            string legacyTrack =
                Path.Combine(
                    legacyEmbeddedDirectory,
                    "legacy-track.mp3");
            await File.WriteAllBytesAsync(
                legacyTrack,
                [111, 112, 113, 114]);

            MusicFile legacyFile =
                new(
                    legacyTrack,
                    legacyEmbeddedDirectory,
                    embeddedMetadata.Artist,
                    embeddedMetadata.AlbumArtist,
                    "Legacy WMP Album",
                    HasEmbeddedArt: true);

            string legacyDestination =
                LibraryLayout.GetDestinationPath(
                    legacyFile,
                    destinationRoot);
            Directory.CreateDirectory(
                Path.GetDirectoryName(
                    legacyDestination)!);
            File.Copy(
                legacyTrack,
                legacyDestination);

            string legacyStaleCover =
                Path.Combine(
                    Path.GetDirectoryName(
                        legacyDestination)!,
                    "Cover.jpg");
            File.Copy(
                legacyEmbeddedFolder,
                legacyStaleCover);
            File.SetLastWriteTimeUtc(
                legacyStaleCover,
                File.GetLastWriteTimeUtc(
                    legacyEmbeddedFolder));

            PlanEntry legacyEntry =
                new(
                    legacyTrack,
                    legacyDestination,
                    PlanEntryStatus.Unchanged,
                    embeddedMetadata with
                    {
                        Album =
                            "Legacy WMP Album",
                    },
                    NeedsAudioCopy: false);

            MusicLoomSettings legacyCleanupSettings =
                new()
                {
                    Path =
                        new PathSettings
                        {
                            SourceDirectory =
                                sourceRoot,
                            DestinationDirectory =
                                destinationRoot,
                            SourcePlaylistDirectory =
                                string.Empty,
                            DestinationPlaylistBase =
                                "/storage/emulated/0/Music/",
                        },
                    Organizer =
                        new OrganizerSettings
                        {
                            Lyrics =
                                new LyricsSettings
                                {
                                    Enabled = false,
                                },
                        },
                };

            AncillaryPlan legacyCleanup =
                await AncillaryPlanner.BuildAsync(
                    legacyCleanupSettings,
                    [legacyEntry]);

            Equal(
                1,
                legacyCleanup.Covers.Count);
            Equal(
                true,
                legacyCleanup.Covers[0]
                    .DeleteDestination);

            string standaloneDirectory =
                Path.Combine(
                    sourceRoot,
                    "standalone-folder");
            Directory.CreateDirectory(
                standaloneDirectory);
            string standaloneFolder =
                Path.Combine(
                    standaloneDirectory,
                    "Folder.jpg");
            await File.WriteAllBytesAsync(
                standaloneFolder,
                [40, 41, 42]);

            Equal(
                standaloneFolder,
                AlbumArtLocator.Find(
                    standaloneDirectory,
                    metadata,
                    onlyExplicit: false)
                ?? string.Empty);

            string wmpTrack =
                Path.Combine(
                    wmpDirectory,
                    "wmp-track.mp3");
            await File.WriteAllBytesAsync(
                wmpTrack,
                [50, 51, 52, 53]);

            TrackMetadata wmpMetadata = new(
                "WMP Artist",
                "WMP Artist",
                "WMP Album",
                HasEmbeddedArt: false);

            MusicFile wmpFile = new(
                wmpTrack,
                wmpDirectory,
                wmpMetadata.Artist,
                wmpMetadata.AlbumArtist,
                wmpMetadata.Album,
                wmpMetadata.HasEmbeddedArt);

            string wmpDestination =
                LibraryLayout.GetDestinationPath(
                    wmpFile,
                    destinationRoot);
            Directory.CreateDirectory(
                Path.GetDirectoryName(
                    wmpDestination)!);
            File.Copy(
                wmpTrack,
                wmpDestination);

            string staleCover =
                Path.Combine(
                    Path.GetDirectoryName(
                        wmpDestination)!,
                    "Cover.jpg");
            File.Copy(
                wmpFolder,
                staleCover);

            PlanEntry wmpEntry = new(
                wmpTrack,
                wmpDestination,
                PlanEntryStatus.Unchanged,
                wmpMetadata,
                NeedsAudioCopy: false);

            MusicLoomSettings cleanupSettings =
                new()
                {
                    Path = new PathSettings
                    {
                        SourceDirectory =
                            sourceRoot,
                        DestinationDirectory =
                            destinationRoot,
                        SourcePlaylistDirectory =
                            string.Empty,
                        DestinationPlaylistBase =
                            "/storage/emulated/0/Music/",
                    },
                    Organizer =
                        new OrganizerSettings
                        {
                            Lyrics =
                                new LyricsSettings
                                {
                                    Enabled =
                                        false,
                                },
                        },
                };

            AncillaryPlan cleanupAncillary =
                await AncillaryPlanner.BuildAsync(
                    cleanupSettings,
                    [wmpEntry]);

            Equal(
                1,
                cleanupAncillary.Covers.Count);
            Equal(
                true,
                cleanupAncillary.Covers[0]
                    .DeleteDestination);

            LibraryPlan cleanupPlan = new(
                [wmpEntry],
                cleanupAncillary.Covers,
                cleanupAncillary.Playlists);

            // A user may replace a planned deletion before confirming.
            byte[] replacement = File.ReadAllBytes(wmpFolder);
            replacement[0] ^= 1;
            File.WriteAllBytes(staleCover, replacement);
            File.SetLastWriteTimeUtc(staleCover, File.GetLastWriteTimeUtc(wmpFolder));
            string unrelatedAudio = Path.ChangeExtension(staleCover, ".mp3");
            File.Copy(wmpFolder, unrelatedAudio);
            Equal(0, (await AncillaryPlanner.BuildAsync(cleanupSettings, [wmpEntry])).Covers.Count);
            Equal(0, (await new LocalLibraryMaterializer()
                .ApplyAsync(cleanupSettings, cleanupPlan)).DeletedCovers);
            if (!replacement.SequenceEqual(File.ReadAllBytes(staleCover)))
                throw new InvalidOperationException("A replacement cover was deleted.");
            File.Delete(unrelatedAudio);
            File.Copy(wmpFolder, staleCover, overwrite: true);

            LocalMaterializeSummary
                cleanupSummary =
                    await new LocalLibraryMaterializer()
                        .ApplyAsync(
                            cleanupSettings,
                            cleanupPlan);

            Equal(
                1,
                cleanupSummary.DeletedCovers);

            if (File.Exists(staleCover))
            {
                throw new InvalidOperationException(
                    "Stale WMP-derived Cover.jpg was not deleted.");
            }

            // Keep the original warm-scan assertion focused on the original
            // library fixture rather than these synthetic cleanup-only tracks.
            File.Delete(wmpTrack);
            File.Delete(legacyTrack);

            // When one album contains a mixture of tagged and untagged
            // tracks, MusicBee's first-ranked Embedded rule can satisfy the
            // tagged tracks but must not suppress the album's cover sidecar
            // for the untagged ones.
            string mixedSrc = Path.Combine(root, "mixed-art-src");
            string mixedTarget = Path.Combine(root, "mixed-art-target");
            Directory.CreateDirectory(mixedSrc);
            Directory.CreateDirectory(mixedTarget);
            string embeddedSong = Path.Combine(mixedSrc, "tagged.flac");
            string untaggedSong = Path.Combine(mixedSrc, "untagged.flac");
            File.WriteAllBytes(embeddedSong, [1, 2]);
            File.WriteAllBytes(untaggedSong, [3, 4]);
            string mixedArtwork = Path.Combine(
                mixedSrc, "Cover.Artist.Mixed Album.jpg");
            File.WriteAllBytes(mixedArtwork, [6, 7, 8]);
            string mixedAlbumOutput = Path.Combine(
                mixedTarget, "Artist", "Mixed Album");
            PlanEntry taggedEntry = new(
                embeddedSong,
                Path.Combine(mixedAlbumOutput, "tagged.flac"),
                PlanEntryStatus.Unchanged,
                new TrackMetadata("Artist", "Artist", "Mixed Album",
                    HasEmbeddedArt: true), NeedsAudioCopy: false);
            PlanEntry untaggedEntry = new(
                untaggedSong,
                Path.Combine(mixedAlbumOutput, "untagged.flac"),
                PlanEntryStatus.Unchanged,
                new TrackMetadata("Artist", "Artist", "Mixed Album",
                    HasEmbeddedArt: false), NeedsAudioCopy: false);
            MusicLoomSettings mixedSettings = new()
            {
                Path = new PathSettings
                {
                    SourceDirectory = mixedSrc,
                    DestinationDirectory = mixedTarget,
                    SourcePlaylistDirectory = string.Empty,
                    DestinationPlaylistBase = "/storage/emulated/0/Music/",
                },
                Organizer = new OrganizerSettings
                {
                    Lyrics = new LyricsSettings { Enabled = false },
                },
            };
            string realRuleFixture = Path.Combine(
                root, "embedded-first-settings.ini");
            File.WriteAllText(realRuleFixture, """
                <ApplicationSettings>
                  <TagArtworkScanFilter>
                    <string>嵌入的</string>
                    <string>Cover.&lt;专辑演出者&gt;.&lt;专辑&gt;.*</string>
                  </TagArtworkScanFilter>
                </ApplicationSettings>
                """);
            string? oldProfile = Environment.GetEnvironmentVariable(
                "MUSICBEE_SETTINGS_PATH");
            try
            {
                Environment.SetEnvironmentVariable(
                    "MUSICBEE_SETTINGS_PATH", realRuleFixture);
                AncillaryPlan onlyEmbedded =
                    await AncillaryPlanner.BuildAsync(mixedSettings,
                        [taggedEntry]);
                if (onlyEmbedded.Covers.Any(static cover =>
                    !cover.DeleteDestination))
                    throw new InvalidOperationException(
                        "Embedded-first albums with every track tagged "
                        + "must not redundantly write a shared cover.");

                AncillaryPlan partiallyEmbedded =
                    await AncillaryPlanner.BuildAsync(mixedSettings,
                        [taggedEntry, untaggedEntry]);
                if (partiallyEmbedded.Covers.Count != 1
                    || partiallyEmbedded.Covers[0].SourcePath != mixedArtwork
                    || !partiallyEmbedded.Covers[0].NeedsWrite)
                    throw new InvalidOperationException(
                        "Embedded-first rules discarded the required cover "
                        + "for untagged tracks sharing an album.");
            }
            finally
            {
                Environment.SetEnvironmentVariable(
                    "MUSICBEE_SETTINGS_PATH", oldProfile);
            }

            CountingReader finalReader = new();
            LibraryPlan finalPlan =
                await new LibraryScanner(finalReader)
                    .BuildPlanAsync(settings, state);

            Equal(0, finalPlan.PendingTrackCount);
            Equal(0, finalPlan.CoverWriteCount);
            Equal(0, finalPlan.PlaylistWriteCount);
            Equal(0, finalPlan.PendingCount);
            Equal(0, finalReader.ReadCount);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void Equal<T>(T expected, T actual)
        where T : notnull
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new InvalidOperationException(
                $"expected '{expected}', got '{actual}'");
        }
    }

    private sealed class CountingReader : ITrackMetadataReader
    {
        public int ReadCount { get; private set; }

        public ValueTask<TrackMetadata> ReadAsync(
            string path,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReadCount++;
            return ValueTask.FromResult(new TrackMetadata(
                "Artist",
                "Album Artist",
                "Album",
                HasEmbeddedArt: false));
        }
    }
}
