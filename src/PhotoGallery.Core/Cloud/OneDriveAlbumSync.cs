using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using PhotoGallery.Core.Data;

namespace PhotoGallery.Core.Cloud;

/// <summary>An album in the user's OneDrive: its name, a stamp that changes with it, and how many photos it holds.</summary>
public sealed record OneDriveAlbumInfo(string Id, string Name, string? ETag, int ChildCount);

/// <summary>Reads the albums in the user's OneDrive. Only reads.</summary>
public interface IOneDriveAlbumReader
{
    /// <summary>Every album in the user's OneDrive. Throws if they can't all be read.</summary>
    Task<IReadOnlyList<OneDriveAlbumInfo>> GetAlbumsAsync(CancellationToken ct = default);

    /// <summary>What's in an album (its own copies of the photos), or null if the album is gone.</summary>
    Task<IReadOnlyList<OneDriveAlbumChild>?> GetChildrenAsync(string albumId, CancellationToken ct = default);

    /// <summary>The id OneDrive has for a file, by its path in OneDrive ("Pictures/a.jpg"); null if it has none.</summary>
    Task<string?> FindItemIdAsync(string oneDrivePath, CancellationToken ct = default);
}

public sealed record LinkedAlbum(long AlbumId, string Name);

/// <param name="Added">Albums that came from OneDrive.</param>
/// <param name="Deleted">Albums deleted in OneDrive, so deleted here too.</param>
/// <param name="Changed">Albums whose photos or name changed here to match OneDrive's (the added ones too).</param>
public sealed record AlbumSyncResult(IReadOnlyList<LinkedAlbum> Added, IReadOnlyList<LinkedAlbum> Deleted, IReadOnlyList<long> Changed)
{
    public static readonly AlbumSyncResult None = new([], [], []);

    public bool Any => Added.Count + Deleted.Count + Changed.Count > 0;
}

/// <summary>
/// Links the user's albums in OneDrive with albums here, both ways. An album made in OneDrive comes here (OneDrive's
/// automatic ones, "Your weekend recap (…)" and single days, stay there), and from then on it's like an album shared from
/// here: what changes in it here goes to OneDrive (<see cref="OneDrivePublisher"/>), and what changes in OneDrive comes
/// here: photos put in or taken out, a new name (OneDrive's wins if both changed), and deleting it. Both sides are
/// compared with what they last both had (PublishedAlbumMedia), so each direction carries only the other side's changes.
/// OneDrive's album holds copies, each matched to the photo here by name and size; a photo that isn't here stays in
/// OneDrive's album and is counted (<see cref="NotHere"/>). Only reads OneDrive.
/// </summary>
public sealed partial class OneDriveAlbumSync(IOneDriveAlbumReader reader, PublishRepository published, AppSettings settings)
{
    /// <summary>An album OneDrive lists as unchanged is still read again this often.</summary>
    public TimeSpan ReadAgainAfter { get; init; } = TimeSpan.FromHours(1);

    /// <summary>
    /// An album publishing has just changed in OneDrive is left this long, so a read that doesn't show the change yet
    /// can't undo it here. One taken back from OneDrive (deleted here) isn't brought back for an hour.
    /// </summary>
    public TimeSpan QuietAfterPublishing { get; init; } = TimeSpan.FromMinutes(3);

    public Func<DateTime> Clock { get; init; } = () => DateTime.UtcNow;

    private readonly Dictionary<string, (string? ETag, int Count, DateTime At)> _read = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<long, int> _notHere = new();
    private readonly Dictionary<long, DateTime> _quietUntil = [];
    private readonly Dictionary<string, DateTime> _takenBack = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<long, (string OneDriveAlbumId, string Signature)>? _signatures;

    /// <summary>How many photos in a linked album's OneDrive album aren't here (as of the last read).</summary>
    public int NotHere(long albumId) => _notHere.GetValueOrDefault(albumId);

