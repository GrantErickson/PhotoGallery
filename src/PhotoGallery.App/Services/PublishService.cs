using PhotoGallery.Core;
using PhotoGallery.Core.Cloud;

namespace PhotoGallery.App.Services;

/// <summary>
/// Publishes to OneDrive in the background (Settings › Publish to OneDrive): a pass every few minutes, the next straight
/// away while there's more to send, and one when a setting changes. Started only in the copy of the app doing the
/// background work, so two copies open on the same data don't publish twice. Events are raised on a background thread.
/// </summary>
public sealed class PublishService(AppServices services)
{
    private static readonly TimeSpan Every = TimeSpan.FromMinutes(5);
    private readonly SemaphoreSlim _wake = new(0);
    private OneDrivePublisher? _publisher;
    private int _started;

    /// <summary>A pass started or ended.</summary>
    public event Action? StateChanged;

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
        _ = Task.Run(LoopAsync);
    }

    /// <summary>A published album's address on OneDrive's website, "" if OneDrive gives none, or null if it's gone from OneDrive.</summary>
    public Task<string?> GetAlbumWebUrlAsync(Core.Data.PublishedAlbum album, CancellationToken ct = default) =>
        Publisher.GetAlbumWebUrlAsync(album, ct);

    /// <summary>A setting changed, or the user asked: a pass now.</summary>
    public void Nudge()
    {
        if (_started == 1) _wake.Release();
    }

    private async Task LoopAsync()
    {
        while (true)
        {
            var more = false;
            var options = Options;
            if (options.Any || HasChosenAlbums())
            {
                IsWorking = true;
                StateChanged?.Invoke();
                try
                {
                    var result = await Publisher.RunAsync(options);
                    more = result.MoreToDo;
                    Problem = null;
                }
                catch (OneDriveWebUnavailableException)
                {
                    Problem = "Waiting for OneDrive: connect it above, under Live Photos and people.";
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
                StateChanged?.Invoke();
            }
            if (more) continue;
            await _wake.WaitAsync(Every);
            while (_wake.CurrentCount > 0) await _wake.WaitAsync(); // several nudges at once: one pass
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
}
