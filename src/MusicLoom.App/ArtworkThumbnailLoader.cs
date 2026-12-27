using System.Collections.Concurrent;
using System.Security.Cryptography;
using MusicLoom.Core.Planning;
using MusicLoom.Core.Scanning;

namespace MusicLoom.App;

/// <summary>
/// One loader per library view. Only realized rows and the first screen enter
/// the queue. The caller's context owns image construction, never file I/O.
/// </summary>
internal sealed class ArtworkThumbnailLoader<T> where T : class
{
    private readonly Task<MusicBeeArtworkPreferences> _preferences;
    private readonly Func<PlanEntry, MusicBeeArtworkCandidate, byte[]?> _read;
    private readonly Func<byte[], Task<T>> _decode;
    private readonly Action<Exception> _report;
    private readonly SemaphoreSlim _slots = new(6);
    private readonly ConcurrentDictionary<string, Lazy<IReadOnlyList<string>>> _directories =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Lazy<Task<T?>>> _sources =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Lazy<Task<T?>>> _images = new();

    public ArtworkThumbnailLoader(Func<MusicBeeArtworkPreferences> preferences,
        Func<PlanEntry, MusicBeeArtworkCandidate, byte[]?> read,
        Func<byte[], Task<T>> decode, Action<Exception> report)
    {
        _preferences = Task.Run(preferences);
        _read = read;
        _decode = decode;
        _report = report;
    }

    public async Task<T?> LoadAsync(PlanEntry entry, CancellationToken cancellation)
    {
        await _slots.WaitAsync(cancellation);
        try
        {
            var preferences = await _preferences;
            cancellation.ThrowIfCancellationRequested();
            // A common MusicBee profile puts embedded art first. In that case
            // successful hits don't even need an inventory of the directory.
            if (preferences.EmbeddedFirst && entry.Metadata?.HasEmbeddedArt != false)
            {
                T? first = await ResolveAsync(entry, new(null, true));
                cancellation.ThrowIfCancellationRequested();
                if (first is not null) return first;
            }

            var candidates = await Task.Run(() =>
            {
                var directory = Path.GetDirectoryName(entry.SourcePath) ?? string.Empty;
                var images = _directories.GetOrAdd(directory, path => new(() =>
                    MusicBeeArtworkResolver.ListImages(path, preferences))).Value;
                cancellation.ThrowIfCancellationRequested();
                return MusicBeeArtworkResolver.Enumerate(entry.SourcePath,
                    entry.Metadata ?? new TrackMetadata(null, null, null, false),
                    preferences, images).ToArray();
            }, cancellation);
            foreach (var candidate in candidates)
            {
                cancellation.ThrowIfCancellationRequested();
                if (candidate.IsEmbedded && (preferences.EmbeddedFirst || entry.Metadata?.HasEmbeddedArt == false))
                    continue;
                T? image = await ResolveAsync(entry, candidate);
                cancellation.ThrowIfCancellationRequested();
                if (image is not null) return image;
            }
            return null;
        }
        finally { _slots.Release(); }
    }

    // A recycled row can stop waiting without invalidating a shared cover.
    // Never key embedded pictures by album: different tracks may have different art.
    private Task<T?> ResolveAsync(PlanEntry entry, MusicBeeArtworkCandidate candidate) =>
        _sources.GetOrAdd(candidate.CacheKey(entry.SourcePath),
            _ => new(() => ReadAsync(entry, candidate))).Value;

    private async Task<T?> ReadAsync(PlanEntry entry, MusicBeeArtworkCandidate candidate)
    {
        try
        {
            var (bytes, key) = await Task.Run(() =>
            {
                byte[]? data = _read(entry, candidate);
                return (data, data is { Length: > 0 } ? Convert.ToHexString(SHA256.HashData(data)) : null);
            });
            if (bytes is null || key is null) return null;
            return await _images.GetOrAdd(key, _ => new(() => DecodeAsync(bytes))).Value;
        }
        catch (Exception error) { _report(error); return null; }
    }

    private async Task<T?> DecodeAsync(byte[] bytes)
    {
        try { return await _decode(bytes); }
        catch (Exception error) { _report(error); return null; }
    }
}
