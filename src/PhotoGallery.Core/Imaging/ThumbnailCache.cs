using PhotoGallery.Core.Media;
using Windows.Graphics.Imaging;
using Windows.Media.Editing;
using Windows.Storage;
using Windows.Storage.Streams;

namespace PhotoGallery.Core.Imaging;

/// <summary>
/// Disk cache of grid thumbnails (JPEG, keyed by media id). Sources: the Windows thumbnail cache when it
/// already has the file (<see cref="ShellThumbnailer"/>), otherwise a WIC decode for images or a Media
/// Foundation frame for videos. HEIC decoding is capped at ~8 files/s by the codec, so interactive
/// requests (visible tiles) take priority over background warming.
/// </summary>
public sealed class ThumbnailCache : IDisposable
{
    public const int RequestedSize = 360;

    private readonly string _root;
    private readonly ShellThumbnailer _shell;
    private readonly SemaphoreSlim _fallbackGate;
    private int _interactive;

    public ThumbnailCache(string root, int shellThreads = 4, int? decodeConcurrency = null)
    {
        _root = root;
        _shell = new ShellThumbnailer(shellThreads);
        _fallbackGate = new SemaphoreSlim(decodeConcurrency ?? Math.Max(4, Environment.ProcessorCount / 2));
    }

    /// <summary>
    /// Optional renderer consulted first (media id, source path) — the app uses it to draw edited photos with
    /// their edits applied. Return null to fall through to the normal sources.
    /// </summary>
    public Func<long, string, CancellationToken, Task<SoftwareBitmap?>>? Renderer { get; set; }

    /// <summary>
    /// Optional, in a shared library: thumbnails other computers made (<see cref="Sync.ThumbPacks"/>), as JPEG, and whether
    /// each shows the photo as it is now. A current one is taken before making one; an out-of-date one only when none can
    /// be made here (the photo isn't on this disk), and it's marked stale so it's made again once it can be.
    /// </summary>
    public Func<long, CancellationToken, Task<(byte[] Jpeg, bool Current)?>>? Shared { get; set; }

    /// <summary>Raised when a thumbnail can't be produced (source path, error).</summary>
    public event Action<string, Exception>? Failed;

    public string GetPath(long id) => PathIn(_root, id);

    public static string PathIn(string root, long id) => Path.Combine(root, (id & 0xFF).ToString("x2"), $"{id}.jpg");

    private static string StaleMarker(string path) => path + ".stale";

    /// <summary>The cache in <paramref name="root"/> has a thumbnail for the photo, made here or current when it came.</summary>
    public static bool HasCurrent(string root, long id)
    {
        var path = PathIn(root, id);
        return File.Exists(path) && !File.Exists(StaleMarker(path));
    }

    /// <summary>A thumbnail made before (not one kept from out of date: <see cref="GetOrCreateAsync"/> decides on those).</summary>
    public bool TryGetCached(long id, out string path)
    {
        path = GetPath(id);
        return File.Exists(path) && (Shared is null || !File.Exists(StaleMarker(path))); // markers only come from packs
    }

    /// <summary>
    /// Returns the cached thumbnail path, generating it if needed; null if nothing can render the file.
    /// Background requests yield to interactive ones.
    /// </summary>
    public async Task<string?> GetOrCreateAsync(long id, string sourcePath, CancellationToken ct = default, bool background = false)
    {
        if (TryGetCached(id, out var target)) return target;
        // One kept from out of date: until the photo is on this disk, it's the best there is.
        if (File.Exists(target) && (!File.Exists(sourcePath) || CloudFiles.IsOnlineOnly(sourcePath))) return target;
        if (background)
        {
            while (Volatile.Read(ref _interactive) > 0) await Task.Delay(100, ct);
        }
        else
        {
            Interlocked.Increment(ref _interactive);
        }
        try
        {
            var shared = Shared is { } fetch ? await fetch(id, ct) : null;
            if (shared is { Current: true } current)
            {
                await WriteBytesAsync(target, current.Jpeg, stale: false, ct);
                return target;
            }
            try
            {
                if (await MakeAsync(id, sourcePath, target, ct)) return target;
            }
            catch (Exception ex) when (ex is not OperationCanceledException && shared is not null)
            {
                Failed?.Invoke(sourcePath, ex);
            }
            if (shared is { } old)
            {
                await WriteBytesAsync(target, old.Jpeg, stale: true, ct);
                return target;
            }
            return File.Exists(target) ? target : null; // the stale one, if there was one
        }
        catch (Exception ex) when (ex is not OperationCanceledException) // WinRT surfaces codec failures as COMException
        {
            Failed?.Invoke(sourcePath, ex);
            return null;
        }
        finally
        {
            if (!background) Interlocked.Decrement(ref _interactive);
        }
    }

    /// <summary>Makes the thumbnail from the file (or the app's renderer); false if nothing here can.</summary>
    private async Task<bool> MakeAsync(long id, string sourcePath, string target, CancellationToken ct)
    {
        if (Renderer is { } renderer && await renderer(id, sourcePath, ct) is { } rendered)
        {
            using (rendered)
            using (var opaque = SoftwareBitmap.Convert(rendered, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore))
                await WriteJpegAsync(target, encoder => encoder.SetSoftwareBitmap(opaque), ct);
            return true;
        }

        var pixels = await _shell.GetAsync(sourcePath, RequestedSize, ct);
        if (pixels is not null)
        {
            await WriteJpegAsync(target, encoder => encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore,
                (uint)pixels.Width, (uint)pixels.Height, 96, 96, pixels.Bgra), ct);
            return true;
        }
        // Decoding a cloud-only placeholder would download it; wait until OneDrive has it locally.
        if (CloudFiles.IsOnlineOnly(sourcePath)) return false;

