using Dapper;
using PhotoGallery.Core;
using PhotoGallery.Core.Media;
using PhotoGallery.Core.Sync;

namespace PhotoGallery.App.Services;

/// <summary>
/// A library shared with other computers through a folder in OneDrive (Settings › Share this library). Writes what
/// changed here once changes stop coming for a few seconds (or after a minute of them), takes in what the others wrote
/// (watching the folder, and every minute), packs the thumbnails made here, and on the computer in charge writes a full
/// copy every week. Only the copy of the app that does the background work syncs; another open on the same data reads
/// the same database. Events are raised on background threads.
/// </summary>
public sealed class SharingService(AppServices services)
{
    /// <summary>A full copy is written when the newest is this old (by the computer in charge).</summary>
    public static readonly TimeSpan CopyEvery = TimeSpan.FromDays(7);
    /// <summary>
    /// ...or sooner, once the change files since it come to this much: a computer joining reads them all on top of the
    /// copy (a big indexing pass can write hundreds of megabytes in a day).
    /// </summary>
    public const long CopyAfterBytes = 50L * 1024 * 1024;
    private static readonly TimeSpan Quiet = TimeSpan.FromSeconds(5), AtMost = TimeSpan.FromMinutes(1), PackEvery = TimeSpan.FromMinutes(10);
    private const int PacksAtATime = 5;

    private SyncReplica? _replica;
    private ThumbPacks? _packs;
    private FileSystemWatcher? _watcher;
    private readonly SemaphoreSlim _wake = new(0);
    private int _started;
    private bool _inCharge = true;
    private long _lastSeq;
    private DateTime _pendingSince, _lastSync, _lastPack, _lastPrune, _lastCopyCheck;

    /// <summary>Something here changed (synced, a problem, who's in charge): Settings shows it again.</summary>
    public event Action? StateChanged;
    /// <summary>This computer took charge, or another did.</summary>
    public event Action? ChargeChanged;

    /// <summary>This library is shared with other computers.</summary>
    public bool IsShared => _replica is not null;
    public LibraryFolder? Folder => _replica?.Folder;
    public SyncReplica? Replica => _replica;

    /// <summary>
    /// This computer may do the jobs only one computer does: removing photos that are gone, OneDrive's people and tags,
    /// publishing, place names, compressing videos, estimated dates and locations. Always, for a library that isn't shared.
    /// </summary>
    public bool InCharge => _inCharge;

    public DateTimeOffset? LastSynced { get; private set; }
    /// <summary>What's wrong, in words for Settings; null when all is well.</summary>
    public string? Problem { get; private set; }
    /// <summary>This computer was away so long that changes it needed are gone: it has to be rebuilt from the newest copy.</summary>
    public bool NeedsRebuild { get; private set; }
    /// <summary>This library is shared, but its folder isn't where this computer last had it (moved, most likely).</summary>
    public bool FolderMissing { get; private set; }
    public bool IsCopying { get; private set; }

    /// <summary>At start (before anything shows a thumbnail): opens the shared library, if this one is.</summary>
    public void Open()
    {
        bool shared;
        using (var db = services.Database.Open()) shared = SyncSchema.IsEnabled(db);
        if (!shared) return;
        _inCharge = ComputerInCharge.IsThisComputer(services.Database); // also while the folder isn't found: no jobs that only the one in charge should do
        if (services.Settings.SharedLibraryFolder is not { Length: > 0 } path)
        {
            Problem = "This library is shared, but this computer doesn't know the folder it's shared through.";
            return;
        }
        var folder = new LibraryFolder(path);
        if (!folder.IsHere)
        {
            // Writing to it now would start a new, empty library folder where the old one was.
            FolderMissing = true;
            Problem = $"This library is shared through {path}, but that folder isn't there. If it was moved, use Find the shared folder… to say where it is now.";
            Log.Info($"Sharing: {path} isn't there, so the library isn't kept in step until it's found");
            return;
        }
        Attach(folder);
    }

