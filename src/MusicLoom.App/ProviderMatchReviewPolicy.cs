using MusicLoom.Core.Lyrics;
using MusicLoom.Core.Scanning;
using MusicLoom.Core.Synchronization;
using MusicLoom.LyricsProviders;

namespace MusicLoom.App;

/// <summary>
/// A provider auto-match is not a human confirmation. Just like NetEase,
/// an unconfirmed match requires review only when its metadata is suspect.
/// The persisted Confirmed flag remains explicit user intent, not a guessed
/// approval; old databases are reclassified without changing any rows.
/// </summary>
internal static class ProviderMatchReviewPolicy
{
    // A scan replaces the initial auto-provider signature with a file
    // signature. Origin remains authoritative across rescans and restarts.
    internal static CloudLyricsSource? AutomaticProvider(LibraryLyricsOrigin origin) => origin switch
    {
        LibraryLyricsOrigin.AutoQq => CloudLyricsSource.QqMusic,
        LibraryLyricsOrigin.AutoKugou => CloudLyricsSource.KugouMusic,
        LibraryLyricsOrigin.AutoMigu => CloudLyricsSource.MiguMusic,
        _ => null,
    };

    internal static bool OwnsLyrics(LibraryLyricsRecord canonical, CloudLyricsSource provider)
    {
        if (AutomaticProvider(canonical.Origin) is { } automatic) return automatic == provider;
        string prefix = CloudLyricsSourceNames.Slug(provider) + ":";
        return canonical.SourceSignature.StartsWith("manual-" + prefix, StringComparison.OrdinalIgnoreCase)
            || canonical.SourceSignature.StartsWith("auto-" + prefix, StringComparison.OrdinalIgnoreCase);
    }

    internal static async Task<Func<PlanEntry, LibraryLyricsOrigin, TrackSyncWarning?>> LoadOutputReviewAsync(
        string database, CancellationToken cancellationToken)
    {
        var snapshot = await new SqliteProviderMatchStore(database).LoadSnapshotAsync(cancellationToken);
        return (entry, origin) =>
        {
            if (AutomaticProvider(origin) is not { } provider
                || !snapshot.TryGetValue(entry.SourcePath, out var matches)
                || !matches.TryGetValue(provider, out var match)
                || (!match.Suppressed && !NeedsReview(entry, match)))
                return null;

            return new TrackSyncWarning(entry.SourcePath, entry.Metadata?.Title, match.Candidate?.Title,
                entry.Metadata?.Artist, match.Candidate?.Artist, false, false) { AutomaticOrigin = origin };
        };
    }

    internal static bool NeedsReview(PlanEntry? local, StoredProviderMatch? match)
    {
        if (match?.IsMatched != true || match.Confirmed)
            return false;

        CloudLyricsCandidate candidate = match.Candidate!;
        if (local?.Metadata is null
            || string.IsNullOrWhiteSpace(candidate.Title)
            || string.IsNullOrWhiteSpace(candidate.Artist))
            return true;

        // Reuse exactly the NetEase title/artist normalization/compatibility
        // logic, including Chinese normalization and artist credit subsets.
        string recordedArtist = string.IsNullOrWhiteSpace(local.Metadata.Artist)
            ? local.Metadata.AlbumArtist ?? string.Empty
            : local.Metadata.Artist;
        TrackSyncWarning? mismatch = SyncExecutor.DetectMetadataWarning(
            local.SourcePath, local.Metadata.Title, recordedArtist,
            candidate.Title, candidate.Artist);
        if (mismatch is not null)
            return true;

        // A different release (e.g. Live/Remix vs studio) can carry
        // matching titles and artists but different lyrics. Only compare
        // when both records actually provide an album.
        return !string.IsNullOrWhiteSpace(local.Metadata.Album)
            && !string.IsNullOrWhiteSpace(candidate.Album)
            && !SyncExecutor.MetadataValuesEquivalent(
                local.Metadata.Album, candidate.Album);
    }

    internal static bool AnyNeedsReview(
        PlanEntry local,
        IReadOnlyDictionary<CloudLyricsSource, StoredProviderMatch>? matches) =>
        matches is not null && matches.Values.Any(match =>
            NeedsReview(local, match));

    internal static bool IsReady(
        PlanEntry local, StoredProviderMatch? match) =>
        match?.IsMatched == true && !NeedsReview(local, match);
}
