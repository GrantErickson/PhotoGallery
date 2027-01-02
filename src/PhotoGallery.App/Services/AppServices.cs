using PhotoGallery.Core;
using PhotoGallery.Core.Cloud;
using PhotoGallery.Core.Data;
using PhotoGallery.Core.Imaging;
using PhotoGallery.Core.Media;

namespace PhotoGallery.App.Services;

/// <summary>Composition root: one instance of each service for the app's lifetime.</summary>
public sealed class AppServices
{
    public AppServices()
    {
        Paths = AppPaths.Default;
        Paths.EnsureCreated();
        Log.Initialize(Paths.Root, App.IsDevBuild ? "dev" : null);
        BackgroundWork = new BackgroundWorkLock(Paths.Root);
        // A shared library joined last time takes the old database's place now, before anything opens it.
        var joined = TryApplyJoined(Paths);
        Settings = AppSettings.Load(Paths);
        if (joined is not null)
        {
            Settings.LibraryRoots = joined.Roots;
            Settings.SharedLibraryFolder = joined.Folder;
            Settings.Save(Paths);
        }
        Database = new GalleryDatabase(Paths.Database) { Paths = Core.Sync.SyncPaths.ForOneDrive(Settings.OneDriveRoot) };
        Database.Migrate();
        Media = new MediaRepository(Database);
        Collections = new CollectionRepository(Database);
        Edits = new EditRepository(Database);
        People = new PeopleRepository(Database);
        Transcripts = new TranscriptRepository(Database);
        PhotoTexts = new PhotoTextRepository(Database);
        Embeddings = new EmbeddingRepository(Database);
        Places = new PlaceRepository(Database);
        Pois = new PoiRepository(Database);
        Locations = new LocationRepository(Database);
        Dates = new DateRepository(Database);
        PlaceNames = new PlaceNameService(this);
        PlaceSearch = new PlaceSearchService(this);
        Faces = new Imaging.FaceCropper(Paths.Faces);
        Faces.ClearOnce("shared"); // from here on a shared library's computers show the same pictures
        Thumbnails = new ThumbnailCache(Paths.Thumbnails);
        Thumbnails.Failed += (path, ex) => Log.Error($"Thumbnail failed for {path}", ex);
        // Edited photos get thumbnails with their edits applied.
        Thumbnails.Renderer = async (id, path, ct) =>
            Edits.Get(id) is { } ops ? await Editing.EditRenderer.RenderPreviewAsync(path, ops, ThumbnailCache.RequestedSize) : null;
        Sharing = new SharingService(this);
        Sharing.Open(); // thumbnails other computers made, from here on
        OneDrive = new OneDriveClient(Settings.ClientId, Paths.TokenCache);
        WebSession = new OneDriveWebSession(this);
        LiveVideo = new OneDriveLiveVideoClient(WebSession);
        PeopleOnline = new OneDrivePeopleClient(WebSession);
        Motion = new MotionVideoService(Media, OneDrive, LiveVideo, Settings, Paths.MotionCache);
        Indexing = new IndexingService(this);
        CloudSync = new CloudSyncService(this);
        PeopleChanges = new PeopleChangesService(this);
        Published = new PublishRepository(Database);
        Publishing = new PublishService(this);
        Transcription = new TranscriptionService(this);
        PhotoText = new PhotoTextService(this);
        Sharpness = new SharpnessService(this);
        Similar = new EmbeddingService(this);
        Search = new SearchService(this);
        PlacesOnline = new PoiService(this);
        Compressions = new CompressionRepository(Database);
        Compression = new CompressionService(this);
        DateWriting = new DateWritingService(this);
        Remote = new RemoteAccessService(this);
        Media.Removed += ForgetRemoved;
    }