    /// <param name="allAlbums">Settings › Publish to OneDrive › Albums: every album here is kept in step, not just the shared ones.</param>
    public async Task<AlbumSyncResult> RunAsync(bool allAlbums, CancellationToken ct = default)
    {
        var now = Clock();
        var remote = await reader.GetAlbumsAsync(ct);
        var listed = new Dictionary<string, OneDriveAlbumInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var album in remote) listed.TryAdd(album.Id, album);
        var links = published.GetAlbumLinks();
        List<LinkedAlbum> added = [], deleted = [];
        List<long> changed = [];

        foreach (var link in links.Where(l => l.Here && (allAlbums || l.Chosen)))
        {
            if (_quietUntil.TryGetValue(link.AlbumId, out var quiet) && quiet > now) continue;
            listed.TryGetValue(link.OneDriveAlbumId, out var info);
            if (info is not null && _read.TryGetValue(info.Id, out var last) && last.ETag == info.ETag && last.Count == info.ChildCount &&
                now - last.At < ReadAgainAfter)
                continue;
            var children = await reader.GetChildrenAsync(link.OneDriveAlbumId, ct);
            if (children is null)
            {
                // Deleted in OneDrive: only when it's neither listed nor there when asked for by its id.
                if (info is not null) continue;
                published.DeleteAlbumDeletedInOneDrive(link.AlbumId);
                _notHere.TryRemove(link.AlbumId, out _);
                deleted.Add(new(link.AlbumId, link.NameHere));
                Log.Info("OneDrive albums: one was deleted in OneDrive, so here too");
                continue;
            }
            if (await MergeAsync(link, info?.Name, children, ct)) changed.Add(link.AlbumId);
            if (info is not null) _read[info.Id] = (info.ETag, info.ChildCount, now);
        }

        var known = links.Select(l => l.OneDriveAlbumId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var info in listed.Values.Where(a => !known.Contains(a.Id) && a.Name.Trim().Length > 0 && !IsAutomatic(a.Name) &&
                                                       !(_takenBack.TryGetValue(a.Id, out var until) && until > now)))
        {
            if (await reader.GetChildrenAsync(info.Id, ct) is not { } children) continue;
            if (published.ImportAlbum(info.Id, info.Name) is not { } albumId) continue;
            await MergeAsync(new AlbumLink(albumId, info.Id, info.Name, info.Name, Here: true, Chosen: true), info.Name, children, ct, log: false);
            _read[info.Id] = (info.ETag, info.ChildCount, now);
            added.Add(new(albumId, info.Name));
            changed.Add(albumId);
            Log.Info($"OneDrive albums: one came from OneDrive with {children.Count} photos, {NotHere(albumId)} of them not here");
        }

