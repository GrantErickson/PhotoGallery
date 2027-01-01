using System.Data;
using System.Text.Json;
using Dapper;
using PhotoGallery.Core.Data;

namespace PhotoGallery.Core.Cloud;

public sealed record MetadataSyncProgress(int ItemsRead, int Matched);

public sealed record MetadataSyncResult(int ItemsRead, int Matched, int Tagged, int People, TimeSpan Elapsed);

/// <summary>
/// Pulls OneDrive's AI tags, categories, places and recognised people for every file, from the SharePoint list
/// behind the personal drive (see docs/plan.md "OneDrive tags and people"), and stores them locally:
/// Tags/MediaTags with Source = 1 and People/MediaFaces. Undocumented, so any failure leaves existing data intact.
/// People come from here only until <see cref="OneDriveFaceSync"/> has run: this list's person ids are the groups as
/// first detected (before any merge made in OneDrive), so they split merged people into duplicates.
/// </summary>
public sealed class OneDriveMetadataSync(OneDriveClient client, GalleryDatabase database, MediaRepository media, AppSettings settings)
{
    public const string LastSyncKey = "OneDriveMetadataSynced";
    private const int OneDriveSource = 1;

    private const string FirstPage =
        "https://graph.microsoft.com/v1.0/me/drive/list/items?$select=id&$top=999" +
        "&$expand=fields($select=FileRef,FSObjType,RecognizedEntities,MediaServiceOCR,MediaServiceLocation,TagListTags,UserAddedTags)";

    public async Task<MetadataSyncResult> RunAsync(bool includePeople = true, IProgress<MetadataSyncProgress>? progress = null, CancellationToken ct = default)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        if (string.IsNullOrEmpty(settings.OneDriveRoot)) throw new InvalidOperationException("The OneDrive folder isn't known.");
        var root = Path.TrimEndingDirectorySeparator(settings.OneDriveRoot);
        var ids = media.GetIndexState().ToDictionary(e => e.Key, e => e.Value.Id, StringComparer.OrdinalIgnoreCase);

        var tagsByMedia = new Dictionary<long, List<CloudTag>>();
        var peopleByMedia = new Dictionary<long, List<string>>();
        int read = 0, matched = 0;
        string? url = FirstPage;
        while (url is not null)
        {
            using var page = await client.GetJsonAsync(url, ct);
            var body = page.RootElement;
            foreach (var item in body.GetProperty("value").EnumerateArray())
            {
                read++;
                if (!item.TryGetProperty("fields", out var fields)) continue;
                if (fields.TryGetProperty("FSObjType", out var type) && type.ToString() == "1") continue; // folder
                if (Str(fields, "FileRef") is not { } fileRef || ToLocalPath(fileRef, root) is not { } local || !ids.TryGetValue(local, out var mediaId))
                    continue;
                matched++;

                var tags = CloudTagParser.Parse(Str(fields, "MediaServiceOCR"), Str(fields, "MediaServiceLocation"),
                    Lookups(fields, "TagListTags"), Str(fields, "UserAddedTags"));
                if (tags.Count > 0) tagsByMedia[mediaId] = tags;
                var people = Lookups(fields, "RecognizedEntities").Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (people.Count > 0 && includePeople) peopleByMedia[mediaId] = people;
            }
            progress?.Report(new MetadataSyncProgress(read, matched));
            url = body.TryGetProperty("@odata.nextLink", out var next) ? next.GetString() : null;
        }

