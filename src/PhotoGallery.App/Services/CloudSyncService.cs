using System.Globalization;
using PhotoGallery.Core;
using PhotoGallery.Core.Cloud;

namespace PhotoGallery.App.Services;

/// <summary>
/// Keeps OneDrive tags and people up to date: after sign-in, daily, or on request. Tags come through Graph; people,
/// their names and face positions through the OneDrive web session (a full read of every photo's faces monthly or
/// on request, otherwise just the newest photos).
/// </summary>
public sealed class CloudSyncService(AppServices services)
{
    private static readonly TimeSpan MaxAge = TimeSpan.FromDays(1);
    private static readonly TimeSpan FullScanAge = TimeSpan.FromDays(30);
    private int _running;

    /// <summary>Status text for the status bar / settings (raised on a background thread).</summary>
    public event Action<string>? StatusChanged;

    /// <summary>Raised when new tags/people were stored; views should re-query.</summary>
    public event Action? Completed;

    public bool IsRunning => _running == 1;

    public DateTime? LastSync => SyncTime(OneDriveMetadataSync.LastSyncKey);
    public DateTime? LastFaceSync => SyncTime(OneDriveFaceSync.LastSyncKey);
    public DateTime? LastFullFaceScan => SyncTime(OneDriveFaceSync.LastFullScanKey);

    private DateTime? SyncTime(string key) =>
        DateTime.TryParse(services.Media.GetSyncValue(key), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var when) ? when : null;

    private static bool Stale(DateTime? last, TimeSpan age) => last is null || DateTime.UtcNow - last > age;

    /// <summary>How many items, and photos, OneDrive had the last time each was read to the end: what a read is part-way to.</summary>
    private const string TagItemsKey = "OneDriveMetadataItems", FacePhotosKey = "OneDriveFacesPhotos";

    private int? LastCount(string key) =>
        int.TryParse(services.Media.GetSyncValue(key), NumberStyles.None, CultureInfo.InvariantCulture, out var count) && count > 0 ? count : null;

    /// <summary>Syncs whatever is connected and older than a day.</summary>
    public void SyncIfStale()
    {
        var tags = services.OneDrive.IsSignedIn && Stale(LastSync, MaxAge);
        var people = services.PeopleOnline.IsConnected && Stale(LastFaceSync, MaxAge);
        if (tags || people) Start(tags: tags, people: people);
    }

    /// <param name="fullFaceScan">Re-read every photo's faces rather than only the newest.</param>
    public void Start(bool fullFaceScan = false, bool tags = true, bool people = true)
    {
        if (!services.OwnsBackgroundWork)
        {
            StatusChanged?.Invoke("Another copy of Photo Gallery is open, and syncs with OneDrive until it closes.");
            return;
        }
        if (!services.Sharing.InCharge)
        {
            StatusChanged?.Invoke("The computer in charge of the shared library reads tags and people from OneDrive.");
            return;
        }
        if (Interlocked.Exchange(ref _running, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            var messages = new List<string>();
            try
            {
                var readTags = tags && services.OneDrive.IsSignedIn;
                var readPeople = people && services.PeopleOnline.IsConnected;
                var steps = (readTags ? 1 : 0) + (readPeople ? 1 : 0);
                if (readTags)
                {
                    try
                    {
                        var before = LastCount(TagItemsKey);
                        StatusChanged?.Invoke(ReadProgress.Text(1, steps, "reading tags", null, before, "files in OneDrive"));
                        var sync = new OneDriveMetadataSync(services.OneDrive, services.Database, services.Media, services.Settings);
                        // Once people come from the web session, the list's pre-merge person ids would only add duplicates.
                        var result = await sync.RunAsync(includePeople: LastFaceSync is null, new Progress<MetadataSyncProgress>(p =>
                            StatusChanged?.Invoke(ReadProgress.Text(1, steps, "reading tags", p.ItemsRead, before, "files in OneDrive"))));
                        Log.Info($"OneDrive metadata sync: {result}");
                        services.Media.SetSyncValue(TagItemsKey, result.ItemsRead.ToString(CultureInfo.InvariantCulture));
                        // OneDrive lists every file it holds, documents too: said, so its count isn't taken for the library's.
                        messages.Add($"{result.Tagged:N0} photos tagged ({result.Matched:N0} of OneDrive's {result.ItemsRead:N0} files are in the library)");
                        Completed?.Invoke();
                    }
                    catch (Exception ex)
                    {
                        Log.Error("OneDrive metadata sync failed", ex);
                        messages.Add(OneDriveClient.IsPassingRefusal(ex)
                            ? "OneDrive isn't giving out tags right now, as happens at times; Photo Gallery asks again later by itself"
                            : $"couldn't read tags: {ex.Message}");
                    }
                }

                if (readPeople)
                {
                    try
                    {
                        var full = fullFaceScan || Stale(LastFullFaceScan, FullScanAge);
                        // Only a read of every photo has an end to be part-way to; a check for new faces stops when it has them.
                        var doing = full ? "reading people and faces" : "checking for new faces";
                        var before = full ? LastCount(FacePhotosKey) : null;
                        StatusChanged?.Invoke(ReadProgress.Text(steps, steps, doing, null, before, "photos in OneDrive"));
                        var sync = new OneDriveFaceSync(services.PeopleOnline, services.Database, services.Media, services.Settings) { MeasureShown = MeasureShownAsync };
                        var result = await sync.RunAsync(full, new Progress<FaceSyncProgress>(p =>
                            StatusChanged?.Invoke(ReadProgress.Text(steps, steps, doing, p.PhotosRead, before, "photos in OneDrive"))));
                        Log.Info($"OneDrive face sync: {result}");
                        if (full) services.Media.SetSyncValue(FacePhotosKey, result.PhotosRead.ToString(CultureInfo.InvariantCulture));
                        // Avatars are re-cropped from the new face boxes: only those of the people a face changed for
                        // (all 3,000 after every check made People slow to show its faces each time).
                        if (sync.EveryoneChanged) services.Faces.Clear();
                        else services.Faces.Forget(sync.PeopleChanged);
                        messages.Add($"{result.People:N0} people, {result.Named:N0} named" +
                                     (full ? $" ({result.PhotosMatched:N0} of OneDrive's {result.PhotosRead:N0} photos are in the library)" : ""));
                        Completed?.Invoke();
                    }
                    catch (Exception ex)
                    {
                        Log.Error("OneDrive face sync failed", ex);
                        messages.Add(ex is OneDriveWebUnavailableException
                            ? "people weren't read: OneDrive needs signing in again, in Settings under Live Photos and people"
                            : $"couldn't read people: {ex.Message}");
                    }
                }

                StatusChanged?.Invoke(messages.Count == 0 ? "" : "OneDrive: " + string.Join(" · ", messages));
            }
            finally
            {
                Interlocked.Exchange(ref _running, 0);
            }
        });
    }
    /// <summary>A photo's size as it's shown (upright, cropped as the file says), by opening it the way the viewer does; null if it can't be opened.</summary>
    private static async Task<(int Width, int Height)?> MeasureShownAsync(string path, CancellationToken ct)
    {
        try
        {
            var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(path).AsTask(ct);
            using var stream = await file.OpenReadAsync().AsTask(ct);
            var decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(stream).AsTask(ct);
            return ((int)decoder.OrientedPixelWidth, (int)decoder.OrientedPixelHeight);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Log.Info($"OneDrive face sync: couldn't open {path} to measure it ({e.Message}); the library's size is used");
            return null;
        }
    }
}
