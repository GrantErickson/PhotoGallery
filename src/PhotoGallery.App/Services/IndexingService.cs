using PhotoGallery.Core.Data;
using PhotoGallery.Core.Indexing;

namespace PhotoGallery.App.Services;

/// <summary>
/// Runs the incremental indexer on startup and whenever the watcher sees changes (coalescing requests that
/// arrive mid-run), then warms grid thumbnails in the background. Events are raised on background threads.
/// </summary>
public sealed class IndexingService(AppServices services)
{
    private readonly Lock _gate = new();
    private LibraryWatcher? _watcher;
    private Task? _running;
    private bool _pending;
    /// <summary>Holds on indexing (<see cref="HoldAsync"/>); runs asked for meanwhile wait until the last is let go.</summary>
    private int _holds;
    /// <summary>The run loop is going (set and cleared under the gate, unlike the task's own completion).</summary>
    private bool _looping;

    /// <summary>What the last index run said: the status bar says it again once thumbnails have been built.</summary>
    private string? _indexed;
    private CancellationTokenSource _warmCts = new();

    public event Action<IndexProgress>? ProgressChanged;
    /// <summary>The library contents changed; views should re-query.</summary>
    public event Action? LibraryChanged;
    public event Action<string?>? StatusChanged;

    public bool IsRunning { get; private set; }

    /// <summary>For other background work that changes what views show (e.g. which photos are utility shots).</summary>
    public void RaiseLibraryChanged() => LibraryChanged?.Invoke();

    public void Start()
    {
        RestartWatcher();
        RequestIndex();
    }

    public void RestartWatcher()
    {
        if (!services.OwnsBackgroundWork) return; // the other open copy watches
        _watcher?.Dispose();
        _watcher = new LibraryWatcher(services.Settings.LibraryRoots);
        _watcher.Changed += RequestIndex;
    }

