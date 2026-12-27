using Microsoft.UI.Xaml.Media.Imaging;
using System.Text;
using System.Text.Json.Nodes;
using MusicLoom.Core.Configuration;

namespace MusicLoom.App;

public sealed partial class MainWindow
{
    // Windows CI only. AppDiagnostics selects a fresh, private directory
    // before any path is initialized. Never test against a real user profile.
    private async Task VerifyMcpSmokeAsync(string cover, Action<bool, string> check)
    {
        if (!AppDiagnostics.IsolatedMcpSmoke) return;
        string root = AppDiagnostics.DataDirectory;
        string source = Directory.CreateDirectory(Path.Combine(root, "sample")).FullName;
        string target = Directory.CreateDirectory(Path.Combine(root, "export")).FullName;
        string song = Path.Combine(source, "silent.wav");
        using (var wav = new BinaryWriter(File.Create(song)))
        {
            wav.Write("RIFF"u8); wav.Write(16036); wav.Write("WAVEfmt "u8);
            wav.Write(16); wav.Write((short)1); wav.Write((short)1); wav.Write(8000);
            wav.Write(16000); wav.Write((short)2); wav.Write((short)16);
            wav.Write("data"u8); wav.Write(16000); wav.Write(new byte[16000]);
        }
        byte[] original = await File.ReadAllBytesAsync(song);
        File.Copy(cover, Path.Combine(source, "Cover.png"));
        check(_mcp is null && !McpToggle.IsOn, "MCP: starts off");
        _settings = new MusicLoomSettings
        {
            Path = new PathSettings { SourceDirectory = source, DestinationDirectory = target },
            Organizer = new OrganizerSettings { Lyrics = new LyricsSettings { StorageMode = LyricsStorageModes.Sidecar } },
        };
        PopulateSettingsForm(_settings);
        McpToggle.IsOn = true;
        try
        {
            for (int i = 0; i < 80 && (_mcp is null || _settingsSavePending); i++) await Task.Delay(50);
            if (_mcp is null || _mcpToken is not string token) throw new InvalidOperationException("MCP toggle did not start.");
            check((await TomlSettingsStore.LoadAsync(ConfigPath)).Ui.McpEnabled
                && !(await File.ReadAllTextAsync(ConfigPath)).Contains(token, StringComparison.Ordinal)
                && await LoadMcpTokenAsync(Path.Combine(root, "mcp.key"), false) == token,
                "MCP: toggle persisted, token protected for current Windows user");
            using HttpClient local = new(new HttpClientHandler { UseProxy = false });
            local.BaseAddress = _mcp.Endpoint;
            local.DefaultRequestHeaders.Authorization = new("Bearer", token);
            local.DefaultRequestHeaders.Add("Accept", "application/json, text/event-stream");
            async Task<JsonObject> Call(string name, JsonObject? args = null)
            {
                JsonObject request = new()
                {
                    ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/call",
                    ["params"] = new JsonObject { ["name"] = name, ["arguments"] = args ?? new() },
                };
                using var response = await local.PostAsync("", new StringContent(request.ToJsonString(), Encoding.UTF8, "application/json"));
                response.EnsureSuccessStatusCode();
                var result = JsonNode.Parse(await response.Content.ReadAsStringAsync())!["result"]!;
                var data = result["structuredContent"]!.AsObject();
                if (result["isError"]!.GetValue<bool>()) throw new InvalidOperationException(name + " failed: " + data["error"]);
                return data;
            }
            async Task Job(string name, JsonObject? args = null)
            {
                var job = await Call(name, args);
                for (int i = 0; i < 120; i++)
                {
                    await Task.Delay(50);
                    var status = await Call("library_status");
                    if (status["busy"]!.GetValue<bool>()) continue;
                    check(status["jobId"]!.ToString() == job["jobId"]!.ToString()
                        && status["outcome"]!.ToString() == "completed", "MCP: " + name + " completed");
                    return;
                }
                throw new TimeoutException(name);
            }
            await Job("scan_library");
            var list = await Call("list_tracks");
            string id = list["items"]![0]!["id"]!.ToString();
            for (int i = 0; i < 40 && _allLibraryItems[0].Artwork is null; i++) await Task.Delay(50);
            check(_allLibraryItems[0].Artwork is BitmapImage, "Library: realized thumbnail decoded through WinUI");
            const string test = "[00:00.100]test";
            await Call("set_lyrics", new() { ["trackId"] = id, ["lrc"] = test });
            await Call("set_lyrics_offset", new() { ["trackIds"] = new JsonArray(id), ["milliseconds"] = 250 });
            var doc = await Call("get_lyrics", new() { ["trackId"] = id });
            check(doc["lrc"]!.ToString() == test && doc["offsetMilliseconds"]!.GetValue<int>() == 250
                && !Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories).Any(), "MCP: edits are staged until sync");
            await Job("sync_library", new() { ["viewId"] = list["viewId"]!.ToString() });
            string sidecar = Directory.EnumerateFiles(target, "*.lrc", SearchOption.AllDirectories).Single();
            check((await File.ReadAllTextAsync(sidecar)).Contains("[00:00.350]", StringComparison.Ordinal)
                && (await File.ReadAllBytesAsync(song)).SequenceEqual(original), "MCP: sync applied offset, preserved source bytes");
            await ConfigureMcpAsync(rotate: true);
            using var invalid = await local.GetAsync("");
            check(invalid.StatusCode == System.Net.HttpStatusCode.Unauthorized, "MCP: previous token rejected after rotation");
        }
        finally { McpToggle.IsOn = false; }
        check(_mcp is null, "MCP: switching off stops listener immediately");
    }
}
