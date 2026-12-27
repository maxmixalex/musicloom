using MusicLoom.Core.Lyrics;
using MusicLoom.Core.Scanning;
using MusicLoom.Core.State;
using MusicLoom.Metadata;
using MusicLoom.Tagging;

namespace MusicLoom.App;

/// <summary>
/// Resolves the one canonical lyric document during a library scan.
/// Embedded source tags > source-sidecar .lrc > NetEase provider cache,
/// except for explicit user-selected NetEase lyrics.
/// The destination directory is exclusively generated output: its LRCs
/// must never override a canonical database document during scanning.
/// </summary>
internal sealed class LibraryLyricsIndexer
{
    private readonly SqliteLyricsCache _cache;
    private readonly Func<string, string?>? _readEmbedded;
    private readonly AtlMetadataReader? _scannedMetadata;
    private readonly Action<string, Exception>? _reportError;

    public LibraryLyricsIndexer(
        SqliteLyricsCache cache,
        Func<string, string?>? readEmbedded = null,
        Action<string, Exception>? reportError = null,
        AtlMetadataReader? scannedMetadata = null)
    {
        _cache = cache;
        _readEmbedded = readEmbedded;
        _scannedMetadata = scannedMetadata;
        _reportError = reportError;
    }

    private static bool IsWave(string path) =>
        Path.GetExtension(path).Equals(".wav", StringComparison.OrdinalIgnoreCase);

    private string? ReadEmbedded(FileInfo source)
    {
        string path = source.FullName;
        if (_readEmbedded is not null) return _readEmbedded(path);
        string? text = _scannedMetadata is not null && _scannedMetadata.TryTakeLyrics(source, out var captured)
            ? captured : AtlTrackInspector.ReadEmbeddedLyrics(path);
        return string.IsNullOrWhiteSpace(text) && IsWave(path)
            ? TagLibSharpLyricsWriter.ReadWaveId3Lyrics(path)
            : text;
    }

