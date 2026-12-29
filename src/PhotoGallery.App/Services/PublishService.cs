using PhotoGallery.Core;
using PhotoGallery.Core.Cloud;

namespace PhotoGallery.App.Services;

/// <summary>
/// Publishes to OneDrive in the background (Settings › Publish to OneDrive): a pass every few minutes, the next straight
/// away while there's more to send, and one when a setting changes or the OneDrive sign-in comes back. Each pass first
/// brings here what changed in OneDrive's albums (<see cref="OneDriveAlbumSync"/>: albums made there come here, linked
/// both ways), through the Graph sign-in, so that goes on even while publishing waits for its own sign-in. Started only
/// in the copy of the app doing the background work, so two copies open on the same data don't publish twice (a minute
/// after it starts, or straight away when an album is shared). Events are raised on a background thread.
/// </summary>
public sealed class PublishService(AppServices services)
{
    private static readonly TimeSpan Every = TimeSpan.FromMinutes(5);
    /// <summary>OneDrive's albums are read at most this often, however often publishing is nudged.</summary>
    private static readonly TimeSpan AlbumsAtMost = TimeSpan.FromSeconds(30);
    private readonly SemaphoreSlim _wake = new(0);
    private OneDrivePublisher? _publisher;
    private GraphAlbumReader? _albumReader;
    private OneDriveAlbumSync? _albumSync;
    private DateTime _albumsRead;
    private int _started;

    /// <summary>A pass started or ended.</summary>
    public event Action? StateChanged;

    /// <summary>Albums that reached OneDrive in the last pass, by name.</summary>
    public event Action<IReadOnlyList<string>>? AlbumsArrived;

    /// <summary>Albums here that changed, came or went because of changes made in OneDrive.</summary>
    public event Action<AlbumSyncResult>? AlbumsChangedInOneDrive;

    private GraphAlbumReader AlbumReader => LazyInitializer.EnsureInitialized(ref _albumReader, () => new GraphAlbumReader(services.OneDrive));

    private OneDriveAlbumSync AlbumSync =>
        LazyInitializer.EnsureInitialized(ref _albumSync, () => new OneDriveAlbumSync(AlbumReader, services.Published, services.Settings));

    /// <summary>How many photos in a linked album's OneDrive album aren't on this PC (as of the last read; 0 if not read yet).</summary>
    public int AlbumPhotosNotHere(long albumId) => _albumSync?.NotHere(albumId) ?? 0;

    /// <summary>Why publishing is waiting (not connected, OneDrive unreachable), or null.</summary>
    public string? Problem { get; private set; }

    public bool IsWorking { get; private set; }

    public bool IsStarted => _started == 1;

    public PublishOptions Options
    {
        get
        {
            var s = services.Settings;
            return new PublishOptions(s.PublishCaptions, s.PublishTags, s.PublishAlbums, s.PublishFavoritesMinStars);
        }
    }

