using ATL;
using MusicLoom.Core.Scanning;

namespace MusicLoom.Metadata;

public sealed class AtlMetadataReader : ITrackMetadataReader
{
    private readonly Dictionary<string, (long Size, long Ticks, string? Lyrics)>? _scanLyrics;

    public AtlMetadataReader() : this(false) { }

    public AtlMetadataReader(bool captureLyrics)
    {
        if (captureLyrics) _scanLyrics = new(StringComparer.Ordinal);
    }

    // One scan, one consumer. Never retain audio/cover bytes or persist
    // these observations as part of TrackMetadata or a UI snapshot.
    public bool TryTakeLyrics(FileInfo source, out string? text)
    {
        text = null;
        if (_scanLyrics is null || !_scanLyrics.Remove(source.FullName, out var row)
            || !source.Exists || source.Length != row.Size || source.LastWriteTimeUtc.Ticks != row.Ticks)
            return false;
        text = row.Lyrics;
        return true;
    }

    public ValueTask<TrackMetadata> ReadAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        FileInfo? source = _scanLyrics is null ? null : new FileInfo(path);
        bool capture = source?.Exists == true;
        Track track = AtlTrackInspector.Open(path);
        if (capture)
        {
            string? lyrics = AtlTrackInspector.ReadLyrics(track);
            _scanLyrics![source!.FullName] = (source.Length, source.LastWriteTimeUtc.Ticks, lyrics);
        }

        return ValueTask.FromResult(
            new TrackMetadata(
                NormalizeMultiValue(track.Artist),
                NormalizeMultiValue(track.AlbumArtist),
                NullIfWhiteSpace(track.Album),
                track.EmbeddedPictures.Count > 0,
                NullIfWhiteSpace(track.Title)));
    }

    private static string? NormalizeMultiValue(
        string? value)
    {
        string? normalized =
            NullIfWhiteSpace(value);

        if (normalized is null)
        {
            return null;
        }

        // ATL normally uses DisplayValueSeparator, but normalize embedded
        // NULs defensively for malformed/legacy tags as well.
        return string.Join(
            ';',
            normalized
                .Split(
                    ['\0', ';'],
                    StringSplitOptions.RemoveEmptyEntries
                    | StringSplitOptions.TrimEntries));
    }

    private static string? NullIfWhiteSpace(
        string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? null
            : value.Trim();
}
