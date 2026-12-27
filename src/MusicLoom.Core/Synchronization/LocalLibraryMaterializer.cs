using System.Collections.Concurrent;
using System.Text;
using MusicLoom.Core.Configuration;
using MusicLoom.Core.Planning;
using MusicLoom.Core.Scanning;

namespace MusicLoom.Core.Synchronization;

public enum LocalMaterializeErrorKind
{
    Track,
    Cover,
    Playlist,
}

public sealed record LocalMaterializeError(
    LocalMaterializeErrorKind Kind,
    string SourcePath,
    string DestinationPath,
    string Message);

public sealed record LocalMaterializeSummary(
    int CopiedTracks,
    int SkippedTracks,
    int CopiedCovers,
    int SkippedCovers,
    int WrittenPlaylists,
    int SkippedPlaylists,
    IReadOnlyList<LocalMaterializeError> Errors,
    int DeletedCovers = 0);

public sealed record LocalMaterializeProgress(
    int Processed,
    int Total,
    string SourcePath,
    string Stage);

public sealed class LocalLibraryMaterializer
{
    public async Task<LocalMaterializeSummary> ApplyAsync(
        MusicLoomSettings settings,
        LibraryPlan plan,
        IProgress<LocalMaterializeProgress>? progress = null,
        int? maxParallelTrackCopies = null,
        CancellationToken cancellationToken = default,
        bool includeAncillary = true)
    {
        cancellationToken.ThrowIfCancellationRequested();
        LibraryPathSafety.Validate(settings);
        string destinationRoot = Path.GetFullPath(settings.Path.DestinationDirectory);
        if (plan.ErrorCount != 0 || OutputConflicts.Find(plan.Entries, settings).Count != 0)
            throw new InvalidDataException("Cannot apply a plan with scan errors or conflicting outputs.");

        foreach (PlanEntry entry in plan.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if ((entry.NeedsAudioCopy || entry.Status is PlanEntryStatus.Modified or PlanEntryStatus.New)
                && entry.DestinationPath is not null)
            {
                LibraryPathSafety.ValidateOutput(destinationRoot, entry.DestinationPath);
                // Validate the whole confirmed plan before touching any output.
                entry.ObservedAudio?.CheckSource(new FileInfo(entry.SourcePath));
                entry.ObservedAudio?.CheckDestination(entry.DestinationPath);
            }
        }

        IReadOnlyList<CoverPlanEntry> covers =
            includeAncillary
                ? plan.Covers
                : [];
        IReadOnlyList<PlaylistPlanEntry> playlists =
            includeAncillary
                ? plan.Playlists
                : [];

        // Preserve compatibility for tests/callers that manually construct a
        // track-only plan. Real scans already contain ancillary work.
        if (includeAncillary && !plan.AncillaryPlanned)
        {
            AncillaryPlan ancillary =
                await AncillaryPlanner.BuildAsync(
                    settings,
                    plan.Entries,
                    cancellationToken);
            covers = ancillary.Covers;
            playlists = ancillary.Playlists;
        }

        PlanEntry[] trackWork =
            plan.Entries
                .Where(static entry =>
                    entry.Status
                        != PlanEntryStatus.Error
                    && entry.DestinationPath
                        is not null
                    && entry.NeedsAudioCopy)
                .ToArray();

        CoverPlanEntry[] coverWork =
            covers
                .Where(static cover =>
                    cover.NeedsWrite)
                .ToArray();

        PlaylistPlanEntry[] playlistWork =
            playlists
                .Where(static playlist =>
                    playlist.NeedsWrite)
                .ToArray();

        foreach (var cover in coverWork)
            LibraryPathSafety.ValidateOutput(destinationRoot, cover.DestinationPath);
        foreach (var playlist in playlistWork)
            LibraryPathSafety.ValidateOutput(destinationRoot, playlist.DestinationPath);
        Directory.CreateDirectory(destinationRoot);

        int totalWork =
            trackWork.Length
            + coverWork.Length
            + playlistWork.Length;

        int completedWork = 0;
        int copiedTracks = 0;
        int skippedTracks = 0;
        int copiedCovers = 0;
        int deletedCovers = 0;
        int skippedCovers =
            covers.Count
            - coverWork.Length;
        int writtenPlaylists = 0;
        int skippedPlaylists =
            playlists.Count
            - playlistWork.Length;

        ConcurrentBag<LocalMaterializeError>
            errors = [];

        int degree =
            maxParallelTrackCopies
            ?? Math.Clamp(
                Environment.ProcessorCount,
                4,
                8);

        ParallelOptions options = new()
        {
            CancellationToken =
                cancellationToken,
            MaxDegreeOfParallelism =
                degree,
        };

        await Parallel.ForEachAsync(
            trackWork,
            options,
            async (entry, token) =>
            {
                token.ThrowIfCancellationRequested();

                try
                {
                    string destination =
                        entry.DestinationPath
                        ?? throw new InvalidOperationException(
                            "Track copy is missing a destination path.");

                    string? destinationDirectory =
                        Path.GetDirectoryName(
                            destination);

                    if (!string.IsNullOrEmpty(
                            destinationDirectory))
                    {
                        Directory.CreateDirectory(
                            destinationDirectory);
                    }

                    // A changed quick hash can invalidate equal size + mtime.
                    // Only a full byte comparison can veto a planned copy.
                    if (FilesAreIdentical(entry.SourcePath, destination)
                        && await FileContent.EqualsAsync(entry.SourcePath, destination, token))
                    {
                        Interlocked.Increment(
                            ref skippedTracks);
                    }
                    else
                    {
                        await AtomicCopyWithTimesAsync(
                            entry.SourcePath,
                            destination,
                            token,
                            entry.ObservedAudio);

                        Interlocked.Increment(
                            ref copiedTracks);
                    }
                }
                catch (Exception exception)
                    when (exception
                        is not OperationCanceledException)
                {
                    errors.Add(
                        new LocalMaterializeError(
                            LocalMaterializeErrorKind.Track,
                            entry.SourcePath,
                            entry.DestinationPath
                                ?? string.Empty,
                            exception.Message));
                }
                finally
                {
                    int processed =
                        Interlocked.Increment(
                            ref completedWork);

                    progress?.Report(
                        new LocalMaterializeProgress(
                            processed,
                            totalWork,
                            entry.SourcePath,
                            "copy-audio"));
                }

            });

        foreach (CoverPlanEntry cover
            in coverWork)
        {
            cancellationToken
                .ThrowIfCancellationRequested();

            try
            {
                if (cover.DeleteDestination)
                {
                    // Revalidate after confirmation in case another program
                    // replaced the cover while the plan was on screen.
                    if (MusicBeeArtworkResolver.IsCoverReplica(cover.DestinationPath)
                        && AlbumArtLocator.FilesHaveSameContent(cover.SourcePath, cover.DestinationPath))
                    {
                        File.Delete(
                            cover.DestinationPath);
                        deletedCovers++;
                    }
                    else
                    {
                        skippedCovers++;
                    }
                }
                else if (FilesAreIdentical(
                        cover.SourcePath,
                        cover.DestinationPath))
                {
                    skippedCovers++;
                }
                else
                {
                    string? directory =
                        Path.GetDirectoryName(
                            cover.DestinationPath);

                    if (!string.IsNullOrEmpty(
                            directory))
                    {
                        Directory.CreateDirectory(
                            directory);
                    }

                    await AtomicCopyWithTimesAsync(
                        cover.SourcePath,
                        cover.DestinationPath,
                        cancellationToken);

                    copiedCovers++;
                }
            }
            catch (Exception exception)
                when (exception
                    is not OperationCanceledException)
            {
                errors.Add(
                    new LocalMaterializeError(
                        LocalMaterializeErrorKind.Cover,
                        cover.SourcePath,
                        cover.DestinationPath,
                        exception.Message));
            }
            finally
            {
                int processed =
                    Interlocked.Increment(
                        ref completedWork);

                progress?.Report(
                    new LocalMaterializeProgress(
                        processed,
                        totalWork,
                        cover.SourcePath,
                        cover.DeleteDestination
                            ? "delete-cover"
                            : "copy-cover"));
            }
        }

        foreach (PlaylistPlanEntry playlist
            in playlistWork)
        {
            cancellationToken
                .ThrowIfCancellationRequested();

            try
            {
                if (await PlaylistMatchesAsync(
                        playlist,
                        cancellationToken))
                {
                    skippedPlaylists++;
                }
                else
                {
                    string? directory =
                        Path.GetDirectoryName(
                            playlist.DestinationPath);

                    if (!string.IsNullOrEmpty(
                            directory))
                    {
                        Directory.CreateDirectory(
                            directory);
                    }

                    await AtomicWriteTextAsync(
                        playlist.DestinationPath,
                        playlist.Content,
                        cancellationToken);

                    writtenPlaylists++;
                }
            }
            catch (Exception exception)
                when (exception
                    is not OperationCanceledException)
            {
                errors.Add(
                    new LocalMaterializeError(
                        LocalMaterializeErrorKind.Playlist,
                        playlist.SourcePath,
                        playlist.DestinationPath,
                        exception.Message));
            }
            finally
            {
                int processed =
                    Interlocked.Increment(
                        ref completedWork);

                progress?.Report(
                    new LocalMaterializeProgress(
                        processed,
                        totalWork,
                        playlist.SourcePath,
                        "write-playlist"));
            }
        }

        return new LocalMaterializeSummary(
            copiedTracks,
            skippedTracks,
            copiedCovers,
            skippedCovers,
            writtenPlaylists,
            skippedPlaylists,
            errors.ToArray(),
            deletedCovers);
    }

