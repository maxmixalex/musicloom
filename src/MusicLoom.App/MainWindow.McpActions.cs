using System.Text.Json.Nodes;
using MusicLoom.Core.Configuration;
using MusicLoom.Core.Lyrics;
using MusicLoom.Core.Scanning;
using MusicLoom.Core.State;
using MusicLoom.LyricsProviders;

namespace MusicLoom.App;

public sealed partial class MainWindow
{
    private LibraryMcpView McpSnapshot(bool playlists)
    {
        var index = _libraryFacetLoaded;
        var rows = _allLibraryItems.Select(item =>
        {
            string path = item.Entry.SourcePath;
            return new McpTrack(item.Entry, item.Kind, item.RelativePath,
                _state?.Tracks.GetValueOrDefault(path),
                index ? _libraryFacetLyrics.GetValueOrDefault(path) : null,
                index ? _libraryFacetMatches.GetValueOrDefault(path) : null);
        }).ToArray();
        McpPlaylist[] lists = [];
        if (playlists)
        {
            var byRow = _allLibraryItems.Select((row, i) => (row, i)).ToDictionary(x => x.row, x => x.i);
            lists = _playlists.Where(p => !p.IsVirtual).Select(p => new McpPlaylist(
                p.Name, p.IsReady, p.Tracks.Where(byRow.ContainsKey).Select(t => byRow[t]).ToArray())).ToArray();
        }
        return new(_mcpViewId, rows, lists, _plan, index || rows.Length == 0);
    }

    private async Task<JsonObject> InvokeMcpAsync(McpCall call, CancellationToken ct)
    {
        bool busy = _busy || _mcpRunning || _mcpWriting || _lyricsEditInProgress || _settingsSavePending;
        if (call.Name == "library_status")
            return new()
            {
                ["viewId"] = _mcpViewId, ["busy"] = busy, ["operation"] = OperationStatusText.Text,
                ["jobId"] = _mcpJob, ["job"] = _mcpJobName, ["outcome"] = _mcpOutcome,
                ["tracks"] = _allLibraryItems.Count, ["hasScan"] = _plan is not null,
                ["indexReady"] = _libraryFacetLoaded || _allLibraryItems.Count == 0,
                ["canCancel"] = _operationCancellation is not null,
            };
        if (call.Name == "cancel_operation")
        {
            var active = _operationCancellation ?? throw new McpProblem("No cancellable operation.");
            await active.CancelAsync();
            return new() { ["cancellationRequested"] = true };
        }
        if (_settings is not { } settings) throw new McpProblem("Settings are loading.");
        if (call.Name == "get_settings") return McpSettings(settings);
        if (_mcpNeedsScan && call.Name is not ("scan_library" or "update_sync_settings"))
            throw new McpProblem("Library settings changed. Run scan_library first.");
        if (busy) throw new McpProblem("MusicLoom is busy. Poll library_status.");
        if (call.Args.ContainsKey("viewId") && call.Text("viewId") != _mcpViewId)
            throw new McpProblem("The library changed. Review the current view first.");

        switch (call.Name)
        {
            case "library_summary": case "list_tracks": case "list_playlists": case "get_tracks": case "sync_preview":
                var view = McpSnapshot(call.Name is "library_summary" or "list_playlists" || call.Args.ContainsKey("playlistId"));
                return await Task.Run(() => view.Query(call), ct);
            case "scan_library": case "auto_match": case "sync_library":
                if (string.IsNullOrWhiteSpace(settings.Path.SourceDirectory) || string.IsNullOrWhiteSpace(settings.Path.DestinationDirectory))
                    throw new McpProblem("Configure the library directories in MusicLoom first.");
                _mcpJob = NewMcpId();
                _mcpJobName = call.Name;
                _mcpRunning = true;
                _mcpOutcome = "running";
                _ = RunMcpJobAsync(call);
                return new() { ["jobId"] = _mcpJob, ["accepted"] = true };
            case "search_matches":
                return await _mcpSearch.SearchAsync(call.Text("provider"), call.Text("query"), ct);
            case "preview_lyrics":
                var doc = await _mcpSearch.Resolve(call.Text("candidateId")).LyricsAsync(ct);
                return new() { ["lrc"] = doc?.ToString() };
            case "playback":
                switch (call.Text("action"))
                {
                    case "pause": _mediaPlayer.Pause(); break;
                    case "resume": _mediaPlayer.Play(); break;
                    case "next": await PlayQueueOffsetAsync(1); break;
                    case "previous": await PlayQueueOffsetAsync(-1); break;
                }
                return new() { ["action"] = call.Text("action") };
        }

        LibraryDisplayItem[] items = call.Args.ContainsKey("trackId") || call.Args.ContainsKey("trackIds")
            ? call.Tracks.Select(id => _allLibraryItems[LibraryMcpView.Resolve(_mcpViewId, id, _allLibraryItems.Count)]).ToArray()
            : [];
        if (call.Name == "show_tracks")
        {
            LibrarySearchBox.Text = string.Empty;
            ClearLibraryFacets();
            NavigateTo("library");
            LibraryList.SelectedItems.Clear();
            foreach (var item in items) LibraryList.SelectedItems.Add(item);
            LibraryList.ScrollIntoView(items[0]);
            return new() { ["selected"] = items.Length };
        }
        if (call.Name == "play_track")
        {
            await PlayLibraryItemAsync(items[0]);
            return new() { ["requested"] = call.Text("trackId") };
        }
        if (call.Name == "get_lyrics")
        {
            var cache = new SqliteLyricsCache(DatabasePath);
            string path = items[0].Entry.SourcePath;
            var lyrics = await cache.GetLibraryAsync(path, ct);
            return new() { ["origin"] = lyrics?.Origin.ToString(), ["lrc"] = lyrics?.Text,
                ["offsetMilliseconds"] = await cache.GetOffsetMillisecondsAsync(path, ct) ?? 0 };
        }

        _mcpWriting = true;
        SetBusy(true, L("Updating library via MCP…", "正在通过 MCP 整理音乐库…"));
        try
        {
            ct.ThrowIfCancellationRequested();
            if (call.Name == "update_sync_settings") return await UpdateMcpSettingsAsync(call, settings, ct);
            if (call.Name == "clear_database")
            {
                if (_libraryFacetLoading) throw new McpProblem("Wait for the library index to finish refreshing.");
                await ResetLibraryDatabaseAsync();
                _mcpSearch = new();
                return new() { ["cleared"] = true, ["viewId"] = _mcpViewId };
            }

            if (_state is null || _stateStore is null || items.Length == 0)
                throw new McpProblem("Scan the library first.");
            int count = await ApplyMcpEditAsync(call, items, ct);
            InvalidateLibraryFacetSnapshot();
            ReconcileMatchActionRows(items);
            if (_selectedLibraryItem is { } selected && items.Contains(selected))
            {
                RefreshCurrentMatchCard(selected);
                await ShowTrackDetailsAsync(selected);
                await RefreshCloudMatchTabsAsync(selected);
            }
            return new() { ["changed"] = count, ["destinationWritten"] = false };
        }
        finally
        {
            _mcpWriting = false;
            SetBusy(false, L("Ready", "就绪"));
        }
    }

