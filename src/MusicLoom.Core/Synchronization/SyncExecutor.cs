using System.Security.Cryptography;
using System.Text;
using MusicLoom.Core.Configuration;
using MusicLoom.Core.Enrichment;
using MusicLoom.Core.Lyrics;
using MusicLoom.Core.Scanning;
using MusicLoom.Core.State;
using OpenccNetLib;

namespace MusicLoom.Core.Synchronization;

public sealed record TrackSyncError(
    string SourcePath,
    string Stage,
    string Message);

public sealed record TrackSyncWarning(
    string SourcePath,
    string? RecordedTitle,
    string? MatchedTitle,
    string? RecordedArtist,
    string? MatchedArtist,
    bool TitleMismatch,
    bool ArtistMismatch)
{
    public LibraryLyricsOrigin? AutomaticOrigin { get; init; }
}

public sealed record SyncExecutionSummary(
    LocalMaterializeSummary Local,
    int CompletedTracks,
    int ExistingLyrics,
    int WrittenLyrics,
    int NoMatch,
    int NoLyrics,
    int UnsupportedLyrics,
    IReadOnlyList<TrackSyncWarning> Warnings,
    IReadOnlyList<TrackSyncError> Errors,
    IReadOnlyList<string> CompletedSourcePaths);

public sealed record SyncExecutionProgress(
    int Processed,
    int Total,
    string SourcePath,
    string Stage,
    long? NeteaseSongId = null,
    string? NeteaseTrackName = null,
    string? NeteaseTrackArtist = null,
    string? NeteaseTrackAlbum = null,
    TrackSyncWarning? Warning = null,
    string? NeteaseCoverUrl = null);

public sealed class SyncExecutor
{
    private static readonly object
        ChineseConverterLock = new();
    private static readonly Opencc
        SimplifiedChineseConverter =
            new(
                OpenccConfig.T2S,
                isFrozen: true);

    private readonly LocalLibraryMaterializer _materializer;
    private readonly ITrackRecognizer _recognizer;
    private readonly ITrackLyricsProvider _lyricsProvider;
    private readonly ITrackLyricsWriter _lyricsWriter;
    private readonly ITrackLyricsCache? _lyricsCache;
    private readonly ILibraryLyricsCache? _libraryLyricsCache;
    private readonly IEmbeddedLyricsCleaner? _embeddedLyricsCleaner;
    private readonly ILyricsOffsetStore? _lyricsOffsetStore;
    private readonly int _checkpointInterval;
    private readonly Func<PlanEntry, LibraryLyricsOrigin, TrackSyncWarning?>? _reviewLyrics;

    public SyncExecutor(
        LocalLibraryMaterializer materializer,
        ITrackRecognizer recognizer,
        ITrackLyricsProvider lyricsProvider,
        ITrackLyricsWriter lyricsWriter,
        int checkpointInterval = 25,
        ITrackLyricsCache? lyricsCache = null,
        ILibraryLyricsCache? libraryLyricsCache = null,
        IEmbeddedLyricsCleaner? embeddedLyricsCleaner = null,
        ILyricsOffsetStore? lyricsOffsetStore = null,
        Func<PlanEntry, LibraryLyricsOrigin, TrackSyncWarning?>? reviewLyrics = null)
    {
        if (checkpointInterval <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(checkpointInterval),
                "Checkpoint interval must be positive.");
        }