    public async Task<LibraryPlan> RefreshAsync(
        LibraryPlan plan,
        StateDocument state,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (plan.Entries.Count == 0) return plan;

        string? only = plan.Entries.Count == 1 ? plan.Entries[0].SourcePath : null;
        var current = await _cache.LoadLibraryIndexAsync(cancellationToken, only);
        Dictionary<string, RemoteLyricsHeader> remoteRows = plan.Entries.Any(entry =>
            state.Tracks.TryGetValue(entry.SourcePath, out var row)
            && !row.NeteaseMatchSuppressed && row.NeteaseSongId.HasValue)
            ? await _cache.LoadRemoteIndexAsync(cancellationToken, only)
            : new(StringComparer.OrdinalIgnoreCase);
        PlanEntry[]? revised = null;
        List<IndexedLyricsUpdate> changed = [];

        for (int i = 0; i < plan.Entries.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            PlanEntry entry = plan.Entries[i];
            if (entry.Status == PlanEntryStatus.Error) continue;

            try
            {
                await RefreshTrackAsync(
                    entry,
                    state,
                    current,
                    remoteRows,
                    changed,
                    cancellationToken);

                // The audio scanner ran before we indexed the local LRC.
                // Compare durable timestamps so dismissing the confirmation
                // dialog or restarting cannot lose a pending sidecar edit.
                if (entry.Status == PlanEntryStatus.Unchanged
                    && current.TryGetValue(entry.SourcePath, out var lyrics)
                    && lyrics.HasLyrics
                    && state.Tracks.TryGetValue(entry.SourcePath, out var track)
                    && ((lyrics.Origin is LibraryLyricsOrigin.Sidecar or LibraryLyricsOrigin.Embedded
                            && lyrics.UpdatedAt > (track.LyricsCheckedAt ?? track.ProcessedAt))
                        || (lyrics.Origin == LibraryLyricsOrigin.AutoMigu
                            && track.Lyrics == LyricsState.Unknown)))
                {
                    revised ??= plan.Entries.ToArray();
                    revised[i] = entry with
                    {
                        Status = PlanEntryStatus.Modified,
                        NeedsAudioCopy = false,
                        Detail = "Materialize canonical cached lyrics.",
                    };
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                // One corrupt file or unreadable sidecar must not erase the
                // previously indexed document or prevent the rest of a scan.
                _reportError?.Invoke(entry.SourcePath, exception);
            }
        }

        await _cache.SaveLibraryBatchAsync(
            changed,
            cancellationToken);
        return revised is null ? plan : new LibraryPlan(revised, plan.Covers, plan.Playlists);
    }

    private async Task RefreshTrackAsync(
        PlanEntry entry,
        StateDocument state,
        Dictionary<string, LibraryLyricsHeader> currentRows,
        Dictionary<string, RemoteLyricsHeader> remoteRows,
        List<IndexedLyricsUpdate> changed,
        CancellationToken cancellationToken)
    {
        currentRows.TryGetValue(entry.SourcePath, out LibraryLyricsHeader? current);
        if (current?.Origin is LibraryLyricsOrigin.ManualEdited or LibraryLyricsOrigin.ManualEmpty)
            return;

        FileInfo source = new(entry.SourcePath);
        if (!source.Exists)
        {
            return;
        }

        state.Tracks.TryGetValue(
            entry.SourcePath, out TrackState? track);

        long? songId =
            track is { NeteaseMatchSuppressed: false }
                ? track.NeteaseSongId
                : null;

        RemoteLyricsHeader? remote =
            songId is long id
            && remoteRows.TryGetValue(
                entry.SourcePath,
                out RemoteLyricsHeader? candidate)
            && candidate.SongId == id
                ? candidate
                : null;

        string sourceSidecarPath =
            SidecarLrcLyricsWriter.GetSidecarPath(entry.SourcePath);

        string signature = string.Join(
            "|",
            Stamp(source),
            Stamp(new FileInfo(sourceSidecarPath)),
            songId?.ToString() ?? "none",
            remote?.FetchedAt.UtcTicks.ToString() ?? "no-remote",
            remote?.MergeVersion.ToString() ?? "no-merge-version");

        // Refresh only legacy WAV signatures that predate RIFF ID3 fallback.
        if (IsWave(entry.SourcePath)) signature += "|wav-id3-v1";

        // Most files can keep their original signature. For a tag editor
        // that preserves timestamps, reuse the scanner's probe. Retain it
        // after sync and detect a reversion after cancelled confirmation.
        ulong? probe = entry.ChangedSourceHash;
        if (probe is null && track is not null
            && current?.SourceSignature.StartsWith("probe:", StringComparison.Ordinal) == true
            && StateStore.IsSourceStatUnchanged(track, source))
            probe = track.QuickHash;
        if (probe.HasValue) signature = $"probe:{probe.Value:x16}|{signature}";

        // Recover the user's prior manual confirmation when upgrading
        // from builds that had no explicit lyric-provenance mode. Ordinary
        // automatic matches still follow local-first precedence.
        bool confirmedProvider = track?.NeteaseMatchConfirmed == true
            && remote is { HasLyrics: true };
        bool explicitProvider =
            current?.Origin == LibraryLyricsOrigin.ManualNetease
            && current.SongId == songId;
        bool preferProvider = explicitProvider || confirmedProvider;

        if (current?.SourceSignature == signature
            && current.SongId == songId
            && (!preferProvider
                || current.Origin == LibraryLyricsOrigin.ManualNetease))
        {
            return;
        }

        // Only hydrate changed documents. The common warm path never copies
        // the library's lyrics into managed strings.
        CachedTrackLyrics? candidateText = remote?.HasLyrics == true
            ? await _cache.GetAsync(entry.SourcePath, remote.SongId, cancellationToken)
            : null;
        if (remote?.HasLyrics == true && candidateText?.FetchedAt != remote.FetchedAt)
            return; // The provider changed while we were indexing.

        // User-selected lyrics survive source-tag/sidecar rescans and
        // remain distinct from automatic recognition.
        if (preferProvider && remote is not null)
        {
            LibraryLyricsRecord preferred = new(
                entry.SourcePath,
                LibraryLyricsOrigin.ManualNetease,
                candidateText?.Lrc,
                songId,
                signature,
                DateTimeOffset.UtcNow);
            changed.Add(new(preferred, current));
            currentRows[entry.SourcePath] = LibraryLyricsHeader.From(preferred);
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        string? embedded = ReadEmbedded(source);

        LibraryLyricsOrigin origin = LibraryLyricsOrigin.None;
        string? lyrics = null;

        if (!string.IsNullOrWhiteSpace(embedded))
        {
            origin = LibraryLyricsOrigin.Embedded;
            lyrics = embedded;
        }

        if (lyrics is null)
        {
            string? localSidecar =
                await ReadIfPresentAsync(
                    sourceSidecarPath, cancellationToken);

            if (!string.IsNullOrWhiteSpace(localSidecar))
            {
                origin = LibraryLyricsOrigin.Sidecar;
                lyrics = localSidecar;
            }
        }

        if (lyrics is null && remote?.HasLyrics == true)
        {
            origin = LibraryLyricsOrigin.Netease;
            lyrics = candidateText?.Lrc;
        }
        else if (lyrics is null && remote is not null)
        {
            // Known no-lyrics responses remain distinct from a missing
            // provider record; neither can resurrect a previous match.
            origin = LibraryLyricsOrigin.Netease;
        }

        LibraryLyricsRecord? previous = current?.HasLyrics == true && (current.Origin == origin
            || lyrics is null)
            ? await _cache.GetLibraryAsync(entry.SourcePath, cancellationToken) : null;
        if (lyrics is null
            && current is
            {
                Origin: LibraryLyricsOrigin.AutoQq
                    or LibraryLyricsOrigin.AutoKugou
                    or LibraryLyricsOrigin.AutoMigu,
                HasLyrics: true,
            })
        {
            // Unlike ManualEdited, automated metadata choices are lower
            // priority than source embedded/sidecar and NetEase caches.
            // They remain canonical if none of those sources is available,
            // and a scan can replace them when local lyrics appear.
            origin = current.Origin;
            lyrics = previous?.Text;
        }

        bool unchangedText = current is not null && current.Origin == origin
            && string.Equals(previous?.Text, lyrics, StringComparison.Ordinal);
        if (unchangedText && current!.SongId == songId
            && current.SourceSignature == signature)
        {
            return;
        }

        LibraryLyricsRecord updated = new(
            entry.SourcePath,
            origin,
            lyrics,
            songId,
            signature,
            unchangedText ? current!.UpdatedAt : DateTimeOffset.UtcNow);
        changed.Add(new(updated, current));
        currentRows[entry.SourcePath] = LibraryLyricsHeader.From(updated);
    }

    private static async Task<string?> ReadIfPresentAsync(
        string? path,
        CancellationToken cancellationToken)
    {
        if (path is null || !File.Exists(path))
        {
            return null;
        }

        string content = await File.ReadAllTextAsync(
            path, cancellationToken);
        return string.IsNullOrWhiteSpace(content)
            ? null
            : content;
    }

    private static string Stamp(FileInfo info) => info.Exists
        ? $"{info.FullName}:{info.Length}:{info.LastWriteTimeUtc.Ticks}"
        : $"{info.FullName}:missing";
}
