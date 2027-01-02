using System.Globalization;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.Graphics.Canvas;
using PhotoGallery.App.Editing;
using PhotoGallery.Core;
using PhotoGallery.Core.Cloud;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Media.FaceAnalysis;

namespace PhotoGallery.App.Imaging;

/// <summary>
/// Makes an avatar for a person: crops their photo to the face box OneDrive found for them. Photos without a box
/// fall back to Windows' on-device face detector (detection only, no recognition): the largest face among a few of
/// the person's photos. Results (and "no usable face") are cached on disk per person. Also crops single faces, to
/// look at when telling who someone is.
/// </summary>
public sealed class FaceCropper(string cacheDirectory)
{
    private const int DetectSize = 1600;
    private const int OutputSize = 256;
    private const int SampleSize = 192;
    /// <summary>Faces smaller than this fraction of the photo's short side make poor avatars.</summary>
    private const double MinFaceFraction = 0.08;
    /// <summary>Good enough to stop looking at more candidates.</summary>
    private const double GoodFaceFraction = 0.22;

    private readonly SemaphoreSlim _gate = new(2);
    private FaceDetector? _detector;

    /// <summary>A shared library's picture of a person (Sync.FacePacks.ReadAsync): used rather than making one here.</summary>
    public Func<long, CancellationToken, Task<byte[]?>>? Shared { get; set; }

    /// <summary>A picture was made here of a person, from a photo: for a shared library to pass on (Sync.FacePacks.Add).</summary>
    public Action<long, long, string>? Made { get; set; }