    /// <summary>
    /// The shared folder was moved: uses it from <paramref name="path"/>, once that's this library's folder (this
    /// computer's own folder is in it).
    /// </summary>
    public void UseMovedFolder(string path)
    {
        var folder = new LibraryFolder(path);
        string? me;
        using (var db = services.Database.Open()) me = db.ExecuteScalar<string?>("SELECT Value FROM _SyncMeta WHERE Key = 'Computer'");
        if (me is null || !Directory.Exists(folder.ComputerFolder(me)))
            throw new InvalidOperationException($"{path} isn't this library's folder: there's nothing from this computer in it.");
        CloudFiles.Pin(path);
        services.Settings.SharedLibraryFolder = path;
        services.SaveSettings();
        FolderMissing = false;
        Problem = null;
        Attach(folder);
        Log.Info($"Sharing: the library's folder is {path} now");
        Start();
        StateChanged?.Invoke();
    }

    private void Attach(LibraryFolder folder)
    {
        _replica = new SyncReplica(services.Database, folder);
        _packs = new ThumbPacks(services.Database, folder, services.Paths.Thumbnails);
        services.Thumbnails.Shared = _packs.ReadAsync;
        _inCharge = ComputerInCharge.IsThisComputer(services.Database);
    }

    /// <summary>The copy of the app that does the background work: keeps the library in step from now on.</summary>
    public void Start()
    {
        if (_replica is null || !services.OwnsBackgroundWork || Interlocked.Exchange(ref _started, 1) == 1) return;
        try
        {
            Directory.CreateDirectory(_replica.Folder.Computers);
            _watcher = new FileSystemWatcher(_replica.Folder.Computers) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size };
            _watcher.Created += (_, e) => Arrived(e.FullPath);
            _watcher.Renamed += (_, e) => Arrived(e.FullPath);
            _watcher.EnableRaisingEvents = true;
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException)
        {
            Log.Error("Sharing: can't watch the library folder; looking every minute instead", e);
        }
        _ = Task.Run(LoopAsync);
    }

    private volatile bool _arrived;

    private void Arrived(string path)
    {
        if (LibraryFolder.IsPartial(path) || !path.Contains(Path.DirectorySeparatorChar + "changes" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return;
        _arrived = true;
        _wake.Release();
    }

    /// <summary>Syncs now (the user asked, or this computer's changes shouldn't wait).</summary>
    public void Nudge()
    {
        _arrived = true;
        _wake.Release();
    }

    private async Task LoopAsync()
    {
        _arrived = true; // what the others did while this computer was off
        while (true)
        {
            await _wake.WaitAsync(Quiet);
            var tidy = _tidyNow; // asked in Settings: first in step, so the copy has everything
            _tidyNow = false;
            try
            {
                if (tidy || _arrived || OwnChangesReady() || DateTime.UtcNow - _lastSync >= AtMost)
                {
                    _arrived = false;
                    await SyncOnceAsync();
                }
                if (DateTime.UtcNow - _lastPack >= PackEvery)
                {
                    // A few packs at a time, so syncing doesn't wait long; while there are more, the next go is the next round.
                    var packed = await Task.Run(() => _packs!.Write(maxPacks: PacksAtATime));
                    _lastPack = packed >= PacksAtATime * ThumbPacks.PackSize ? DateTime.MinValue : DateTime.UtcNow;
                    if (packed > 0) Log.Info($"Sharing: {packed:N0} thumbnails packed for the other computers");
                }
                if (_inCharge && !IsCopying && (tidy || DateTime.UtcNow - _lastCopyCheck >= TimeSpan.FromHours(1)))
                {
                    _lastCopyCheck = DateTime.UtcNow;
                    var folder = _replica!.Folder;
                    if (tidy)
                    {
                        Log.Info("Sharing: tidying up the shared folder, asked in Settings");
                        await WriteCopyAsync();
                    }
                    else if (SyncReplica.LatestCopyMade(folder) is not { } made || DateTimeOffset.UtcNow - made >= CopyEvery)
                        await WriteCopyAsync();
                    else if (SyncReplica.ChangeBytesSinceLatestCopy(folder) is var since and >= CopyAfterBytes)
                    {
                        Log.Info($"Sharing: {since / 1048576.0:N0} MB of changes since the last full copy: writing a new one");
                        await WriteCopyAsync();
                    }
                }
                // Hourly: change files go as soon as the copy has them and every computer has taken them in.
                if (tidy || DateTime.UtcNow - _lastPrune >= TimeSpan.FromHours(1))
                {
                    _lastPrune = DateTime.UtcNow;
                    Prune(tidy);
                }
            }
            catch (Exception e) when (e is not OutOfMemoryException) // the loop goes on whatever happened
            {
                Log.Error("Sharing: keeping the library in step failed; trying again in a minute", e);
                SetProblem($"Keeping the library in step failed: {e.Message}");
                _lastSync = DateTime.UtcNow; // not again at once
            }
            finally
            {
                if (tidy)
                {
                    IsTidying = false;
                    StateChanged?.Invoke();
                }
            }
        }
    }

    private void Prune(bool asked)
    {
        var changes = _replica!.PruneOwnChanges();
        if (_inCharge) SyncReplica.PruneCopies(_replica.Folder);
        var packs = _packs!.Prune();
        if (changes.Removed > 0) Log.Info($"Sharing: {changes.Removed:N0} change files ({MB(changes.Bytes)}) a full copy has were let go");
        if (packs.Removed > 0) Log.Info($"Sharing: {packs.Removed:N0} thumbnail packs ({MB(packs.Bytes)}) no thumbnail is in any more were let go");
        if (!asked && TidyStatus is null) return; // Settings only says once a tidy-up was asked for

        var gone = new List<string>();
        if (changes.Removed > 0) gone.Add($"{changes.Removed:N0} change files ({MB(changes.Bytes)})");
        if (packs.Removed > 0) gone.Add($"{packs.Removed:N0} thumbnail packs ({MB(packs.Bytes)})");
        var said = gone.Count > 0
            ? $"Tidied up at {DateTime.Now:t}: {string.Join(" and ", gone)} nothing needs any more were let go."
            : $"Tidied up at {DateTime.Now:t}: nothing to let go.";
        var held = new List<string>();
        if (changes.Waiting > 0) held.Add($"{changes.Waiting:N0} change files");
        if (packs.Waiting > 0) held.Add($"{packs.Waiting:N0} thumbnail packs");
        var waitingFor = changes.WaitingFor.Union(packs.WaitingFor).ToList();
        if (held.Count > 0)
            said += waitingFor.Count > 0
                ? $" {string.Join(" and ", held)} more go once {string.Join(" and ", waitingFor)} {(waitingFor.Count == 1 ? "has" : "have")} caught up."
                : $" {string.Join(" and ", held)} more go within the hour.";
        TidyStatus = said;
        StateChanged?.Invoke();
    }

    private static string MB(long bytes) => $"{bytes / 1048576.0:N0} MB";

    private volatile bool _tidyNow;

    /// <summary>A tidy-up asked for in Settings is under way.</summary>
    public bool IsTidying { get; private set; }

    /// <summary>What the last tidy-up did, for Settings; null until one is asked for.</summary>
    public string? TidyStatus { get; private set; }

    /// <summary>
    /// Asked in Settings, on the computer in charge: writes a full copy now, then lets go of the change files it has that
    /// every computer has taken in (and copies beyond the last few). Those still to be taken in go within the hour once they are.
    /// </summary>
    public void TidyNow()
    {
        IsTidying = true;
        _tidyNow = true;
        _wake.Release();
        StateChanged?.Invoke();
    }

    /// <summary>
    /// This computer's changes are ready to go: none came in the last few seconds (a burst is over), or they've waited a
    /// minute (a long burst, like indexing, goes out a minute at a time).
    /// </summary>
    private bool OwnChangesReady()
    {
        long seq;
        using (var db = services.Database.Open()) seq = db.ExecuteScalar<long?>("SELECT max(Seq) FROM _SyncLog") ?? 0;
        if (seq == 0)
        {
            _lastSeq = 0;
            return false;
        }
        if (_lastSeq == 0) _pendingSince = DateTime.UtcNow;
        var quiet = seq == _lastSeq;
        _lastSeq = seq;
        return quiet || DateTime.UtcNow - _pendingSince >= AtMost;
    }

    private async Task SyncOnceAsync()
    {
        var result = await _replica!.SyncAsync();
        _lastSync = DateTime.UtcNow;
        _lastSeq = 0;
        LastSynced = DateTimeOffset.Now;
        if (result.Written + result.Read > 0)
            Log.Info($"Sharing: {result.Written:N0} changes written, {result.Read:N0} taken in from {result.FilesRead:N0} files");

        if (result.Removed.Count > 0) services.ForgetRemoved(result.Removed);
        services.Thumbnails.Invalidate(result.Thumbnails);
        services.Similar.Refresh(result.Embeddings);
        if (result.Changed)
        {
            services.Indexing.RaiseLibraryChanged();
            // Arrived from others: what this computer does for the photos on its disk may have more to do.
            services.Similar.Nudge();
            services.PhotoText.Nudge();
            services.Sharpness.Nudge();
            services.Transcription.Nudge();
        }
        if (result.Tables.Contains("SyncState")) CheckCharge();

        NeedsRebuild = result.Behind.Count > 0;
        SetProblem(NeedsRebuild
            ? "This computer was away so long that changes it needs were let go. Rebuild it from the newest full copy (below) to catch up."
            : result.NewerFormat.Count > 0
                ? $"{Names(result.NewerFormat)} {(result.NewerFormat.Count == 1 ? "uses" : "use")} a newer version of Photo Gallery. Update this one to take in their changes."
                : result.Skipped > 0 ? $"{result.Skipped:N0} changes couldn't be taken in here (see the log)." : null);
    }

    private void SetProblem(string? problem)
    {
        Problem = problem;
        StateChanged?.Invoke();
    }

    private string Names(IEnumerable<string> computers) =>
        string.Join(", ", computers.Select(id => _replica!.Folder.ReadComputer(id)?.Name ?? id));

    private void CheckCharge()
    {
        var now = ComputerInCharge.IsThisComputer(services.Database);
        if (now == _inCharge) return;
        _inCharge = now;
        if (now) _lastCopyCheck = DateTime.MinValue; // is a full copy due?
        Log.Info(now ? "Sharing: this computer is in charge now" : "Sharing: another computer is in charge now");
        ChargeChanged?.Invoke();
        StateChanged?.Invoke();
    }

    private async Task WriteCopyAsync()
    {
        IsCopying = true;
        StateChanged?.Invoke();
        try
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var path = await _replica!.WriteCopyAsync(services.Settings.LibraryRoots);
            SyncReplica.PruneCopies(_replica.Folder);
            Log.Info($"Sharing: full copy {Path.GetFileName(path)} written in {clock.Elapsed.TotalSeconds:N0} s");
        }
        finally
        {
            IsCopying = false;
            StateChanged?.Invoke();
        }
    }

    // ---------- Settings ----------

    /// <summary>The computers sharing the library, as each last said in its folder.</summary>
    public List<ComputerInfo> Computers()
    {
        if (_replica is null) return [];
        return [.. _replica.Folder.ComputerIds().Select(_replica.Folder.ReadComputer).OfType<ComputerInfo>().OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase)];
    }

    public string? InChargeId()
    {
        using var db = services.Database.Open();
        return ComputerInCharge.Id(db, null);
    }

    /// <summary>
    /// Where a new shared library goes unless the user picks another: beside the app in OneDrive's Apps folder, where
    /// PhotoGallery.bat install puts it for all the computers.
    /// </summary>
    public string SuggestedFolder() =>
        services.Settings.OneDriveRoot is { Length: > 0 } oneDrive
            ? Path.Combine(oneDrive, "Apps", "Photo Gallery", "Library")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Photo Gallery library");

    /// <summary>
    /// The first computer: shares this library through <paramref name="path"/> (a folder in OneDrive, empty or new), writes
    /// the full copy the others join from, and is the one in charge.
    /// </summary>
    public async Task StartSharingAsync(string path, IProgress<string>? progress = null)
    {
        if (_replica is not null) throw new InvalidOperationException("This library is already shared.");
        Directory.CreateDirectory(path);
        if (Directory.Exists(Path.Combine(path, "computers")) || Directory.Exists(Path.Combine(path, "copies")))
            throw new InvalidOperationException("A library is already shared in that folder. To use it here, join it instead.");
        CloudFiles.Pin(path);
        var folder = new LibraryFolder(path);
        progress?.Report("Getting the library ready to share…");
        using (await services.Indexing.HoldAsync(CancellationToken.None)) // nothing changes the library halfway
        {
            // The way back, should sharing ever need undoing: the database as it was, beside the one in use.
            progress?.Report("Keeping a copy of the library as it is now…");
            var before = Path.Combine(services.Paths.Root, $"gallery.before-sharing-{DateTime.Now:yyyy-MM-dd-HHmmss}.db");
            await Task.Run(() => services.Database.SaveCopy(before));
            Log.Info($"Sharing: the database from before is kept as {Path.GetFileName(before)}");
            await Task.Run(() => new SyncReplica(services.Database, folder).StartSharing());
            services.Settings.SharedLibraryFolder = path;
            services.SaveSettings();
            Attach(folder);
            progress?.Report("Writing the full copy the other computers start from…");
            await WriteCopyAsync();
        }
        Log.Info($"Sharing: this library is shared through {path} now");
        Start();
        StateChanged?.Invoke();
    }

    /// <summary>
    /// Another computer: makes this computer's copy of the library shared in <paramref name="path"/>, which replaces this
    /// one's when the app starts again. A computer being rebuilt keeps its id (<paramref name="rebuild"/>).
    /// </summary>
    public async Task JoinAsync(string path, bool rebuild = false, IProgress<string>? progress = null)
    {
        var folder = new LibraryFolder(path);
        if (SyncReplica.LatestCopy(folder) is null)
            throw new InvalidOperationException("That folder has no shared library in it yet. If another computer is sharing to it, wait until OneDrive brings the files here.");
        if (Interlocked.Exchange(ref _joining, 1) == 1) throw new InvalidOperationException("This computer is joining the library already.");
        void Say(string text)
        {
            JoinStatus = text;
            progress?.Report(text);
            StateChanged?.Invoke();
        }
        // The library is replaced at the next start, thumbnails and all: nothing to index or build meanwhile, and the
        // download goes faster without.
        using var pause = services.Indexing.Pause();
        try
        {
            Problem = null;
            Say("Starting to read the library…");
            var computer = rebuild ? _replica?.Id : null;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            await Task.Run(() => JoinedLibrary.PrepareAsync(services.Paths, folder, services.Database.Paths, computer: computer,
                progress: new Reporter(Say)));
            // Only now, so OneDrive downloads what the join reads first: the thumbnails (gigabytes) follow from here.
            CloudFiles.Pin(path);
            Log.Info($"Sharing: joined the library shared in {path} in {clock.Elapsed.TotalSeconds:N0} s; it's used from the next start");
        }
        catch (Exception e)
        {
            Log.Error($"Sharing: joining the library shared in {path} failed", e);
            Problem = $"Joining didn't work: {e.Message}";
            throw;
        }
        finally
        {
            JoinStatus = null;
            Volatile.Write(ref _joining, 0);
            StateChanged?.Invoke();
        }
    }

    private int _joining;
    /// <summary>A join is being got ready (here, whichever page started it): what it's doing, in words.</summary>
    public bool IsJoining => Volatile.Read(ref _joining) == 1;
    public string? JoinStatus { get; private set; }

    /// <summary>Reports at once, on whatever thread: the page shows <see cref="JoinStatus"/> on its own thread.</summary>
    private sealed class Reporter(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }

    /// <summary>What joining does, for the question before it.</summary>
    public const string JoinExplanation =
        "This computer's library is replaced by the shared one, with its photo folders (in this computer's OneDrive), ratings, tags, " +
        "albums, people and thumbnails, so there's nothing to choose or index first. What was changed only on this computer isn't " +
        "carried over (its database is kept, renamed, beside the new one).\n\n" +
        "Getting it ready takes a few minutes while OneDrive downloads it; Settings shows how far it is. Then Photo Gallery starts " +
        "again to use it.";
    // (At a first start it starts again by itself; from Settings, with Restart now, so nothing open is cut short.)

    /// <summary>A library shared in OneDrive that a new computer (nothing indexed, not shared) could join instead of starting its own.</summary>
    public sealed record JoinOffer(string Folder, string From);

    public JoinOffer? OfferToJoin()
    {
        if (_replica is not null || FolderMissing || JoinedLibrary.IsPending(services.Paths) || services.Settings.RemoteOpenAtStart) return null;
        using (var db = services.Database.Open())
            if (SyncSchema.IsEnabled(db) || db.ExecuteScalar<long>("SELECT EXISTS (SELECT 1 FROM Media)") == 1) return null;
        var folder = new LibraryFolder(SuggestedFolder());
        try
        {
            if (SyncReplica.LatestCopy(folder) is not { } copy) return null;
            var by = SyncReplica.ReadManifest(copy).By;
            return new JoinOffer(folder.Root, folder.ReadComputer(by)?.Name ?? "another computer");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>Why this computer can't be the one in charge, or null if it can.</summary>
    public string? WhyNotInCharge() => ComputerInCharge.WhyNot(services.Database, services.Settings.LibraryRoots);

    /// <summary>Makes this computer the one in charge (the others hear of it at their next sync).</summary>
    public void TakeCharge()
    {
        ComputerInCharge.Take(services.Database);
        CheckCharge();
        Nudge();
    }
}