        await _fallbackGate.WaitAsync(ct);
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(sourcePath);
            using var bitmap = await FromCodecAsync(file) ?? await FromVideoAsync(file);
            if (bitmap is null) return false;
            using var opaque = SoftwareBitmap.Convert(bitmap, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore);
            await WriteJpegAsync(target, encoder => encoder.SetSoftwareBitmap(opaque), ct);
            return true;
        }
        finally
        {
            _fallbackGate.Release();
        }
    }

    private static async Task WriteBytesAsync(string target, byte[] jpeg, bool stale, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temp = target + $".{Environment.CurrentManagedThreadId}.tmp";
        await File.WriteAllBytesAsync(temp, jpeg, ct);
        File.Move(temp, target, overwrite: true);
        if (stale) await File.WriteAllBytesAsync(StaleMarker(target), [], ct);
        else File.Delete(StaleMarker(target));
    }

    private static async Task WriteJpegAsync(string target, Action<BitmapEncoder> setPixels, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        using var output = new InMemoryRandomAccessStream();
        var props = new BitmapPropertySet { ["ImageQuality"] = new BitmapTypedValue(0.85f, Windows.Foundation.PropertyType.Single) };
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, output, props);
        setPixels(encoder);
        await encoder.FlushAsync();
        output.Seek(0);
        var temp = target + $".{Environment.CurrentManagedThreadId}.tmp";
        await using (var fs = File.Create(temp))
            await output.AsStreamForRead().CopyToAsync(fs, ct);
        File.Move(temp, target, overwrite: true);
        File.Delete(StaleMarker(target)); // made here: current
    }

    /// <summary>
    /// Images: WIC decode scaled to thumbnail size and EXIF-oriented. Colour management is skipped — it made
    /// JPEG thumbnails 3x slower (58 vs 184 files/s at 4 threads); a P3 photo's tile is marginally less saturated.
    /// </summary>
    private static async Task<SoftwareBitmap?> FromCodecAsync(StorageFile file)
    {
        if (!MediaFormats.TryGetKind(file.Path, out var kind) || kind == MediaKind.Video) return null;
        try
        {
            using var stream = await file.OpenReadAsync();
            var decoder = await BitmapDecoder.CreateAsync(stream);
            if (await FromHeifPreviewAsync(decoder) is { } preview) return preview;
            var scale = Math.Min(1.0, RequestedSize / (double)Math.Max(decoder.OrientedPixelWidth, decoder.OrientedPixelHeight));
            var transform = new BitmapTransform
            {
                ScaledWidth = (uint)Math.Max(1, decoder.PixelWidth * scale),
                ScaledHeight = (uint)Math.Max(1, decoder.PixelHeight * scale),
                InterpolationMode = BitmapInterpolationMode.Fant,
            };
            return await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, transform,
                ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage);
        }
        catch (Exception ex) when (ex is ArgumentException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    /// <summary>
    /// HEIC files carry a small HEVC preview (iPhone ≈ 357×201 for 18 MP). HEVC decoding is limited by per-frame
    /// overhead rather than size, and the preview decodes ~2x faster than the full image (12 vs 6 files/s at
    /// 16 threads). Only used when it's big enough for a tile and has the image's orientation.
    /// </summary>
    private static async Task<SoftwareBitmap?> FromHeifPreviewAsync(BitmapDecoder decoder)
    {
        if (decoder.DecoderInformation?.CodecId != BitmapDecoder.HeifDecoderId) return null;
        try
        {
            using var preview = await decoder.GetThumbnailAsync();
            var previewDecoder = await BitmapDecoder.CreateAsync(preview);
            if (Math.Max(previewDecoder.PixelWidth, previewDecoder.PixelHeight) < 300) return null;
            if (previewDecoder.PixelWidth > previewDecoder.PixelHeight != decoder.OrientedPixelWidth > decoder.OrientedPixelHeight) return null;
            return await previewDecoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
        }
        catch (Exception ex) when (ex is ArgumentException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    /// <summary>Videos: a frame near the start via Media Foundation (MediaComposition).</summary>
    private static async Task<SoftwareBitmap?> FromVideoAsync(StorageFile file)
    {
        if (!MediaFormats.TryGetKind(file.Path, out var kind) || kind != MediaKind.Video) return null;
        try
        {
            var clip = await MediaClip.CreateFromFileAsync(file);
            var composition = new MediaComposition();
            composition.Clips.Add(clip);
            var at = TimeSpan.FromMilliseconds(Math.Min(1000, clip.OriginalDuration.TotalMilliseconds / 2));
            using var frame = await composition.GetThumbnailAsync(at, 0, RequestedSize, VideoFramePrecision.NearestKeyFrame);
            var decoder = await BitmapDecoder.CreateAsync(frame);
            return await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
        }
        catch (Exception ex) when (ex is ArgumentException or System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            return null;
        }
    }

    public void Invalidate(IEnumerable<long> ids)
    {
        foreach (var id in ids)
        {
            try
            {
                File.Delete(GetPath(id));
                File.Delete(StaleMarker(GetPath(id)));
            }
            catch (IOException)
            {
            }
        }
    }

    public void Dispose()
    {
        _shell.Dispose();
        _fallbackGate.Dispose();
    }
}