    /// <summary>Indexes a single new file immediately (under whichever library root contains it).</summary>
    public PhotoGallery.Core.Media.MediaItem? IndexFileNow(string path)
    {
        var root = services.Settings.LibraryRoots.FirstOrDefault(r =>
            path.StartsWith(Path.TrimEndingDirectorySeparator(r) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        // Copies land in an already-indexed folder, so that folder can stand in for the root (e.g. roots given as 8.3 paths).
        root ??= Path.GetDirectoryName(path);
        if (root is null) return null;
        var item = new LibraryIndexer(services.Database, services.Media).IndexFile(path, root);
        if (item is not null) LibraryChanged?.Invoke();
        return item;
    }

    public void RequestIndex()
    {
        if (!services.OwnsBackgroundWork)
        {
            // Two indexers on one database would trip over each other. Single new files still go in (IndexFileNow).
            StatusChanged?.Invoke("Another copy of Photo Gallery is open, and does the indexing until it closes.");
            return;
        }
        lock (_gate)
        {
            if (_looping && _running is { IsCompleted: false } || _holds > 0) // (a loop that died unexpectedly is restarted)
            {
                _pending = true;
                return;
            }
            _looping = true;
            _running = Task.Run(RunLoopAsync);
        }
    }

    /// <summary>
    /// Keeps the indexer from reading the library (waiting for a run in progress to finish) until the result is disposed:
    /// for a file being swapped for a compressed copy, which it mustn't read halfway. Runs asked for meanwhile happen after.
    /// </summary>
    public async Task<IDisposable> HoldAsync(CancellationToken ct)
    {
        Task? running;
        lock (_gate)
        {
            _holds++;
            running = _running;
        }
        try
        {
            if (running is not null) await running.WaitAsync(ct);
        }
        catch
        {
            Release();
            throw;
        }
        return new Hold(this);
    }

    /// <summary>
    /// Like <see cref="HoldAsync"/> without waiting: no new runs and no thumbnail building until the result is disposed (a
    /// run in progress finishes). For joining a shared library, which replaces this one.
    /// </summary>
    public IDisposable Pause()
    {
        lock (_gate) _holds++;
        _warmCts.Cancel();
        return new Hold(this);
    }

    private bool _warmWaiting; // a run ended during a hold: its thumbnails are built when the hold is let go

    private void Release()
    {
        bool resume, warm;
        lock (_gate)
        {
            _holds--;
            resume = _holds == 0 && _pending;
            if (resume) _pending = false;
            warm = _holds == 0 && !resume && _warmWaiting && !_looping;
            if (warm)
            {
                _warmWaiting = false;
                _warmCts = new CancellationTokenSource();
            }
        }
        if (resume) RequestIndex();
        if (warm) _ = Task.Run(() => WarmThumbnailsAsync(_warmCts.Token));
    }

    private sealed class Hold(IndexingService owner) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) owner.Release();
        }
    }

    private async Task RunLoopAsync()
    {
        while (true)
        {
            await _warmCts.CancelAsync();
            IsRunning = true;
            IndexResult? result = null;
            try
            {
                var indexer = new LibraryIndexer(services.Database, services.Media);
                indexer.ItemsChanged += services.Thumbnails.Invalidate;
                result = await indexer.RunAsync(services.Settings.LibraryRoots, new SyncProgress(p => ProgressChanged?.Invoke(p)));
            }
            catch (Exception ex)
            {
                StatusChanged?.Invoke($"Indexing failed: {ex.Message}");
            }
            finally
            {
                IsRunning = false;
            }

            if (result is not null)
            {
                _indexed = result.Added + result.Updated + result.Removed == 0
                    ? $"Library up to date · {result.Found:N0} files"
                    : $"Indexed {result.Found:N0} files · {result.Added:N0} new, {result.Updated:N0} changed, {result.Removed:N0} removed";
                StatusChanged?.Invoke(_indexed);
                if (result.Added + result.Updated + result.Removed > 0) LibraryChanged?.Invoke();
                EstimateLocations();
            }

            lock (_gate)
            {
                if (!_pending)
                {
                    _looping = false;
                    if (_holds > 0)
                    {
                        _warmWaiting = true;
                        return;
                    }
                    _warmCts = new CancellationTokenSource();
                    _ = Task.Run(() => WarmThumbnailsAsync(_warmCts.Token));
                    return;
                }
                if (_holds > 0)
                {
                    _looping = false; // still pending: the run starts when the hold is let go
                    return;
                }
                _pending = false;
            }
        }
    }

    /// <summary>
    /// Gives photos without a location the one taken nearest in time (or takes estimates away when switched off). After
    /// every index run, since new photos can place others; when nothing changed it's a fraction of a second.
    /// </summary>
    public void EstimateLocations()
    {
        if (!services.Sharing.InCharge) return; // a shared library: the computer in charge works them out for all
        try
        {
            var changed = services.Settings.EstimateLocations ? services.Locations.EstimateAll() : services.Locations.ClearEstimates();
            if (changed == 0) return;
            PhotoGallery.Core.Log.Info($"Approximate locations: {changed:N0} changed");
            services.PlacesOnline.Nudge(); // the park or restaurant at the new ones
            LibraryChanged?.Invoke();
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex)
        {
            PhotoGallery.Core.Log.Error("Estimating locations failed", ex);
        }
    }

    /// <summary>Pre-builds thumbnails newest-first so scrolling back through years is instant.</summary>
    private async Task WarmThumbnailsAsync(CancellationToken ct)
    {
        try
        {
            var items = services.Media.Query(new MediaFilter { IncludeScreenshots = true });
            var missing = items.Where(i => !services.Thumbnails.TryGetCached(i.Id, out _)).Select(i => i.Id).ToList();
            services.Sharpness.Nudge(); // new photos to measure and compare
            services.Similar.Nudge();
            services.PlacesOnline.Nudge();
            if (missing.Count == 0) return;
            var done = 0;
            try
            {
                await Parallel.ForEachAsync(missing, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, async (id, token) =>
                {
                    if (services.Media.GetPath(id) is { } path) await services.Thumbnails.GetOrCreateAsync(id, path, token, background: true);
                    var n = Interlocked.Increment(ref done);
                    if (n % 200 == 0) StatusChanged?.Invoke($"Building thumbnails {n:N0} / {missing.Count:N0}");
                });
            }
            finally
            {
                // Done (or stopped): the count isn't news any more, so the status bar goes back to what indexing said.
                if (done >= 200) StatusChanged?.Invoke(_indexed);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Progress&lt;T&gt; posts to the captured context; the pipeline has none, so report synchronously.</summary>
    private sealed class SyncProgress(Action<IndexProgress> report) : IProgress<IndexProgress>
    {
        public void Report(IndexProgress value) => report(value);
    }
}