    /// <summary>Drops what's cached under the ids of items that left the library, before new files reuse the ids.</summary>
    public void ForgetRemoved(IReadOnlyCollection<long> ids)
    {
        Thumbnails.Invalidate(ids);
        Similar.Forget(ids);
        foreach (var id in ids)
            foreach (var extension in new[] { ".mov", ".mp4" })
            {
                try
                {
                    File.Delete(Path.Combine(Paths.MotionCache, id + extension));
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
    }


    /// <summary>A joined library (Settings › Share this library) takes the old one's place; null if none was waiting or it can't yet.</summary>
    private static Core.Sync.JoinedLibrary.Pending? TryApplyJoined(AppPaths paths)
    {
        try
        {
            return Core.Sync.JoinedLibrary.ApplyPending(paths);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            Log.Error("The joined library couldn't take the old one's place (another copy of the app open?); trying again at the next start", ex);
            return null;
        }
    }
    public AppPaths Paths { get; }
    /// <summary>Held by the copy of the app that does the background work (see <see cref="BackgroundWorkLock"/>).</summary>
    public BackgroundWorkLock BackgroundWork { get; }
    /// <summary>A newer Photo Gallery arriving through OneDrive while this copy is open.</summary>
    public UpdateService Updates { get; } = new();
    /// <summary>
    /// This copy indexes, syncs, serves remote access and works through the backlogs; otherwise another copy open on the
    /// same data does, and this one only does what's asked of it on screen.
    /// </summary>
    public bool OwnsBackgroundWork => BackgroundWork.IsHeld;
    public AppSettings Settings { get; }
    public GalleryDatabase Database { get; }
    public MediaRepository Media { get; }
    public CollectionRepository Collections { get; }
    public EditRepository Edits { get; }
    public PeopleRepository People { get; }
    public TranscriptRepository Transcripts { get; }
    public TranscriptionService Transcription { get; }
    public PhotoTextRepository PhotoTexts { get; }
    public PhotoTextService PhotoText { get; }
    public SharpnessService Sharpness { get; }
    public EmbeddingRepository Embeddings { get; }
    /// <summary>Similar photos and searching by description (CLIP).</summary>
    public EmbeddingService Similar { get; }
    /// <summary>Searching: the people, places and dates a search names, and what the rest of its words look like.</summary>
    public SearchService Search { get; }
    public PlaceRepository Places { get; }
    /// <summary>Named places from OpenStreetMap (parks, schools, restaurants…) and which photos were taken at them.</summary>
    public PoiRepository Pois { get; }
    public PoiService PlacesOnline { get; }
    /// <summary>Approximate locations (from photos taken around the same time) and tracks.</summary>
    public LocationRepository Locations { get; }
    /// <summary>Dates for photos without one of their own (from a copy's original, numbered neighbours, a folder's name).</summary>
    public DateRepository Dates { get; }
    /// <summary>Other computers on the network opening this library (when turned on in Settings).</summary>
    public RemoteAccessService Remote { get; }
    public PlaceNameService PlaceNames { get; }
    /// <summary>Finding a place on the map by name.</summary>
    public PlaceSearchService PlaceSearch { get; }
    public Imaging.FaceCropper Faces { get; }
    /// <summary>The library shared with other computers through a folder in OneDrive, if it is.</summary>
    public SharingService Sharing { get; }
    public CloudSyncService CloudSync { get; }
    /// <summary>Names and merges made here, on their way to OneDrive.</summary>
    public PeopleChangesService PeopleChanges { get; }
    /// <summary>What's been published to OneDrive (Settings › Publish to OneDrive).</summary>
    public PublishRepository Published { get; }
    public PublishService Publishing { get; }
    public ThumbnailCache Thumbnails { get; }
    public OneDriveClient OneDrive { get; }
    public MotionVideoService Motion { get; }
    public OneDriveWebSession WebSession { get; }
    public OneDriveLiveVideoClient LiveVideo { get; }
    public OneDrivePeopleClient PeopleOnline { get; }
    public IndexingService Indexing { get; }
    /// <summary>Videos to compress in place, and what became of them.</summary>
    public CompressionRepository Compressions { get; }
    public CompressionService Compression { get; }
    /// <summary>Writes dates set by hand into their files (on the computer in charge).</summary>
    public DateWritingService DateWriting { get; }

    public void SaveSettings() => Settings.Save(Paths);
}
