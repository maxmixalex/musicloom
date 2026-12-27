using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using MusicLoom.Core.Configuration;
using Windows.ApplicationModel.DataTransfer;
using Windows.Security.Cryptography;
using Windows.Security.Cryptography.DataProtection;

namespace MusicLoom.App;

public sealed partial class MainWindow
{
    private LibraryMcpServer? _mcp;
    private string? _mcpToken;
    private bool _mcpClosed, _mcpFailed, _mcpWriting;
    private int _mcpGeneration;
    private readonly SemaphoreSlim _mcpSetup = new(1);
    private string _mcpViewId = NewMcpId();
    private string? _mcpJob, _mcpOutcome, _mcpJobName;
    private bool _mcpRunning, _mcpNeedsScan;
    private LibraryMcpSearch _mcpSearch = new();

    private static string NewMcpId() => Guid.NewGuid().ToString("N");

    private void UpdateMcpLabels()
    {
        McpTitle.Text = L("Local MCP server", "本机 MCP 服务");
        McpDescription.Text = L(
            "For trusted clients only. The token grants all tools, including sync and database reset. Set tool permissions in Bridge.",
            "令牌可调用全部工具，包括同步和清空数据库。请仅交给可信客户端，并在 Bridge 中按工具配置权限。");
        McpCopyUrl.Content = L("Copy URL", "复制地址");
        McpCopyToken.Content = L("Copy auth", "复制认证值");
        McpRotate.Content = L("Rotate", "重置令牌");
        McpButtons.Visibility = McpToggle.IsOn ? Visibility.Visible : Visibility.Collapsed;
        bool active = _mcp?.Running == true;
        McpCopyUrl.IsEnabled = McpCopyToken.IsEnabled = active;
        McpStatus.Text = active ? _mcp!.Endpoint.AbsoluteUri : _mcpFailed
            ? L("Could not start. Check port 39731 and retry.", "启动失败，请检查 39731 端口后重试。")
            : McpToggle.IsOn ? L("Starting…", "启动中…") : L("Off", "已关闭");
    }

    private void McpToggle_Toggled(object sender, RoutedEventArgs args)
    {
        if (_loadingSettings) return;
        if (!McpToggle.IsOn) StopMcp();
        UpdateMcpLabels();
        ScheduleSettingsSave(immediately: true);
    }

    private void StopMcp()
    {
        ++_mcpGeneration;
        _mcp?.Dispose();
        _mcp = null;
        _mcpToken = null;
        _mcpFailed = false;
        _mcpSearch = new();
    }

    private static async Task<string> LoadMcpTokenAsync(string path, bool rotate)
    {
        if (!rotate && File.Exists(path))
        {
            var protectedBytes = CryptographicBuffer.DecodeFromBase64String(await File.ReadAllTextAsync(path));
            var bytes = await new DataProtectionProvider().UnprotectAsync(protectedBytes);
            if (bytes.Length != 32) throw new InvalidDataException("Invalid MCP key.");
            return CryptographicBuffer.EncodeToHexString(bytes);
        }
        var key = CryptographicBuffer.CreateFromByteArray(RandomNumberGenerator.GetBytes(32));
        var encrypted = await new DataProtectionProvider("LOCAL=user").ProtectAsync(key);
        string temp = path + "." + NewMcpId();
        try
        {
            await File.WriteAllTextAsync(temp, CryptographicBuffer.EncodeToBase64String(encrypted));
            File.Move(temp, path, overwrite: rotate);
        }
        finally { File.Delete(temp); }
        return CryptographicBuffer.EncodeToHexString(key);
    }

