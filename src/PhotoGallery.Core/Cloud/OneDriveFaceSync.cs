using System.Diagnostics;
using Dapper;
using Microsoft.Data.Sqlite;
using PhotoGallery.Core.Data;

namespace PhotoGallery.Core.Cloud;

public sealed record FaceSyncProgress(int PhotosRead, int PhotosMatched);

public sealed record FaceSyncResult(int People, int Named, int PhotosRead, int PhotosMatched, int PhotosUpdated, int Faces,
    int Remapped, int Combined, bool FullScan, TimeSpan Elapsed);

/// <summary>
/// Brings OneDrive's people into the gallery through the web session (see <see cref="OneDrivePeopleClient"/>):
/// names given in OneDrive, which photos each person is in, and where their face is. Unlike the SharePoint list
/// column <see cref="OneDriveMetadataSync"/> reads, faces here mostly point at people as merged in OneDrive; the rest
/// (groups merged away, which can keep the person's name) are resolved so one person no longer shows up as several.
/// A full scan reads every photo's faces (about 250 requests for 250,000 photos); an incremental one reads the newest
/// photos until a page brings nothing new, then resolves people merged since. The same listing says which photos
/// OneDrive has a Live Photo video for.
/// </summary>
public sealed class OneDriveFaceSync(OneDrivePeopleClient client, GalleryDatabase database, MediaRepository media, AppSettings settings)
{
    public const string LastSyncKey = "OneDriveFacesSynced";
    public const string LastFullScanKey = "OneDriveFacesFullScan";
    /// <summary>
    /// OneDrive finds faces a while after upload, perhaps without giving the photo a new ETag, so an incremental run
    /// always takes the newest photos' faces again (which writes nothing where they're the same).
    /// </summary>
    internal int NewestRetaken { get; init; } = 2000;

    /// <summary>
    /// Opens a photo that's on this computer and says how big it is as shown (upright, after any crop kept in the
    /// file); null if it can't. For the faces OneDrive lists without the photo's size: the size the library read is
    /// the camera's note of it, which an edited copy may still carry from before its crop. Without this (or for a
    /// photo that's only in OneDrive) the library's size is used.
    /// </summary>
    public Func<string, CancellationToken, Task<(int Width, int Height)?>>? MeasureShown { get; init; }

    public async Task<FaceSyncResult> RunAsync(bool fullScan, IProgress<FaceSyncProgress>? progress = null, CancellationToken ct = default)
    {
        var clock = Stopwatch.StartNew();
        if (string.IsNullOrEmpty(settings.OneDriveRoot)) throw new InvalidOperationException("The OneDrive folder isn't known.");
        var root = Path.TrimEndingDirectorySeparator(settings.OneDriveRoot);
        var driveId = await client.GetDriveIdAsync(ct);

        var everyone = new List<OneDrivePerson>();
        await foreach (var person in client.GetPeopleAsync(driveId, ct)) everyone.Add(person);
        var byId = everyone.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);

        var index = media.GetIndexState();
        var etags = LoadETags();
        var persons = LoadPersonMap();
        int read = 0, matched = 0, updated = 0, faces = 0, quietPages = 0, placedHere = 0;
        var leftOut = new List<(string Path, IReadOnlyList<string> Why)>(); // faces OneDrive listed that can't be shown
        string? next = null;
        do
        {
            var page = await client.GetPhotosAsync(driveId, next, ct: ct);
            var changed = new List<(long MediaId, OneDrivePhoto Photo)>();
            foreach (var listed in page.Photos)
            {
                var photo = listed;
                read++;
                if (photo.FolderPath is null) continue;
                var local = Path.Combine(root, photo.FolderPath.Replace('/', Path.DirectorySeparatorChar), photo.Name);
                if (!index.TryGetValue(local, out var file)) continue;
                matched++;
                if (photo.Unplaced.Count > 0)
                {
                    // OneDrive gave the faces but not the photo's size: the library's own size places them.
                    var (width, height) = media.GetSize(file.Id);
                    if (MeasureShown is not null && !file.OnlineOnly && await MeasureShown(local, ct) is { Width: > 0, Height: > 0 } shown)
                        (width, height) = shown;
                    photo = photo.PlacedIn(width, height);
                    placedHere += photo.Faces.Count - listed.Faces.Count;
                }
                if (photo.LeftOut.Count > 0) leftOut.Add((local, photo.LeftOut));
                if (!fullScan && read > NewestRetaken && etags.TryGetValue(file.Id, out var etag) && etag == photo.ETag) continue;
                changed.Add((file.Id, photo));
            }
            var stored = StorePage(changed, byId, persons);
            faces += stored.Faces;
            updated += stored.Changed;
            progress?.Report(new FaceSyncProgress(read, matched));
            quietPages = changed.Count == 0 ? quietPages + 1 : 0;
            next = page.NextLink;
            if (!fullScan && read >= NewestRetaken && quietPages > 0) break;
        } while (next is not null);
        ReportLeftOut(leftOut);
        if (placedHere > 0) Log.Info($"OneDrive face sync: {placedHere:N0} faces OneDrive listed without the photo's size were placed by the size in the library");

