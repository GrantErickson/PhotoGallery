using System.Net;
using System.Text.Json;
using PhotoGallery.Core.Data;
using PhotoGallery.Core.Transcripts;

namespace PhotoGallery.Core.Cloud;

/// <summary>What to publish (Settings › Publish to OneDrive). Favorites: photos with at least so many stars; 0 = none.</summary>
public sealed record PublishOptions(bool Captions, bool Tags, bool Albums, int FavoritesMinStars)
{
    public bool Any => Captions || Tags || Albums || FavoritesMinStars > 0;
}

/// <summary>A pass's outcome: changes OneDrive took and turned down, and whether there's more to send straight away.</summary>
public sealed record PublishResult(int Sent, int Refused, bool MoreToDo);

/// <summary>
/// Publishes what's added in the gallery to OneDrive: captions from video transcripts, tags, albums and favorites. Each
/// pass compares what should be in OneDrive with what was published before (<see cref="PublishRepository"/>) and sends
/// the difference, so it only ever changes or takes back what it put there, and nothing comes back from OneDrive.
/// Turning a part off leaves what's in OneDrive. What OneDrive turns down is set aside with its reason; when it can't be
/// reached the pass stops (an <see cref="HttpRequestException"/>, or <see cref="OneDriveWebUnavailableException"/> when
/// not connected) and everything waits for the next. An album in OneDrive holds copies of its photos, made with the
/// captions and tags the photo has then (seen 2026-11-28); later changes reach the photo but not the album's copy.
/// </summary>
public sealed class OneDrivePublisher(OneDrivePublishClient client, PublishRepository published)
{
    /// <summary>Wait between changes, to keep the load on OneDrive light.</summary>
    public TimeSpan Pace { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Changes per pass; the rest go in the next (straight after), so a long first publish shows progress.</summary>
    public int ChangesPerPass { get; init; } = 30;

    private string? _driveId;
    private int _budget, _sent, _refused;

    public async Task<PublishResult> RunAsync(PublishOptions options, CancellationToken ct = default)
    {
        (_budget, _sent, _refused) = (ChangesPerPass, 0, 0);
        // Albums off: still the ones chosen to go on their own (an album's Share).
        var albums = options.Albums || published.HasChosenAlbums();
        try
        {
            // An album holds copies, which take the captions and tags the photo has when it goes in, but not later ones:
            // so tags and the captions of videos in albums go first, then the albums, then the rest of the captions.
            if (options.Tags) await TagsAsync(ct);
            if (options.FavoritesMinStars > 0) await FavoritesAsync(options.FavoritesMinStars, ct);
            if (options.Captions && albums) await PublishCaptionsAsync(inAlbumsOnly: true, ct);
            if (albums) await AlbumsAsync(all: options.Albums, ct);
            if (options.Captions) await CaptionsAsync(ct);
        }
        catch (PassFull)
        {
            return new(_sent, _refused, MoreToDo: true);
        }
        return new(_sent, _refused, MoreToDo: false);
    }

    private sealed class PassFull : Exception;

    /// <summary>Before each change: stops the pass when it has sent its share, and waits <see cref="Pace"/> between changes.</summary>
    private async Task NextChangeAsync(CancellationToken ct)
    {
        if (_budget <= 0) throw new PassFull();
        if (_budget-- < ChangesPerPass && Pace > TimeSpan.Zero) await Task.Delay(Pace, ct);
    }

    /// <summary>
    /// Sends one change. OneDrive turning it down sets <paramref name="keys"/> aside (false); not reaching it throws, and
    /// the pass stops. With <paramref name="goneIfNotFound"/>, a 404 (what it was sent to is gone) is thrown too.
    /// </summary>
    private async Task<bool> SendAsync(string kind, IEnumerable<long> keys, string what, Func<Task> send, bool goneIfNotFound = false)
    {
        var keyList = keys.ToList();
        try
        {
            await send();
            _sent++;
            _serverErrors.Remove((kind, keyList[0]));
            return true;
        }
        catch (HttpRequestException ex) when (IsRefusal(ex.StatusCode) && !(goneIfNotFound && ex.StatusCode == HttpStatusCode.NotFound) ||
                                              (int?)ex.StatusCode >= 500 && ServerErrorAgain(kind, keyList[0]))
        {
            foreach (var key in keyList) published.Refuse(kind, key, ex.Message);
            _refused++;
            Log.Info($"Publish: OneDrive turned down {what} ({(int?)ex.StatusCode})");
            return false;
        }
    }

    /// <summary>OneDrive's server failing on the same change pass after pass: set aside on the third, so the rest can go.</summary>
    private bool ServerErrorAgain(string kind, long key) =>
        (_serverErrors[(kind, key)] = _serverErrors.GetValueOrDefault((kind, key)) + 1) >= 3;

    private readonly Dictionary<(string Kind, long Key), int> _serverErrors = [];

    private static bool IsRefusal(HttpStatusCode? status) => status is HttpStatusCode.BadRequest or HttpStatusCode.NotFound
        or HttpStatusCode.MethodNotAllowed or HttpStatusCode.Conflict or HttpStatusCode.Gone or HttpStatusCode.RequestEntityTooLarge
        or HttpStatusCode.UnsupportedMediaType or HttpStatusCode.UnprocessableEntity;

    private async Task<string> DriveIdAsync(CancellationToken ct) => _driveId ??= await client.GetDriveIdAsync(ct);

    /// <summary>The address of a published album on OneDrive's website (to share it there), "" if OneDrive gives none, or null if it's gone from OneDrive.</summary>
    public async Task<string?> GetAlbumWebUrlAsync(PublishedAlbum album, CancellationToken ct = default) =>
        await client.GetAlbumWebUrlAsync(await DriveIdAsync(ct), album.OneDriveAlbumId, ct);

    // ---------- Captions ----------

    private async Task CaptionsAsync(CancellationToken ct)
    {
        foreach (var stale in published.GetCaptionsToTakeBack())
        {
            if (stale.Name.Length == 0)
            {
                published.ForgetCaption(stale.MediaId);
                continue;
            }
            await NextChangeAsync(ct);
            if (await SendAsync(PublishRepository.CaptionKind, [stale.MediaId], "taking back captions",
                    () => client.DeleteCaptionsAsync(stale.ItemId, stale.Name, ct)))
                published.ForgetCaption(stale.MediaId);
        }
        await PublishCaptionsAsync(inAlbumsOnly: false, ct);
    }

    private async Task PublishCaptionsAsync(bool inAlbumsOnly, CancellationToken ct)
    {
        while (published.GetCaptionsToPublish(10, inAlbumsOnly) is { Count: > 0 } jobs)
            foreach (var job in jobs)
            {
                await NextChangeAsync(ct);
                await SendAsync(PublishRepository.CaptionKind, [job.MediaId], $"captions for {job.FileName}", async () =>
                    published.SaveCaption(job, await UploadCaptionsAsync(job, ct)));
            }
    }

    /// <summary>Puts the video's captions in OneDrive (in place of any published before) and returns the track's id.</summary>
    private async Task<string> UploadCaptionsAsync(CaptionJob job, CancellationToken ct)
    {
        var tracks = await client.GetCaptionTracksAsync(job.ItemId, ct);
        // Only the file changed (compressed in place) and OneDrive kept the captions: nothing to send.
        if (job.OldItemId == job.ItemId && job.OldTranscriptUtc == job.TranscriptUtc && job.OldTrackId is { Length: > 0 } kept &&
            tracks.Any(t => t.Id == kept))
            return kept;
        // Ours from before, including one from a try whose answer got lost: replaced, so there's only ever one.
        foreach (var old in tracks.Where(t => t.Id == job.OldTrackId || t.DisplayName == CaptionFile.DisplayName))
            await client.DeleteCaptionsAsync(job.ItemId, old.Id, ct);
        var vtt = CaptionFile.ToWebVtt(JsonSerializer.Deserialize<List<TranscriptSegment>>(job.Segments) ?? []);
        if (!vtt.Contains("-->")) return ""; // nothing worth showing once fillers and sound labels are dropped
        var trackId = await client.UploadCaptionsAsync(job.ItemId, CaptionFile.DisplayName, CaptionFile.LanguageTag(job.Language), vtt, ct);
        Log.Info($"Publish: captions for {job.FileName}");
        return trackId;
    }

    // ---------- Tags ----------

    private async Task TagsAsync(CancellationToken ct)
    {
        var refused = published.GetRefused(PublishRepository.TagsKind);
        var wanted = published.GetWantedTags().Where(t => t.Name.Length <= OneDrivePublishClient.MaxTagLength).ToLookup(t => t.MediaId);
        var have = published.GetPublishedTags().ToLookup(t => t.MediaId);
        foreach (var mediaId in wanted.Select(g => g.Key).Union(have.Select(g => g.Key)).Where(id => !refused.Contains(id)).ToList())
        {
            var want = wanted[mediaId].ToList();
            var had = have[mediaId].ToList();
            var itemId = want.FirstOrDefault()?.ItemId ?? had[0].ItemId;
            if (had.Count > 0 && had[0].ItemId != itemId) had = []; // the file went up again as a new item: start afresh there
            var add = want.Select(t => t.Name).Except(had.Select(t => t.Name), StringComparer.OrdinalIgnoreCase).ToList();
            var remove = had.Select(t => t.Name).Except(want.Select(t => t.Name), StringComparer.OrdinalIgnoreCase).ToList();
            if (add.Count + remove.Count == 0) continue;
            await NextChangeAsync(ct);
            if (await SendAsync(PublishRepository.TagsKind, [mediaId], "tags", () => client.ChangeTagsAsync(itemId, add, remove, ct)))
                published.SetPublishedTags(mediaId, itemId, want.Select(t => t.Name));
        }
    }

    // ---------- Favorites ----------

    private async Task FavoritesAsync(int minStars, CancellationToken ct)
    {
        var refused = published.GetRefused(PublishRepository.FavoriteKind);
        var wanted = published.GetWantedFavorites(minStars).Where(f => !refused.Contains(f.MediaId)).ToDictionary(f => f.MediaId);
        var have = published.GetPublishedFavorites().ToDictionary(f => f.MediaId);
        // A file that went up again as a new item is a new favorite; the old item is gone with its favorite.
        var add = wanted.Values.Where(f => !have.TryGetValue(f.MediaId, out var h) || h.ItemId != f.ItemId).ToList();
        var remove = have.Values.Where(h => !wanted.ContainsKey(h.MediaId) && !refused.Contains(h.MediaId)).ToList();
        foreach (var batch in remove.Chunk(OneDrivePublishClient.FavoritesPerCall))
        {
            await NextChangeAsync(ct);
            if (await SendAsync(PublishRepository.FavoriteKind, batch.Select(f => f.MediaId), "removing favorites",
                    () => client.RemoveFavoritesAsync(batch.Select(f => f.ItemId).ToList(), ct)))
                published.RemovePublishedFavorites(batch.Select(f => f.MediaId));
        }
        foreach (var batch in add.Chunk(OneDrivePublishClient.FavoritesPerCall))
        {
            await NextChangeAsync(ct);
            if (await SendAsync(PublishRepository.FavoriteKind, batch.Select(f => f.MediaId), "favorites",
                    () => client.AddFavoritesAsync(batch.Select(f => f.ItemId).ToList(), ct)))
                published.AddPublishedFavorites(batch);
        }
    }

    // ---------- Albums ----------

    /// <summary>
    /// Keeps OneDrive's albums in step: <paramref name="all"/> of them (Settings › Albums), or only the ones chosen to go
    /// on their own, leaving any published before alone, as with a part turned off.
    /// </summary>
    private async Task AlbumsAsync(bool all, CancellationToken ct)
    {
        var refused = published.GetRefused(PublishRepository.AlbumKind);
        var here = published.GetWantedAlbums();
        var chosen = all ? new HashSet<long>() : published.GetChosenAlbumIds();
        var albums = all ? here : here.Where(a => a.Chosen).ToList();
        var wanted = published.GetWantedAlbumMembers().ToLookup(m => m.AlbumId);
        var done = published.GetPublishedAlbums().ToDictionary(a => a.AlbumId);
        var doneMembers = published.GetPublishedAlbumMembers().ToLookup(m => m.AlbumId);

        // Deleted here: OneDrive's goes too (the photos themselves stay).
        foreach (var gone in done.Values.Where(p => here.All(a => a.AlbumId != p.AlbumId) && (all || chosen.Contains(p.AlbumId)) &&
                                                    !refused.Contains(p.AlbumId)).ToList())
        {
            var drive = await DriveIdAsync(ct);
            await NextChangeAsync(ct);
            if (await SendAsync(PublishRepository.AlbumKind, [gone.AlbumId], $"deleting album {gone.Name}",
                    () => client.DeleteAlbumAsync(drive, gone.OneDriveAlbumId, ct)))
                published.ForgetAlbum(gone.AlbumId);
        }
        foreach (var album in albums.Where(a => !refused.Contains(a.AlbumId)))
        {
            try
            {
                await AlbumAsync(album, wanted[album.AlbumId].ToList(), done.GetValueOrDefault(album.AlbumId), doneMembers[album.AlbumId].ToList(), ct);
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                // Deleted in OneDrive: not made again unless the user asks (Settings › Try again).
                published.ForgetAlbum(album.AlbumId);
                published.Refuse(PublishRepository.AlbumKind, album.AlbumId, $"The album “{album.Name}” was deleted in OneDrive.");
                _refused++;
                Log.Info("Publish: an album was deleted in OneDrive; it isn't published again");
            }
        }
    }

    /// <summary>Brings one OneDrive album in line with the album here. OneDrive's album gone: 404.</summary>
    private async Task AlbumAsync(AlbumWanted album, List<AlbumMemberRow> want, PublishedAlbum? done, List<AlbumMemberRow> have, CancellationToken ct)
    {
        var drive = await DriveIdAsync(ct);
        if (done is null)
        {
            var first = want.Take(OneDrivePublishClient.AlbumItemsPerCall).ToList();
            await NextChangeAsync(ct);
            string? id = null;
            if (!await SendAsync(PublishRepository.AlbumKind, [album.AlbumId], $"album {album.Name}",
                    async () => id = await client.CreateAlbumAsync(drive, album.Name, first.Select(m => m.ItemId).ToList(), ct)))
                return;
            done = new PublishedAlbum(album.AlbumId, id!, album.Name, null);
            published.SaveAlbum(done);
            published.AddAlbumMembers(first);
            have = first.Select(m => new AlbumMemberRow { AlbumId = m.AlbumId, MediaId = m.MediaId, ItemId = m.ItemId, FileName = m.FileName, FileSize = m.FileSize }).ToList();
            Log.Info($"Publish: album {album.Name}");
        }
        if (done.Name != album.Name)
        {
            await NextChangeAsync(ct);
            if (!await SendAsync(PublishRepository.AlbumKind, [album.AlbumId], $"renaming album {album.Name}",
                    () => client.RenameAlbumAsync(drive, done.OneDriveAlbumId, album.Name, ct), goneIfNotFound: true))
                return;
            published.SaveAlbum(done = done with { Name = album.Name });
        }

        // A photo whose file went up again as a new item is taken out and put back in.
        var add = want.Where(m => !have.Any(h => h.MediaId == m.MediaId && h.ItemId == m.ItemId)).ToList();
        var remove = have.Where(h => !want.Any(m => m.MediaId == h.MediaId && m.ItemId == h.ItemId)).ToList();
        foreach (var batch in add.Chunk(OneDrivePublishClient.AlbumItemsPerCall))
        {
            await NextChangeAsync(ct);
            if (!await SendAsync(PublishRepository.AlbumKind, [album.AlbumId], $"adding to album {album.Name}",
                    () => client.AddToAlbumAsync(drive, done.OneDriveAlbumId, batch.Select(m => m.ItemId).ToList(), ct), goneIfNotFound: true))
                return;
            published.AddAlbumMembers(batch);
            have.AddRange(batch.Select(m => new AlbumMemberRow { AlbumId = m.AlbumId, MediaId = m.MediaId, ItemId = m.ItemId, FileName = m.FileName, FileSize = m.FileSize }));
        }

        if (remove.Count > 0)
        {
            var allFound = await FindCopiesAsync(drive, done, have, ct);
            // A copy OneDrive doesn't have (when every copy it has is accounted for) is nothing to take out.
            var missing = remove.Where(h => h.ChildId is null).ToList();
            if (allFound && missing.Count > 0) published.RemoveAlbumMembers(album.AlbumId, missing.Select(h => h.MediaId));
            foreach (var batch in remove.Where(h => h.ChildId is not null).Chunk(OneDrivePublishClient.AlbumItemsPerCall))
            {
                await NextChangeAsync(ct);
                if (!await SendAsync(PublishRepository.AlbumKind, [album.AlbumId], $"taking photos out of album {album.Name}",
                        () => client.RemoveFromAlbumAsync(drive, done.OneDriveAlbumId, batch.Select(h => h.ChildId!).ToList(), ct), goneIfNotFound: true))
                    return;
                published.RemoveAlbumMembers(album.AlbumId, batch.Select(h => h.MediaId));
            }
            have.RemoveAll(h => remove.Contains(h));
        }

        // The cover chosen here (none chosen: OneDrive picks), once OneDrive has made its copy.
        if (album.CoverMediaId is { } cover && cover != done.CoverMediaId && have.Any(h => h.MediaId == cover))
        {
            await FindCopiesAsync(drive, done, have, ct);
            if (have.First(h => h.MediaId == cover).ChildId is not { } childId) return;
            await NextChangeAsync(ct);
            if (await SendAsync(PublishRepository.AlbumKind, [album.AlbumId], $"the cover of album {album.Name}",
                    () => client.SetAlbumCoverAsync(drive, done.OneDriveAlbumId, childId, ct), goneIfNotFound: true))
                published.SaveAlbum(done with { CoverMediaId = cover });
        }
    }

    /// <summary>
    /// Finds the album's own ids for the copies of its photos that don't have one yet: same name and size (OneDrive
    /// renames a second copy with the same name, so then the same size and the name's start). True if every copy
    /// OneDrive has is accounted for. The album gone: 404.
    /// </summary>
    private async Task<bool> FindCopiesAsync(string drive, PublishedAlbum album, List<AlbumMemberRow> have, CancellationToken ct)
    {
        if (have.All(h => h.ChildId is not null)) return true;
        var children = await client.GetAlbumChildrenAsync(drive, album.OneDriveAlbumId, ct)
                       ?? throw new HttpRequestException("The album is gone from OneDrive.", null, HttpStatusCode.NotFound);
        var free = children.Where(c => have.All(h => h.ChildId != c.Id)).ToList();
        var found = MatchCopies(have, free);
        if (found.Count > 0) published.SetChildIds(album.AlbumId, found);
        return free.Count == 0;
    }

    /// <summary>
    /// Gives the photos whose copy isn't known yet one of the <paramref name="free"/> copies, by name and size, then by
    /// size and the name's start (taken copies leave the list). Returns photo → copy for those found.
    /// </summary>
    internal static Dictionary<long, string> MatchCopies(IEnumerable<AlbumMemberRow> photos, List<OneDriveAlbumChild> free)
    {
        var found = new Dictionary<long, string>();
        var unknown = photos.Where(h => h.ChildId is null).ToList();
        foreach (var pass in new Func<AlbumMemberRow, OneDriveAlbumChild, bool>[]
                 {
                     (h, c) => string.Equals(c.Name, h.FileName, StringComparison.OrdinalIgnoreCase) && (c.Size == h.FileSize || c.Size < 0),
                     (h, c) => c.Size == h.FileSize && c.Name.StartsWith(Path.GetFileNameWithoutExtension(h.FileName), StringComparison.OrdinalIgnoreCase),
                 })
            foreach (var h in unknown.Where(h => h.ChildId is null))
                if (free.FirstOrDefault(c => pass(h, c)) is { } child)
                {
                    h.ChildId = child.Id;
                    found[h.MediaId] = child.Id;
                    free.Remove(child);
                }
        return found;
    }
}
