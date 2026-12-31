using PhotoGallery.Core;
using PhotoGallery.Core.Media;
using PhotoGallery.Core.Metadata;

namespace PhotoGallery.App.Services;

/// <summary>
/// Writes dates set by hand into their files (Media.DateWrite), in the copy of the app that does the background work.
/// In a shared library only the computer in charge does: it has every file, and no two computers then change one file
/// at once (OneDrive would keep both, as two files). Dates set on the other computers arrive with their changes.
/// Events are raised on a background thread.
/// </summary>
public sealed class DateWritingService(AppServices services)
{
    /// <summary>How long a file that couldn't be written just now (in use, changed since it was indexed) is left.</summary>
    private static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(10);

    private readonly SemaphoreSlim _wake = new(0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Dictionary<long, DateTime> _later = [];
    private int _started;
    private int _written;
    private readonly Dictionary<string, int> _keptHere = [];

    /// <summary>The waiting dates have all been written, or kept here only (why → how many); said once per batch.</summary>
    public event Action<int, IReadOnlyDictionary<string, int>>? Finished;

    public void Start()
    {
        if (!services.OwnsBackgroundWork) return; // the other open copy of the app writes them
        if (Interlocked.Exchange(ref _started, 1) == 1) return;
        _ = Task.Run(WorkAsync);
    }

    /// <summary>Dates were set (here, or on another computer): write them now.</summary>
    public void Nudge()
    {
        Start();
        if (_wake.CurrentCount == 0) _wake.Release();
    }

    /// <summary>The app is closing: stop after the file being written (each one is written whole or not at all).</summary>
    public void Shutdown() => _stop.Cancel();

    private async Task WorkAsync()
    {
        try
        {
            DateFileWriter.CleanUpAfterCrash(services.Media);
        }
        catch (Exception ex)
        {
            Log.Error("Clearing away a photo's unfinished new version failed", ex);
        }
        while (!_stop.IsCancellationRequested)
        {
            List<MediaItem> waiting = [];
            try
            {
                if (services.Sharing.InCharge)
                {
                    foreach (var (id, when) in _later.ToList())
                        if (when <= DateTime.UtcNow) _later.Remove(id);
                    waiting = services.Dates.Waiting(500, _later.Keys);
                }
            }
            catch (Microsoft.Data.Sqlite.SqliteException ex)
            {
                Log.Error("Finding dates to write into files failed", ex);
            }
            if (waiting.Count == 0)
            {
                Report();
                try
                {
                    await _wake.WaitAsync(_later.Count > 0 ? RetryAfter : TimeSpan.FromMinutes(1), _stop.Token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                continue;
            }
            foreach (var item in waiting)
            {
                if (_stop.IsCancellationRequested || !services.Sharing.InCharge) break;
                await WriteAsync(item);
            }
        }
    }

    private async Task WriteAsync(MediaItem item)
    {
        if (services.Compression.CurrentId == item.Id) // written once the compressed copy has taken its place
        {
            _later[item.Id] = DateTime.UtcNow + RetryAfter;
            return;
        }
        try
        {
            var root = services.Settings.LibraryRoots.FirstOrDefault(r =>
                item.Path.StartsWith(Path.TrimEndingDirectorySeparator(r) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                ?? Path.GetDirectoryName(item.Path)!;
            var outcome = await DateFileWriter.WriteAsync(item, root, services.Database, services.Media, services.Indexing.HoldAsync, _stop.Token);
            switch (outcome.Result)
            {
                case DateFileResult.Written or DateFileResult.AlreadyThere:
                    _later.Remove(item.Id);
                    services.Dates.Finish(item.Id, item.DateTaken, DateWrite.None);
                    _written++;
                    Log.Info($"Wrote the date {item.TakenLocal:yyyy-MM-dd HH:mm:ss} into {item.Path}{(outcome.Result == DateFileResult.AlreadyThere ? " (it had it)" : "")}");
                    break;
                case DateFileResult.CantHold:
                    _later.Remove(item.Id);
                    services.Dates.Finish(item.Id, item.DateTaken, DateWrite.CantWrite);
                    var why = outcome.Note ?? "it can't hold one";
                    _keptHere[why] = _keptHere.GetValueOrDefault(why) + 1;
                    Log.Info($"Kept the date of {item.Path} in Photo Gallery only: {why}");
                    break;
                default:
                    if (!_later.ContainsKey(item.Id)) Log.Info($"Writing the date into {item.Path} waits: {outcome.Note}");
                    _later[item.Id] = DateTime.UtcNow + RetryAfter;
                    break;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            // Not this file's fault, maybe (the database busy): tried again later.
            Log.Error($"Writing the date into {item.Path} failed", ex);
            _later[item.Id] = DateTime.UtcNow + RetryAfter;
        }
    }

    private void Report()
    {
        if (_written == 0 && _keptHere.Count == 0) return;
        var kept = new Dictionary<string, int>(_keptHere);
        var written = _written;
        _written = 0;
        _keptHere.Clear();
        Finished?.Invoke(written, kept);
    }
}