    private async Task RunMcpJobAsync(McpCall call)
    {
        try
        {
            if (call.Name == "sync_library") await RunBackgroundSyncAsync(fromMcp: true);
            else
            {
                if (call.Name == "scan_library" || _plan is null)
                {
                    if (!await ScanLibraryAsync(clearInfoBar: true, recordActivity: true))
                    {
                        if (_mcpOutcome == "running") _mcpOutcome = "failed";
                        return;
                    }
                }
                if (call.Name == "auto_match")
                {
                    string provider = call.Text("provider");
                    if (provider == "netease") await RunAutomaticNeteaseMatchAsync();
                    else await RunAutomaticProviderMatchAsync(LibraryMcpView.Provider(provider));
                }
            }
            if (_mcpOutcome == "running") _mcpOutcome = "completed";
        }
        catch (OperationCanceledException) { _mcpOutcome = "cancelled"; }
        catch (Exception error)
        {
            _mcpOutcome = "failed";
            AppDiagnostics.LogException("MCP library operation failed.", error);
        }
        finally { _mcpRunning = false; }
    }

    private async Task<int> ApplyMcpEditAsync(McpCall call, LibraryDisplayItem[] items, CancellationToken ct)
    {
        var database = new SqliteLyricsCache(DatabasePath);
        var store = new SqliteProviderMatchStore(DatabasePath);
        string provider = call.Text("provider");
        var first = items[0];
        string path = first.Entry.SourcePath;
        switch (call.Name)
        {
            case "set_match":
                var candidate = _mcpSearch.Resolve(call.Text("candidateId"));
                if (candidate.Netease is { } netease)
                    await SaveManualMatchAsync(first, netease, refreshLyrics: false);
                else
                    await store.SaveMatchAsync(path, candidate.Cloud!, confirmed: true);
                return 1;
            case "refresh_lyrics":
                LrcDocument? lyrics;
                if (provider == "netease")
                {
                    if (!_state!.Tracks.TryGetValue(path, out var track) || track.NeteaseSongId is not long id || track.NeteaseMatchSuppressed)
                        throw new McpProblem("No active match.");
                    using MusicLoom.Netease.NeteaseClient client = new();
                    lyrics = await client.GetLyricsAsync(id, ct);
                    if (lyrics is not { Lines.Count: > 0 }) throw new McpProblem("No timed lyrics returned. Existing lyrics retained.");
                    await database.SaveExplicitAsync(path, id, lyrics, ct);
                    await QueueLyricOutputSyncAsync(first);
                }
                else
                {
                    var current = await store.GetAsync(path, LibraryMcpView.Provider(provider), ct);
                    if (current?.IsMatched != true) throw new McpProblem("No active match.");
                    var song = current.Candidate!;
                    using CloudLyricsClient client = new();
                    lyrics = await client.GetLyricsAsync(song, ct);
                    if (lyrics is not { Lines.Count: > 0 }) throw new McpProblem("No timed lyrics returned. Existing lyrics retained.");
                    await SaveManualLyricsAsync(first, new(path, LibraryLyricsOrigin.ManualEdited, lyrics.ToString(), null,
                        "manual-" + CloudLyricsSourceNames.Slug(song.Source) + ":" + song.Id, DateTimeOffset.UtcNow));
                }
                return 1;
            case "set_lyrics":
                var edited = LrcDocument.Parse(call.Text("lrc"));
                if (edited.Lines.Count == 0) throw new McpProblem("Expected timed LRC. Existing lyrics retained.");
                await SaveManualLyricsAsync(first, new(path, LibraryLyricsOrigin.ManualEdited, edited.ToString(),
                    null, "manual-edited", DateTimeOffset.UtcNow));
                return 1;
            case "clear_lyrics": case "set_lyrics_offset":
                foreach (var row in items)
                {
                    string source = row.Entry.SourcePath;
                    if (call.Name == "clear_lyrics")
                        await database.SaveLibraryAsync(new(source, LibraryLyricsOrigin.ManualEmpty, null,
                            null, "manual-empty", DateTimeOffset.UtcNow));
                    else await database.SetOffsetMillisecondsAsync(source, call.Number("milliseconds"));
                }
                await QueueLyricOutputsAsync(items);
                return items.Length;
            case "confirm_match": case "clear_match":
                return await McpReviewAsync(items, provider, call.Name == "confirm_match", store, database);
            default: throw new McpProblem("Invalid operation.");
        }
    }

