using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using MusicLoom.App;
using MusicLoom.LyricsProviders;
using MusicLoom.Core.Configuration;
using MusicLoom.Core.Planning;
using MusicLoom.Core.Scanning;
using MusicLoom.Core.State;

internal static class McpAndArtworkRegression
{
    public static void Transport() => TransportAsync().GetAwaiter().GetResult();
    public static void Queries() => QueriesAsync().GetAwaiter().GetResult();
    public static void Covers() => CoversAsync().GetAwaiter().GetResult();

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private static async Task TransportAsync()
    {
        string token = Guid.NewGuid().ToString("N");
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        int calls = 0;
        var tools = new LibraryMcpTools((call, ct) =>
        {
            calls++;
            return Task.FromResult<JsonObject>(new() { ["tool"] = call.Name });
        });
        using var server = new LibraryMcpServer(token, tools, _ => { }, port);
        Check(server.Endpoint.Host == "localhost" && server.Endpoint.IsLoopback,
            "Use the non-elevated HTTP.sys localhost namespace.");
        using HttpClient client = new(new HttpClientHandler { UseProxy = false });
        client.Timeout = TimeSpan.FromSeconds(8);

        async Task<JsonNode?> Post(string json, int expected = 200, string? credential = null, string? origin = null,
            string? version = null, string? method = null)
        {
            using HttpRequestMessage request = new(HttpMethod.Post, server.Endpoint);
            if (credential != "") request.Headers.Authorization = new("Bearer", credential ?? token);
            if (origin is not null) request.Headers.Add("Origin", origin);
            if (version is not null) request.Headers.Add("MCP-Protocol-Version", version);
            if (method is not null) request.Headers.Add("Mcp-Method", method);
            request.Headers.Add("Accept", "application/json, text/event-stream");
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            using var result = await client.SendAsync(request);
            string text = await result.Content.ReadAsStringAsync();
            Check((int)result.StatusCode == expected, $"HTTP {result.StatusCode}, expected {expected}");
            return text.Length == 0 ? null : JsonNode.Parse(text);
        }

        const string list = """{"jsonrpc":"2.0","id":"a","method":"tools/list"}""";
        await Post(list, 401, "");
        await Post(list, 401, "wrong");
        await Post(list, 403, origin: "https://invalid.example");
        await Post("[", 400);
        await Post("[]", 400);
        await Post(list, 400, version: "2030-01-01");
        await Post(new string('X', 1048577), 413);
        var init = await Post("""{"jsonrpc":"2.0","id":0,"method":"initialize","params":{"protocolVersion":"2025-06-18","clientInfo":{"name":"client","version":"1"},"capabilities":{}}}""");
        Check(init?["result"]?["protocolVersion"]?.ToString() == "2025-06-18", "Version negotiation");
        await Post("""{"jsonrpc":"2.0","method":"notifications/initialized"}""", 202);
        var discovery = await Post(list);
        var catalogue = discovery!["result"]!["tools"]!.AsArray();
        Check(catalogue.Count == 26 && catalogue.Select(t => t!["name"]!.ToString()).Distinct().Count() == catalogue.Count,
            "Missing or duplicate tool permission");
        foreach (var tool in catalogue)
        {
            if (tool!["name"]!.ToString() is "sync_library" or "clear_database" or "clear_lyrics")
                Check(!tool["annotations"]!["readOnlyHint"]!.GetValue<bool>() &&
                    tool["annotations"]!["destructiveHint"]!.GetValue<bool>(), "Missing write annotation");
        }
        const string discover = """{"jsonrpc":"2.0","id":1,"method":"server/discover","params":{"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientInfo":{"name":"test","version":"1"},"io.modelcontextprotocol/clientCapabilities":{}}}}""";
        await Post(discover, 400, version: "2026-07-28", method: "tools/call");
        var modern = await Post(discover, version: "2026-07-28", method: "server/discover");
        Check(modern?["result"]?["resultType"]?.ToString() == "complete", "Missing modern results");
        const string call = """{"jsonrpc":"2.0","id":"z","method":"tools/call","params":{"name":"library_summary","arguments":{}}}""";
        var invalid = await Post(call.Replace("library_summary", "clear_database"));
        Check(invalid?["result"]?["isError"]?.GetValue<bool>() == true && calls == 0, "Missing destructive guard");
        await Post(call.Replace("{}", """{"path":"test"}"""));
        Check(calls == 0, "Unexpected path was accepted");
        var result = await Post(call);
        Check(calls == 1 && result?["result"]?["structuredContent"]?["tool"]?.ToString() == "library_summary",
            "Tool didn't execute");
        using HttpRequestMessage get = new(HttpMethod.Get, server.Endpoint);
        get.Headers.Authorization = new("Bearer", token);
        using var response = await client.SendAsync(get);
        Check(response.StatusCode == HttpStatusCode.MethodNotAllowed, "GET must not open an SSE session");
        server.Dispose();
        using var restarted = new LibraryMcpServer(Guid.NewGuid().ToString("N"), tools, _ => { }, port);
        await Post(list, 401);
    }

