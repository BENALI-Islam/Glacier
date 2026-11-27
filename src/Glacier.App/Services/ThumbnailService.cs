using System.Security.Cryptography;
using System.Text;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage;
using Windows.Graphics.Imaging;
using Windows.Storage.FileProperties;
using Windows.Storage.Streams;

namespace Glacier.App.Services;

// Real shell thumbnails (photos, videos, PDFs) for the file icons.
//
// Thumbnails are written once to a small on-disk cache and shown from a file URI. Building a BitmapImage
// from a live WinRT stream while the UI tree is being read or recycled proved fragile (E_PENDING followed by
// a WinUI fail-fast), and the cache also makes previews instant on the next visit. Work for a folder the
// user has already left is skipped, and only a few thumbnails are produced at once.
internal sealed class ThumbnailService
{
    private const int Capacity = 400;
    private readonly SemaphoreSlim _gate = new(3);
    private readonly Dictionary<string, BitmapImage> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _order = new();
    private readonly Dictionary<string, SoftwareBitmapSource> _softCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _directory;
    private int _generation;

    // Diagnostic switch: GLACIER_THUMBNAIL_EXTENSIONS=.pdf,.png limits thumbnails to those types.
    private static readonly HashSet<string>? OnlyExtensions =
        Environment.GetEnvironmentVariable("GLACIER_THUMBNAIL_EXTENSIONS") is { Length: > 0 } list
            ? new HashSet<string>(list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), StringComparer.OrdinalIgnoreCase)
            : null;

    public ThumbnailService()
    {
        _directory = Path.Combine(AppData.Directory, "thumbnails");
        try { Directory.CreateDirectory(_directory); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // Called when the user navigates: thumbnails still queued for the previous folder are not worth producing.
    public void FolderChanged() => Interlocked.Increment(ref _generation);

    public async Task<object?> LoadAsync(string path, long modifiedTicks)
    {
        if (OnlyExtensions is not null && !OnlyExtensions.Contains(Path.GetExtension(path))) return null;
        var key = path + "|" + modifiedTicks;
        if (_cache.TryGetValue(key, out var cached)) return cached;
        var generation = Volatile.Read(ref _generation);
        await _gate.WaitAsync();
        try
        {
            if (generation != Volatile.Read(ref _generation)) return null;
            if (_cache.TryGetValue(key, out cached)) return cached;
            var target = Path.Combine(_directory, Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(key.ToUpperInvariant()))) + ".thumb");
            // Diagnostic modes (GLACIER_THUMBNAIL_MODE): "work-only" produces thumbnails but shows none;
            // "static" shows one fixed picture without touching the shell thumbnail API.
            var mode = Environment.GetEnvironmentVariable("GLACIER_THUMBNAIL_MODE");
            if (mode == "softbitmap")
            {
                var made = await ProduceSoftwareBitmapAsync(path);
                if (made is null) return null;
                _softCache[key] = made;
                return made;
            }
            if (mode == "static")
            {
                var any = Environment.GetEnvironmentVariable("GLACIER_THUMBNAIL_STATIC");
                return any is null ? null : new BitmapImage(new Uri(any)) { DecodePixelWidth = 192 };
            }
            if (!File.Exists(target) && !await ProduceAsync(path, target)) return null;
            if (mode == "work-only") return null;
            var image = new BitmapImage(new Uri(target)) { DecodePixelWidth = 192 };
            _cache[key] = image;
            _order.Enqueue(key);
            while (_order.Count > Capacity) _cache.Remove(_order.Dequeue());
            return image;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or UriFormatException or
            System.Runtime.InteropServices.COMException or NotSupportedException or InvalidOperationException)
        {
            return null;
        }
        finally { _gate.Release(); }
    }

    private static async Task<SoftwareBitmapSource?> ProduceSoftwareBitmapAsync(string path)
    {
        var file = await StorageFile.GetFileFromPathAsync(path);
        using var thumbnail = await file.GetThumbnailAsync(ThumbnailMode.SingleItem, 192, ThumbnailOptions.UseCurrentScale);
        if (thumbnail is null || thumbnail.Type != ThumbnailType.Image || thumbnail.Size == 0) return null;
        var decoder = await BitmapDecoder.CreateAsync(thumbnail);
        using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
        var source = new SoftwareBitmapSource();
        await source.SetBitmapAsync(bitmap);
        return source;
    }

    private static async Task<bool> ProduceAsync(string path, string target)
    {
        var file = await StorageFile.GetFileFromPathAsync(path);
        using var thumbnail = await file.GetThumbnailAsync(ThumbnailMode.SingleItem, 192, ThumbnailOptions.UseCurrentScale);
        // Without a real preview Windows returns its generic icon; keep our own icon in that case.
        if (thumbnail is null || thumbnail.Type != ThumbnailType.Image || thumbnail.Size == 0 || thumbnail.Size > 8_000_000) return false;
        var bytes = new byte[thumbnail.Size];
        using (var reader = new DataReader(thumbnail.GetInputStreamAt(0)))
        {
            await reader.LoadAsync((uint)thumbnail.Size);
            reader.ReadBytes(bytes);
        }
        var temp = target + "." + Environment.CurrentManagedThreadId + ".tmp";
        await File.WriteAllBytesAsync(temp, bytes);
        File.Move(temp, target, true);
        return true;
    }
}
