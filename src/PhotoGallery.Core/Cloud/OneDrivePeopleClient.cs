using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace PhotoGallery.Core.Cloud;

/// <summary>A person OneDrive recognises (after any merges made in OneDrive), with the name given there.</summary>
public sealed record OneDrivePerson(string Id, string? Name, int PhotoCount, bool IsHidden, string? RepresentativeItemId);

/// <summary>
/// A face box in the upright (EXIF-rotated, as displayed) picture, as fractions of the picture's longer side. OneDrive
/// reports the picture's size inconsistently (sometimes before rotation, sometimes before an iPhone HEIC's display
/// crop, sometimes downscaled), but its boxes are always in an upright frame whose long side matches that size's.
/// </summary>
public readonly record struct FaceBox(double X, double Y, double Width, double Height)
{
    public double Area => Width * Height;

    /// <summary>The box in pixels (or any units) of the upright picture shown at this size.</summary>
    public (double X, double Y, double Width, double Height) In(double width, double height)
    {
        var scale = Math.Max(width, height);
        return (X * scale, Y * scale, Width * scale, Height * scale);
    }
}

/// <summary>One detected face: OneDrive's id for the face, the person it belongs to and where it is.</summary>
public sealed record OneDriveFace(string FaceId, string PersonId, FaceBox Box);

/// <summary>A face OneDrive listed on a photo it gave no size for: its box is still in pixels, of a frame whose size isn't known.</summary>
public sealed record OneDriveUnplacedFace(string FaceId, string PersonId, double Left, double Top, double Width, double Height);

/// <summary>A photo in OneDrive with the faces detected in it, and whether OneDrive has its Live Photo video.</summary>
public sealed record OneDrivePhoto(string ItemId, string Name, string? FolderPath, string? ETag, IReadOnlyList<OneDriveFace> Faces, bool IsLive = false)
{
    /// <summary>Why each face OneDrive listed that isn't in <see cref="Faces"/> was left out ("no person", "no box", "no photo size").</summary>
    public IReadOnlyList<string> LeftOut { get; init; } = [];

    /// <summary>Faces on a photo OneDrive gave no size for; <see cref="PlacedIn"/> places them by the photo's size in the library.</summary>
    public IReadOnlyList<OneDriveUnplacedFace> Unplaced { get; init; } = [];

    /// <summary>
    /// This photo with its <see cref="Unplaced"/> faces placed as if OneDrive had measured them in the photo at the
    /// size the library knows (which is the usual case: OneDrive's size is mostly the file's own). Only the two sides'
    /// lengths matter, not which is the width. If any of the boxes doesn't fit in a picture that size, OneDrive measured
    /// a different one, so none of them are placed and all are left out ("no photo size"), as they are when the
    /// library doesn't know the size either.
    /// </summary>
    public OneDrivePhoto PlacedIn(int width, int height)
    {
        if (Unplaced.Count == 0) return this;
        const double Slack = 1.02; // an iPhone HEIC's display crop differs by a few pixels
        double longSide = Math.Max(width, height), shortSide = Math.Min(width, height);
        var fits = shortSide > 0 && Unplaced.All(f =>
            Math.Max(f.Left + f.Width, f.Top + f.Height) <= longSide * Slack &&
            Math.Min(f.Left + f.Width, f.Top + f.Height) <= shortSide * Slack);
        if (!fits) return this with { LeftOut = [.. LeftOut, .. Unplaced.Select(_ => "no photo size")], Unplaced = [] };
        return this with
        {
            Unplaced = [],
            Faces = [.. Faces, .. Unplaced.Select(f => new OneDriveFace(f.FaceId, f.PersonId, new FaceBox(
                Math.Clamp(f.Left / longSide, 0, 1), Math.Clamp(f.Top / longSide, 0, 1),
                Math.Clamp(f.Width / longSide, 0, 1), Math.Clamp(f.Height / longSide, 0, 1))))],
        };
    }
}

public sealed record OneDrivePhotoPage(IReadOnlyList<OneDrivePhoto> Photos, string? NextLink);