        if (fullScan) DropUnverifiedFaces();
        var remapped = await ResolveUnlistedAsync(driveId, byId, persons, ct);
        var named = StorePeople(everyone);
        var combined = CombineSameNames(byId);
        media.RecomputeMotion(); // which photos OneDrive has a Live Photo video for

        var now = DateTime.UtcNow.ToString("O");
        media.SetSyncValue(LastSyncKey, now);
        if (fullScan) media.SetSyncValue(LastFullScanKey, now);
        if (remapped > 0 || combined > 0) EveryoneChanged = true;
        return new FaceSyncResult(everyone.Count, named, read, matched, updated, faces, remapped, combined, fullScan, clock.Elapsed);
    }

    /// <summary>The file, beside the database, listing the photos read in the last run with faces OneDrive listed that can't be shown.</summary>
    /// <summary>
    /// After a run: the people (their ids here) a face was added to, taken from or moved on, so a picture of their
    /// face made before may be out of date. Everyone's may be when <see cref="EveryoneChanged"/>.
    /// </summary>
    public HashSet<long> PeopleChanged { get; } = [];
    /// <summary>After a run: people were folded into others, or faces dropped wholesale; any face picture may be out of date.</summary>
    public bool EveryoneChanged { get; private set; }

    public string LeftOutFile => Path.Combine(Path.GetDirectoryName(database.Path)!, "faces-left-out.txt");

    /// <summary>
    /// Says which faces OneDrive listed that aren't shown here (no person yet, no box, no photo size): counted in the
    /// log, each photo in <see cref="LeftOutFile"/>. So a photo missing faces can be told apart: OneDrive didn't list
    /// any, or listed some that couldn't be used.
    /// </summary>
    private void ReportLeftOut(List<(string Path, IReadOnlyList<string> Why)> leftOut)
    {
        static string Why(IEnumerable<string> reasons) =>
            string.Join(", ", reasons.GroupBy(r => r).OrderByDescending(g => g.Count()).Select(g => $"{g.Count():N0} {g.Key}"));
        try
        {
            File.WriteAllLines(LeftOutFile, leftOut.Select(l => $"{l.Path}\t{Why(l.Why)}"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Error($"OneDrive face sync: couldn't write {LeftOutFile}", e);
        }
        if (leftOut.Count > 0)
            Log.Info($"OneDrive face sync: {leftOut.Sum(l => l.Why.Count):N0} faces OneDrive listed on {leftOut.Count:N0} photos aren't shown here " +
                     $"({Why(leftOut.SelectMany(l => l.Why))}); each photo is in {LeftOutFile}");
    }

    private Dictionary<long, string> LoadETags()
    {
        using var db = database.Open();
        return db.Query<(long Id, string ETag)>("SELECT Id, OneDriveETag FROM Media WHERE OneDriveETag IS NOT NULL").ToDictionary(r => r.Id, r => r.ETag);
    }

    /// <summary>OneDrive person id → local person: aliases (people merged here) first, then each person's own id.</summary>
    private Dictionary<string, long> LoadPersonMap()
    {
        using var db = database.Open();
        var map = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var (guid, id) in db.Query<(string, long)>("SELECT OneDrivePersonId, Id FROM People WHERE OneDrivePersonId IS NOT NULL")) map[guid] = id;
        foreach (var (guid, id) in db.Query<(string, long)>("SELECT OneDrivePersonId, PersonId FROM PersonAliases")) map[guid] = id;
        return map;
    }

    private static long Resolve(SqliteConnection db, SqliteTransaction tx, string guid, Dictionary<string, OneDrivePerson> byId, Dictionary<string, long> persons)
    {
        if (persons.TryGetValue(guid, out var id)) return id;
        byId.TryGetValue(guid, out var person);
        id = db.ExecuteScalar<long>(
            """
            INSERT INTO People (Id, OneDrivePersonId, Name, NameFromOneDrive, Hidden) VALUES (@id, @guid, @name, @fromOneDrive, @hidden)
            ON CONFLICT(OneDrivePersonId) DO UPDATE SET OneDrivePersonId = excluded.OneDrivePersonId RETURNING Id
            """, new { id = Sync.SyncIds.ForPerson(db, tx, guid), guid, name = person?.Name, fromOneDrive = person?.Name is not null, hidden = person?.IsHidden == true }, tx);
        persons[guid] = id;
        return id;
    }

    /// <summary>One photo's face as stored.</summary>
    private sealed record StoredFace(long MediaId, long PersonId, double? BoxX, double? BoxY, double? BoxW, double? BoxH, string? OneDriveFaceId);

    /// <summary>
    /// Makes the faces of these photos OneDrive's, writing only what differs; returns how many faces they have. (Taking
    /// each photo's faces out and putting them back, as this once did, sent every face to the other computers as a
    /// change, and held the database long enough on a full scan that other work waiting to write gave up.) Also says how
    /// many of the photos' faces changed.
    /// </summary>
    private (int Faces, int Changed) StorePage(List<(long MediaId, OneDrivePhoto Photo)> photos, Dictionary<string, OneDrivePerson> byId, Dictionary<string, long> persons)
    {
        if (photos.Count == 0) return (0, 0);
        using var db = database.Open();
        using var tx = db.BeginTransaction();
        var had = photos.Select(p => p.MediaId).Chunk(500)
            .SelectMany(chunk => db.Query<StoredFace>(
                "SELECT MediaId, PersonId, BoxX, BoxY, BoxW, BoxH, OneDriveFaceId FROM MediaFaces WHERE MediaId IN @chunk", new { chunk }, tx))
            .ToLookup(f => f.MediaId);
        // Faces taken off someone by hand ("not this person"): OneDrive may list them as before for a while, or for good.
        var rejected = photos.Select(p => p.MediaId).Chunk(500)
            .SelectMany(chunk => db.Query<(long MediaId, long PersonId, string? FaceId, long? Actual)>(
                "SELECT MediaId, PersonId, OneDriveFaceId, ActualPersonId FROM FaceRejections WHERE MediaId IN @chunk", new { chunk }, tx))
            .ToDictionary(r => (r.MediaId, r.PersonId));
        var stored = 0;
        var touched = new List<long>();
        foreach (var (mediaId, photo) in photos)
        {
            // An update that changes nothing isn't a change (nothing is sent for it).
            db.Execute("UPDATE Media SET OneDriveItemId = @ItemId, OneDriveETag = @ETag, CloudLive = @IsLive WHERE Id = @mediaId",
                new { photo.ItemId, photo.ETag, photo.IsLive, mediaId }, tx);
            // A person is listed once per photo; keep their largest face.
            var faces = new Dictionary<long, StoredFace>();
            foreach (var face in photo.Faces.OrderByDescending(f => f.Box.Area))
            {
                var personId = Resolve(db, tx, face.PersonId, byId, persons);
                if (rejected.TryGetValue((mediaId, personId), out var not) && (not.FaceId is null || not.FaceId == face.FaceId))
                {
                    if (not.Actual is not { } actual) continue; // not them, and nobody else named
                    personId = actual;                           // said to be someone else
                }
                faces.TryAdd(personId, new StoredFace(mediaId, personId, face.Box.X, face.Box.Y, face.Box.Width, face.Box.Height, face.FaceId));
            }
            stored += faces.Count;
            var old = had[mediaId].ToDictionary(f => f.PersonId);
            var changed = false;
            foreach (var gone in old.Values.Where(f => !faces.ContainsKey(f.PersonId)))
            {
                db.Execute("DELETE FROM MediaFaces WHERE MediaId = @MediaId AND PersonId = @PersonId", gone, tx);
                PeopleChanged.Add(gone.PersonId);
                changed = true;
            }
            foreach (var face in faces.Values)
            {
                if (old.TryGetValue(face.PersonId, out var was) && was == face) continue;
                db.Execute(
                    """
                    INSERT INTO MediaFaces (MediaId, PersonId, BoxX, BoxY, BoxW, BoxH, OneDriveFaceId)
                    VALUES (@MediaId, @PersonId, @BoxX, @BoxY, @BoxW, @BoxH, @OneDriveFaceId)
                    ON CONFLICT(MediaId, PersonId) DO UPDATE SET
                        BoxX = excluded.BoxX, BoxY = excluded.BoxY, BoxW = excluded.BoxW, BoxH = excluded.BoxH, OneDriveFaceId = excluded.OneDriveFaceId
                    """, face, tx);
                PeopleChanged.Add(face.PersonId);
                changed = true;
            }
            if (changed) touched.Add(mediaId);
        }
        SearchIndex.RefreshTags(db, tx, touched);
        tx.Commit();
        return (stored, touched.Count);
    }

    /// <summary>After a full scan every photo OneDrive knows has fresh faces; links without a face id are stale.</summary>
    private void DropUnverifiedFaces()
    {
        using var db = database.Open();
        var removed = db.Execute("DELETE FROM MediaFaces WHERE OneDriveFaceId IS NULL");
        if (removed > 0) EveryoneChanged = true;
        if (removed > 0) Log.Info($"Face sync: dropped {removed:N0} face links not confirmed by OneDrive");
    }

    /// <summary>
    /// Faces can point at groups the people list leaves out: groups merged into someone in OneDrive (which may carry
    /// that person's name too), or whose faces OneDrive has since given to someone else while the photo listing still
    /// shows the old group. Named ones get their name (and are then combined with the listed person of that name);
    /// for the others a few of their faces are looked up one by one, and the group is folded into whoever most of
    /// them belong to now. Returns how many groups were resolved.
    /// </summary>
    private async Task<int> ResolveUnlistedAsync(string driveId, Dictionary<string, OneDrivePerson> byId, Dictionary<string, long> persons, CancellationToken ct)
    {
        const int Samples = 5, Agree = 3;
        List<(long PersonId, string Guid)> unlisted;
        using (var db = database.Open())
            unlisted = db.Query<(long, string)>(
                    "SELECT p.Id, p.OneDrivePersonId FROM People p WHERE p.OneDrivePersonId IS NOT NULL AND EXISTS (SELECT 1 FROM MediaFaces f WHERE f.PersonId = p.Id)")
                .Where(r => !byId.ContainsKey(r.Item2)).ToList();

        var resolved = 0;
        foreach (var (personId, guid) in unlisted)
        {
            if (await client.GetPersonAsync(driveId, guid, ct) is { Name: { } name })
            {
                using var db = database.Open();
                db.Execute("UPDATE People SET Name = @name, NameFromOneDrive = 1 WHERE Id = @personId AND (Name IS NULL OR NameFromOneDrive = 1)",
                    new { name, personId });
                resolved++;
                Log.Info($"Face sync: unlisted person {guid} is named \"{name}\" in OneDrive");
                continue;
            }

            // Where did this group's faces go? Look at a few, spread over time.
            List<(string FaceId, string ItemId)> faces;
            using (var db = database.Open())
                faces = db.Query<(string, string)>(
                    """
                    SELECT f.OneDriveFaceId, m.OneDriveItemId FROM MediaFaces f JOIN Media m ON m.Id = f.MediaId
                    WHERE f.PersonId = @personId AND f.OneDriveFaceId IS NOT NULL AND m.OneDriveItemId IS NOT NULL
                    ORDER BY m.DateTaken
                    """, new { personId }).AsList();
            var samples = Math.Min(Samples, faces.Count);
            var needed = Math.Min(Agree, samples);
            var votes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < samples; i++)
            {
                var (faceId, itemId) = faces[(int)((i + 0.5) * faces.Count / samples)];
                var now = (await client.GetPhotoAsync(driveId, itemId, ct))?.Faces
                    .FirstOrDefault(f => string.Equals(f.FaceId, faceId, StringComparison.OrdinalIgnoreCase))?.PersonId;
                if (now is null || string.Equals(now, guid, StringComparison.OrdinalIgnoreCase)) continue;
                votes[now] = votes.GetValueOrDefault(now) + 1;
                if (votes[now] >= needed) break;
            }
            if (votes.Count == 0) continue;
            var winner = votes.MaxBy(v => v.Value);
            if (winner.Value < needed) continue;

            using (var db = database.Open())
            using (var tx = db.BeginTransaction())
            {
                var target = Resolve(db, tx, winner.Key, byId, persons);
                if (target == personId) continue;
                var mediaIds = PeopleRepository.Fold(db, tx, personId, target);
                SearchIndex.RefreshTags(db, tx, mediaIds);
                tx.Commit();
                persons[guid] = target;
            }
            resolved++;
            Log.Info($"Face sync: faces of unlisted person {guid} now belong to {winner.Key}");
        }
        return resolved;
    }

    /// <summary>
    /// Applies OneDrive's names (unless the person was renamed here), remembers the photo OneDrive shows for each
    /// person, and drops people left without photos. Returns how many people have a name.
    /// </summary>
    private int StorePeople(List<OneDrivePerson> everyone)
    {
        using var db = database.Open();
        using var tx = db.BeginTransaction();
        var names = db.Query<(long Id, string? Name)>("SELECT Id, Name FROM People", transaction: tx).ToDictionary(p => p.Id, p => p.Name);
        foreach (var person in everyone)
            db.Execute(
                """
                UPDATE People SET
                    Name = CASE WHEN Name IS NULL OR NameFromOneDrive = 1 THEN @Name ELSE Name END,
                    NameFromOneDrive = CASE WHEN Name IS NULL OR NameFromOneDrive = 1 THEN @Name IS NOT NULL ELSE 0 END,
                    OneDriveCoverItemId = @RepresentativeItemId
                WHERE OneDrivePersonId = @Id
                """, person, tx);
        // Someone left with no photos goes, unless a face was taken off them by hand: they're kept, so it stays off (and can go back).
        db.Execute("DELETE FROM People WHERE Id NOT IN (SELECT PersonId FROM MediaFaces) AND Id NOT IN (SELECT PersonId FROM FaceRejections) " +
                   "AND (Name IS NULL OR NameFromOneDrive = 1)", transaction: tx);
        // Only the photos of people whose name changed are searched for differently (people taken out had none).
        var renamed = db.Query<(long Id, string? Name)>("SELECT Id, Name FROM People", transaction: tx)
            .Where(p => !names.TryGetValue(p.Id, out var was) || was != p.Name).Select(p => p.Id).ToList();
        SearchIndex.RefreshTags(db, tx, renamed.Chunk(500)
            .SelectMany(chunk => db.Query<long>("SELECT MediaId FROM MediaFaces WHERE PersonId IN @chunk", new { chunk }, tx)).Distinct().ToList());
        var named = db.ExecuteScalar<int>("SELECT count(*) FROM People WHERE Name IS NOT NULL");
        tx.Commit();
        return named;
    }

    /// <summary>
    /// People with the same name are one person (OneDrive keeps the name on groups it merged, and a name can be given
    /// twice): combine them, into the one OneDrive lists if any, else the one with the most photos.
    /// </summary>
    private int CombineSameNames(Dictionary<string, OneDrivePerson> listed)
    {
        using var db = database.Open();
        var groups = db.Query<(long Id, string Name, string? Guid, long Count)>(
                "SELECT p.Id, p.Name, p.OneDrivePersonId, (SELECT count(*) FROM MediaFaces f WHERE f.PersonId = p.Id) FROM People p WHERE p.Name IS NOT NULL")
            .GroupBy(p => p.Name.Trim(), StringComparer.CurrentCultureIgnoreCase)
            .Where(g => g.Count() > 1)
            .ToList();
        var combined = 0;
        foreach (var group in groups)
        {
            var target = group.OrderByDescending(p => p.Guid is not null && listed.ContainsKey(p.Guid)).ThenByDescending(p => p.Count).First();
            using var tx = db.BeginTransaction();
            var mediaIds = new HashSet<long>();
            foreach (var other in group.Where(p => p.Id != target.Id))
            {
                mediaIds.UnionWith(PeopleRepository.Fold(db, tx, other.Id, target.Id));
                combined++;
            }
            SearchIndex.RefreshTags(db, tx, mediaIds.ToList());
            tx.Commit();
            Log.Info($"Face sync: combined {group.Count()} people named \"{group.Key}\"");
        }
        return combined;
    }
}