    /// <summary>Forgets every avatar (after people or face boxes change); they're re-cropped when next shown.</summary>
    public void Clear()
    {
        if (!Directory.Exists(cacheDirectory)) return;
        foreach (var file in Directory.EnumerateFiles(cacheDirectory))
        {
            if (Path.GetFileName(file).StartsWith('.')) continue; // a mark, not a picture
            try { File.Delete(file); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// Forgets every avatar once: those made before changes from other computers said whose to make again may show a
    /// picture chosen since on another computer wrongly.
    /// </summary>
    public void ClearOnce(string mark)
    {
        var path = Path.Combine(cacheDirectory, "." + mark);
        if (File.Exists(path)) return;
        Clear();
        try { Directory.CreateDirectory(cacheDirectory); File.WriteAllText(path, ""); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>Forgets these people's avatars (their faces changed); they're re-cropped when next shown.</summary>
    public void Forget(IEnumerable<long> personIds)
    {
        foreach (var id in personIds)
        {
            var target = Path.Combine(cacheDirectory, $"{id}.jpg");
            try { File.Delete(target); File.Delete(target + ".none"); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// A crop made before, without making one: true if the person has been tried (<paramref name="path"/> is their face,
    /// or null if none of their photos had a usable one); false if not yet.
    /// </summary>
    public bool TryGetCached(long personId, out string? path)
    {
        var target = Path.Combine(cacheDirectory, $"{personId}.jpg");
        path = File.Exists(target) ? target : null;
        return path is not null || File.Exists(target + ".none");
    }

    /// <summary>
    /// Path of a square face crop for the person, or null if none of the candidates has a usable face. Candidates
    /// with a face box (fractions of the upright photo) are cropped to it directly. In a shared library the picture
    /// another computer made is used if there is one, and one made here is passed on.
    /// </summary>
    public async Task<string?> GetOrCreateAsync(long personId, IEnumerable<(long MediaId, string Path, FaceBox? Box)> candidates)
    {
        var target = Path.Combine(cacheDirectory, $"{personId}.jpg");
        var miss = target + ".none";
        if (File.Exists(target)) return target;
        if (File.Exists(miss)) return null;

        await _gate.WaitAsync();
        try
        {
            if (File.Exists(target)) return target;
            Directory.CreateDirectory(cacheDirectory);
            if (Shared is { } fetch && await fetch(personId, CancellationToken.None) is { } jpeg)
            {
                await File.WriteAllBytesAsync(target, jpeg);
                return target;
            }
            if (!FaceDetector.IsSupported) return null;
            _detector ??= await FaceDetector.CreateAsync();

            (CanvasBitmap Bitmap, BitmapBounds Face, double Fraction)? best = null;
            long from = 0;
            foreach (var (mediaId, path, box) in candidates)
            {
                if (box is { } known)
                {
                    if (await KnownFaceAsync(path, known) is not { } face) continue;
                    best?.Bitmap.Dispose();
                    best = face;
                    from = mediaId;
                    break;
                }
                var found = await LargestFaceAsync(path);
                if (found is null) continue;
                if (best is null || found.Value.Fraction > best.Value.Fraction)
                {
                    best?.Bitmap.Dispose();
                    best = found;
                    from = mediaId;
                }
                else
                {
                    found.Value.Bitmap.Dispose();
                }
                if (best.Value.Fraction >= GoodFaceFraction) break;
            }

            if (best is not { } choice)
            {
                await File.WriteAllTextAsync(miss, "");
                return null;
            }
            using (choice.Bitmap)
                await SaveCropAsync(choice.Bitmap, choice.Face, target, OutputSize);
            Made?.Invoke(personId, from, target);
            return target;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.Error($"Face crop failed for person {personId}", ex);
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// A square crop around one face (OneDrive's box, fractions of the upright photo), cached per photo and face; null
    /// if the photo can't be read. Small faces are decoded from a bigger picture so they come out about as sharp.
    /// </summary>
    public async Task<string?> GetSampleAsync(long mediaId, string path, FaceBox box)
    {
        var folder = Path.Combine(cacheDirectory, "samples");
        var target = Path.Combine(folder, string.Create(CultureInfo.InvariantCulture, $"{mediaId}-{box.X:F4}-{box.Y:F4}-{box.Width:F4}.jpg"));
        if (File.Exists(target)) return target;
        await _gate.WaitAsync();
        try
        {
            if (File.Exists(target)) return target;
            Directory.CreateDirectory(folder);
            var decode = (int)Math.Clamp(SampleSize / (Math.Max(box.Width, box.Height) * 1.8), 1024, 4096);
            using var source = await EditRenderer.LoadAsync(path, decode);
            double width = source.SizeInPixels.Width, height = source.SizeInPixels.Height;
            var (x, y, w, h) = box.In(width, height);
            var face = new BitmapBounds
            {
                X = (uint)Math.Clamp(Math.Round(x), 0, width - 1), Y = (uint)Math.Clamp(Math.Round(y), 0, height - 1),
                Width = (uint)Math.Max(1, Math.Round(w)), Height = (uint)Math.Max(1, Math.Round(h)),
            };
            await SaveCropAsync(source, face, target, SampleSize);
            return target;
        }
        catch (Exception ex) when (ex is ArgumentException or System.Runtime.InteropServices.COMException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The photo with OneDrive's box for this person's face, if the face is big enough for an avatar.</summary>
    private static async Task<(CanvasBitmap Bitmap, BitmapBounds Face, double Fraction)?> KnownFaceAsync(string path, FaceBox box)
    {
        try
        {
            var source = await EditRenderer.LoadAsync(path, DetectSize);
            double width = source.SizeInPixels.Width, height = source.SizeInPixels.Height;
            var (x, y, w, h) = box.In(width, height);
            var face = new BitmapBounds
            {
                X = (uint)Math.Clamp(Math.Round(x), 0, width - 1), Y = (uint)Math.Clamp(Math.Round(y), 0, height - 1),
                Width = (uint)Math.Max(1, Math.Round(w)), Height = (uint)Math.Max(1, Math.Round(h)),
            };
            if (face.Height < 48)
            {
                source.Dispose();
                return null;
            }
            return (source, face, face.Height / Math.Min(width, height));
        }
        catch (Exception ex) when (ex is ArgumentException or System.Runtime.InteropServices.COMException or FileNotFoundException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private async Task<(CanvasBitmap Bitmap, BitmapBounds Face, double Fraction)?> LargestFaceAsync(string path)
    {
        CanvasBitmap? source = null;
        try
        {
            source = await EditRenderer.LoadAsync(path, DetectSize);
            using var bgra = SoftwareBitmap.CreateCopyFromBuffer(source.GetPixelBytes().AsBuffer(), BitmapPixelFormat.Bgra8,
                (int)source.SizeInPixels.Width, (int)source.SizeInPixels.Height, BitmapAlphaMode.Premultiplied);
            var format = FaceDetector.GetSupportedBitmapPixelFormats().Contains(BitmapPixelFormat.Gray8) ? BitmapPixelFormat.Gray8 : BitmapPixelFormat.Nv12;
            using var gray = SoftwareBitmap.Convert(bgra, format);
            var faces = await _detector!.DetectFacesAsync(gray);
            if (faces.Count == 0) return Discard();
            var face = faces.MaxBy(f => f.FaceBox.Width * f.FaceBox.Height)!.FaceBox;
            var fraction = face.Height / (double)Math.Min(source.SizeInPixels.Width, source.SizeInPixels.Height);
            if (fraction < MinFaceFraction) return Discard();
            var result = (source, face, fraction);
            source = null; // ownership passes to the caller
            return result;
        }
        catch (Exception ex) when (ex is ArgumentException or System.Runtime.InteropServices.COMException or FileNotFoundException)
        {
            return Discard();
        }

        (CanvasBitmap, BitmapBounds, double)? Discard()
        {
            source?.Dispose();
            return null;
        }
    }

    private static async Task SaveCropAsync(CanvasBitmap source, BitmapBounds face, string target, int size)
    {
        // Pad the face box so the avatar shows the head rather than just the features.
        double width = source.SizeInPixels.Width, height = source.SizeInPixels.Height;
        var side = Math.Min(Math.Max(face.Width, face.Height) * 1.8, Math.Min(width, height));
        var x = Math.Clamp(face.X + face.Width / 2.0 - side / 2, 0, width - side);
        var y = Math.Clamp(face.Y + face.Height / 2.0 - side / 2, 0, height - side);
        using var crop = new CanvasRenderTarget(EditRenderer.Device, size, size, 96);
        // Source rectangles are in DIPs, which differ from pixels unless the photo says 96 DPI (JPEGs often say 72).
        var dips = source.Size.Width / width;
        using (var session = crop.CreateDrawingSession())
            session.DrawImage(source, new Rect(0, 0, size, size), new Rect(x * dips, y * dips, side * dips, side * dips));
        await crop.SaveAsync(target, CanvasBitmapFileFormat.Jpeg, 0.9f);
    }
}