    private static async Task<bool> PlaylistMatchesAsync(
        PlaylistPlanEntry playlist,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(playlist.DestinationPath))
        {
            return false;
        }

        string existing = await File.ReadAllTextAsync(
            playlist.DestinationPath,
            Encoding.UTF8,
            cancellationToken);

        return string.Equals(
            existing,
            playlist.Content,
            StringComparison.Ordinal);
    }

    private static bool FilesAreIdentical(
        string sourcePath,
        string destinationPath)
    {
        if (!File.Exists(destinationPath))
        {
            return false;
        }

        FileInfo source = new(sourcePath);
        FileInfo destination = new(destinationPath);
        return source.Length == destination.Length
            && source.LastWriteTimeUtc.Ticks
                == destination.LastWriteTimeUtc.Ticks;
    }

    internal static Task EnsurePrivateAudioAsync(
        string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Copy the current target (including its existing tags) to a sibling
        // and replace only this name, leaving all other links untouched.
        return File.Exists(path) && !AudioFileLinks.IsSingleLink(path)
            ? AtomicCopyWithTimesAsync(path, path, cancellationToken)
            : Task.CompletedTask;
    }

    private static async Task AtomicCopyWithTimesAsync(
        string sourcePath,
        string destinationPath,
        CancellationToken cancellationToken,
        AudioObservation? observedAudio = null)
    {
        FileInfo source = new(sourcePath);
        string temporaryPath =
            CreateSiblingTemporaryPath(
                destinationPath);

        try
        {
            FileStreamOptions readOptions =
                new()
                {
                    Mode = FileMode.Open,
                    Access = FileAccess.Read,
                    Share = FileShare.Read,
                    Options =
                        FileOptions.Asynchronous
                        | FileOptions.SequentialScan,
                    BufferSize = 1,
                };

            FileStreamOptions writeOptions =
                new()
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    Options =
                        FileOptions.Asynchronous
                        | FileOptions.SequentialScan,
                    BufferSize = 1,
                    PreallocationSize =
                        source.Length,
                };

            await using (
                FileStream input =
                    new(
                        sourcePath,
                        readOptions))
            await using (
                FileStream output =
                    new(
                        temporaryPath,
                        writeOptions))
            {
                await input.CopyToAsync(
                    output,
                    1024 * 1024,
                    cancellationToken);
                await output.FlushAsync(
                    cancellationToken);
            }

            File.SetLastWriteTimeUtc(
                temporaryPath,
                source.LastWriteTimeUtc);
            File.SetLastAccessTimeUtc(
                temporaryPath,
                source.LastAccessTimeUtc);

            cancellationToken.ThrowIfCancellationRequested();
            observedAudio?.CheckSource(new FileInfo(sourcePath));
            observedAudio?.CheckDestination(destinationPath);
            File.Move(
                temporaryPath,
                destinationPath,
                overwrite: observedAudio is not { DestinationLength: null });
        }
        finally
        {
            TryDelete(temporaryPath);
        }
    }

    private static async Task AtomicWriteTextAsync(
        string destinationPath,
        string content,
        CancellationToken cancellationToken)
    {
        string temporaryPath =
            CreateSiblingTemporaryPath(
                destinationPath);

        try
        {
            await File.WriteAllTextAsync(
                temporaryPath,
                content,
                new UTF8Encoding(
                    encoderShouldEmitUTF8Identifier: false),
                cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(
                temporaryPath,
                destinationPath,
                overwrite: true);
        }
        finally
        {
            TryDelete(temporaryPath);
        }
    }

    private static string CreateSiblingTemporaryPath(
        string destinationPath)
    {
        string? directory =
            Path.GetDirectoryName(destinationPath);
        string fileName =
            Path.GetFileName(destinationPath);

        return Path.Combine(
            directory ?? string.Empty,
            $".{fileName}.musicloom-{Guid.NewGuid():N}.tmp");
    }

    private static void TryDelete(string path)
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
            // Never let cleanup hide the operation that actually failed.
        }
    }
}
