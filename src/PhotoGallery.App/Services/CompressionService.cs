using PhotoGallery.Core;
using PhotoGallery.Core.Compression;
using PhotoGallery.Core.Data;

namespace PhotoGallery.App.Services;

/// <summary>
/// Compresses the videos put on the list (Compressions table), one at a time, in the copy of the app that does the
/// background work: a list made in the other open copy is picked up within a minute. The list survives closing the app;
/// the video being done then is started again next time. Events are raised on a background thread.
/// </summary>
public sealed class CompressionService(AppServices services)
{
    /// <summary>A video that stays open this many times in a row (playing, say) is given up on.</summary>
    private const int MaxPostponements = 5;

    private readonly SemaphoreSlim _wake = new(0);
    private readonly Dictionary<long, int> _postponed = [];
    /// <summary>The video last put to the back of the list, so it isn't tried again straight away when it's the only one.</summary>
    private long? _lastPostponed;
    private CancellationTokenSource _current = new();
    private FfmpegTools? _tools;
    private int _started;
    private Run _run = new();

    /// <summary>The list, the current video or its progress changed.</summary>
    public event Action? StateChanged;
    /// <summary>The list ran out: what was done since it last started (shown once).</summary>
    public event Action<Run>? Finished;

    /// <summary>What's been done since the list last started from empty.</summary>
    public sealed class Run
    {
        public int Compressed { get; set; }
        public int LeftAsIs { get; set; }
        public int Failed { get; set; }
        public long OriginalBytes { get; set; }
        public long NewBytes { get; set; }
        public int Waiting { get; set; }
        public int Done => Compressed + LeftAsIs + Failed;
        public int Total => Done + Waiting + (InProgress ? 1 : 0);
        public bool InProgress { get; set; }
        public long SavedBytes => OriginalBytes - NewBytes;
    }

    public Run Current => _run;
    public string? CurrentName { get; private set; }
    /// <summary>The video being compressed, if one is.</summary>
    public long? CurrentId { get; private set; }
    public double CurrentProgress { get; private set; }
    /// <summary>Why nothing is being compressed although videos are waiting (FFmpeg missing…).</summary>
    public string? Problem { get; private set; }
    /// <summary>Videos are waiting or one is being compressed.</summary>
    public bool IsActive => _run.InProgress || _run.Waiting > 0;

