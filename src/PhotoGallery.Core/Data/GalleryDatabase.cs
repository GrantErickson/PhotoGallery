using Dapper;
using Microsoft.Data.Sqlite;

namespace PhotoGallery.Core.Data;

/// <summary>Owns the SQLite file: connection setup (WAL) and schema migrations keyed on PRAGMA user_version.</summary>
public sealed class GalleryDatabase
{
    private readonly string _connectionString;

    static GalleryDatabase()
    {
        SqlMapper.AddTypeHandler(new BoolHandler());
    }

    public GalleryDatabase(string path)
    {
        Path = path;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = true,
        }.ToString();
    }

    public string Path { get; }

    /// <summary>
    /// How this computer's folders are known to the other computers sharing the library (its OneDrive folder as
    /// <c>{OneDrive}</c>): paths are shared in that form, and ids made from paths use it.
    /// </summary>
    public Sync.SyncPaths Paths { get; set; } = Sync.SyncPaths.ForThisComputer();

    /// <summary>Closes this database's pooled connections (e.g. so its file can be deleted); other databases are left alone.</summary>
    public void CloseConnections()
    {
        using var connection = new SqliteConnection(_connectionString);
        SqliteConnection.ClearPool(connection);
    }

    /// <summary>
    /// Writes a copy of the whole database to <paramref name="path"/> (a new file), as it is now: consistent even while
    /// the app goes on using it.
    /// </summary>
    public void SaveCopy(string path)
    {
        using var db = Open();
        db.Execute("VACUUM INTO @path", new { path }, commandTimeout: 0);
    }

    public SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        connection.Execute("PRAGMA synchronous=NORMAL; PRAGMA foreign_keys=ON; PRAGMA temp_store=MEMORY; PRAGMA cache_size=-65536;");
        return connection;
    }

    public void Migrate()
    {
        using var db = Open();
        db.Execute("PRAGMA journal_mode=WAL;");
        var version = db.ExecuteScalar<long>("PRAGMA user_version;");
        // Another copy of the app (one being worked on) may have taken it further; this one carries on with what it knows.
        if (version > Migrations.Length) Log.Info($"The database is from a newer build (v{version}; this one knows v{Migrations.Length})");
        for (var i = (int)version; i < Migrations.Length; i++)
        {
            using var tx = db.BeginTransaction();
            db.Execute(Migrations[i], transaction: tx);
            db.Execute($"PRAGMA user_version = {i + 1};", transaction: tx);
            tx.Commit();
        }

        // A copy of a shared library (Sync): its change triggers list each table's columns, so they're made again for
        // the columns there are now.
        if (Sync.SyncSchema.IsEnabled(db))
        {
            using var tx = db.BeginTransaction();
            Sync.SyncSchema.InstallTriggers(db, tx);
            tx.Commit();
        }
    }

    private static readonly string[] Migrations =
    [
        """
        CREATE TABLE Folders (
            Id       INTEGER PRIMARY KEY,
            ParentId INTEGER REFERENCES Folders(Id) ON DELETE CASCADE,
            Path     TEXT NOT NULL UNIQUE COLLATE NOCASE,
            Name     TEXT NOT NULL
        );
        CREATE INDEX IX_Folders_Parent ON Folders(ParentId);

        CREATE TABLE Media (
            Id           INTEGER PRIMARY KEY,
            FolderId     INTEGER NOT NULL REFERENCES Folders(Id) ON DELETE CASCADE,
            Path         TEXT NOT NULL UNIQUE COLLATE NOCASE,
            FileName     TEXT NOT NULL,
            FileSize     INTEGER NOT NULL,
            FileModified INTEGER NOT NULL,
            Kind         INTEGER NOT NULL,
            DateTaken    INTEGER NOT NULL,
            DateSource   INTEGER NOT NULL,
            Width        INTEGER NOT NULL DEFAULT 0,
            Height       INTEGER NOT NULL DEFAULT 0,
            Orientation  INTEGER NOT NULL DEFAULT 0,
            DurationMs   INTEGER NOT NULL DEFAULT 0,
            CameraMake   TEXT,
            CameraModel  TEXT,
            Latitude     REAL,
            Longitude    REAL,
            IsScreenshot INTEGER NOT NULL DEFAULT 0,
            ContentId    TEXT,
            MotionOffset INTEGER NOT NULL DEFAULT 0,
            MotionLength INTEGER NOT NULL DEFAULT 0,
            Motion       INTEGER NOT NULL DEFAULT 0,
            PairedId     INTEGER,
            IsHidden     INTEGER NOT NULL DEFAULT 0,
            Rating       INTEGER NOT NULL DEFAULT 0,
            OneDriveItemId TEXT
        );
        CREATE INDEX IX_Media_Timeline ON Media(IsHidden, DateTaken DESC, Id DESC);
        CREATE INDEX IX_Media_Folder ON Media(FolderId);
        CREATE INDEX IX_Media_ContentId ON Media(ContentId) WHERE ContentId IS NOT NULL;
        CREATE INDEX IX_Media_Size ON Media(FileSize);

        CREATE VIRTUAL TABLE MediaFts USING fts5(Name, Folder, Tags, Camera, tokenize = 'unicode61 remove_diacritics 2');

        -- Tags: Source = 0 Local/User, 1 OneDrive AI; TagType = 0 Keyword, 1 Person, 2 Object, 3 Location.
        CREATE TABLE Tags (
            Id      INTEGER PRIMARY KEY,
            Name    TEXT NOT NULL COLLATE NOCASE,
            Source  INTEGER NOT NULL DEFAULT 0,
            TagType INTEGER NOT NULL DEFAULT 0,
            UNIQUE (Name, Source)
        );
        CREATE TABLE MediaTags (
            MediaId INTEGER NOT NULL REFERENCES Media(Id) ON DELETE CASCADE,
            TagId   INTEGER NOT NULL REFERENCES Tags(Id) ON DELETE CASCADE,
            PRIMARY KEY (MediaId, TagId)
        ) WITHOUT ROWID;
        CREATE INDEX IX_MediaTags_Tag ON MediaTags(TagId);

        -- Placeholders for OneDrive people/faces (deferred).
        CREATE TABLE People (
            Id               INTEGER PRIMARY KEY,
            Name             TEXT,
            OneDrivePersonId TEXT UNIQUE
        );
        CREATE TABLE MediaFaces (
            MediaId  INTEGER NOT NULL REFERENCES Media(Id) ON DELETE CASCADE,
            PersonId INTEGER NOT NULL REFERENCES People(Id) ON DELETE CASCADE,
            BoxX REAL, BoxY REAL, BoxW REAL, BoxH REAL,
            PRIMARY KEY (MediaId, PersonId)
        ) WITHOUT ROWID;

        CREATE TABLE Albums (
            Id           INTEGER PRIMARY KEY,
            Name         TEXT NOT NULL,
            Created      INTEGER NOT NULL,
            CoverMediaId INTEGER REFERENCES Media(Id) ON DELETE SET NULL
        );
        CREATE TABLE AlbumMedia (
            AlbumId   INTEGER NOT NULL REFERENCES Albums(Id) ON DELETE CASCADE,
            MediaId   INTEGER NOT NULL REFERENCES Media(Id) ON DELETE CASCADE,
            SortOrder INTEGER NOT NULL,
            PRIMARY KEY (AlbumId, MediaId)
        ) WITHOUT ROWID;

        -- Non-destructive edits (Phase 6).
        CREATE TABLE Edits (
            MediaId        INTEGER PRIMARY KEY REFERENCES Media(Id) ON DELETE CASCADE,
            OperationsJson TEXT NOT NULL,
            Modified       INTEGER NOT NULL
        );

        CREATE TABLE SyncState (
            Key   TEXT PRIMARY KEY,
            Value TEXT
        );
        """,
        // v2/v3: OneDrive's 406 refusals were misread as "no motion"; v3 repeats the reset for rows marked
        // while diagnosing. Refusals are no longer recorded as CloudMissing.
        """
        UPDATE Media SET Motion = 3 WHERE Motion = 4;
        """,
        """
        UPDATE Media SET Motion = 3 WHERE Motion = 4;
        """,
        // v4: cached hashes for duplicate detection (cleared by Upsert when the file changes).
        """
        ALTER TABLE Media ADD COLUMN QuickHash TEXT;
        ALTER TABLE Media ADD COLUMN PerceptualHash INTEGER;
        """,
        // v5: OneDrive people (named here), merges of split people, lookups by person and tag type.
        """
        ALTER TABLE People ADD COLUMN Hidden INTEGER NOT NULL DEFAULT 0;
        CREATE TABLE PersonAliases (
            OneDrivePersonId TEXT PRIMARY KEY,
            PersonId INTEGER NOT NULL REFERENCES People(Id) ON DELETE CASCADE
        );
        CREATE INDEX IX_MediaFaces_Person ON MediaFaces(PersonId);
        CREATE INDEX IX_Tags_Type ON Tags(TagType, Source);
        """,
        // v6: copies saved from the editor remember their original.
        """
        ALTER TABLE Media ADD COLUMN DerivedFromId INTEGER REFERENCES Media(Id) ON DELETE SET NULL;
        """,
        // v7: cloud-only placeholders are indexed from the name only, and re-read once downloaded.
        """
        ALTER TABLE Media ADD COLUMN OnlineOnly INTEGER NOT NULL DEFAULT 0;
        """,
        // v8: people and face boxes from OneDrive's web API: names given in OneDrive (until renamed here), the photo
        // OneDrive uses for each person, each face's OneDrive id, and the item's eTag to spot changes.
        """
        ALTER TABLE People ADD COLUMN NameFromOneDrive INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE People ADD COLUMN OneDriveCoverItemId TEXT;
        ALTER TABLE MediaFaces ADD COLUMN OneDriveFaceId TEXT;
        ALTER TABLE Media ADD COLUMN OneDriveETag TEXT;
        CREATE INDEX IX_Media_OneDriveItem ON Media(OneDriveItemId) WHERE OneDriveItemId IS NOT NULL;
        """,
        // v9: video transcripts (valid for the file size/date they were made from), and what was said in the search
        // index. FTS5 tables can't gain columns, so MediaFts is rebuilt with a Speech column.
        """
        CREATE TABLE Transcripts (
            MediaId      INTEGER PRIMARY KEY REFERENCES Media(Id) ON DELETE CASCADE,
            Status       INTEGER NOT NULL,
            Language     TEXT,
            Model        TEXT NOT NULL,
            FileSize     INTEGER NOT NULL,
            FileModified INTEGER NOT NULL,
            CreatedUtc   TEXT NOT NULL,
            Error        TEXT,
            Segments     TEXT NOT NULL,
            Text         TEXT NOT NULL
        );
        CREATE VIRTUAL TABLE MediaFtsNew USING fts5(Name, Folder, Tags, Camera, Speech, tokenize = 'unicode61 remove_diacritics 2');
        INSERT INTO MediaFtsNew (rowid, Name, Folder, Tags, Camera) SELECT rowid, Name, Folder, Tags, Camera FROM MediaFts;
        DROP TABLE MediaFts;
        ALTER TABLE MediaFtsNew RENAME TO MediaFts;
        """,
        // v10: text read from photos (OCR) with word boxes, and its words in the search index (MediaFts rebuilt again).
        """
        CREATE TABLE PhotoText (
            MediaId      INTEGER PRIMARY KEY REFERENCES Media(Id) ON DELETE CASCADE,
            FileSize     INTEGER NOT NULL,
            FileModified INTEGER NOT NULL,
            Engine       TEXT NOT NULL,
            CreatedUtc   TEXT NOT NULL,
            Lines        TEXT NOT NULL,
            Text         TEXT NOT NULL
        );
        CREATE VIRTUAL TABLE MediaFtsNew USING fts5(Name, Folder, Tags, Camera, Speech, PhotoText, tokenize = 'unicode61 remove_diacritics 2');
        INSERT INTO MediaFtsNew (rowid, Name, Folder, Tags, Camera, Speech) SELECT rowid, Name, Folder, Tags, Camera, Speech FROM MediaFts;
        DROP TABLE MediaFts;
        ALTER TABLE MediaFtsNew RENAME TO MediaFts;
        """,
        // v11: places you named (centre + radius) and the photos at each.
        """
        CREATE TABLE Places (
            Id           INTEGER PRIMARY KEY,
            Name         TEXT NOT NULL,
            Latitude     REAL NOT NULL,
            Longitude    REAL NOT NULL,
            RadiusMeters REAL NOT NULL,
            LonScale     REAL NOT NULL
        );
        CREATE TABLE MediaPlaces (
            MediaId INTEGER NOT NULL REFERENCES Media(Id) ON DELETE CASCADE,
            PlaceId INTEGER NOT NULL REFERENCES Places(Id) ON DELETE CASCADE,
            PRIMARY KEY (MediaId, PlaceId)
        ) WITHOUT ROWID;
        CREATE INDEX IX_MediaPlaces_Place ON MediaPlaces(PlaceId);
        CREATE INDEX IX_Media_Location ON Media(Latitude, Longitude) WHERE Latitude IS NOT NULL;
        """,
        // v12: whether OneDrive has a Live Photo video for the photo (its photo.livePhoto facet, read by the face
        // sync); NULL until OneDrive has said. The face sync is made due, as a full scan, so every photo gets it.
        """
        ALTER TABLE Media ADD COLUMN CloudLive INTEGER;
        UPDATE SyncState SET Value = '2000-01-01T00:00:00.0000000Z' WHERE Key IN ('OneDriveFacesSynced', 'OneDriveFacesFullScan');
        """,
        // v13: how sharp each photo looks (Imaging.Sharpness, from its thumbnail; -1 = couldn't tell), for Blurry photos.
        """
        ALTER TABLE Media ADD COLUMN Sharpness REAL;
        CREATE INDEX IX_Media_Sharpness ON Media(Sharpness) WHERE Sharpness >= 0;
        """,
        // v14: CLIP embeddings (768 × int8, empty = couldn't be read) for Similar photos and searching by description.
        """
        CREATE TABLE Embeddings (
            MediaId      INTEGER PRIMARY KEY REFERENCES Media(Id) ON DELETE CASCADE,
            FileSize     INTEGER NOT NULL,
            FileModified INTEGER NOT NULL,
            Vector       BLOB NOT NULL
        ) WITHOUT ROWID;
        """,
        // v15: named places from OpenStreetMap (parks, schools, restaurants…), the tiles already looked up, and the
        // place each photo was taken at (NULL = not looked at, 0 = none).
        """
        CREATE TABLE Pois (
            Id        INTEGER PRIMARY KEY,
            OsmKey    TEXT NOT NULL UNIQUE,
            Name      TEXT NOT NULL,
            Kind      TEXT NOT NULL,
            Latitude  REAL NOT NULL,
            Longitude REAL NOT NULL,
            South     REAL,
            West      REAL,
            North     REAL,
            East      REAL
        );
        CREATE INDEX IX_Pois_Location ON Pois(Latitude, Longitude);
        CREATE TABLE PoiTiles (
            Tile       TEXT PRIMARY KEY,
            FetchedUtc TEXT NOT NULL,
            Count      INTEGER NOT NULL
        ) WITHOUT ROWID;
        ALTER TABLE Media ADD COLUMN PoiId INTEGER;
        """,
        // v16: areas' real outlines (bounding boxes alone put a whole neighbourhood inside a long riverside reserve).
        // What was looked up with boxes is forgotten, and its names taken out of the search index, to be redone.
        $"""
        ALTER TABLE Pois ADD COLUMN Shape BLOB;
        CREATE TEMP TABLE PoiReset AS SELECT Id FROM Media WHERE PoiId > 0;
        UPDATE Media SET PoiId = NULL WHERE PoiId IS NOT NULL;
        DELETE FROM Pois;
        DELETE FROM PoiTiles;
        UPDATE MediaFts SET Tags = {SearchIndex.TagsExpression} WHERE rowid IN (SELECT Id FROM PoiReset);
        DROP TABLE PoiReset;
        """,
        // v17: the same again: the v16 lookups asked for "tags" only, which left multipolygons (big parks and
        // reserves) without their outlines.
        $"""
        CREATE TEMP TABLE PoiReset AS SELECT Id FROM Media WHERE PoiId > 0;
        UPDATE Media SET PoiId = NULL WHERE PoiId IS NOT NULL;
        DELETE FROM Pois;
        DELETE FROM PoiTiles;
        UPDATE MediaFts SET Tags = {SearchIndex.TagsExpression} WHERE rowid IN (SELECT Id FROM PoiReset);
        DROP TABLE PoiReset;
        """,
        // v18: utility shots (receipts, documents, screens, boxes…): how much more a photo looks like one than like a
        // memory (null until scored), and a choice made by hand that overrides it (and screenshots): 1 is, 0 isn't.
        """
        ALTER TABLE Media ADD COLUMN Utility REAL;
        ALTER TABLE Media ADD COLUMN UtilityOverride INTEGER;
        """,
        // v19: reviewing unnamed people. NotTagged: someone known but not worth naming, left out of "Who's this?"
        // until named after all (Hidden already means "not someone I know"); both stay on this PC. PeopleChanges:
        // names and merges made here, sent to OneDrive in order; Failed ones OneDrive refused, set aside for the user.
        """
        ALTER TABLE People ADD COLUMN NotTagged INTEGER NOT NULL DEFAULT 0;
        CREATE TABLE PeopleChanges (
            Id               INTEGER PRIMARY KEY,
            Kind             TEXT NOT NULL,
            OneDrivePersonId TEXT NOT NULL,
            IntoPersonId     TEXT,
            Name             TEXT,
            Created          INTEGER NOT NULL,
            Attempts         INTEGER NOT NULL DEFAULT 0,
            Failed           INTEGER NOT NULL DEFAULT 0,
            LastError        TEXT
        );
        """,
        // v20: approximate locations for photos without one, from located photos taken around the same time
        // (Places.LocationEstimator). LocationSource: 0 the file's, 1 estimated, 2 an estimate removed by hand.
        // Estimates live in Latitude/Longitude so the map, your places and place names include them; the file's own
        // GPS always wins when it has some, and estimates are never written to files.
        """
        ALTER TABLE Media ADD COLUMN LocationSource INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE Media ADD COLUMN LocationAccuracy REAL;
        ALTER TABLE Media ADD COLUMN LocationFromId INTEGER REFERENCES Media(Id) ON DELETE SET NULL;
        CREATE INDEX IX_Media_LocationFrom ON Media(LocationFromId) WHERE LocationFromId IS NOT NULL;
        """,
        // v21: how far the camera's clock was ahead of UTC (minutes), from the photo's own record of it (EXIF
        // OffsetTimeOriginal, an iPhone video's creation date) or a name in UTC (OneDrive uploads, Pixel): when it was
        // really taken, so photos from people in different time zones aren't lined up by their clocks' hours. Filled
        // by re-reading every file once (LibraryIndexer.MetadataVersion 3).
        "ALTER TABLE Media ADD COLUMN UtcOffset INTEGER;",
        // v22: videos to compress in place, and what became of them. State: 0 waiting, 1 compressed (OriginalSize →
        // NewSize), 2 left as it was (Note says why: already compact, slow motion…), 3 failed (Note says why).
        """
        CREATE TABLE Compressions (
            MediaId      INTEGER PRIMARY KEY REFERENCES Media(Id) ON DELETE CASCADE,
            State        INTEGER NOT NULL,
            Queued       INTEGER NOT NULL,
            Finished     INTEGER,
            OriginalSize INTEGER,
            NewSize      INTEGER,
            Note         TEXT
        );
        CREATE INDEX IX_Compressions_Waiting ON Compressions(Queued) WHERE State = 0;
        """,
        // v23: what's been published to OneDrive (Settings › Publish to OneDrive), so each pass sends only what changed
        // and only ever changes or takes back what this app put there. ItemId is the OneDrive item it went to (a file
        // uploaded again gets a new one). Captions, tags and favorites go when their photo leaves the library (what's in
        // OneDrive stays); albums and their photos are kept until OneDrive's copies are taken back. Refusals: what
        // OneDrive turned down (Kind caption, tags, favorite or album; Key the photo's or album's id), left alone until
        // the user tries again.
        """
        CREATE TABLE PublishedCaptions (
            MediaId       INTEGER PRIMARY KEY REFERENCES Media(Id) ON DELETE CASCADE,
            ItemId        TEXT NOT NULL,
            TrackId       TEXT NOT NULL,
            TranscriptUtc TEXT NOT NULL,
            FileSize      INTEGER NOT NULL,
            FileModified  INTEGER NOT NULL
        );
        CREATE TABLE PublishedTags (
            MediaId INTEGER NOT NULL REFERENCES Media(Id) ON DELETE CASCADE,
            Name    TEXT NOT NULL COLLATE NOCASE,
            ItemId  TEXT NOT NULL,
            PRIMARY KEY (MediaId, Name)
        ) WITHOUT ROWID;
        CREATE TABLE PublishedFavorites (
            MediaId INTEGER PRIMARY KEY REFERENCES Media(Id) ON DELETE CASCADE,
            ItemId  TEXT NOT NULL
        );
        CREATE TABLE PublishedAlbums (
            AlbumId         INTEGER PRIMARY KEY,
            OneDriveAlbumId TEXT NOT NULL,
            Name            TEXT NOT NULL,
            CoverMediaId    INTEGER
        );
        CREATE TABLE PublishedAlbumMedia (
            AlbumId  INTEGER NOT NULL,
            MediaId  INTEGER NOT NULL,
            ItemId   TEXT NOT NULL,
            FileName TEXT NOT NULL,
            FileSize INTEGER NOT NULL,
            ChildId  TEXT,
            PRIMARY KEY (AlbumId, MediaId)
        ) WITHOUT ROWID;
        CREATE TABLE PublishRefusals (
            Kind    TEXT NOT NULL,
            Key     INTEGER NOT NULL,
            Error   TEXT NOT NULL,
            Created INTEGER NOT NULL,
            PRIMARY KEY (Kind, Key)
        ) WITHOUT ROWID;
        """,
        // v24: how good each photo or video looks (Similarity.PhotoQuality: about 1–10, from its embedding), null until
        // scored, for the quality filter (good, great, best) and sorting by it.
        """
        ALTER TABLE Media ADD COLUMN Quality REAL;
        CREATE INDEX IX_Media_Quality ON Media(Quality) WHERE Quality IS NOT NULL;
        """,
        // v25: moments (Similarity.Moments): series of similar photos taken one after another, so a gallery can show the
        // best of each. MomentId is the moment's first photo's id (a label: it stays when that photo goes); null for a
        // photo on its own.
        """
        ALTER TABLE Media ADD COLUMN MomentId INTEGER;
        CREATE INDEX IX_Media_Moment ON Media(MomentId) WHERE MomentId IS NOT NULL;
        """,
        // v26: albums put in OneDrive one at a time, to share them (an album's Share), even with Settings › Publish to
        // OneDrive › Albums off. No foreign key: an album deleted here stays listed until OneDrive's is taken back.
        """
        CREATE TABLE AlbumsToPublish (AlbumId INTEGER PRIMARY KEY);
        """,
        // v27: dates estimated for files without one (Media.DateEstimator): DateSource 4 from a copy's original, 5 between
        // numbered neighbours, 6 from the folder's name; DateFromId the photo it came from (the original, or the nearer
        // neighbour). Never written to files.
        """
        ALTER TABLE Media ADD COLUMN DateFromId INTEGER REFERENCES Media(Id) ON DELETE SET NULL;
        """,
        // v28: where a shared library's thumbnails are (Sync.ThumbPacks): which computer's pack holds each photo's, where
        // in it, and the file and edit it shows (Edits.Modified, 0 for none), so an out-of-date one is made again.
        """
        CREATE TABLE ThumbPacks (
            MediaId      INTEGER PRIMARY KEY REFERENCES Media(Id) ON DELETE CASCADE,
            Computer     TEXT NOT NULL,
            Pack         INTEGER NOT NULL,
            Offset       INTEGER NOT NULL,
            Length       INTEGER NOT NULL,
            FileSize     INTEGER NOT NULL,
            FileModified INTEGER NOT NULL,
            Edited       INTEGER NOT NULL
        );
        """,
        // v29: dates set by hand (DateSource 7, DateRepository.SetDates): the date, offset and source each had before it
        // was first changed, and whether the new one is in the file yet (Media.DateWrite: 1 waiting, 2 can't be).
        """
        ALTER TABLE Media ADD COLUMN DateBefore INTEGER;
        ALTER TABLE Media ADD COLUMN UtcOffsetBefore INTEGER;
        ALTER TABLE Media ADD COLUMN DateSourceBefore INTEGER;
        ALTER TABLE Media ADD COLUMN DateWrite INTEGER NOT NULL DEFAULT 0;
        CREATE INDEX IX_Media_DateWrite ON Media(DateWrite) WHERE DateWrite = 1;
        """,
        // v30: people set aside for later in Who's this? (PeopleRepository.SetLater): when (Unix seconds, local time, as
        // Media.DateTaken). They come back to reviewing once they're in a photo taken after it; no name is kept.
        """
        ALTER TABLE People ADD COLUMN Later INTEGER;
        """,
        // v31: "not this person" (PeopleRepository.NotThisPerson): a face taken off someone by hand, as it was, so
        // OneDrive listing it again doesn't put it back and it can be undone. ActualPersonId: who it is instead, when
        // said. PeopleChanges carries the photo and face for the two face changes sent to OneDrive.
        """
        CREATE TABLE FaceRejections (
            MediaId        INTEGER NOT NULL REFERENCES Media(Id) ON DELETE CASCADE,
            PersonId       INTEGER NOT NULL REFERENCES People(Id) ON DELETE CASCADE,
            OneDriveFaceId TEXT,
            BoxX REAL, BoxY REAL, BoxW REAL, BoxH REAL,
            ActualPersonId INTEGER REFERENCES People(Id) ON DELETE SET NULL,
            At             INTEGER NOT NULL,
            PRIMARY KEY (MediaId, PersonId)
        ) WITHOUT ROWID;
        ALTER TABLE PeopleChanges ADD COLUMN ItemId TEXT;
        ALTER TABLE PeopleChanges ADD COLUMN FaceId TEXT;
        """,
        // v32: the photo chosen by hand for a person's picture (PeopleRepository.SetCover). It comes before the one
        // OneDrive names (OneDriveCoverItemId), which a read from OneDrive keeps writing.
        """
        ALTER TABLE People ADD COLUMN CoverMediaId INTEGER REFERENCES Media(Id) ON DELETE SET NULL;
        """,
        // v33: where a shared library's pictures of people are (Sync.FacePacks): which computer's pack holds each
        // person's, where in it, the photo it was made from and what chose that photo then.
        """
        CREATE TABLE FacePacks (
            PersonId INTEGER PRIMARY KEY REFERENCES People(Id) ON DELETE CASCADE,
            Computer TEXT NOT NULL,
            Pack     INTEGER NOT NULL,
            Offset   INTEGER NOT NULL,
            Length   INTEGER NOT NULL,
            MediaId  INTEGER NOT NULL REFERENCES Media(Id) ON DELETE CASCADE,
            Basis    TEXT NOT NULL
        );
        """,
    ];

    private sealed class BoolHandler : SqlMapper.TypeHandler<bool>
    {
        public override bool Parse(object value) => Convert.ToInt64(value) != 0;
        public override void SetValue(System.Data.IDbDataParameter parameter, bool value) => parameter.Value = value ? 1 : 0;
    }
}
