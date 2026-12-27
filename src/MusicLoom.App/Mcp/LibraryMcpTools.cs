using System.Text.Json.Nodes;

namespace MusicLoom.App;

internal sealed class McpProblem(string message) : Exception(message);

internal sealed record McpCall(string Name, JsonObject Args)
{
    public string Text(string key) => Args[key]?.GetValue<string>() ?? "";
    public int Number(string key, int fallback = 0) => Args[key]?.GetValue<int>() ?? fallback;
    public string[] Tracks => Args["trackIds"] is JsonArray ids
        ? ids.Select(id => id!.GetValue<string>()).Distinct(StringComparer.Ordinal).ToArray()
        : [Text("trackId")];
}

// Each permission has its own MCP name. The same catalogue validates calls
// at the server even if a client ignores the advertised JSON Schema.
internal sealed class LibraryMcpTools(Func<McpCall, CancellationToken, Task<JsonObject>> invoke)
{
    private sealed record Tool(string Name, string Description, string Fields = "",
        bool Write = false, bool Online = false, bool Destructive = false);

    private static readonly Tool[] Tools =
    [
        new("library_status", "Get current view ID, busy state, operation progress and last job outcome."),
        new("library_summary", "Count displayed library statuses, missing indexed lyrics, incomplete tags, and playlists."),
        new("list_tracks", "Page the library or a playlist in its original order. Use status=warning for manual review. IDs expire when the library reloads.",
            "query status issue playlistId offset limit"),
        new("get_tracks", "Read track metadata, sync status, lyric provenance and all four provider matches with review flags.", "trackIds!"),
        new("list_playlists", "List MusicBee playlists with readiness, IDs and track counts.", "offset limit"),
        new("get_lyrics", "Read the indexed document and its total output offset, without fetching anything.", "trackId!"),
        new("sync_preview", "Summarize the last scan. Use scan_library first if the view is cached. Does not change files."),
        new("get_settings", "Read library paths and sync options. Credentials are never returned."),
        new("search_matches", "Search one provider for metadata. Returns temporary candidate IDs for set_match and preview_lyrics.",
            "provider! query!", Online: true),
        new("preview_lyrics", "Retrieve a search candidate's timed lyrics without saving.", "candidateId!", Online: true),
        new("show_tracks", "Select tracks in MusicLoom for review. Changes UI filters and selection.", "trackIds!", true),
        new("scan_library", "Start a library scan and refresh local indexes. Poll library_status.", Write: true),
        new("auto_match", "Run incremental matching for the library. May submit audio fingerprints or metadata to this provider. Poll library_status.",
            "provider!", true, true),
        new("set_match", "Set a track's confirmed match from a recent search. Use refresh_lyrics separately to replace lyrics.",
            "trackId! candidateId!", true, Destructive: true),
        new("confirm_match", "Confirm existing matches for one provider. Does not write destination files.",
            "provider! trackIds!", true),
        new("clear_match", "Suppress matches for this provider and discard only its own linked lyrics.",
            "provider! trackIds!", true, Destructive: true),
        new("refresh_lyrics", "Fetch lyrics for the current match and replace the indexed lyrics if timed lyrics exist.",
            "trackId! provider!", true, true, true),
        new("set_lyrics", "Replace the indexed timed LRC for a track. Output files change on sync.",
            "trackId! lrc!", true, Destructive: true),
        new("clear_lyrics", "Explicitly clear indexed lyrics. Sync will remove managed lyrics from the destination.",
            "trackIds!", true, Destructive: true),
        new("set_lyrics_offset", "Set absolute output offset in milliseconds. Zero resets it.", "trackIds! milliseconds!", true),
        new("sync_library", "Recheck and synchronize the configured destination, including audio, lyrics, covers, playlists and managed cleanup. Requires current viewId. Poll library_status.",
            "viewId!", true, true, true),
        new("cancel_operation", "Cancel the active scan, match or sync. Completed work is retained.", Write: true),
        new("update_sync_settings", "Change sync, matching and startup options. Paths, access controls and executable settings stay local.",
            "storageMode overwriteLyrics includeRomanization refreshHours concurrency autoScan", true, Destructive: true),
        new("clear_database", "Permanently reset the local library database including all manual decisions and lyrics. Keeps files and settings. Requires current viewId and confirmation CLEAR.",
            "viewId! confirmation!", true, Destructive: true),
        new("play_track", "Play a local library track in MusicLoom.", "trackId!", true),
        new("playback", "Control local playback.", "action!", true),
    ];