    public FfmpegTools? FindTools() => FfmpegTools.Find(services.Settings.FfmpegPath);

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1) return;
        _ = Task.Run(WorkAsync);
    }

    /// <summary>Puts videos on the list; returns how many were added. This copy, or the other open one, compresses them.</summary>
    public int Queue(IReadOnlyCollection<long> ids)
    {
        var added = services.Compressions.Enqueue(ids);
        Nudge();
        return added;
    }

    /// <summary>Wakes the worker (videos were added, or FFmpeg may have been installed).</summary>
    public void Nudge()
    {
        if (services.OwnsBackgroundWork) Start();
        _wake.Release();
    }

    /// <summary>Takes every video not yet done off the list and stops the current one (which is left as it was).</summary>
    public int StopAll()
    {
        var removed = services.Compressions.CancelWaiting();
        _current.Cancel();
        _run.Waiting = 0;
        StateChanged?.Invoke();
        return removed;
    }

    /// <summary>The app is closing: stop the current video (it's done again next time; the list stays).</summary>
    public void Shutdown() => _current.Cancel();

    private async Task WorkAsync()
    {
        try
        {
            VideoCompressor.CleanUpAfterCrash(services.Media, services.Paths.Compression);
        }
        catch (Exception ex)
        {
            Log.Error("Clearing away an unfinished compression failed", ex);
        }
        while (true)
        {
            if (!services.Sharing.InCharge) // a shared library: the computer in charge, which has every video, compresses them
            {
                await _wake.WaitAsync(TimeSpan.FromMinutes(1));
                continue;
            }
            var next = services.Compressions.NextWaiting();
            _run.Waiting = services.Compressions.CountWaiting();
            if (next is null)
            {
                FinishRun();
                // The other open copy of the app may put videos on the list too: look again now and then.
                await _wake.WaitAsync(TimeSpan.FromMinutes(1));
                continue;
            }
            var tools = _tools ??= FindTools();
            if (tools is null || !await tools.HasX265Async(CancellationToken.None))
            {
                Problem = tools is null
                    ? $"FFmpeg isn't installed (in a terminal: {FfmpegTools.InstallCommand}), so {_run.Waiting:N0} videos are waiting"
                    : $"This FFmpeg can't make HEVC video; install the full build ({FfmpegTools.InstallCommand}). {_run.Waiting:N0} videos are waiting";
                _tools = null; // look again next time (it may have been installed meanwhile)
                StateChanged?.Invoke();
                await _wake.WaitAsync(TimeSpan.FromMinutes(5));
                continue;
            }
            Problem = null;
            if (_lastPostponed == next)
            {
                // Nothing else to do but the one that was in use: give it a minute.
                _lastPostponed = null;
                await _wake.WaitAsync(TimeSpan.FromMinutes(1));
                continue;
            }
            if (_current.IsCancellationRequested) _current = new CancellationTokenSource();
            await CompressAsync(next.Value, tools, _current.Token);
        }
    }

    private async Task CompressAsync(long id, FfmpegTools tools, CancellationToken ct)
    {
        var item = services.Media.Get(id);
        if (item is null) return; // gone from the library (and from the list with it)
        if (services.Transcription.CurrentId == id)
        {
            // Its transcript is being made from the file right now: once that's done, it carries over.
            services.Compressions.Postpone(id, "being transcribed");
            _lastPostponed = id;
            return;
        }

        _run.InProgress = true;
        _run.Waiting = Math.Max(0, _run.Waiting - 1);
        CurrentName = item.FileName;
        CurrentId = item.Id;
        CurrentProgress = 0;
        StateChanged?.Invoke();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var root = services.Settings.LibraryRoots.FirstOrDefault(r =>
                item.Path.StartsWith(Path.TrimEndingDirectorySeparator(r) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                ?? Path.GetDirectoryName(item.Path)!;
            var lastReport = DateTime.MinValue;
            var progress = new SyncProgress(p =>
            {
                CurrentProgress = p;
                if (DateTime.UtcNow - lastReport < TimeSpan.FromMilliseconds(500)) return;
                lastReport = DateTime.UtcNow;
                StateChanged?.Invoke();
            });
            var outcome = await new VideoCompressor(tools).CompressInPlaceAsync(item, root, services.Database, services.Media,
                services.Paths.Compression, services.Indexing.HoldAsync, progress, ct);
            Record(item, outcome, clock.Elapsed);
        }
        catch (OperationCanceledException)
        {
            Log.Info($"Compressing {item.Path} stopped; the video is as it was");
        }
        catch (Exception ex)
        {
            Log.Error($"Compressing {item.Path} failed; the video is as it was", ex);
            services.Compressions.Finish(id, CompressionState.Failed, item.FileSize, note: ex.Message);
            _run.Failed++;
        }
        finally
        {
            _run.InProgress = false;
            CurrentName = null;
            CurrentId = null;
            StateChanged?.Invoke();
        }
    }

    private void Record(PhotoGallery.Core.Media.MediaItem item, CompressOutcome outcome, TimeSpan elapsed)
    {
        switch (outcome.Result)
        {
            case CompressResult.Compressed:
                services.Compressions.Finish(item.Id, CompressionState.Compressed, outcome.OriginalSize, outcome.NewSize, outcome.Note);
                _run.Compressed++;
                _run.OriginalBytes += outcome.OriginalSize;
                _run.NewBytes += outcome.NewSize;
                services.Thumbnails.Invalidate([item.Id]); // made again from the new file (it looks the same)
                // A date set by hand meanwhile is in the copy only if it was in the file when the copy was made.
                services.Dates.WriteAgain(item.Id);
                services.DateWriting.Nudge();
                Log.Info($"Compressed {item.Path}: {outcome.OriginalSize / 1048576.0:N0} MB → {outcome.NewSize / 1048576.0:N1} MB " +
                         $"({outcome.NewSize * 100.0 / outcome.OriginalSize:0}%) in {elapsed.TotalMinutes:0.0} min{(outcome.Note is null ? "" : $"; {outcome.Note}")}");
                break;
            case CompressResult.LeftAsIs:
                services.Compressions.Finish(item.Id, CompressionState.LeftAsIs, outcome.OriginalSize, outcome.NewSize, outcome.Note);
                _run.LeftAsIs++;
                Log.Info($"Left {item.Path} as it was: {outcome.Note}");
                break;
            case CompressResult.InUse:
                var times = _postponed[item.Id] = _postponed.GetValueOrDefault(item.Id) + 1;
                if (times < MaxPostponements)
                {
                    services.Compressions.Postpone(item.Id, outcome.Note ?? "in use");
                    _lastPostponed = item.Id;
                    _run.Waiting++;
                    Log.Info($"Compressing {item.Path} postponed: {outcome.Note}");
                    break;
                }
                _postponed.Remove(item.Id);
                goto default;
            default:
                services.Compressions.Finish(item.Id, CompressionState.Failed, outcome.OriginalSize, outcome.NewSize, outcome.Note);
                _run.Failed++;
                Log.Error($"Couldn't compress {item.Path}: {outcome.Note}");
                break;
        }
    }

    private void FinishRun()
    {
        var run = _run;
        if (run.Done == 0) return;
        _run = new Run();
        _postponed.Clear();
        StateChanged?.Invoke();
        Finished?.Invoke(run);
    }

    /// <summary>Progress&lt;T&gt; posts to a captured context; this worker has none, so report straight away.</summary>
    private sealed class SyncProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