    private OneDrivePublisher Publisher =>
        LazyInitializer.EnsureInitialized(ref _publisher, () => new OneDrivePublisher(new OneDrivePublishClient(services.WebSession), services.Published));

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1) return;
        // Signed in (again): what was waiting for OneDrive goes now, not at the next round.
        services.WebSession.Connected += Nudge;
        services.WebSession.SignedInAgain += Nudge;
        _ = Task.Run(LoopAsync);
    }

    /// <summary>
    /// The user is waiting (an album shared): a pass now, starting publishing first if this copy does the background
    /// work but hasn't started it yet (it waits a minute after the app opens).
    /// </summary>
    public void PublishNow()
    {
        if (services.OwnsBackgroundWork) Start();
        Nudge();
    }

    /// <summary>
    /// A published album's address on OneDrive's website, "" if OneDrive gives none, or null if it's gone from OneDrive.
    /// Asked through the Graph sign-in when there is one (it renews itself), else publishing's.
    /// </summary>
    public async Task<string?> GetAlbumWebUrlAsync(Core.Data.PublishedAlbum album, CancellationToken ct = default)
    {
        if (services.OneDrive.IsSignedIn || await services.OneDrive.TrySignInSilentAsync(ct))
        {
            try
            {
                return await AlbumReader.GetWebUrlAsync(album.OneDriveAlbumId, ct);
            }
            catch (HttpRequestException ex)
            {
                Log.Info($"Sharing: Graph couldn't give an album's address ({(int?)ex.StatusCode}); asking OneDrive's website instead");
            }
        }
        return await Publisher.GetAlbumWebUrlAsync(album, ct);
    }

    /// <summary>A setting changed, or the user asked: a pass now.</summary>
    public void Nudge()
    {
        if (_started == 1) _wake.Release();
    }

    private async Task LoopAsync()
    {
        while (true)
        {
            if (!services.Sharing.InCharge) // a shared library: the computer in charge publishes what was made on any of them
            {
                IsWorking = false;
                Problem = null;
                await _wake.WaitAsync(Every);
                continue;
            }
            if (DateTime.UtcNow - _albumsRead >= AlbumsAtMost) await SyncAlbumsAsync();
            var more = false;
            var options = Options;
            if (options.Any || HasChosenAlbums())
            {
                IsWorking = true;
                StateChanged?.Invoke();
                var albumsBefore = PublishedAlbums();
                try
                {
                    var result = await Publisher.RunAsync(options);
                    more = result.MoreToDo;
                    Problem = null;
                }
                catch (OneDriveWebUnavailableException)
                {
                    Problem = services.WebSession.NeedsSignIn
                        ? "OneDrive needs you to sign in again, in Settings › Live Photos and people."
                        : "Waiting for OneDrive: connect it in Settings › Live Photos and people.";
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
                {
                    Problem = $"OneDrive couldn't be reached ({ex.Message}); trying again in a few minutes.";
                    Log.Info($"Publish: OneDrive couldn't be reached ({ex.Message})");
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Problem = $"Couldn't publish to OneDrive: {ex.Message}";
                    Log.Error("Publishing to OneDrive failed", ex);
                }
                IsWorking = false;
                NotePublished();
                if (albumsBefore is not null && PublishedAlbums() is { } albumsAfter &&
                    albumsAfter.Where(a => !albumsBefore.ContainsKey(a.Key)).Select(a => a.Value).ToList() is { Count: > 0 } arrived)
                    AlbumsArrived?.Invoke(arrived);
                StateChanged?.Invoke();
            }
            if (more) continue;
            await _wake.WaitAsync(Every);
            while (_wake.CurrentCount > 0) await _wake.WaitAsync(); // several nudges at once: one pass
        }
    }

    /// <summary>Brings here what changed in OneDrive's albums, when signed in to OneDrive (Graph).</summary>
    private async Task SyncAlbumsAsync()
    {
        _albumsRead = DateTime.UtcNow;
        AlbumSyncResult result;
        try
        {
            if (!services.OneDrive.IsSignedIn && !await services.OneDrive.TrySignInSilentAsync()) return;
            result = await AlbumSync.RunAsync(services.Settings.PublishAlbums);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException or InvalidDataException or
                                       System.Text.Json.JsonException or InvalidOperationException)
        {
            Log.Info($"OneDrive albums: couldn't read them this time ({ex.GetType().Name})");
            return;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.Error("OneDrive albums: bringing changes here failed", ex);
            return;
        }
        if (!result.Any) return;
        AlbumsChangedInOneDrive?.Invoke(result);
        StateChanged?.Invoke();
    }

    /// <summary>The sync hears which albums publishing just changed in OneDrive (see <see cref="OneDriveAlbumSync.NotePublished"/>).</summary>
    private void NotePublished()
    {
        try
        {
            _albumSync?.NotePublished();
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException)
        {
            Log.Error("OneDrive albums: couldn't read what publishing changed", ex);
        }
    }

    /// <summary>Albums shared on their own (an album's Share) go even with every part of publishing off.</summary>
    private bool HasChosenAlbums()
    {
        try
        {
            return services.Published.HasChosenAlbums();
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException)
        {
            Log.Error("Publish: couldn't read the albums to share", ex);
            return false;
        }
    }

    /// <summary>The albums in OneDrive from here (id → name), or null if they couldn't be read.</summary>
    private Dictionary<long, string>? PublishedAlbums()
    {
        try
        {
            return services.Published.GetPublishedAlbums().ToDictionary(a => a.AlbumId, a => a.Name);
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException)
        {
            Log.Error("Publish: couldn't read the published albums", ex);
            return null;
        }
    }
}
