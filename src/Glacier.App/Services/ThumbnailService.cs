using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage;
using Windows.Storage.FileProperties;

namespace Glacier.App.Services;

// Real shell thumbnails (photos, videos, PDFs) for the file icons. Runs on the UI thread because a
// BitmapImage must be created there; the disk work is awaited. At most a few thumbnails load at once,
// and recently used ones are kept so scrolling back is instant.
internal sealed class ThumbnailService
{
    private const int Capacity = 400;
    private readonly SemaphoreSlim _gate = new(4);
    private readonly Dictionary<string, BitmapImage> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _order = new();

    public async Task<object?> LoadAsync(string path, long modifiedTicks)
    {
        var key = path + "|" + modifiedTicks;
        if (_cache.TryGetValue(key, out var cached)) return cached;
        await _gate.WaitAsync();
        try
        {
            if (_cache.TryGetValue(key, out cached)) return cached;
            var file = await StorageFile.GetFileFromPathAsync(path);
            using var thumbnail = await file.GetThumbnailAsync(ThumbnailMode.SingleItem, 192, ThumbnailOptions.UseCurrentScale);
            // Without a real preview Windows returns its generic icon; keep our own icon in that case.
            if (thumbnail is null || thumbnail.Type != ThumbnailType.Image) return null;
            var image = new BitmapImage();
            await image.SetSourceAsync(thumbnail);
            _cache[key] = image;
            _order.Enqueue(key);
            while (_order.Count > Capacity) _cache.Remove(_order.Dequeue());
            return image;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
            System.Runtime.InteropServices.COMException or NotSupportedException or InvalidOperationException)
        {
            return null;
        }
        finally { _gate.Release(); }
    }
}
