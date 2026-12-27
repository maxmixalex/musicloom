using System.Text;
using MusicLoom.Core.Configuration;
using MusicLoom.Core.Scanning;

namespace MusicLoom.Core.Planning;

public sealed record AncillaryPlan(
    IReadOnlyList<CoverPlanEntry> Covers,
    IReadOnlyList<PlaylistPlanEntry> Playlists);

public static class AncillaryPlanner
{
    public static async Task<AncillaryPlan> BuildAsync(
        MusicLoomSettings settings,
        IReadOnlyList<PlanEntry> entries,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(entries);

        string destinationRoot = Path.GetFullPath(
            settings.Path.DestinationDirectory);

        MusicBeeArtworkPreferences artworkPreferences =
            MusicBeeArtworkPreferences.Load(
                settings.Path.SourcePlaylistDirectory,
                settings.Path.SourceDirectory);
        List<CoverPlanEntry> covers = BuildCovers(
            entries, destinationRoot, artworkPreferences, cancellationToken);

        List<PlaylistPlanEntry> playlists = await BuildPlaylistsAsync(
            settings,
            entries,
            destinationRoot,
            cancellationToken);

        return new AncillaryPlan(covers, playlists);
    }

    private static List<CoverPlanEntry> BuildCovers(
        IReadOnlyList<PlanEntry> entries,
        string destinationRoot,
        MusicBeeArtworkPreferences artworkPreferences,
        CancellationToken cancellationToken)
    {
        List<CoverPlanEntry> covers = [];
        // Many albums can share one flat MusicBee folder. Scope the listing
        // to this plan only, so the next scan sees artwork changes.
        Dictionary<string, IReadOnlyList<string>> imagesByDirectory = new(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        foreach (IGrouping<string, PlanEntry> group in entries
            .Where(static entry =>
                entry.Status != PlanEntryStatus.Error
                && entry.DestinationPath is not null
                && entry.Metadata is not null)
            .GroupBy(
                static entry =>
                    Path.GetDirectoryName(entry.DestinationPath!)
                    ?? string.Empty,
                StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string albumDirectory = group.Key;
            if (PathsEqual(albumDirectory, destinationRoot))
            {
                continue;
            }

            PlanEntry first = group.First();
            TrackMetadata metadata = first.Metadata!;
            string sourceDirectory =
                Path.GetDirectoryName(first.SourcePath)
                ?? string.Empty;
            if (!imagesByDirectory.TryGetValue(sourceDirectory, out var images))
            {
                images = MusicBeeArtworkResolver.ListImages(sourceDirectory, artworkPreferences);
                imagesByDirectory.Add(sourceDirectory, images);
            }

            string? cover = null;
            foreach (MusicBeeArtworkCandidate candidate in
                MusicBeeArtworkResolver.Enumerate(
                    first.SourcePath, metadata, artworkPreferences, images))
            {
                if (candidate.IsEmbedded)
                {
                    // A destination album folder may hold both tracks
                    // with and without embedded artwork. Only omit its
                    // shared sidecar when EVERY track has embedded art;
                    // otherwise the untagged tracks still need MusicBee's
                    // next-ranked external candidate.
                    if (group.All(static track =>
                        track.Metadata?.HasEmbeddedArt == true))
                    {
                        break;
                    }
                    continue;
                }
                cover = candidate.Path;
                break;
            }
            if (cover is null)
            {
                AddStaleWmpCoverCleanup(
                    covers,
                    sourceDirectory,
                    images,
                    albumDirectory,
                    metadata.HasEmbeddedArt,
                    albumMissing:
                        string.IsNullOrWhiteSpace(
                            metadata.Album));
                continue;
            }

            string destinationCover = Path.Combine(
                albumDirectory,
                "Cover" + Path.GetExtension(cover));

            covers.Add(new CoverPlanEntry(
                cover,
                destinationCover,
                NeedsWrite: !FilesAreIdentical(
                    cover,
                    destinationCover)));
        }

        return covers;
    }

    private static void AddStaleWmpCoverCleanup(
        List<CoverPlanEntry> covers,
        string sourceDirectory,
        IReadOnlyList<string> images,
        string albumDirectory,
        bool embeddedArtPresent,
        bool albumMissing)
    {
        if (images.Count == 0 || !Directory.Exists(albumDirectory)) return;

        string? folderCache = images.FirstOrDefault(path =>
            string.Equals(Path.GetFileNameWithoutExtension(path), "Folder", StringComparison.OrdinalIgnoreCase)
            && PathsEqual(Path.GetDirectoryName(path)!, sourceDirectory));

        if (folderCache is null
            || !AlbumArtLocator
                .IsLikelyWindowsMediaPlayerFolderCache(
                    sourceDirectory,
                    folderCache,
                    embeddedArtPresent,
                    albumMissing))
        {
            return;
        }

        foreach (string destinationCover
            in Directory.EnumerateFiles(
                albumDirectory,
                "Cover.*",
                SearchOption.TopDirectoryOnly))
        {
            // Only Cover.<image extension> can be a generated replica.
            // Size and timestamps alone never authorize deletion.
            if (!MusicBeeArtworkResolver.IsCoverReplica(destinationCover)
                || !AlbumArtLocator.FilesHaveSameContent(folderCache, destinationCover))
            {
                continue;
            }

            covers.Add(
                new CoverPlanEntry(
                    folderCache,
                    destinationCover,
                    NeedsWrite: true,
                    DeleteDestination: true));
        }
    }

    private static async Task<List<PlaylistPlanEntry>>
        BuildPlaylistsAsync(
            MusicLoomSettings settings,
            IReadOnlyList<PlanEntry> entries,
            string destinationRoot,
            CancellationToken cancellationToken)
    {
        List<PlaylistPlanEntry> playlists = [];
        string sourcePlaylistDirectory =
            settings.Path.SourcePlaylistDirectory;

        if (string.IsNullOrWhiteSpace(sourcePlaylistDirectory)
            || !Directory.Exists(sourcePlaylistDirectory))
        {
            return playlists;
        }

        Dictionary<string, string> pathMapping =
            new(StringComparer.OrdinalIgnoreCase);

        foreach (PlanEntry entry in entries)
        {
            if (entry.Status == PlanEntryStatus.Error
                || entry.DestinationPath is null)
            {
                continue;
            }

            pathMapping[entry.SourcePath] = entry.DestinationPath;
        }

        foreach (string playlistPath in Directory.EnumerateFiles(
            sourcePlaylistDirectory,
            "*.m3u",
            SearchOption.TopDirectoryOnly))
        {
            cancellationToken.ThrowIfCancellationRequested();

            string[] sourceLines = await File.ReadAllLinesAsync(
                playlistPath,
                Encoding.UTF8,
                cancellationToken);
            IReadOnlyList<string> parsed =
                PlaylistMapper.ParseM3u(sourceLines);
            IReadOnlyList<string> mapped = PlaylistMapper.Map(
                PlaylistMapper.ResolvePaths(parsed, Path.GetDirectoryName(Path.GetFullPath(playlistPath))!),
                pathMapping,
                destinationRoot,
                settings.Path.DestinationPlaylistBase);

            string outputPath = Path.Combine(
                destinationRoot,
                Path.GetFileNameWithoutExtension(playlistPath)
                + ".txt");
            string output = string.Join("\n", mapped);

            bool needsWrite = true;
            if (File.Exists(outputPath))
            {
                string existing = await File.ReadAllTextAsync(
                    outputPath,
                    Encoding.UTF8,
                    cancellationToken);
                needsWrite = !string.Equals(
                    existing,
                    output,
                    StringComparison.Ordinal);
            }

            playlists.Add(new PlaylistPlanEntry(
                playlistPath,
                outputPath,
                output,
                needsWrite));
        }

        return playlists;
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

    private static bool PathsEqual(string left, string right)
    {
        return string.Equals(
            Path.GetFullPath(left).TrimEnd(
                Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar),
            Path.GetFullPath(right).TrimEnd(
                Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar),
            OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal);
    }
}