        _materializer = materializer;
        _recognizer = recognizer;
        _lyricsProvider = lyricsProvider;
        _lyricsWriter = lyricsWriter;
        _lyricsCache = lyricsCache;
        _libraryLyricsCache = libraryLyricsCache;
        _embeddedLyricsCleaner = embeddedLyricsCleaner;
        _lyricsOffsetStore = lyricsOffsetStore;
        _reviewLyrics = reviewLyrics;
        _checkpointInterval = checkpointInterval;
    }

    public async Task<SyncExecutionSummary> ExecuteAsync(
        MusicLoomSettings settings,
        LibraryPlan plan,
        StateDocument state,
        StateStore stateStore,
        IProgress<SyncExecutionProgress>? progress = null,
        CancellationToken cancellationToken = default,
        bool lyricsOnly = false,
        bool recognizeUnmatched = true)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(stateStore);

        LibraryPathSafety.ValidateStatePath(settings, stateStore.Path);
        Progress<LocalMaterializeProgress>
            materializeProgress = new(value =>
            {
                progress?.Report(
                    new SyncExecutionProgress(
                        value.Processed,
                        value.Total,
                        value.SourcePath,
                        value.Stage));
            });

        LocalMaterializeSummary local =
            await _materializer.ApplyAsync(
                settings,
                plan,
                materializeProgress,
                cancellationToken:
                    cancellationToken,
                includeAncillary:
                    !lyricsOnly);

        List<TrackSyncError> errors = local.Errors
            .Select(static error => new TrackSyncError(
                error.SourcePath,
                error.Kind switch
                {
                    LocalMaterializeErrorKind.Track => "copy-audio",
                    LocalMaterializeErrorKind.Cover => "copy-cover",
                    LocalMaterializeErrorKind.Playlist => "write-playlist",
                    _ => "materialize",
                },
                error.Message))
            .ToList();
        List<TrackSyncWarning> warnings = [];

        HashSet<string> failedTrackSources = local.Errors
            .Where(static error =>
                error.Kind == LocalMaterializeErrorKind.Track)
            .Select(static error => error.SourcePath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // When metadata changes the destination path (for example after fixing
        // multi-artist separators), clean up the old file only if it still
        // exactly matches the version MusicLoom previously wrote. User-edited
        // or otherwise drifted destination files are never deleted.
        string destinationRoot =
            Path.GetFullPath(
                settings.Path.DestinationDirectory);

        // Another track can take over the old path in the same plan (e.g.
        // swapped album tags). Never delete a live output after copying it.
        HashSet<string> liveOutputs = plan.Entries
            .Where(static entry => entry.DestinationPath is not null)
            .Select(static entry => Path.GetFullPath(entry.DestinationPath!))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (PlanEntry entry in plan.Entries)
        {
            if (entry.Status == PlanEntryStatus.Error || !entry.NeedsAudioCopy
                || entry.DestinationPath is null
                || failedTrackSources.Contains(
                    entry.SourcePath)
                || !state.Tracks.TryGetValue(
                    entry.SourcePath,
                    out TrackState? previous)
                || previous.DestinationPath is null
                || liveOutputs.Contains(Path.GetFullPath(previous.DestinationPath))
                || !File.Exists(
                    entry.DestinationPath)
                || !File.Exists(
                    previous.DestinationPath)
                || !StateStore.HasDestinationVersion(
                    previous))
            {
                continue;
            }

            try
            {
                string previousFull =
                    Path.GetFullPath(
                        previous.DestinationPath);

                if (!IsWithinRoot(
                        destinationRoot,
                        previousFull))
                {
                    continue;
                }

                LibraryPathSafety.ValidateOutput(destinationRoot, previousFull);
                FileInfo previousFile =
                    new(previousFull);

                if (!StateStore
                    .IsDestinationVersionUnchanged(
                        previous,
                        previousFile))
                {
                    continue;
                }

                File.Delete(previousFull);
                RemoveEmptyParents(
                    Path.GetDirectoryName(
                        previousFull),
                    destinationRoot);
            }
            catch (Exception exception)
                when (exception
                    is not OperationCanceledException)
            {
                errors.Add(
                    new TrackSyncError(
                        entry.SourcePath,
                        "cleanup-old-destination",
                        exception.Message));
            }
        }

        StateDocument updatedState = state with
        {
            RecipeVersion = SyncRecipe.CurrentVersion,
            Tracks = new Dictionary<string, TrackState>(
                state.Tracks,
                StringComparer.OrdinalIgnoreCase),
        };

        bool savingCheckpoint = false;
        int completedTracks = 0;
        List<string> completedSources = [];
        int existingLyrics = 0;
        int writtenLyrics = 0;
        int noMatch = 0;
        int noLyrics = 0;
        int unsupportedLyrics = 0;

        string expectedRecipe = SyncRecipe.For(settings);
        bool sidecarMode = settings.Organizer.Lyrics.Enabled
            && LyricsStorageModes.Normalize(settings.Organizer.Lyrics.StorageMode)
                == LyricsStorageModes.Sidecar;
        PlanEntry[] work = plan.Entries
            .Where(entry =>
                (entry.Status is PlanEntryStatus.New or PlanEntryStatus.Modified)
                && !failedTrackSources.Contains(entry.SourcePath))
            .ToArray();

        try
        {
            for (int index = 0; index < work.Length; index++)
            {
            cancellationToken.ThrowIfCancellationRequested();
            PlanEntry entry = work[index];

            if (entry.DestinationPath is null || entry.Metadata is null)
            {
                errors.Add(new TrackSyncError(
                    entry.SourcePath,
                    "plan",
                    "The plan entry is missing a destination path or metadata."));
                continue;
            }

            string stage = "state";
            TrackState partial;
            try
            {
                if (!entry.NeedsAudioCopy)
                    entry.ObservedAudio?.CheckDestination(entry.DestinationPath);
                partial = BuildPartialState(entry, updatedState);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // The source may disappear between copying and enrichment.
                // Do not abandon completed work for the rest of the library.
                errors.Add(new TrackSyncError(entry.SourcePath, stage, error.Message));
                progress?.Report(new SyncExecutionProgress(
                    index + 1, work.Length, entry.SourcePath, "failed"));
                continue;
            }

            // Untimed text stays available in SQLite. Never serialize it as
            // an empty LRC over a valid target or replace it via a provider.
            async Task KeepUntimedAsync()
            {
                partial = partial with
                {
                    Lyrics = LyricsState.Existing,
                    LyricsCheckedAt = DateTimeOffset.UtcNow,
                    LyricsFingerprint = null,
                };
                existingLyrics++;
                await CompleteAsync(entry, partial, expectedRecipe, index + 1);
            }

            // Stage the partial state before any external/network operation.
            // If cancellation occurs, this is enough for the next scan to
            // reuse metadata and an already materialized destination.
            updatedState.Tracks[entry.SourcePath] = partial with { RecipeVersion = string.Empty };

            try
            {
                if (settings.Organizer.Lyrics.Enabled
                    && (_embeddedLyricsCleaner is not null || _lyricsWriter is not SidecarLrcLyricsWriter))
                {
                    stage = "prepare-audio-tags";
                    await LocalLibraryMaterializer.EnsurePrivateAudioAsync(
                        entry.DestinationPath, cancellationToken);
                }

                // Sidecar mode owns the destination's lyrics exclusively.
                // Strip stale embedded lyrics regardless of whether any local
                // or remote lyrics are cached or available. This must happen
                // before every early-completion branch below, including a
                // negative cache hit and an unchanged local sidecar.
                if (sidecarMode && _embeddedLyricsCleaner is not null)
                {
                    stage = "remove-embedded-lyrics";
                    await _embeddedLyricsCleaner.RemoveAsync(
                        entry.DestinationPath,
                        cancellationToken);
                }

                if (!settings.Organizer.Lyrics.Enabled)
                {
                    await CompleteAsync(
                        entry,
                        partial,
                        expectedRecipe,
                        index + 1);
                    continue;
                }

                if (_libraryLyricsCache is not null)
                {
                    LibraryLyricsRecord? canonical =
                        await _libraryLyricsCache.GetLibraryAsync(
                            entry.SourcePath,
                            cancellationToken);

                    if (canonical?.Origin == LibraryLyricsOrigin.ManualEmpty)
                    {
                        // User explicitly deleted all lyrics, including replicas.
                        // Never touch the source audio or source sidecar.
                        stage = "clear-lyrics";
                        if (!sidecarMode && _embeddedLyricsCleaner is not null)
                        {
                            await _embeddedLyricsCleaner.RemoveAsync(
                                entry.DestinationPath, cancellationToken);
                        }
                        string sidecar = SidecarLrcLyricsWriter.GetSidecarPath(
                            entry.DestinationPath);
                        if (File.Exists(sidecar)) File.Delete(sidecar);
                        partial = partial with
                        {
                            Lyrics = LyricsState.NoLyrics,
                            LyricsCheckedAt = DateTimeOffset.UtcNow,
                            LyricsFingerprint = null,
                        };
                        await CompleteAsync(entry, partial, expectedRecipe, index + 1);
                        continue;
                    }

                    if (canonical is
                        {
                            Origin: LibraryLyricsOrigin.ManualEdited
                                or LibraryLyricsOrigin.AutoQq
                                or LibraryLyricsOrigin.AutoKugou
                                or LibraryLyricsOrigin.AutoMigu,
                            HasLyrics: true,
                        } && canonical.Text is string editedText)
                    {
                        // An unrelated provider warning must never block local
                        // lyrics or an explicit edit. Review the actual origin.
                        if (canonical.Origin != LibraryLyricsOrigin.ManualEdited
                            && _reviewLyrics?.Invoke(entry, canonical.Origin) is { } review)
                        {
                            warnings.Add(review);
                            updatedState.Tracks[entry.SourcePath] = partial with { RecipeVersion = string.Empty };
                            progress?.Report(new SyncExecutionProgress(
                                index + 1, work.Length, entry.SourcePath, "match", Warning: review));
                            continue;
                        }
                        stage = "write-edited-lyrics";
                        LrcDocument edited = LrcDocument.Parse(editedText);
                        if (edited.Lines.Count == 0)
                        {
                            await KeepUntimedAsync();
                            continue;
                        }
                        int offset = _lyricsOffsetStore is null ? 0 :
                            await _lyricsOffsetStore.GetOffsetMillisecondsAsync(
                                entry.SourcePath, cancellationToken) ?? 0;
                        LrcDocument shifted = LrcDocument.Shift(edited, offset);
                        bool explicitlyEdited = canonical.Origin
                            == LibraryLyricsOrigin.ManualEdited;
                        LyricsWriteResult output = await _lyricsWriter.WriteAsync(
                            entry.DestinationPath,
                            shifted.ForSynchronization(
                                settings.Organizer.Lyrics.IncludeRomanization),
                            overrideExisting: explicitlyEdited
                                || settings.Organizer.Lyrics.OverrideExisting,
                            cancellationToken);
                        partial = partial with
                        {
                            Lyrics = output.Status == LyricsWriteStatus.Written
                                ? LyricsState.Written
                                : output.Status == LyricsWriteStatus.SkippedExisting
                                    ? LyricsState.Existing : LyricsState.Unsupported,
                            LyricsCheckedAt = DateTimeOffset.UtcNow,
                            LyricsFingerprint = output.Status
                                == LyricsWriteStatus.Written
                                    ? ComputeLyricsFingerprint(shifted)
                                    : partial.LyricsFingerprint,
                        };
                        if (output.Status == LyricsWriteStatus.Written) writtenLyrics++;
                        else if (output.Status == LyricsWriteStatus.SkippedExisting) existingLyrics++;
                        else unsupportedLyrics++;
                        await CompleteAsync(entry, partial, expectedRecipe, index + 1);
                        continue;
                    }

                    if (canonical is
                        {
                            Origin: LibraryLyricsOrigin.Embedded,
                            HasLyrics: true,
                        })
                    {
                        // Source-embedded lyrics must become an LRC in sidecar
                        // mode. An explicit offset also rewrites the generated
                        // audio tag in embedded mode, leaving source untouched.
                        int? storedOffset = _lyricsOffsetStore is null ? null :
                            await _lyricsOffsetStore.GetOffsetMillisecondsAsync(
                                entry.SourcePath, cancellationToken);
                        if ((_lyricsWriter is SidecarLrcLyricsWriter
                                || storedOffset.HasValue)
                            && canonical.Text is string embeddedText)
                        {
                            LrcDocument embedded = LrcDocument.Parse(embeddedText);
                            if (embedded.Lines.Count == 0)
                            {
                                await KeepUntimedAsync();
                                continue;
                            }
                            LrcDocument shifted = LrcDocument.Shift(embedded, storedOffset ?? 0);
                            LyricsWriteResult result = await _lyricsWriter.WriteAsync(
                                entry.DestinationPath,
                                shifted.ForSynchronization(
                                    settings.Organizer.Lyrics.IncludeRomanization),
                                storedOffset.HasValue
                                    || settings.Organizer.Lyrics.OverrideExisting,
                                cancellationToken);
                            partial = partial with
                            {
                                Lyrics = result.Status == LyricsWriteStatus.Written
                                    ? LyricsState.Written
                                    : result.Status == LyricsWriteStatus.SkippedExisting
                                        ? LyricsState.Existing : LyricsState.Unsupported,
                                LyricsCheckedAt = DateTimeOffset.UtcNow,
                                LyricsFingerprint =
                                    result.Status == LyricsWriteStatus.Written
                                        ? ComputeLyricsFingerprint(shifted)
                                        : partial.LyricsFingerprint,
                            };
                            if (result.Status == LyricsWriteStatus.Written) writtenLyrics++;
                            else if (result.Status == LyricsWriteStatus.SkippedExisting) existingLyrics++;
                            else unsupportedLyrics++;
                            await CompleteAsync(entry, partial, expectedRecipe, index + 1);
                            continue;
                        }

                        // Embedded mode: copying the source preserves local lyrics.
                        partial = partial with
                        {
                            Lyrics = LyricsState.Existing,
                            LyricsCheckedAt = DateTimeOffset.UtcNow,
                        };
                        existingLyrics++;
                        await CompleteAsync(
                            entry, partial, expectedRecipe, index + 1);
                        continue;
                    }

                    if (canonical is
                        {
                            Origin: LibraryLyricsOrigin.Sidecar,
                            HasLyrics: true,
                        } && canonical.Text is string localText)
                    {
                        // A manual change to the NetEase match cannot
                        // rewrite local source lyrics: they have priority.
                        if (lyricsOnly)
                        {
                            partial = partial with
                            {
                                Lyrics = LyricsState.Existing,
                                LyricsCheckedAt = DateTimeOffset.UtcNow,
                            };
                            existingLyrics++;
                            await CompleteAsync(
                                entry, partial, expectedRecipe, index + 1);
                            continue;
                        }

                        // Local LRC takes priority over NetEase even with
                        // OverrideExisting enabled. Materialize from the DB.
                        LrcDocument localDocument =
                            LrcDocument.Parse(localText);

                        if (localDocument.Lines.Count == 0)
                        {
                            await KeepUntimedAsync();
                            continue;
                        }

                        int? localOffset = _lyricsOffsetStore is null ? null :
                            await _lyricsOffsetStore.GetOffsetMillisecondsAsync(
                                entry.SourcePath, cancellationToken);
                        LrcDocument shiftedLocal = LrcDocument.Shift(
                            localDocument, localOffset ?? 0);
                        LrcDocument localOutput = shiftedLocal.ForSynchronization(
                            settings.Organizer.Lyrics.IncludeRomanization);
                        if (_lyricsWriter is SidecarLrcLyricsWriter)
                        {
                            string outputPath =
                                SidecarLrcLyricsWriter.GetSidecarPath(
                                    entry.DestinationPath);
                            if (File.Exists(outputPath)
                                && string.Equals(
                                    await File.ReadAllTextAsync(outputPath, cancellationToken),
                                    localOutput.ToStandardLrcString(),
                                    StringComparison.Ordinal))
                            {
                                partial = partial with
                                {
                                    Lyrics = LyricsState.Existing,
                                    LyricsFingerprint = ComputeLyricsFingerprint(shiftedLocal),
                                    LyricsCheckedAt = DateTimeOffset.UtcNow,
                                };
                                existingLyrics++;
                                await CompleteAsync(
                                    entry, partial, expectedRecipe, index + 1);
                                continue;
                            }
                        }

                        stage = "write-local-lyrics";
                        progress?.Report(new SyncExecutionProgress(
                            index, work.Length, entry.SourcePath, stage));

                        LyricsWriteResult localWrite =
                            await _lyricsWriter.WriteAsync(
                                entry.DestinationPath,
                                localOutput,
                                localOffset.HasValue
                                    || settings.Organizer.Lyrics.OverrideExisting,
                                cancellationToken);

                        partial = partial with
                        {
                            Lyrics = localWrite.Status switch
                            {
                                LyricsWriteStatus.Written =>
                                    LyricsState.Written,
                                LyricsWriteStatus.SkippedExisting =>
                                    LyricsState.Existing,
                                _ => LyricsState.Unsupported,
                            },
                            LyricsCheckedAt = DateTimeOffset.UtcNow,
                            LyricsFingerprint =
                                localWrite.Status == LyricsWriteStatus.Written
                                    ? ComputeLyricsFingerprint(shiftedLocal)
                                    : partial.LyricsFingerprint,
                        };

                        if (localWrite.Status == LyricsWriteStatus.Written)
                        {
                            writtenLyrics++;
                        }
                        else if (localWrite.Status ==
                            LyricsWriteStatus.SkippedExisting)
                        {
                            existingLyrics++;
                        }
                        else
                        {
                            unsupportedLyrics++;
                        }

                        await CompleteAsync(
                            entry, partial, expectedRecipe, index + 1);
                        continue;
                    }
                }

                if (!settings.Organizer.Lyrics.OverrideExisting
                    && !lyricsOnly)
                {
                    stage = "inspect-lyrics";
                    progress?.Report(new SyncExecutionProgress(
                        index,
                        work.Length,
                        entry.SourcePath,
                        stage));

                    LyricsProbeResult probe =
                        await _lyricsWriter.ProbeAsync(
                            entry.DestinationPath,
                            cancellationToken);

                    if (probe.Status
                        == LyricsProbeStatus.UnsupportedFormat)
                    {
                        partial = partial with
                        {
                            Lyrics = LyricsState.Unsupported,
                            LyricsCheckedAt = DateTimeOffset.UtcNow,
                        };
                        unsupportedLyrics++;
                        await CompleteAsync(
                            entry,
                            partial,
                            expectedRecipe,
                            index + 1);
                        continue;
                    }

                    if (probe.Status
                        == LyricsProbeStatus.Present)
                    {
                        partial = partial with
                        {
                            Lyrics = LyricsState.Existing,
                            LyricsCheckedAt = DateTimeOffset.UtcNow,
                        };
                        existingLyrics++;
                        await CompleteAsync(
                            entry,
                            partial,
                            expectedRecipe,
                            index + 1);
                        continue;
                    }
                }

                long? songId = partial.NeteaseSongId;
                if (songId is null
                    && partial.NeteaseMatchSuppressed)
                {
                    partial = partial with
                    {
                        Recognition =
                            RecognitionState.NoMatch,
                        RecognitionCheckedAt =
                            DateTimeOffset.UtcNow,
                        Lyrics =
                            LyricsState.NoLyrics,
                        LyricsCheckedAt =
                            DateTimeOffset.UtcNow,
                    };
                    noMatch++;
                    await CompleteAsync(
                        entry,
                        partial,
                        expectedRecipe,
                        index + 1);
                    continue;
                }

                if (songId is null && !recognizeUnmatched)
                {
                    // The GUI has a dedicated NetEase auto-match action.
                    // Syncing an unmatched local file must not launch network
                    // recognition or make it permanently pending.
                    await CompleteAsync(
                        entry, partial, expectedRecipe, index + 1);
                    continue;
                }

                if (songId is null)
                {
                    stage = "recognize";
                    progress?.Report(new SyncExecutionProgress(
                        index,
                        work.Length,
                        entry.SourcePath,
                        stage));

                    TrackRecognitionResult recognition =
                        await _recognizer.RecognizeAsync(
                            entry.SourcePath,
                            cancellationToken);

                    partial = partial with
                    {
                        Recognition = recognition.Status ==
                            TrackRecognitionStatus.Matched
                                ? RecognitionState.Matched
                                : RecognitionState.NoMatch,
                        RecognitionCheckedAt = DateTimeOffset.UtcNow,
                        NeteaseSongId = recognition.TrackId,
                        NeteaseTrackName = recognition.TrackName,
                        NeteaseTrackArtist = recognition.Artist,
                        NeteaseTrackAlbum = recognition.Album,
                        NeteaseCoverUrl = recognition.CoverUrl,
                        NeteaseMatchSuppressed = false,
                        NeteaseMatchConfirmed = false,
                    };

                    if (recognition.Status == TrackRecognitionStatus.NoMatch
                        || recognition.TrackId is null)
                    {
                        noMatch++;
                        await CompleteAsync(entry, partial, expectedRecipe, index + 1);
                        continue;
                    }

                    songId = recognition.TrackId;
                }
                else if (partial.Recognition == RecognitionState.Unknown)
                {
                    partial = partial with
                    {
                        Recognition = RecognitionState.Matched,
                    };
                }

                TrackSyncWarning? matchWarning =
                    DetectMatchWarning(
                        entry,
                        partial);

                if (matchWarning is not null)
                {
                    warnings.Add(
                        matchWarning);
                }

                progress?.Report(
                    new SyncExecutionProgress(
                        index,
                        work.Length,
                        entry.SourcePath,
                        "match",
                        partial.NeteaseSongId,
                        partial.NeteaseTrackName,
                        partial.NeteaseTrackArtist,
                        partial.NeteaseTrackAlbum,
                        matchWarning,
                        partial.NeteaseCoverUrl));

                if (matchWarning is not null)
                {
                    // A suspicious automatic match is a review gate, not an
                    // error. Persist the recognition result but deliberately
                    // leave the recipe incomplete so manual confirmation turns
                    // the row into Pending and the next sync can continue with
                    // lyric retrieval/write without recopying audio.
                    updatedState.Tracks[
                        entry.SourcePath] =
                        partial with
                        {
                            RecipeVersion =
                                string.Empty,
                            ProcessedAt =
                                DateTimeOffset.UtcNow,
                        };

                    await SaveCheckpointAsync();
                    continue;
                }

                stage = "fetch-lyrics";
                progress?.Report(new SyncExecutionProgress(
                    index,
                    work.Length,
                    entry.SourcePath,
                    stage));

                // An already fetched version in SQLite is authoritative.
                // Network retrieval happens only on a cache miss (or during
                // an explicit refresh, which updates the cache first).
                CachedTrackLyrics? cached =
                    _lyricsCache is null
                        ? null
                        : await _lyricsCache.GetAsync(
                            entry.SourcePath,
                            songId.Value,
                            cancellationToken);

                // Preserve configured enrichment TTL semantics. A cache
                // miss includes a stale record; successfully refreshed data
                // atomically replaces the canonical row before materializing.
                if (cached is not null
                    && (cached.MergeVersion <
                            LrcDocument.MergeAlgorithmVersion
                        || (!lyricsOnly
                            && !IsLyricsCacheFresh(
                                cached,
                                settings,
                                DateTimeOffset.UtcNow))))
                {
                    cached = null;
                }

                LyricsLookupResult lookup;
                if (cached is not null)
                {
                    LrcDocument? lyrics = cached.ToDocument();
                    lookup = lyrics is null
                        ? LyricsLookupResult.NoLyrics()
                        : LyricsLookupResult.Found(lyrics);
                }
                else
                {
                    lookup = await _lyricsProvider.GetLyricsAsync(
                        songId.Value,
                        cancellationToken);

                    if (_lyricsCache is not null)
                    {
                        await _lyricsCache.SaveAsync(
                            entry.SourcePath,
                            songId.Value,
                            lookup.Lyrics is { Lines.Count: > 0 }
                                ? lookup.Lyrics
                                : null,
                            cancellationToken);
                    }
                }

                if (lookup.Status == LyricsLookupStatus.NoLyrics
                    || lookup.Lyrics is null
                    || lookup.Lyrics.Lines.Count == 0)
                {
                    // No replacement document exists. A negative provider
                    // response is not permission to delete a destination LRC,
                    // irrespective of the overwrite preference.
                    partial = partial with
                    {
                        Lyrics = LyricsState.NoLyrics,
                        LyricsCheckedAt = DateTimeOffset.UtcNow,
                    };
                    noLyrics++;
                    await CompleteAsync(entry, partial, expectedRecipe, index + 1);
                    continue;
                }

                // The target directory is a generated artifact tree.
                // The user's overwrite setting, not a historical
                // ownership fingerprint, determines replacement.
                stage = "write-lyrics";
                progress?.Report(new SyncExecutionProgress(
                    index,
                    work.Length,
                    entry.SourcePath,
                    stage));

                int? outputOffset = _lyricsOffsetStore is null ? null :
                    await _lyricsOffsetStore.GetOffsetMillisecondsAsync(
                        entry.SourcePath, cancellationToken);
                LrcDocument shiftedRemote = LrcDocument.Shift(
                    lookup.Lyrics, outputOffset ?? 0);
                LyricsWriteResult write = await _lyricsWriter.WriteAsync(
                    entry.DestinationPath,
                    shiftedRemote.ForSynchronization(settings.Organizer.Lyrics.IncludeRomanization),
                    outputOffset.HasValue
                        || settings.Organizer.Lyrics.OverrideExisting,
                    cancellationToken);

                LyricsState lyricsState = write.Status switch
                {
                    LyricsWriteStatus.Written => LyricsState.Written,
                    LyricsWriteStatus.SkippedExisting => LyricsState.Existing,
                    LyricsWriteStatus.UnsupportedFormat => LyricsState.Unsupported,
                    _ => throw new InvalidOperationException(
                        $"Unknown lyric write status '{write.Status}'."),
                };

                if (lyricsState == LyricsState.Written)
                {
                    writtenLyrics++;
                }
                else if (lyricsState == LyricsState.Existing)
                {
                    existingLyrics++;
                }
                else
                {
                    unsupportedLyrics++;
                }

                partial = partial with
                {
                    Lyrics = lyricsState,
                    LyricsCheckedAt = DateTimeOffset.UtcNow,
                    LyricsFingerprint = lyricsState == LyricsState.Written
                        ? ComputeLyricsFingerprint(shiftedRemote)
                        : partial.LyricsFingerprint,
                };

                await CompleteAsync(entry, partial, expectedRecipe, index + 1);
            }
            catch (Exception exception) when (!savingCheckpoint && exception is not OperationCanceledException)
            {
                // Persist useful partial work (copied destination, metadata,
                // successful recognition) but never claim the current recipe
                // completed. The next scan will retry enrichment without
                // recopying an unchanged destination.
                updatedState.Tracks[entry.SourcePath] = partial with
                {
                    RecipeVersion = string.Empty,
                    ProcessedAt = DateTimeOffset.UtcNow,
                };

                errors.Add(new TrackSyncError(
                    entry.SourcePath,
                    stage,
                    exception.Message));

                progress?.Report(new SyncExecutionProgress(
                    index + 1,
                    work.Length,
                    entry.SourcePath,
                    "failed"));

                // Retryable errors are uncommon and may contain useful partial
                // work (for example a successful recognition before lyric fetch
                // failed). Persist immediately so a process crash does not lose it.
                await stateStore.SaveAsync(
                    updatedState,
                    cancellationToken);
            }
        }

            await stateStore.SaveAsync(updatedState, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // Persist tracks that completed before cancellation so the next
            // scan can resume without rediscovering metadata or recopying
            // destinations that are already safe.
            await stateStore.SaveAsync(
                updatedState,
                CancellationToken.None);
            throw;
        }

        return new SyncExecutionSummary(
            local,
            completedTracks,
            existingLyrics,
            writtenLyrics,
            noMatch,
            noLyrics,
            unsupportedLyrics,
            warnings,
            errors,
            completedSources);

        async Task SaveCheckpointAsync()
        {
            // Let a failed save escape the track-level exception filter.
            // Otherwise a completed track could also be reported as failed.
            savingCheckpoint = true;
            await stateStore.SaveAsync(updatedState, cancellationToken);
            savingCheckpoint = false;
        }

        async Task CompleteAsync(
            PlanEntry entry,
            TrackState trackState,
            string recipe,
            int processed)
        {
            TrackState completed = trackState with
            {
                RecipeVersion = recipe,
                ProcessedAt = DateTimeOffset.UtcNow,
            };

            updatedState.Tracks[entry.SourcePath] =
                CaptureDestinationVersion(
                    completed,
                    entry.DestinationPath
                    ?? throw new InvalidOperationException(
                        "Completed plan entry has no destination path."));
            completedTracks++;
            completedSources.Add(entry.SourcePath);

            if (completedTracks % _checkpointInterval == 0)
            {
                await SaveCheckpointAsync();
            }

            progress?.Report(new SyncExecutionProgress(
                processed, work.Length, entry.SourcePath, "complete"));
        }
    }

    public static TrackSyncWarning? DetectMatchWarning(
        PlanEntry entry,
        TrackState state)
    {
        ArgumentNullException.ThrowIfNull(
            entry);
        ArgumentNullException.ThrowIfNull(
            state);

        if (state.NeteaseSongId is null
            || state.NeteaseMatchSuppressed
            || state.NeteaseMatchConfirmed
            || entry.Metadata is null)
        {
            return null;
        }

        return DetectMetadataWarning(
            entry.SourcePath,
            entry.Metadata.Title,
            entry.Metadata.AlbumArtist ?? entry.Metadata.Artist,
            state.NeteaseTrackName,
            state.NeteaseTrackArtist);
    }

    /// <summary>
    /// Shared metadata review rule, used by the original NetEase warning
    /// path and the additional QQ/KuGou/Migu adapters. Normalize Unicode,
    /// traditional/simplified Chinese and multi-artist credit subsets once.
    /// The caller separately enforces its provider's confirmation flag.
    /// </summary>
    public static TrackSyncWarning? DetectMetadataWarning(
        string sourcePath, string? recordedTitle, string? recordedArtist,
        string? matchedTitle, string? matchedArtist)
    {
        bool titleMismatch = HasComparableValue(recordedTitle)
            && HasComparableValue(matchedTitle)
            && !MetadataValuesEqual(recordedTitle!, matchedTitle!);

        bool artistMismatch = HasComparableValue(recordedArtist)
            && HasComparableValue(matchedArtist)
            && !ArtistsCompatible(recordedArtist!, matchedArtist!);

        return titleMismatch || artistMismatch
            ? new TrackSyncWarning(sourcePath, recordedTitle, matchedTitle,
                recordedArtist, matchedArtist, titleMismatch, artistMismatch)
            : null;
    }

    public static bool MetadataValuesEquivalent(string? left, string? right) =>
        HasComparableValue(left) && HasComparableValue(right)
        && MetadataValuesEqual(left!, right!);

    private static bool HasComparableValue(
        string? value) =>
        !string.IsNullOrWhiteSpace(
            value);

    private static bool MetadataValuesEqual(
        string left,
        string right) =>
        string.Equals(
            NormalizeMetadataValue(
                left),
            NormalizeMetadataValue(
                right),
            StringComparison.Ordinal);

    private static bool ArtistsCompatible(
        string recorded,
        string matched)
    {
        if (MetadataValuesEqual(
                recorded,
                matched))
        {
            return true;
        }

        HashSet<string> recordedArtists =
            SplitArtists(
                recorded);
        HashSet<string> matchedArtists =
            SplitArtists(
                matched);

        if (recordedArtists.Count == 0
            || matchedArtists.Count == 0)
        {
            return false;
        }

        // NetEase frequently credits fewer performers than the local tag.
        // Treat that documented subset as compatible, but not the reverse.
        return matchedArtists.IsSubsetOf(
            recordedArtists);
    }

    private static HashSet<string> SplitArtists(
        string value)
    {
        char[] separators =
        [
            ';', '；',
            '/', '／',
            '・', '·',
            ',', '，',
            '&', '＆',
        ];

        return value
            .Split(
                separators,
                StringSplitOptions
                    .RemoveEmptyEntries
                | StringSplitOptions
                    .TrimEntries)
            .Select(
                NormalizeMetadataValue)
            .Where(
                static part =>
                    part.Length > 0)
            .ToHashSet(
                StringComparer.Ordinal);
    }

    private static string NormalizeMetadataValue(
        string value)
    {
        string normalized =
            value.Normalize(
                NormalizationForm.FormKC);

        lock (ChineseConverterLock)
        {
            normalized =
                SimplifiedChineseConverter
                    .Convert(
                        normalized);
        }

        StringBuilder builder = new();

        foreach (char character
            in normalized)
        {
            if (char.IsLetterOrDigit(
                    character))
            {
                builder.Append(
                    char.ToLowerInvariant(
                        character));
            }
        }

        return builder.ToString();
    }

    private static TrackState BuildPartialState(
        PlanEntry entry,
        StateDocument state)
    {
        FileInfo source = new(entry.SourcePath);
        state.Tracks.TryGetValue(entry.SourcePath, out TrackState? previous);

        entry.ObservedAudio?.CheckSource(source);
        ulong quickHash = QuickFileHash.Compute(entry.SourcePath);
        if (entry.ObservedAudio is not null
            && previous is { QuickHash: not 0 }
            && StateStore.IsSourceStatUnchanged(previous, source)
            && (entry.ChangedSourceHash ?? previous.QuickHash) != quickHash)
            throw new IOException($"Source content changed after scanning: {entry.SourcePath}");
        bool sourceUnchanged =
            previous is not null
            && StateStore.IsSourceVersionUnchanged(
                previous,
                source,
                quickHash);

        bool sameDestination =
            previous?.DestinationPath is not null
            && entry.DestinationPath is not null
            && PathsEqual(previous.DestinationPath, entry.DestinationPath);

        bool canReuseEnrichment =
            sourceUnchanged
            && sameDestination
            && !entry.NeedsAudioCopy;

        long? songId = sourceUnchanged
            ? previous?.NeteaseSongId
            : null;

        RecognitionState recognition = sourceUnchanged
            ? previous?.Recognition ?? RecognitionState.Unknown
            : RecognitionState.Unknown;

        if (songId is not null && recognition == RecognitionState.Unknown)
        {
            recognition = RecognitionState.Matched;
        }

        TrackMetadata metadata = entry.Metadata
            ?? throw new InvalidOperationException(
                "Cannot persist a plan entry without metadata.");

        return new TrackState
        {
            SourcePath = entry.SourcePath,
            SourceSize = source.Length,
            SourceLastWriteUtcTicks = source.LastWriteTimeUtc.Ticks,
            QuickHash = quickHash,
            RecipeVersion = canReuseEnrichment
                ? previous?.RecipeVersion ?? string.Empty
                : string.Empty,
            DestinationPath = entry.DestinationPath,
            DestinationSize = canReuseEnrichment
                ? previous?.DestinationSize
                : null,
            DestinationLastWriteUtcTicks = canReuseEnrichment
                ? previous?.DestinationLastWriteUtcTicks
                : null,
            Recognition = recognition,
            RecognitionCheckedAt = sourceUnchanged
                ? previous?.RecognitionCheckedAt
                : null,
            NeteaseSongId = songId,
            NeteaseTrackName = sourceUnchanged
                ? previous?.NeteaseTrackName
                : null,
            NeteaseTrackArtist = sourceUnchanged
                ? previous?.NeteaseTrackArtist
                : null,
            NeteaseTrackAlbum = sourceUnchanged
                ? previous?.NeteaseTrackAlbum
                : null,
            NeteaseCoverUrl = sourceUnchanged
                ? previous?.NeteaseCoverUrl
                : null,
            NeteaseMatchSuppressed =
                sourceUnchanged
                && previous?.NeteaseMatchSuppressed
                    == true,
            NeteaseMatchConfirmed =
                sourceUnchanged
                && previous?.NeteaseMatchConfirmed
                    == true,
            Lyrics = canReuseEnrichment
                ? previous?.Lyrics ?? LyricsState.Unknown
                : LyricsState.Unknown,
            LyricsCheckedAt = canReuseEnrichment
                ? previous?.LyricsCheckedAt
                : null,
            LyricsFingerprint = canReuseEnrichment
                ? previous?.LyricsFingerprint
                : null,
            MetadataCaptured = true,
            MetadataSchemaVersion =
                TrackMetadata.CurrentSchemaVersion,
            TitleCaptured = true,
            Title = metadata.Title,
            Artist = metadata.Artist,
            AlbumArtist = metadata.AlbumArtist,
            Album = metadata.Album,
            HasEmbeddedArt = metadata.HasEmbeddedArt,
            ProcessedAt = DateTimeOffset.UtcNow,
        };
    }

    private static TrackState CaptureDestinationVersion(
        TrackState state,
        string destinationPath)
    {
        FileInfo destination = new(destinationPath);
        if (!destination.Exists)
        {
            throw new FileNotFoundException(
                "Cannot complete sync state because the destination file is missing.",
                destinationPath);
        }

        return state with
        {
            DestinationSize = destination.Length,
            DestinationLastWriteUtcTicks =
                destination.LastWriteTimeUtc.Ticks,
        };
    }

    private static bool IsWithinRoot(
        string root,
        string path)
    {
        string fullRoot =
            Path.GetFullPath(root)
                .TrimEnd(
                    Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;

        string fullPath =
            Path.GetFullPath(path);

        return fullPath.StartsWith(
            fullRoot,
            OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal);
    }

    private static void RemoveEmptyParents(
        string? directory,
        string root)
    {
        if (string.IsNullOrWhiteSpace(
                directory))
        {
            return;
        }

        string fullRoot =
            Path.GetFullPath(root)
                .TrimEnd(
                    Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar);

        string? current =
            Path.GetFullPath(directory);

        while (!string.IsNullOrWhiteSpace(
                   current)
            && !string.Equals(
                current,
                fullRoot,
                OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal)
            && IsWithinRoot(
                fullRoot,
                current))
        {
            if (Directory.EnumerateFileSystemEntries(
                    current)
                .Any())
            {
                break;
            }

            Directory.Delete(current);
            current =
                Path.GetDirectoryName(
                    current);
        }
    }

    private static bool PathsEqual(string left, string right) =>
        string.Equals(
            Path.GetFullPath(left),
            Path.GetFullPath(right),
            OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal);

    private static bool IsLyricsCacheFresh(
        CachedTrackLyrics cached,
        MusicLoomSettings settings,
        DateTimeOffset now)
    {
        double hours =
            settings.Organizer.Lyrics.RefreshIntervalHours;
        if (!double.IsFinite(hours) || hours <= 0)
        {
            return false;
        }

        TimeSpan ttl = TimeSpan.FromHours(
            Math.Min(hours, 24 * 365 * 10));
        TimeSpan age = now - cached.FetchedAt;
        return age >= TimeSpan.Zero
            && age <= ttl;
    }

    private static string ComputeLyricsFingerprint(
        LrcDocument lyrics)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(lyrics.ToString());
        return Convert.ToHexString(
            SHA256.HashData(bytes)).ToLowerInvariant();
    }
}