/// <summary>The OneDrive web session isn't connected or was refused.</summary>
public sealed class OneDriveWebUnavailableException(string message) : Exception(message);

/// <summary>
/// OneDrive's people and face positions, read the way onedrive.live.com's Photos › People view does:
/// <c>/_api/v2.1/drives/{driveId}/recognizedEntities</c> for the people and their names, and the photo listing with
/// <c>expand=detectedEntities(expand=recognizedEntity)</c> for each face's box and person. Names and merges made in
/// the gallery are sent the way that view sends them (seen in its own requests). Undocumented, so only the fields
/// used here are relied on. Uses the web session's Authorization header (in memory only), which is only ever sent to
/// the API host.
/// </summary>
public sealed class OneDrivePeopleClient(IOneDriveWebToken token, HttpMessageHandler? handler = null)
{
    private const string ApiRoot = OneDriveWebApi.Root;
    /// <summary>The photo listing only accepts these selections (fewer fields → 400).</summary>
    private const string PhotoFields = "id,name,parentReference,image,photo,cTag,lastModifiedDateTime,fileSystemInfo,createdDateTime,size";
    private const string FacesExpand = "detectedEntities(expand=recognizedEntity)";
    private readonly OneDriveWebApi _api = new(token, handler, "people API", "Connect OneDrive in Settings to read people from OneDrive.");

    public bool IsConnected => token.IsConnected;

    /// <summary>Pause between listing pages, to keep the load on OneDrive light.</summary>
    public TimeSpan PageDelay { get; init; } = TimeSpan.FromMilliseconds(400);

    public async Task<string> GetDriveIdAsync(CancellationToken ct = default)
    {
        using var json = await GetJsonAsync($"{ApiRoot}/drive?select=id", ct);
        return json.RootElement.GetProperty("id").GetString() ?? throw new InvalidDataException("OneDrive didn't return a drive id.");
    }

    /// <summary>Everyone OneDrive has recognised, named first.</summary>
    public async IAsyncEnumerable<OneDrivePerson> GetPeopleAsync(string driveId, [EnumeratorCancellation] CancellationToken ct = default)
    {
        string? url = $"{ApiRoot}/drives/{driveId}/recognizedEntities?top=100";
        while (url is not null)
        {
            using var json = await GetJsonAsync(url, ct);
            foreach (var person in json.RootElement.GetProperty("value").EnumerateArray())
                if (ParsePerson(person) is { } parsed) yield return parsed;
            url = NextLink(json.RootElement);
        }
    }