    private static JsonObject Field(string key)
    {
        static JsonObject String(int length) => new() { ["type"] = "string", ["minLength"] = 1, ["maxLength"] = length };
        static JsonObject Integer(int min, int max) => new() { ["type"] = "integer", ["minimum"] = min, ["maximum"] = max };
        static JsonObject Choice(params string[] options) => new()
        {
            ["type"] = "string", ["enum"] = new JsonArray(options.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray()),
        };
        return key switch
        {
            "trackIds" => new() { ["type"] = "array", ["items"] = String(96), ["minItems"] = 1, ["maxItems"] = 100 },
            "provider" => Choice("netease", "qq", "kugou", "migu"),
            "status" => Choice("synced", "pending", "warning", "error", "syncing"),
            "issue" => Choice("missing_lyrics", "incomplete_tags", "no_match", "duplicate_title_artist"),
            "storageMode" => Choice("embedded", "sidecar"),
            "action" => Choice("pause", "resume", "next", "previous"),
            "confirmation" => Choice("CLEAR"),
            "overwriteLyrics" or "includeRomanization" or "autoScan" => new() { ["type"] = "boolean" },
            "offset" => Integer(0, int.MaxValue),
            "limit" => Integer(1, 100),
            "milliseconds" => Integer(-3600000, 3600000),
            "concurrency" => Integer(1, 12),
            "refreshHours" => Integer(1, 8760),
            "query" => String(256),
            "lrc" => String(120000),
            _ => String(96),
        };
    }

    private static JsonObject Schema(Tool tool)
    {
        JsonObject fields = new();
        JsonArray required = new();
        foreach (string field in tool.Fields.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            string name = field.TrimEnd('!');
            fields[name] = Field(name);
            if (field.EndsWith('!')) required.Add((JsonNode)name);
        }
        return new() { ["type"] = "object", ["properties"] = fields,
            ["required"] = required, ["additionalProperties"] = false };
    }

    public static JsonArray Describe()
    {
        JsonArray result = new();
        foreach (Tool tool in Tools)
        {
            result.Add((JsonNode)new JsonObject
            {
                ["name"] = tool.Name, ["description"] = tool.Description, ["inputSchema"] = Schema(tool),
                ["annotations"] = new JsonObject { ["readOnlyHint"] = !tool.Write,
                    ["destructiveHint"] = tool.Destructive, ["openWorldHint"] = tool.Online },
            });
        }
        return result;
    }

    private static bool Valid(JsonNode? value, JsonNode? field)
    {
        static bool IsText(JsonNode? node, int max) => node is JsonValue v && v.TryGetValue<string>(out var s)
            && !string.IsNullOrWhiteSpace(s) && s.Length <= max && !s.Contains('\0');
        if (field is null || value is null) return false;
        if (field["enum"] is JsonArray choices) return choices.Any(c => JsonNode.DeepEquals(c, value));
        return field["type"]!.GetValue<string>() switch
        {
            "boolean" => value is JsonValue b && b.TryGetValue<bool>(out _),
            "string" => IsText(value, field["maxLength"]!.GetValue<int>()),
            "array" => value is JsonArray list && list.Count is > 0 and <= 100 && list.All(v => IsText(v, 96)),
            "integer" => value is JsonValue num && num.TryGetValue<int>(out int n)
                && n >= field["minimum"]!.GetValue<int>() && n <= field["maximum"]!.GetValue<int>(),
            _ => false,
        };
    }

    public async Task<JsonObject> CallAsync(string name, JsonObject args, CancellationToken ct)
    {
        Tool? tool = Tools.FirstOrDefault(t => t.Name == name);
        if (tool is null) throw new ArgumentException("Unknown tool.");
        try
        {
            var schema = Schema(tool);
            if (schema["required"]!.AsArray().Any(k => !args.ContainsKey(k!.GetValue<string>()))
                || args.Any(pair => !Valid(pair.Value, schema["properties"]![pair.Key])))
                throw new McpProblem("Invalid arguments. Check tools/list for required fields, types and limits.");
            ct.ThrowIfCancellationRequested();
            JsonObject data = await invoke(new(name, args), ct);
            return Result(data, false);
        }
        catch (McpProblem error) { return Result(new() { ["error"] = error.Message }, true); }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { return Result(new() { ["error"] = "Operation failed. Check MusicLoom and refresh the view before retrying." }, true); }
    }

    private static JsonObject Result(JsonObject data, bool failed) => new()
    {
        ["isError"] = failed, ["structuredContent"] = data,
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = data.ToJsonString() }),
    };
}