    public static void CandidateExpiry()
    {
        var search = new LibraryMcpSearch();
        var ids = Enumerable.Range(0, 630).Select(i => search.Remember(new(null,
            new CloudLyricsCandidate(CloudLyricsSource.QqMusic, i.ToString(), "Track", "Artist", "Album", 1000)))).ToArray();
        for (int i = 0; i < ids.Length - 300; i++)
        {
            try { search.Resolve(ids[i]); throw new InvalidOperationException($"Candidate {i} did not expire."); }
            catch (McpProblem) { }
        }
        for (int i = ids.Length - 300; i < ids.Length; i++)
            Check(search.Resolve(ids[i]).Cloud?.Id == i.ToString(), $"Lost recent candidate {i}");
    }

    private static async Task QueriesAsync()
    {
        var temp = Directory.CreateTempSubdirectory("ml-mcp-");
        try
        {
            string path = Path.Combine(temp.FullName, "config.toml");
            var settings = await TomlSettingsStore.LoadAsync(path);
            Check(!settings.Ui.McpEnabled, "MCP must default to disabled.");
            await TomlSettingsStore.SaveAsync(path, settings with { Ui = settings.Ui with { McpEnabled = true } });
            Check((await TomlSettingsStore.LoadAsync(path)).Ui.McpEnabled, "MCP toggle not persisted.");
            var track = new PlanEntry("song1.mp3", "song1-out.mp3", PlanEntryStatus.Modified, new("Artist", null, "Album", true, "第一首"));
            var second = track with { SourcePath = "song2.mp3", Metadata = new(null, null, null, false) };
            var view = new LibraryMcpView("v", [
                new(track, "warning", track.SourcePath, new TrackState { SourcePath = track.SourcePath,
                    NeteaseSongId = 33, NeteaseTrackName = "Other", NeteaseTrackArtist = "Different" }, null, null),
                new(second, "pending", second.SourcePath, null, null, null),
            ], [new("list", false, [1, 0, 1])], new LibraryPlan([track, second]), true);
            var warnings = view.Query(new("list_tracks", new() { ["status"] = "warning" }));
            Check(warnings["total"]!.GetValue<int>() == 1
                && warnings["items"]![0]!["matches"]!["netease"]!["needsReview"]!.GetValue<bool>(), "Warning mismatch");
            var playlist = view.Query(new("list_tracks", new() { ["playlistId"] = "v-p0", ["limit"] = 2 }));
            Check(playlist["total"]!.GetValue<int>() == 3 && playlist["nextOffset"]!.GetValue<int>() == 2
                && playlist["items"]![0]!["id"]!.ToString() == "v-t1", "Playlist order, duplicate or pagination lost");
            Check(view.Query(new("list_tracks", new() { ["query"] = "第一" }))["total"]!.GetValue<int>() == 1,
                "Unicode search failed");
            var api = new LibraryMcpTools((call, _) => Task.FromResult(view.Query(call)));
            var expired = await api.CallAsync("get_tracks", new() { ["trackIds"] = new JsonArray("old-t0") }, default);
            Check(expired["isError"]!.GetValue<bool>(), "Stale view ID accepted");
            foreach (var invalid in new[] { """{"limit":0}""", """{"status":"bogus"}""", """{"offset":-1}""" })
                Check((await api.CallAsync("list_tracks", JsonNode.Parse(invalid)!.AsObject(), default))["isError"]!.GetValue<bool>(), "Invalid page");
        }
        finally { temp.Delete(true); }
    }

    private static async Task CoversAsync()
    {
        var temp = Directory.CreateTempSubdirectory("ml-covers-");
        try
        {
            string folder = temp.FullName;
            File.WriteAllText(Path.Combine(folder, "Cover.png"), "synthetic");
            PlanEntry Entry(int i) => new(Path.Combine(folder, i + ".mp3"), null, PlanEntryStatus.Unchanged, new("A", null, "B", true));
            int read = 0, decoded = 0, shared = 0, active = 0, peak = 0;
            object gate = new();
            var loader = new ArtworkThumbnailLoader<string>(() => new(["嵌入的", "Cover.*"], true),
                (entry, source) =>
                {
                    if (!source.IsEmbedded) { Interlocked.Increment(ref shared); return [3]; }
                    Interlocked.Increment(ref read);
                    return [byte.Parse(Path.GetFileNameWithoutExtension(entry.SourcePath)) switch { 0 => (byte)0, 1 => (byte)1, _ => (byte)2 }];
                },
                async bytes =>
                {
                    Interlocked.Increment(ref decoded);
                    lock (gate) peak = Math.Max(peak, ++active);
                    await Task.Delay(30);
                    lock (gate) active--;
                    if (bytes[0] == 2) throw new InvalidDataException("corrupt embedded image");
                    return bytes[0].ToString();
                }, _ => { });
            var results = await Task.WhenAll(Enumerable.Range(0, 36).Select(i => loader.LoadAsync(Entry(i % 18), default)));
            Check(results[0] == "0" && results[1] == "1" && results[2] == "3", "Wrong album cover or missing fallback");
            Check(read == 18 && decoded == 4 && shared == 1, $"Read {read} / decoded {decoded} / shared {shared}");
            Check(peak is >= 2 and <= 6, $"Unexpected thumbnail concurrency {peak}");
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            try { await loader.LoadAsync(Entry(99), cts.Token); throw new Exception("Cancellation ignored"); }
            catch (OperationCanceledException) { }
            Check(read == 18, "Cancelled row triggered disk read");
        }
        finally { temp.Delete(true); }
    }
}
