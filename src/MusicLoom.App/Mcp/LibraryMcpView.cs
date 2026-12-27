using System.Text.Json.Nodes;
using MusicLoom.Core.Scanning;
using MusicLoom.Core.State;
using MusicLoom.Core.Synchronization;
using MusicLoom.LyricsProviders;

namespace MusicLoom.App;

internal sealed record McpTrack(PlanEntry Entry, string Kind, string RelativePath, TrackState? State,
    LibraryLyricsHeader? Lyrics, IReadOnlyDictionary<CloudLyricsSource, StoredProviderMatch>? Matches);

internal sealed record McpPlaylist(string Name, bool Ready, int[] Tracks);

// The UI produces one snapshot of immutable records. Filtering and JSON
// materialization can then run off the dispatcher without touching a ListView.
internal sealed record LibraryMcpView(string ViewId, McpTrack[] Tracks, McpPlaylist[] Playlists,
    LibraryPlan? Plan, bool IndexReady)
{
    public static int Resolve(string view, string id, int count, char kind = 't')
    {
        string prefix = view + "-" + kind;
        if (!id.StartsWith(prefix, StringComparison.Ordinal)
            || !int.TryParse(id.AsSpan(prefix.Length), out int index) || index < 0 || index >= count
            || id != prefix + index)
            throw new McpProblem("Unknown or expired ID. List the current library again.");
        return index;
    }

    public static CloudLyricsSource Provider(string name) => name switch
    {
        "qq" => CloudLyricsSource.QqMusic, "kugou" => CloudLyricsSource.KugouMusic,
        "migu" => CloudLyricsSource.MiguMusic, _ => throw new McpProblem("Unknown provider."),
    };

    internal static string Slug(CloudLyricsSource source) => source switch
    {
        CloudLyricsSource.QqMusic => "qq", CloudLyricsSource.KugouMusic => "kugou",
        CloudLyricsSource.MiguMusic => "migu", _ => throw new McpProblem("Unknown provider."),
    };

    private static bool Incomplete(McpTrack t) => t.Entry.Metadata is not { } m
        || string.IsNullOrWhiteSpace(m.Title) || string.IsNullOrWhiteSpace(m.Artist)
        || string.IsNullOrWhiteSpace(m.Album);
    private static bool NoMatch(McpTrack t) =>
        t.State?.NeteaseSongId is null && t.Matches?.Values.Any(x => x.IsMatched) != true;

    public JsonObject Query(McpCall call)
    {
        JsonObject output = new() { ["viewId"] = ViewId, ["indexReady"] = IndexReady, ["hasScan"] = Plan is not null };
        int offset = call.Number("offset"), limit = call.Number("limit", 30);
        switch (call.Name)
        {
            case "library_summary":
                JsonObject counts = new();
                foreach (var group in Tracks.GroupBy(t => t.Kind)) counts[group.Key] = group.Count();
                output["tracks"] = Tracks.Length;
                output["playlists"] = Playlists.Length;
                output["statuses"] = counts;
                output["missingLyrics"] = IndexReady ? Tracks.Count(t => t.Lyrics?.HasLyrics != true) : null;
                output["incompleteTags"] = Tracks.Count(Incomplete);
                output["withoutMatch"] = IndexReady ? Tracks.Count(NoMatch) : null;
                break;
            case "sync_preview":
                if (Plan is null) throw new McpProblem("Run scan_library first. Cached rows are not a sync plan.");
                output["copyAudio"] = Plan.AudioCopyCount;
                output["enrichmentOnly"] = Plan.EnrichmentOnlyCount;
                output["covers"] = Plan.CoverWriteCount;
                output["playlists"] = Plan.PlaylistWriteCount;
                output["errors"] = Plan.ErrorCount;
                break;
            case "list_playlists":
                Page(output, Enumerable.Range(0, Playlists.Length).ToArray(), offset, limit, i => new()
                {
                    ["id"] = ViewId + "-p" + i, ["name"] = Playlists[i].Name,
                    ["ready"] = Playlists[i].Ready, ["tracks"] = Playlists[i].Tracks.Length,
                });
                break;
            case "get_tracks":
                JsonArray rows = new();
                foreach (string id in call.Tracks) rows.Add((JsonNode)Track(Resolve(ViewId, id, Tracks.Length), true));
                output["tracks"] = rows;
                break;
            case "list_tracks":
                string query = call.Text("query").Trim(), status = call.Text("status"), issue = call.Text("issue");
                if (!IndexReady && (issue is "missing_lyrics" or "no_match" || status == "warning"))
                    throw new McpProblem("The provider and lyrics index is refreshing. Retry when indexReady is true.");
                IEnumerable<int> source = call.Text("playlistId") is { Length: > 0 } pid
                    ? Playlists[Resolve(ViewId, pid, Playlists.Length, 'p')].Tracks : Enumerable.Range(0, Tracks.Length);
                var duplicates = issue == "duplicate_title_artist" ? Tracks
                    .Where(t => !string.IsNullOrWhiteSpace(t.Entry.Metadata?.Title) && !string.IsNullOrWhiteSpace(t.Entry.Metadata.Artist))
                    .GroupBy(Key).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet() : null;
                var indices = source.Where(i =>
                {
                    var t = Tracks[i];
                    var m = t.Entry.Metadata;
                    bool Matches(string? s) => s?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;
                    return (status.Length == 0 || t.Kind == status)
                        && (query.Length == 0 || Matches(t.RelativePath) || Matches(m?.Title)
                            || Matches(m?.Artist) || Matches(m?.Album) || Matches(m?.AlbumArtist))
                        && issue switch
                        {
                            "missing_lyrics" => t.Lyrics?.HasLyrics != true,
                            "incomplete_tags" => Incomplete(t),
                            "no_match" => NoMatch(t),
                            "duplicate_title_artist" => duplicates!.Contains(Key(t)),
                            _ => true,
                        };
                }).ToArray();
                Page(output, indices, offset, limit, i => Track(i, false));
                break;
            default: throw new McpProblem("Unknown query.");
        }
        return output;
    }

    private static (string?, string?) Key(McpTrack row) =>
        (row.Entry.Metadata?.Title?.Trim().ToUpperInvariant(), row.Entry.Metadata?.Artist?.Trim().ToUpperInvariant());

    private static void Page(JsonObject output, int[] indices, int offset, int limit, Func<int, JsonObject> get)
    {
        JsonArray items = new();
        foreach (int index in indices.Skip(offset).Take(limit)) items.Add((JsonNode)get(index));
        output["items"] = items;
        output["total"] = indices.Length;
        output["nextOffset"] = offset < indices.Length - items.Count ? offset + items.Count : null;
    }

    private JsonObject Track(int index, bool details)
    {
        var row = Tracks[index];
        var entry = row.Entry;
        var metadata = entry.Metadata;
        var state = row.State;
        JsonObject item = new()
        {
            ["id"] = ViewId + "-t" + index, ["file"] = row.RelativePath,
            ["title"] = metadata?.Title, ["artist"] = metadata?.Artist, ["album"] = metadata?.Album,
            ["status"] = row.Kind, ["hasLyrics"] = IndexReady ? row.Lyrics?.HasLyrics == true : null,
            ["lyricsOrigin"] = IndexReady ? row.Lyrics?.Origin.ToString() : null,
        };
        if (!details && row.Kind != "warning") return item;
        item["albumArtist"] = metadata?.AlbumArtist;
        item["embeddedArtwork"] = metadata?.HasEmbeddedArt;
        item["needsAudioCopy"] = entry.NeedsAudioCopy;
        item["detail"] = entry.Detail;
        item["destination"] = entry.DestinationPath;
        JsonObject matches = new();
        if (state is not null)
        {
            var warning = SyncExecutor.DetectMatchWarning(entry, state);
            matches["netease"] = new JsonObject
            {
                ["id"] = state.NeteaseSongId?.ToString(), ["title"] = state.NeteaseTrackName,
                ["artist"] = state.NeteaseTrackArtist, ["album"] = state.NeteaseTrackAlbum,
                ["suppressed"] = state.NeteaseMatchSuppressed, ["confirmed"] = state.NeteaseMatchConfirmed,
                ["needsReview"] = warning is not null, ["titleMismatch"] = warning?.TitleMismatch,
                ["artistMismatch"] = warning?.ArtistMismatch,
            };
        }
        if (row.Matches is not null && IndexReady)
            foreach (var (provider, match) in row.Matches)
            {
                if (provider is not (CloudLyricsSource.QqMusic or CloudLyricsSource.KugouMusic or CloudLyricsSource.MiguMusic)) continue;
                matches[Slug(provider)] = new JsonObject
                {
                    ["id"] = match.Candidate?.Id, ["title"] = match.Candidate?.Title,
                    ["artist"] = match.Candidate?.Artist, ["album"] = match.Candidate?.Album,
                    ["suppressed"] = match.Suppressed, ["confirmed"] = match.Confirmed,
                    ["needsReview"] = ProviderMatchReviewPolicy.NeedsReview(entry, match),
                };
            }
        item["matches"] = matches;
        return item;
    }
}
