using System.Text.Json.Nodes;
using MusicLoom.Core.Lyrics;
using MusicLoom.LyricsProviders;
using MusicLoom.Netease;

namespace MusicLoom.App;

// Only server-obtained provider objects reach the existing network clients.
// Callers cannot supply arbitrary media URLs, signatures or filesystem paths.
internal sealed record McpCandidate(NeteaseMatchCandidate? Netease, CloudLyricsCandidate? Cloud)
{
    public async Task<LrcDocument?> LyricsAsync(CancellationToken ct)
    {
        if (Netease is not null)
        {
            using NeteaseClient netease = new();
            return await netease.GetLyricsAsync(Netease.TrackId, ct);
        }
        using CloudLyricsClient client = new();
        return await client.GetLyricsAsync(Cloud!, ct);
    }
}

internal sealed class LibraryMcpSearch
{
    private const int Capacity = 300;
    private readonly Dictionary<string, McpCandidate> _recent = new();
    private readonly Queue<string> _arrival = new();

    public McpCandidate Resolve(string id) => _recent.TryGetValue(id, out var candidate) ? candidate
        : throw new McpProblem("Unknown or expired candidate. Repeat search_matches.");

    internal string Remember(McpCandidate candidate)
    {
        // Dictionary slots are reused on removal, so Keys.First() can evict
        // a result from the current search before it reaches the client.
        if (_recent.Count == Capacity) _recent.Remove(_arrival.Dequeue());
        string id = Guid.NewGuid().ToString("N");
        _recent.Add(id, candidate);
        _arrival.Enqueue(id);
        return id;
    }

    public async Task<JsonObject> SearchAsync(string provider, string query, CancellationToken token)
    {
        IEnumerable<McpCandidate> results;
        if (provider == "netease")
        {
            using NeteaseClient netease = new();
            results = (await netease.SearchSongsAsync(query, cancellationToken: token)).Select(s => new McpCandidate(s, null));
        }
        else
        {
            using CloudLyricsClient client = new();
            results = (await client.SearchAsync(LibraryMcpView.Provider(provider), query, token)).Select(s => new McpCandidate(null, s));
        }
        JsonArray items = new();
        foreach (var c in results.Take(30))
        {
            string id = Remember(c);
            items.Add((JsonNode)new JsonObject
            {
                ["candidateId"] = id, ["provider"] = provider,
                ["id"] = c.Netease?.TrackId.ToString() ?? c.Cloud?.Id,
                ["title"] = c.Netease?.Name ?? c.Cloud?.Title, ["artist"] = c.Netease?.Artist ?? c.Cloud?.Artist,
                ["album"] = c.Netease?.Album ?? c.Cloud?.Album, ["durationMs"] = c.Netease?.DurationMs ?? c.Cloud?.DurationMilliseconds,
            });
        }
        return new() { ["items"] = items };
    }
}
