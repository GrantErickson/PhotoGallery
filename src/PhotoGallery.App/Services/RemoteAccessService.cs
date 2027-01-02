using System.Runtime.InteropServices;
using PhotoGallery.Core;
using PhotoGallery.Core.Data;
using PhotoGallery.App.Editing;
using PhotoGallery.Core.Duplicates;
using PhotoGallery.Core.Editing;
using PhotoGallery.Core.Media;
using PhotoGallery.Core.Transcripts;
using PhotoGallery.Remote;

namespace PhotoGallery.App.Services;

/// <summary>
/// Remote access, on the computer with the library: once it's turned on in Settings and a passphrase is set, other
/// computers on the network can browse, search and view the library, in a browser or in Photo Gallery's "Another
/// computer" page. The work (searching, decoding photos, fetching Live Photo videos from OneDrive) happens here.
/// </summary>
public sealed class RemoteAccessService(AppServices services) : IRemoteLibrary
{
    private readonly SemaphoreSlim _gate = new(1);
    private DuplicateScan? _duplicates;
    private RemoteServer? _server;

    /// <summary>Raised (on any thread) after it starts, stops or fails to start.</summary>
    public event Action? StateChanged;

    public bool IsRunning => _server is not null;
    public string? Fingerprint => _server?.Fingerprint;
    public int Port => _server?.Port ?? services.Settings.RemotePort;
    public string? LastError { get; private set; }

    public bool HasPassphrase => Secret is not null;

    private RemoteSecret? Secret => services.Settings is { RemotePassphraseSalt: { } salt, RemotePassphraseKey: { } key, RemotePassphraseIterations: > 0 and var iterations }
        ? new RemoteSecret(salt, iterations, key)
        : null;

    /// <summary>Keeps the passphrase (as a key) and restarts, which signs every other computer out.</summary>
    public async Task SetPassphraseAsync(string passphrase)
    {
        var secret = await Task.Run(() => RemoteSecret.Create(passphrase));
        var settings = services.Settings;
        (settings.RemotePassphraseSalt, settings.RemotePassphraseIterations, settings.RemotePassphraseKey) = (secret.Salt, secret.Iterations, secret.Key);
        services.SaveSettings();
        await ApplyAsync();
    }

    /// <summary>Starts or stops to match the settings; restarting signs everyone out.</summary>
    public async Task ApplyAsync()
    {
        await _gate.WaitAsync();
        try
        {
            await StopServerAsync();
            LastError = null;
            var settings = services.Settings;
            if (settings.RemoteEnabled && !services.OwnsBackgroundWork)
                LastError = "another copy of Photo Gallery is open, and serves the library until it closes."; // same port
            else if (settings.RemoteEnabled && Secret is { } secret)
            {
                try
                {
                    var certificate = await Task.Run(HostCertificate.GetOrCreate);
                    _server = await RemoteServer.StartAsync(this, new RemoteServerOptions { Port = settings.RemotePort, Secret = secret, Certificate = certificate });
                    Log.Info($"Remote access: listening on port {_server.Port}");
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or System.Security.Cryptography.CryptographicException
                                               or System.Net.Sockets.SocketException or UnauthorizedAccessException)
                {
                    LastError = ex.Message;
                    Log.Error("Remote access didn't start", ex);
                }
            }
        }
        finally
        {
            _gate.Release();
        }
        StateChanged?.Invoke();
    }