        _signatures = published.GetAlbumSignatures();
        return new(added, deleted, changed);
    }

    /// <summary>
    /// After a publishing pass: albums it changed in OneDrive are left for <see cref="QuietAfterPublishing"/>, and ones
    /// it took back (deleted here) aren't brought back for an hour, in case OneDrive still lists them.
    /// </summary>
    public void NotePublished()
    {
        if (_signatures is not { } before) return;
        var now = Clock();
        var after = published.GetAlbumSignatures();
        foreach (var (albumId, (oneDriveAlbumId, signature)) in before)
            if (!after.TryGetValue(albumId, out var then)) _takenBack[oneDriveAlbumId] = now + TimeSpan.FromHours(1);
            else if (then.Signature != signature) _quietUntil[albumId] = now + QuietAfterPublishing;
        foreach (var albumId in after.Keys.Where(id => !before.ContainsKey(id))) _quietUntil[albumId] = now + QuietAfterPublishing;
        _signatures = after;
    }

    /// <summary>Makes what changed in OneDrive's album here too. True if the album here changed.</summary>
    private async Task<bool> MergeAsync(AlbumLink link, string? nameThere, IReadOnlyList<OneDriveAlbumChild> children, CancellationToken ct, bool log = true)
    {
        var both = published.GetPublishedAlbumMembers(link.AlbumId);
        var free = children.Where(c => both.All(m => m.ChildId != c.Id)).ToList();
        // Copies of photos publishing put in, whose ids weren't known yet.
        var childIds = OneDrivePublisher.MatchCopies(both, free);
        var present = children.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        var removed = both.Where(m => m.ChildId is not null && !present.Contains(m.ChildId)).Select(m => m.MediaId).ToHashSet();
        var taken = both.Select(m => m.MediaId).Where(id => !removed.Contains(id)).ToHashSet();
        var inAlbum = published.GetAlbumMediaIds(link.AlbumId);

        var added = new List<AlbumMemberRow>();
        var notHere = 0;
        foreach (var child in free)
        {
            if (FindPhoto(child, inAlbum, taken) is not { } photo)
            {
                notHere++;
                continue;
            }
            if (removed.Remove(photo.Id))
            {
                // Taken out and put back in OneDrive: the same photo, as a new copy.
                childIds[photo.Id] = child.Id;
                taken.Add(photo.Id);
                continue;
            }
            if (taken.Contains(photo.Id)) continue; // a second copy of a photo it has
            var itemId = photo.OneDriveItemId;
            if (itemId is null && settings.ToOneDrivePath(photo.Path) is { } path) itemId = await reader.FindItemIdAsync(path, ct);
            if (itemId is null)
            {
                notHere++;
                continue;
            }
            added.Add(new AlbumMemberRow
            {
                AlbumId = link.AlbumId, MediaId = photo.Id, ItemId = itemId, FileName = photo.FileName, FileSize = photo.FileSize, ChildId = child.Id,
            });
            taken.Add(photo.Id);
        }
        _notHere[link.AlbumId] = notHere;

        var name = nameThere is not null && nameThere != link.Name && nameThere.Trim().Length > 0 ? nameThere : null;
        if (childIds.Count + removed.Count + added.Count == 0 && name is null) return false;
        published.ApplyAlbumChangesFromOneDrive(link.AlbumId, childIds, removed, added, name);
        if (removed.Count + added.Count == 0 && name is null) return false;
        if (log)
            Log.Info($"OneDrive albums: {added.Count} photos put in and {removed.Count} taken out in OneDrive{(name is null ? "" : ", and renamed")}");
        return true;
    }

    /// <summary>
    /// The photo here an album copy was made from: same name (OneDrive names a second copy "IMG_1 1.jpg") and size. Of
    /// several, one the album doesn't have a copy of yet, one already in the album here, one OneDrive has, the oldest.
    /// </summary>
    private MediaCandidate? FindPhoto(OneDriveAlbumChild child, HashSet<long> inAlbum, HashSet<long> taken)
    {
        if (child.Size < 0) return null;
        var candidates = published.GetMediaOfSize(child.Size);
        var named = candidates.Where(c => string.Equals(c.FileName, child.Name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (named.Count == 0)
            named = candidates.Where(c =>
                    string.Equals(Path.GetExtension(c.FileName), Path.GetExtension(child.Name), StringComparison.OrdinalIgnoreCase) &&
                    child.Name.StartsWith(Path.GetFileNameWithoutExtension(c.FileName) + " ", StringComparison.OrdinalIgnoreCase))
                .ToList();
        return named.OrderBy(c => taken.Contains(c.Id)).ThenByDescending(c => inAlbum.Contains(c.Id)).ThenByDescending(c => c.OneDriveItemId is not null)
            .ThenBy(c => c.Id).FirstOrDefault();
    }

    /// <summary>OneDrive's own albums (made for you, not by you): "Your weekend recap (Jun 7 - Jun 10 2019)", "Sunday, June 4, 2017".</summary>
    public static bool IsAutomatic(string name) => AutomaticName().IsMatch(name);

    [GeneratedRegex(@"^(Your weekend recap \(.+\)|(Monday|Tuesday|Wednesday|Thursday|Friday|Saturday|Sunday), " +
                    @"(January|February|March|April|May|June|July|August|September|October|November|December) \d{1,2}, \d{4})$")]
    private static partial Regex AutomaticName();
}

/// <summary>
/// <see cref="IOneDriveAlbumReader"/> through Microsoft Graph (the Files.Read sign-in, which renews itself). Every
/// request names the fields it wants, so no download links ever come back.
/// </summary>
public sealed partial class GraphAlbumReader(Func<string, CancellationToken, Task<JsonDocument>> getJson, Func<string, CancellationToken, Task<string?>> findItemId)
    : IOneDriveAlbumReader
{
    public GraphAlbumReader(OneDriveClient client) : this(client.GetJsonAsync, async (path, ct) => (await client.GetItemAsync(path, ct))?.Id)
    {
    }

    private const string Drive = "https://graph.microsoft.com/v1.0/me/drive";

    // Graph leaves the bundle facet (which says it's an album) out unless eTag and mediaAlbum are asked for too (seen 2026-12-06).
    private const string AlbumsUrl = Drive + "/bundles?$select=id,name,eTag,bundle,mediaAlbum&$top=200";

    public async Task<IReadOnlyList<OneDriveAlbumInfo>> GetAlbumsAsync(CancellationToken ct = default)
    {
        var albums = new List<OneDriveAlbumInfo>();
        for (string? url = AlbumsUrl; url is not null;)
        {
            using var page = await getJson(url, ct);
            foreach (var bundle in Values(page.RootElement))
                if (bundle.TryGetProperty("bundle", out var facet) && facet.ValueKind == JsonValueKind.Object && facet.TryGetProperty("album", out _) &&
                    Str(bundle, "id") is { } id && IdPattern().IsMatch(id) && Str(bundle, "name") is { } name)
                    albums.Add(new OneDriveAlbumInfo(id, name, Str(bundle, "eTag"),
                        facet.TryGetProperty("childCount", out var count) && count.TryGetInt32(out var n) ? n : -1));
            url = Next(page.RootElement);
        }
        return albums;
    }

    public async Task<IReadOnlyList<OneDriveAlbumChild>?> GetChildrenAsync(string albumId, CancellationToken ct = default)
    {
        var children = new List<OneDriveAlbumChild>();
        try
        {
            for (string? url = $"{Drive}/items/{Id(albumId)}/children?$select=id,name,size&$top=200"; url is not null;)
            {
                using var page = await getJson(url, ct);
                foreach (var child in Values(page.RootElement))
                    if (Str(child, "id") is { } id && Str(child, "name") is { } name)
                        children.Add(new OneDriveAlbumChild(id, name, child.TryGetProperty("size", out var size) && size.TryGetInt64(out var bytes) ? bytes : -1));
                url = Next(page.RootElement);
            }
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        return children;
    }

    public Task<string?> FindItemIdAsync(string oneDrivePath, CancellationToken ct = default) => findItemId(oneDrivePath, ct);

    /// <summary>
    /// An album's address on OneDrive's website (its album view, from the bundle): "" if OneDrive gives none (or one that
    /// isn't its own), null if the album is gone.
    /// </summary>
    public async Task<string?> GetWebUrlAsync(string albumId, CancellationToken ct = default)
    {
        try
        {
            using var bundle = await getJson($"{Drive}/bundles/{Id(albumId)}?$select=id,webUrl", ct);
            return WebUrl(bundle.RootElement);
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound)
        {
            // An album that's gone is a bad request as a bundle (seen 2026-12-06); as an item it's not found.
            try
            {
                using var item = await getJson($"{Drive}/items/{Id(albumId)}?$select=id,webUrl", ct);
                return WebUrl(item.RootElement);
            }
            catch (HttpRequestException gone) when (gone.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        }
    }

    private static string WebUrl(JsonElement item) =>
        Str(item, "webUrl") is { } url && OneDrivePublishClient.IsOneDriveWebsite(url) ? url : "";

    private static IEnumerable<JsonElement> Values(JsonElement page) =>
        page.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : [];

    /// <summary>The next page, only ever from Graph itself (anything else: the list can't be read whole).</summary>
    private static string? Next(JsonElement page) => Str(page, "@odata.nextLink") switch
    {
        null => null,
        var next when next.StartsWith("https://graph.microsoft.com/", StringComparison.Ordinal) => next,
        _ => throw new InvalidDataException("OneDrive's next page isn't on Graph."),
    };

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string Id(string id) => IdPattern().IsMatch(id) ? id : throw new ArgumentException($"Not a OneDrive id: {id}", nameof(id));

    [GeneratedRegex("^[A-Za-z0-9!_.-]+$")]
    private static partial Regex IdPattern();
}
