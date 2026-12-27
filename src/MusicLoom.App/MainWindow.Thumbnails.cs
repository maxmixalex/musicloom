using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using MusicLoom.Core.Configuration;
using MusicLoom.Core.Planning;

namespace MusicLoom.App;

public sealed partial class MainWindow
{
    private ArtworkThumbnailLoader<BitmapImage>? _thumbnails;
    private CancellationTokenSource? _thumbnailView;
    private readonly Dictionary<object, CancellationTokenSource> _thumbnailRows = new();

    private void StopThumbnails()
    {
        _thumbnails = null;
        _thumbnailView?.Cancel();
        _thumbnailView?.Dispose();
        _thumbnailView = null;
        _thumbnailRows.Clear();
    }

    private void StartThumbnails(MusicLoomSettings settings)
    {
        StopThumbnails();
        _thumbnailView = new();
        _thumbnails = new(
            () => MusicBeeArtworkPreferences.Load(
                settings.Path.SourcePlaylistDirectory, settings.Path.SourceDirectory),
            ReadArtworkCandidateBytes,
            bytes => CreateBitmapImageAsync(bytes, 128),
            error => AppDiagnostics.LogException("Could not load MusicBee thumbnail.", error));
    }

    private async void TrackContainerChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        var container = args.ItemContainer;
        if (_thumbnailRows.Remove(container, out var old)) old.Cancel();
        if (args.InRecycleQueue || args.Item is not LibraryDisplayItem item
            || item.Artwork is not null || _thumbnailView is null) return;

        using var request = CancellationTokenSource.CreateLinkedTokenSource(_thumbnailView.Token);
        _thumbnailRows[container] = request;
        try { await LoadThumbnailAsync(item, request.Token); }
        finally
        {
            if (_thumbnailRows.GetValueOrDefault(container) == request) _thumbnailRows.Remove(container);
        }
    }

    private async Task LoadThumbnailAsync(LibraryDisplayItem item, CancellationToken token)
    {
        var loader = _thumbnails;
        if (loader is null || item.Artwork is not null) return;
        try
        {
            var image = await loader.LoadAsync(item.Entry, token);
            if (image is not null && !token.IsCancellationRequested && loader == _thumbnails)
                item.Artwork ??= image;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { AppDiagnostics.LogException("Could not resolve artwork.", error); }
    }
}