    /// <summary>
    /// A single person, including ones the people list leaves out: groups merged into someone in OneDrive keep their
    /// own id (and any name they had), so the same name can belong to several ids.
    /// </summary>
    public async Task<OneDrivePerson?> GetPersonAsync(string driveId, string personId, CancellationToken ct = default)
    {
        try
        {
            using var json = await GetJsonAsync($"{ApiRoot}/drives/{driveId}/recognizedEntities/{Uri.EscapeDataString(personId)}", ct);
            return ParsePerson(json.RootElement);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>
    /// One page of the photo listing (newest first) with faces; pass the previous page's link to continue. The
    /// listing can name a face's person as first grouped (before merges); <see cref="GetPhotoAsync"/> has the current one.
    /// </summary>
    public async Task<OneDrivePhotoPage> GetPhotosAsync(string driveId, string? nextLink, int pageSize = 1000, CancellationToken ct = default)
    {
        if (nextLink is not null && PageDelay > TimeSpan.Zero) await Task.Delay(PageDelay, ct);
        var url = nextLink ?? $"{ApiRoot}/drives/{driveId}/items/root/items" +
            "?$filter=" + Uri.EscapeDataString("photo ne null and photo/takenDateTime ge 1900-01-01T00:00:00.000Z") +
            "&orderby=" + Uri.EscapeDataString("photo/takenDateTime desc") +
            "&select=" + Uri.EscapeDataString(PhotoFields) +
            $"&top={pageSize}&expand=" + Uri.EscapeDataString(FacesExpand);
        using var json = await GetJsonAsync(url, ct);
        var photos = json.RootElement.GetProperty("value").EnumerateArray().Select(ParsePhoto).OfType<OneDrivePhoto>().ToList();
        return new OneDrivePhotoPage(photos, NextLink(json.RootElement));
    }

    /// <summary>A single photo's faces (after a merge in OneDrive, its faces point at the surviving person).</summary>
    public async Task<OneDrivePhoto?> GetPhotoAsync(string driveId, string itemId, CancellationToken ct = default)
    {
        var url = $"{ApiRoot}/drives/{driveId}/items/{itemId}?select={Uri.EscapeDataString(PhotoFields)}&expand={Uri.EscapeDataString(FacesExpand)}";
        try
        {
            using var json = await GetJsonAsync(url, ct);
            return ParsePhoto(json.RootElement);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>
    /// Names a person in OneDrive, as its People page does (<c>PATCH recognizedEntities/{id}</c> with the display name).
    /// Returns the person as OneDrive has them now.
    /// </summary>
    public async Task<OneDrivePerson?> RenameAsync(string driveId, string personId, string name, CancellationToken ct = default)
    {
        using var json = await SendAsync(HttpMethod.Patch, EntityUrl(driveId, personId),
            new { identity = new { user = new { displayName = name } } }, ct);
        return ParsePerson(json.RootElement);
    }

    /// <summary>
    /// Merges a person into another in OneDrive, as its People page does: the merged-away person is patched with the
    /// other's id and name. Returns the person they're now part of.
    /// </summary>
    public async Task<OneDrivePerson?> MergeAsync(string driveId, string personId, string intoId, string intoName, CancellationToken ct = default)
    {
        using var json = await SendAsync(HttpMethod.Patch, EntityUrl(driveId, personId),
            new { id = intoId, identity = new { user = new { displayName = intoName } } }, ct);
        return ParsePerson(json.RootElement);
    }

    /// <summary>
    /// Sets the photo a person's picture is taken from in OneDrive, as its People page does
    /// (<c>PATCH recognizedEntities/{id}</c> with <c>representativeItemId</c>).
    /// </summary>
    public async Task SetCoverAsync(string driveId, string personId, string itemId, CancellationToken ct = default)
    {
        using var _ = await SendAsync(HttpMethod.Patch, EntityUrl(driveId, personId), new { representativeItemId = itemId }, ct);
    }

    /// <summary>
    /// Takes a face off a person in OneDrive, as "not this person" on its People page does
    /// (<c>DELETE recognizedEntities/{person}/detectedEntities/{face}/$ref</c>).
    /// </summary>
    public async Task RemoveFaceAsync(string driveId, string personId, string faceId, CancellationToken ct = default)
    {
        using var _ = await SendAsync(HttpMethod.Delete,
            $"{ApiRoot}/drives/{driveId}/recognizedEntities/{Uri.EscapeDataString(personId)}/detectedEntities/{Uri.EscapeDataString(faceId)}/$ref", null, ct);
    }

    /// <summary>
    /// Says whose a face in a photo is in OneDrive, as naming a face on its website does
    /// (<c>PATCH items/{photo}/detectedEntities/{face}</c>, bound to the person).
    /// </summary>
    public async Task AssignFaceAsync(string driveId, string itemId, string faceId, string personId, CancellationToken ct = default)
    {
        using var _ = await SendAsync(HttpMethod.Patch,
            $"{ApiRoot}/drives/{driveId}/items/{Uri.EscapeDataString(itemId)}/detectedEntities/{Uri.EscapeDataString(faceId)}",
            new Dictionary<string, string> { ["recognizedEntity@odata.bind"] = $"/drives/{driveId}/recognizedEntities/{personId}" }, ct);
    }

    private static string EntityUrl(string driveId, string personId) =>
        $"{ApiRoot}/drives/{driveId}/recognizedEntities/{Uri.EscapeDataString(personId)}?expand={Uri.EscapeDataString("identity/user/thumbnails")}";

    internal static OneDrivePerson? ParsePerson(JsonElement e)
    {
        if (Str(e, "id") is not { } id) return null;
        string? name = null;
        if (e.TryGetProperty("identity", out var identity) && identity.TryGetProperty("user", out var user))
            name = Str(user, "displayName") is { } n && !string.IsNullOrWhiteSpace(n) ? n.Trim() : null;
        var count = e.TryGetProperty("photoCount", out var c) && c.TryGetInt32(out var value) ? value : 0;
        var hidden = e.TryGetProperty("isHidden", out var h) && h.ValueKind == JsonValueKind.True;
        return new OneDrivePerson(id, name, count, hidden, Str(e, "representativeItemId"));
    }

    internal static OneDrivePhoto? ParsePhoto(JsonElement e)
    {
        if (Str(e, "id") is not { } id || Str(e, "name") is not { } name) return null;
        string? folder = null;
        if (e.TryGetProperty("parentReference", out var parent) && Str(parent, "path") is { } path)
        {
            // "/drives/19B4…/root:/Pictures/Camera Roll" → "Pictures/Camera Roll"
            var i = path.IndexOf("root:", StringComparison.Ordinal);
            if (i >= 0) folder = Uri.UnescapeDataString(path[(i + 5)..].TrimStart('/'));
        }

        var faces = new List<OneDriveFace>();
        var leftOut = new List<string>();
        var unplaced = new List<OneDriveUnplacedFace>();
        if (e.TryGetProperty("detectedEntities", out var detected) && detected.ValueKind == JsonValueKind.Array)
        {
            double? size = e.TryGetProperty("image", out var image) && Num(image, "width") is double width and > 0 && Num(image, "height") is double height and > 0
                ? Math.Max(width, height) : null;
            foreach (var face in detected.EnumerateArray())
            {
                if (Str(face, "id") is not { } faceId ||
                    !face.TryGetProperty("recognizedEntity", out var entity) || Str(entity, "id") is not { } personId)
                {
                    leftOut.Add("no person");
                    continue;
                }
                var left = Num(face, "boundingBoxLeft");
                var top = Num(face, "boundingBoxTop");
                var w = Num(face, "boundingBoxWidth");
                var h = Num(face, "boundingBoxHeight");
                if (left is null || top is null || w is not > 0 || h is not > 0)
                {
                    leftOut.Add("no box");
                    continue;
                }
                if (size is not { } longSide)
                {
                    // Placed later, by the photo's size in the library (see OneDrivePhoto.PlacedIn).
                    unplaced.Add(new OneDriveUnplacedFace(faceId, personId, left.Value, top.Value, w.Value, h.Value));
                    continue;
                }
                // Pixels of an upright frame whose long side is image's long side (see FaceBox).
                var box = new FaceBox(
                    Math.Clamp(left.Value / longSide, 0, 1), Math.Clamp(top.Value / longSide, 0, 1),
                    Math.Clamp(w.Value / longSide, 0, 1), Math.Clamp(h.Value / longSide, 0, 1));
                faces.Add(new OneDriveFace(faceId, personId, box));
            }
        }
        // A Live Photo has an (empty) "livePhoto" object in its photo facet.
        var live = e.TryGetProperty("photo", out var photo) && photo.ValueKind == JsonValueKind.Object && photo.TryGetProperty("livePhoto", out _);
        return new OneDrivePhoto(id, name, folder, Str(e, "@odata.etag"), faces, live) { LeftOut = leftOut, Unplaced = unplaced };
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static double? Num(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    private static string? NextLink(JsonElement root) => OneDriveWebApi.NextLink(root);

    private Task<JsonDocument> GetJsonAsync(string url, CancellationToken ct) => _api.GetJsonAsync(url, ct);

    /// <summary>A request to the API host (see <see cref="OneDriveWebApi"/>); <paramref name="body"/> goes as JSON.</summary>
    private Task<JsonDocument> SendAsync(HttpMethod method, string url, object? body, CancellationToken ct) =>
        _api.SendAsync(method, url, body is null ? null : () => JsonContent.Create(body), null, ct);
}