    private async Task ConfigureMcpAsync(bool rotate = false)
    {
        await _mcpSetup.WaitAsync();
        try
        {
            if (_mcpClosed || !McpToggle.IsOn || _settings?.Ui.McpEnabled != true
                || (!rotate && _mcp?.Running == true)) return;
            StopMcp();
            int generation = _mcpGeneration;
            UpdateMcpLabels();
            string token = await LoadMcpTokenAsync(Path.Combine(AppDiagnostics.DataDirectory, "mcp.key"), rotate);
            if (_mcpClosed || generation != _mcpGeneration || !McpToggle.IsOn) return;
            var dispatcher = DispatcherQueue;
            var tools = new LibraryMcpTools((call, ct) =>
            {
                TaskCompletionSource<JsonObject> result = new(TaskCreationOptions.RunContinuationsAsynchronously);
                if (!dispatcher.TryEnqueue(async () =>
                {
                    try
                    {
                        ct.ThrowIfCancellationRequested();
                        if (_mcpClosed || generation != _mcpGeneration)
                            throw new McpProblem("MCP server stopped.");
                        result.TrySetResult(await InvokeMcpAsync(call, ct));
                    }
                    catch (Exception error) { result.TrySetException(error); }
                })) throw new McpProblem("Window closed.");
                return result.Task.WaitAsync(ct);
            });
            _mcp = new(token, tools, error => dispatcher.TryEnqueue(() =>
            {
                if (_mcpClosed || generation != _mcpGeneration) return;
                StopMcp();
                _mcpFailed = true;
                UpdateMcpLabels();
                AppDiagnostics.LogException("MCP listener stopped.", error);
            }));
            _mcpToken = token;
        }
        catch (Exception error)
        {
            _mcpFailed = !_mcpClosed && McpToggle.IsOn;
            AppDiagnostics.LogException("Could not start local MCP.", error);
        }
        finally
        {
            _mcpSetup.Release();
            if (!_mcpClosed) UpdateMcpLabels();
        }
    }

    private async void McpCopyUrl_Click(object sender, RoutedEventArgs args)
    {
        if (_mcp?.Running == true) await CopyTextAsync(_mcp.Endpoint.AbsoluteUri);
    }

    private async void McpCopyToken_Click(object sender, RoutedEventArgs args)
    {
        if (_mcpToken is not string token) return;
        try
        {
            DataPackage data = new();
            data.SetText("Bearer " + token);
            var options = new ClipboardContentOptions { IsAllowedInHistory = false, IsRoamable = false };
            await ClipboardAccessRetry.RunAsync(() =>
            {
                if (!Clipboard.SetContentWithOptions(data, options))
                    throw new InvalidOperationException("Clipboard unavailable.");
            });
            McpStatus.Text = L("Authorization copied.", "已复制认证值，可粘贴到 Authorization。");
        }
        catch (Exception) { McpStatus.Text = L("Copy failed. Try again.", "复制失败，请重试。"); }
    }

    private async void McpRotate_Click(object sender, RoutedEventArgs args) => await ConfigureMcpAsync(true);

    private JsonObject McpSettings(MusicLoomSettings settings) => new()
    {
        ["source"] = settings.Path.SourceDirectory, ["destination"] = settings.Path.DestinationDirectory,
        ["playlistSource"] = settings.Path.SourcePlaylistDirectory, ["phoneBase"] = settings.Path.DestinationPlaylistBase,
        ["autoScan"] = settings.Path.AutoScanOnStartup, ["concurrency"] = settings.Matching.MaxConcurrency,
        ["storageMode"] = settings.Organizer.Lyrics.StorageMode,
        ["overwriteLyrics"] = settings.Organizer.Lyrics.OverrideExisting,
        ["includeRomanization"] = settings.Organizer.Lyrics.IncludeRomanization,
        ["refreshHours"] = settings.Organizer.Lyrics.RefreshIntervalHours,
    };

    private async Task<JsonObject> UpdateMcpSettingsAsync(McpCall call, MusicLoomSettings current, CancellationToken ct)
    {
        if (call.Args.Count == 0) throw new McpProblem("Provide at least one setting.");
        if (_settingsSavePending) throw new McpProblem("Settings are changing. Retry after they are saved.");
        var lyric = current.Organizer.Lyrics;
        bool Bool(string key, bool fallback) => call.Args[key]?.GetValue<bool>() ?? fallback;
        var updated = current with
        {
            Path = current.Path with { AutoScanOnStartup = Bool("autoScan", current.Path.AutoScanOnStartup) },
            Matching = current.Matching with { MaxConcurrency = call.Number("concurrency", current.Matching.MaxConcurrency) },
            Organizer = current.Organizer with { Lyrics = lyric with
            {
                StorageMode = call.Args["storageMode"]?.GetValue<string>() ?? lyric.StorageMode,
                OverrideExisting = Bool("overwriteLyrics", lyric.OverrideExisting),
                IncludeRomanization = Bool("includeRomanization", lyric.IncludeRomanization),
                RefreshIntervalHours = call.Args.ContainsKey("refreshHours") ? call.Number("refreshHours") : lyric.RefreshIntervalHours,
            } },
        };
        await TomlSettingsStore.SaveAsync(ConfigPath, updated, ct);
        _settings = updated;
        PopulateSettingsForm(updated);
        if (SettingsAffectPlan(current, updated))
        {
            _plan = null;
            _mcpNeedsScan = true;
            _mcpViewId = NewMcpId();
        }
        return McpSettings(updated);
    }
}