        var peopleCount = Store(tagsByMedia, includePeople ? peopleByMedia : null);
        media.SetSyncValue(LastSyncKey, DateTime.UtcNow.ToString("O"));
        return new MetadataSyncResult(read, matched, tagsByMedia.Count, peopleCount, clock.Elapsed);
    }

    /// <summary>"/personal/19b4…/Documents/Pictures/a.jpg" → "D:\OneDrive\Pictures\a.jpg".</summary>
    internal static string? ToLocalPath(string fileRef, string oneDriveRoot)
    {
        const string marker = "/Documents/";
        var i = fileRef.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (i < 0) return null;
        var relative = fileRef[(i + marker.Length)..].Replace('/', Path.DirectorySeparatorChar);
        return Path.Combine(oneDriveRoot, relative);
    }

    private static string? Str(JsonElement fields, string name) =>
        fields.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static IEnumerable<string> Lookups(JsonElement fields, string name)
    {
        if (!fields.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Array) yield break;
        foreach (var e in v.EnumerateArray())
            if (e.TryGetProperty("LookupValue", out var value) && value.GetString() is { Length: > 0 } s)
                yield return s;
    }

    /// <summary>
    /// Makes the OneDrive-sourced tags (and face links, if given) what OneDrive has, in one transaction, changing only the
    /// links that differ; returns the number of people. (Taking them all out and putting them back, as this once did,
    /// held the database for many seconds, so other work waiting to write gave up, and sent every link to the other
    /// computers as a change: 690,000 of them each time.)
    /// </summary>
    internal int Store(Dictionary<long, List<CloudTag>> tagsByMedia, Dictionary<long, List<string>>? peopleByMedia)
    {
        using var db = database.Open();
        using var tx = db.BeginTransaction();

        var tagIds = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var tag in tagsByMedia.Values.SelectMany(t => t).DistinctBy(t => t.Name, StringComparer.OrdinalIgnoreCase))
            tagIds[tag.Name] = db.ExecuteScalar<long>(
                """
                INSERT INTO Tags (Id, Name, Source, TagType) VALUES (@id, @Name, @OneDriveSource, @Type)
                ON CONFLICT(Name, Source) DO UPDATE SET TagType = excluded.TagType RETURNING Id
                """, new { id = Sync.SyncIds.ForTag(db, tx, tag.Name, OneDriveSource), tag.Name, OneDriveSource, Type = (int)tag.Type }, tx);
        var touched = new HashSet<long>(); // photos whose searchable tags and names change
        Reconcile(db, tx, "MediaTags", "TagId",
            db.Query<(long, long)>("SELECT MediaId, TagId FROM MediaTags WHERE TagId IN (SELECT Id FROM Tags WHERE Source = @OneDriveSource)", new { OneDriveSource }, tx),
            tagsByMedia.SelectMany(m => m.Value.Select(t => (m.Key, tagIds[t.Name]))), touched);

        if (peopleByMedia is null)
        {
            db.Execute("DELETE FROM Tags WHERE Source = @OneDriveSource AND Id NOT IN (SELECT TagId FROM MediaTags)", new { OneDriveSource }, tx);
            SearchIndex.RefreshTags(db, tx, touched);
            tx.Commit();
            return 0;
        }

        // Merged people: their OneDrive ids map onto the surviving person.
        var aliases = db.Query<(string Guid, long PersonId)>("SELECT OneDrivePersonId, PersonId FROM PersonAliases", transaction: tx)
            .ToDictionary(a => a.Guid, a => a.PersonId, StringComparer.OrdinalIgnoreCase);
        var personIds = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var guid in peopleByMedia.Values.SelectMany(p => p).Distinct(StringComparer.OrdinalIgnoreCase))
            personIds[guid] = aliases.TryGetValue(guid, out var alias) ? alias : db.ExecuteScalar<long>(
                "INSERT INTO People (Id, OneDrivePersonId) VALUES (@id, @guid) ON CONFLICT(OneDrivePersonId) DO UPDATE SET OneDrivePersonId = excluded.OneDrivePersonId RETURNING Id",
                new { id = Sync.SyncIds.ForPerson(db, tx, guid), guid }, tx);
        // A face link that stays keeps where the face is (which the face sync gave it).
        Reconcile(db, tx, "MediaFaces", "PersonId",
            db.Query<(long, long)>("SELECT MediaId, PersonId FROM MediaFaces", transaction: tx),
            peopleByMedia.SelectMany(m => m.Value.Select(guid => (m.Key, personIds[guid]))), touched);

        // Drop OneDrive tags nobody uses any more; keep people the user has named even if OneDrive lost them.
        db.Execute("DELETE FROM Tags WHERE Source = @OneDriveSource AND Id NOT IN (SELECT TagId FROM MediaTags)", new { OneDriveSource }, tx);
        db.Execute("DELETE FROM People WHERE Name IS NULL AND Id NOT IN (SELECT PersonId FROM MediaFaces)", transaction: tx);

        SearchIndex.RefreshTags(db, tx, touched);
        tx.Commit();
        return personIds.Count;
    }

    /// <summary>
    /// Makes a link table's rows (photo, <paramref name="other"/>) the <paramref name="wanted"/> ones, given the ones it
    /// <paramref name="has"/>: takes out the rest and adds the missing, noting their photos in <paramref name="touched"/>.
    /// </summary>
    private static void Reconcile(IDbConnection db, IDbTransaction tx, string table, string other,
        IEnumerable<(long MediaId, long Other)> has, IEnumerable<(long MediaId, long Other)> wanted, HashSet<long> touched)
    {
        var had = has.ToHashSet();
        var want = wanted.ToHashSet();
        foreach (var (mediaId, id) in had.Where(l => !want.Contains(l)))
        {
            db.Execute($"DELETE FROM {table} WHERE MediaId = @mediaId AND {other} = @id", new { mediaId, id }, tx);
            touched.Add(mediaId);
        }
        foreach (var (mediaId, id) in want.Where(l => !had.Contains(l)))
        {
            db.Execute($"INSERT OR IGNORE INTO {table} (MediaId, {other}) VALUES (@mediaId, @id)", new { mediaId, id }, tx);
            touched.Add(mediaId);
        }
    }
}