    public async Task StopAsync()
    {
        await _gate.WaitAsync();
        try
        {
            await StopServerAsync();
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task StopServerAsync()
    {
        if (_server is not { } server) return;
        _server = null;
        await server.DisposeAsync();
    }

    // ---------- The library, as the server sees it ----------

    public string Name => Environment.MachineName;

    public bool AllowChanges => services.Settings.RemoteAllowChanges;

    public List<MediaSummary> Query(MediaFilter filter) => services.Media.Query(filter);

    public List<(string Text, string Kind)> Suggest(string text) =>
        text.Length == 0 ? [] : SearchSuggestion.For(text, services, includeRecent: false).Select(s => (s.Query, s.Kind)).ToList();

    public List<TagRow> GetTags() => services.Collections.GetTags();

    public List<FolderRow> GetFolders() => services.Media.GetFolders();

    public List<(long Id, double Latitude, double Longitude, bool Approximate)> GetGeoPoints() => services.Media.GetGeoPoints();

    public Task<List<PhotoGallery.Core.Places.PlaceHit>> SearchPlacesAsync(string query, bool online, CancellationToken ct) =>
        services.PlaceSearch.SearchAsync(query, online, ct);

    public async Task<List<long>> FindSimilarAsync(long id, CancellationToken ct) =>
        (await services.Similar.FindSimilarAsync(id)).Select(s => s.Id).ToList();

    public DuplicateScan Duplicates => _duplicates ??= new DuplicateScan((progress, ct) =>
        new DuplicateFinder(services.Database, (id, path, c) => services.Thumbnails.GetOrCreateAsync(id, path, c, background: true)).FindAsync(progress, ct));

    public async Task<(List<long> Ids, bool Pictures)> SearchAsync(string text, bool exact, CancellationToken ct)
    {
        try
        {
            var results = await services.Search.SearchAsync(text, exact, ct);
            return (results.Ids, results.Pictures);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or InvalidDataException or TimeoutException or
                                       System.ComponentModel.Win32Exception or Microsoft.Data.Sqlite.SqliteException)
        {
            Log.Error($"Remote search for \"{text}\" couldn't match pictures", ex);
        }
        return (await Task.Run(() => services.Media.SearchWords(text), ct), false);
    }

    public MediaItem? Get(long id) => services.Media.Get(id);

    public async Task<MediaDetails> GetDetailsAsync(MediaItem item, CancellationToken ct)
    {
        string? place = null;
        if (item is { Latitude: { } latitude, Longitude: { } longitude })
        {
            var (mine, spot, area) = await services.PlaceNames.DescribeAsync(item.Id, latitude, longitude);
            var names = new[] { mine?.Name, spot?.Name, area }.OfType<string>().Distinct().ToList();
            if (names.Count > 0) place = string.Join(" · ", names);
        }
        return await Task.Run(() =>
        {
            var faces = services.People.GetFacesIn(item.Id).Where(f => !f.Hidden).ToList();
            var people = faces.GroupBy(f => f.PersonId).Select(g => (g.Key, g.First().DisplayName)).ToList();
            var boxes = faces.Where(f => f.Box is not null)
                .Select(f => new FaceInPhoto(f.PersonId, f.DisplayName, f.Box!.Value.X, f.Box.Value.Y, f.Box.Value.Width, f.Box.Value.Height))
                .ToList();
            var photoText = services.PhotoTexts.Get(item.Id) is { HasText: true } found ? found : null;
            var transcript = services.Transcripts.Get(item.Id) is { HasSpeech: true } said ? TranscriptFormatter.Paragraphs(said.Segments) : null;
            var tags = services.Collections.GetTagsFor(item.Id).Select(t => new TagOnPhoto(t.Id, t.Name, t.IsUserTag)).ToList();
            return new MediaDetails(place, people, photoText?.Text, transcript, services.Edits.Get(item.Id) is not null,
                boxes, photoText?.Lines, tags, services.Collections.GetAlbumsContaining(item.Id),
                item.MomentId is { } moment ? services.Media.GetMomentSize(moment) : 0);
        }, ct);
    }

    public List<PersonRow> GetPeople(bool includeHidden) => services.People.GetPeople(includeHidden);

    public List<PersonRow> GetPeopleToReview() => services.People.GetToReview();

    public (List<FaceSample> Samples, (long First, long Last)? Span) GetFaceSamples(long personId, int count) =>
        (services.People.GetFaceSamples(personId, count), services.People.GetSpan(personId));

    public async Task<string?> GetFaceCropAsync(MediaItem item, long personId, CancellationToken ct) =>
        services.People.GetFacesIn(item.Id).FirstOrDefault(f => f.PersonId == personId)?.Box is { } box
            ? await services.Faces.GetSampleAsync(item.Id, item.Path, box)
            : null;

    public List<AlbumRow> GetAlbums() => services.Collections.GetAlbums();

    // ---------- Changes from another computer (the server checks AllowChanges first; ratings are always allowed) ----------

    public void SetRating(IReadOnlyCollection<long> ids, int rating) => services.Media.SetRating(ids, rating);

    public void SetUtility(IReadOnlyCollection<long> ids, bool? utility) => services.Media.SetUtilityOverride(ids, utility);

    public async Task<(List<long> Deleted, List<string> Failed)> DeleteAsync(IReadOnlyCollection<long> ids) =>
        await Deletion.DeleteWithoutAskingAsync(ids);

    public void AddTag(IReadOnlyCollection<long> ids, string name) => services.Collections.AddTag(ids, name);

    public void RemoveTag(IReadOnlyCollection<long> ids, long tagId) => services.Collections.RemoveTag(ids, tagId);

    public long CreateAlbum(string name) => services.Collections.CreateAlbum(name);

    public void RenameAlbum(long albumId, string name) => services.Collections.RenameAlbum(albumId, name);

    public void DeleteAlbum(long albumId) => services.Collections.DeleteAlbum(albumId);

    public void AddToAlbum(long albumId, IReadOnlyCollection<long> ids) => services.Collections.AddToAlbum(albumId, ids);

    public void RemoveFromAlbum(long albumId, IReadOnlyCollection<long> ids) => services.Collections.RemoveFromAlbum(albumId, ids);

    public void RenamePerson(long personId, string? name) => services.People.Rename(personId, name);

    public void HidePerson(long personId, bool hidden)
    {
        services.People.SetHidden(personId, hidden);
        if (hidden) services.People.SetNotTagged(personId, false);
    }

    public void SetPersonNotTagged(long personId, bool notTagged)
    {
        services.People.SetNotTagged(personId, notTagged);
        if (notTagged) services.People.SetHidden(personId, false);
    }

    public void MergePeople(long sourceId, long targetId) => services.People.Merge(sourceId, targetId);

    // ---------- Editing, with the app's own renderer and saving (see EditSaving, VideoFrames, VideoExport) ----------

    public EditOperations GetEdits(MediaItem item) => services.Edits.Get(item.Id) ?? EditOperations.None;

    public bool CanOverwrite(MediaItem item) => EditRenderer.CanWriteFormat(item.Path);

    private readonly SemaphoreSlim _editGate = new(1);
    /// <summary>The photo being edited from another computer, decoded once (decoding a big HEIC is most of a preview's time).</summary>
    private (long Id, long Modified, int Size, Microsoft.Graphics.Canvas.CanvasBitmap Source)? _editing;

    public async Task<byte[]?> RenderEditAsync(MediaItem item, EditOperations ops, int maxSize, CancellationToken ct)
    {
        await _editGate.WaitAsync(ct);
        try
        {
            if (_editing is not { } open || open.Id != item.Id || open.Modified != item.FileModified || open.Size != maxSize)
            {
                _editing?.Source.Dispose();
                _editing = null;
                _editing = (item.Id, item.FileModified, maxSize, await EditRenderer.LoadAsync(item.Path, maxSize));
            }
            using var rendered = await EditRenderer.RenderAsync(_editing.Value.Source, ops);
            return await DisplayRenderer.EncodeAsync(rendered, 0.85f);
        }
        catch (Exception ex) when (ex is COMException or ArgumentException or IOException or UnauthorizedAccessException)
        {
            Log.Error($"Remote access: couldn't render edits of {item.Path}", ex);
            return null;
        }
        finally
        {
            _editGate.Release();
        }
    }

    public async Task<EditOperations> AutoAdjustAsync(MediaItem item, EditOperations ops, CancellationToken ct)
    {
        using var source = await EditRenderer.LoadAsync(item.Path, 1024);
        var (bgra, width) = EditRenderer.Sample(source, ops.WithoutColor, 256);
        return AutoAdjust.Apply(ops, bgra, width);
    }

    public async Task<string> SaveEditAsync(MediaItem item, EditOperations ops, EditSave mode)
    {
        switch (mode)
        {
            case EditSave.Keep:
                EditSaving.Keep(services, item, ops);
                return ops.IsIdentity ? "Edits removed; it shows the original again." : $"Edits kept in the gallery on {Name}. No file was changed.";
            case EditSave.Copy:
                if (ops.IsIdentity) throw new InvalidOperationException("Nothing to save; make an edit first.");
                return $"Saved {Path.GetFileName(await EditSaving.SaveCopyAsync(services, item, ops))} next to the original.";
            default:
                if (ops.IsIdentity) throw new InvalidOperationException("Nothing to save; make an edit first.");
                await EditSaving.OverwriteAsync(services, item, ops);
                return $"Original overwritten. The previous version is in the Recycle Bin on {Name}.";
        }
    }

    /// <summary>A video's own file, or a Live Photo's video (fetched from OneDrive if need be).</summary>
    private async Task<string?> VideoPathAsync(MediaItem item, CancellationToken ct) =>
        item.Kind == MediaKind.Video ? item.Path
        : await services.Motion.GetVideoAsync(item, ct) is (MotionResult.Ready, { } path) ? path : null;

    public async Task<TimeSpan?> FindSharpestAsync(MediaItem item, CancellationToken ct) =>
        await VideoPathAsync(item, ct) is { } video ? await VideoFrames.FindSharpestAsync(video) : null;

    public async Task<string> SaveFrameAsync(MediaItem item, TimeSpan position)
    {
        var video = await VideoPathAsync(item, CancellationToken.None) ?? throw new InvalidOperationException("It has no video.");
        var saved = await VideoFrames.SaveSnapshotAsync(item, video, position, isLivePhoto: item.Kind != MediaKind.Video);
        var indexed = await Task.Run(() => services.Indexing.IndexFileNow(saved));
        if (indexed is not null) services.Media.SetDerivedFrom(indexed.Id, item.Id);
        return $"Saved {Path.GetFileName(saved)} in {Path.GetFileName(Path.GetDirectoryName(saved))}.";
    }

    public VideoJob StartVideoExport(MediaItem item, VideoEdits edits)
    {
        var job = new VideoJob();
        _ = Task.Run(async () =>
        {
            try
            {
                var source = await VideoPathAsync(item, job.Cancellation.Token) ?? throw new InvalidOperationException("It has no video.");
                var livePhoto = item.Kind != MediaKind.Video;
                var target = VideoExport.NextPath(item.Path, livePhoto);
                var taken = livePhoto ? item.TakenLocal : item.TakenLocal + edits.TrimStart;
                var location = item.FileLocation; // never an estimated one
                await VideoExport.ExportAsync(source, edits, target, taken, location, new Progress<double>(p => job.Progress = p), job.Cancellation.Token);
                var indexed = await Task.Run(() => services.Indexing.IndexFileNow(target));
                if (indexed is not null) services.Media.SetDerivedFrom(indexed.Id, item.Id);
                job.Finish($"Saved {Path.GetFileName(target)} next to the original.");
            }
            catch (OperationCanceledException)
            {
                job.Fail("Stopped; nothing was saved.");
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or COMException or ArgumentException)
            {
                Log.Error($"Remote access: saving a video of {item.Path} failed", ex);
                job.Fail($"Couldn't save the video: {ex.Message}");
            }
        });
        return job;
    }

    public Task<string?> GetThumbnailAsync(MediaItem item, CancellationToken ct) => services.Thumbnails.GetOrCreateAsync(item.Id, item.Path, ct);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, Task> _faces = new();

    /// <summary>
    /// Their face as OneDrive found it (or the clearest among a few photos). Making one means decoding whole photos, two
    /// at a time, so a face not made yet is made in the background and their cover photo answers meanwhile: a page of
    /// people shows at once, and has faces next time.
    /// </summary>
    public async Task<(string? Path, bool Final)> GetFaceAsync(long personId, CancellationToken ct)
    {
        var tried = services.Faces.TryGetCached(personId, out var face);
        if (face is not null) return (face, true);
        if (!tried) _ = _faces.GetOrAdd(personId, id => Task.Run(async () =>
        {
            try
            {
                var candidates = services.People.GetCoverCandidates(id, 8)
                    .Select(c => (c.MediaId, Path: services.Media.GetPath(c.MediaId), c.Box))
                    .Where(c => c.Path is not null)
                    .Select(c => (c.MediaId, c.Path!, c.Box))
                    .ToList();
                await services.Faces.GetOrCreateAsync(id, candidates);
            }
            catch (Exception ex) when (ex is COMException or ArgumentException or IOException or UnauthorizedAccessException)
            {
                Log.Error($"Remote access: couldn't make a face for person {id}", ex);
            }
            finally
            {
                _faces.TryRemove(id, out _);
            }
        }));
        var cover = services.People.Get(personId)?.CoverMediaId is { } coverId && services.Media.GetPath(coverId) is { } path
            ? await services.Thumbnails.GetOrCreateAsync(coverId, path, ct)
            : null;
        return (cover, tried); // tried and no face: the cover is their picture for good
    }

    public async Task<byte[]?> RenderAsync(MediaItem item, int maxSize, CancellationToken ct)
    {
        try
        {
            // Edits kept in the gallery are shown, as they are here.
            if (item.Kind != MediaKind.Video && services.Edits.Get(item.Id) is { } ops)
            {
                using var edited = await Editing.EditRenderer.RenderPreviewAsync(item.Path, ops, maxSize);
                return await DisplayRenderer.EncodeAsync(edited);
            }
            return await DisplayRenderer.RenderAsync(item, maxSize, ct);
        }
        catch (Exception ex) when (ex is COMException or ArgumentException or IOException or UnauthorizedAccessException)
        {
            Log.Error($"Remote access: couldn't render {item.Path}", ex);
            return null;
        }
    }

    public Task<(MotionResult Result, string? Path)> GetMotionAsync(MediaItem item, CancellationToken ct) => services.Motion.GetVideoAsync(item, ct);
}