    private async Task<int> McpReviewAsync(LibraryDisplayItem[] items, string provider, bool confirm,
        SqliteProviderMatchStore matches, SqliteLyricsCache lyrics)
    {
        var pending = new List<LibraryDisplayItem>();
        int count = 0;
        if (provider == "netease")
        {
            var active = items.Where(item => _state!.Tracks.TryGetValue(item.Entry.SourcePath, out var track)
                && track.NeteaseSongId.HasValue && !track.NeteaseMatchSuppressed
                && (!confirm || !track.NeteaseMatchConfirmed)).ToArray();
            if (active.Length == 0) return 0;
            if (!confirm)
                await SuppressNeteaseMatchesAsync(active, fromMcp: true);
            else
                await ConfirmNeteaseMatchesAsync(active, fromMcp: true);
            return active.Length;
        }

        var source = LibraryMcpView.Provider(provider);
        foreach (var row in items)
        {
            string path = row.Entry.SourcePath;
            var current = await matches.GetAsync(path, source);
            if (confirm)
            {
                if (current?.IsMatched != true || current.Confirmed) continue;
                await matches.ConfirmAsync(path, source);
            }
            else
            {
                if (current?.Suppressed == true) continue;
                await matches.SuppressAsync(path, source);
                var doc = await lyrics.GetLibraryAsync(path);
                if (doc is not null && ProviderMatchReviewPolicy.OwnsLyrics(doc, source))
                {
                    await lyrics.SaveLibraryAsync(doc with { Origin = LibraryLyricsOrigin.None, Text = null,
                        SongId = null, SourceSignature = "provider-match-cleared", UpdatedAt = DateTimeOffset.UtcNow });
                    pending.Add(row);
                }
            }
            count++;
        }
        if (pending.Count > 0) await QueueLyricOutputsAsync(pending);
        return count;
    }
}
