using Microsoft.UI.Xaml;
using PhotoGallery.App.Services;

namespace PhotoGallery.App;

public partial class App : Application
{
    private static AppServices? _services;
    private static MainWindow? _window;

    /// <summary>
    /// The installed copy's id on the taskbar, also on its Start menu and taskbar shortcuts (which start it through the
    /// launcher, src/PhotoGallery.Launcher): its windows group under them, and pinning one pins the shortcut.
    /// </summary>
    private const string TaskbarId = "PhotoGallery";

    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, PreserveSig = false)]
    private static extern void SetCurrentProcessExplicitAppUserModelID(string appId);

    public App()
    {
        if (HandedOverForUpdate()) Environment.Exit(0);
        // Not the dev copy, nor one with its own data folder: they stay apart from the installed one.
        if (!IsDevBuild && PhotoGallery.Core.AppPaths.DataOverride is null) SetCurrentProcessExplicitAppUserModelID(TaskbarId);
        InitializeComponent();
        // Menus and dialogs only take the app's theme, which can only be set before any window exists.
        switch (PhotoGallery.Core.AppSettings.Load(PhotoGallery.Core.AppPaths.Default).Theme)
        {
            case "Light": RequestedTheme = ApplicationTheme.Light; break;
            case "System": break;
            default: RequestedTheme = ApplicationTheme.Dark; break;
        }
        // Exceptions on background threads end the process; at least leave a trace of why.
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            PhotoGallery.Core.Log.Error("Fatal background exception", e.ExceptionObject as Exception);
        UnhandledException += (_, e) =>
        {
            PhotoGallery.Core.Log.Error("Unhandled exception", e.Exception);
            e.Handled = true;
            _window?.ShowStatus($"Something went wrong: {e.Exception.Message}");
        };
    }

    /// <summary>A Debug build: the copy being worked on (the installed one, PhotoGallery.bat install, is a Release build).</summary>
    public static bool IsDevBuild =>
#if DEBUG
        true;
#else
        false;
#endif

    public static AppServices Services => _services ?? throw new InvalidOperationException("App not started");

    public static MainWindow MainWindow => _window ?? throw new InvalidOperationException("App not started");

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _services = new AppServices();
        // Unpackaged apps default WebView2's data folder to the exe directory, which may not be writable.
        Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", Path.Combine(_services.Paths.Root, "webview"));
        _window = new MainWindow();
        _window.Closed += (_, _) =>
        {
            // Each step by itself: one that fails (a database another job is holding, say) mustn't stop the rest, or
            // the start again that Restart now asked for.
            Quietly("keeping what was copied", Clipboard.KeepAfterExit);
            Quietly("stopping transcription", _services.Transcription.Shutdown);
            Quietly("stopping video compression", _services.Compression.Shutdown); // the video being compressed is done again next time
            Quietly("stopping writing dates", _services.DateWriting.Shutdown); // after the file being written: the rest wait for next time
            Quietly("stopping remote access", () => Task.Run(_services.Remote.StopAsync).Wait(TimeSpan.FromSeconds(3))); // off the UI thread: its awaits would need it
            Quietly("closing similar photos", _services.Similar.Dispose);
            Quietly("closing thumbnails", _services.Thumbnails.Dispose);
            if (_restarting) StartAgain(_services.Updates.Launcher!);
        };
        _window.Activate();
        // An album shared (or published) has reached OneDrive: said wherever the user is by then.
        var window = _window;
        // A newer Photo Gallery arriving through OneDrive: Restart now, in the status bar, takes it.
        _services.Updates.ReadyChanged += build => window.DispatcherQueue?.TryEnqueue(() => window.ShowUpdate(build));
        _services.Updates.Start();
        _services.DateWriting.Finished +=(written, kept) => window.DispatcherQueue?.TryEnqueue(() => window.ShowStatus(ChangingDates.Written(written, kept)));
        _services.Publishing.AlbumsArrived += names => window.DispatcherQueue?.TryEnqueue(() => window.ShowStatus(names.Count == 1
            ? $"“{names[0]}” is in OneDrive now. Its Share button opens it there, to choose who can see it."
            : $"{names.Count:N0} albums are in OneDrive now."));
        // Albums made or deleted in OneDrive: here too now.
        _services.Publishing.AlbumsChangedInOneDrive += result =>
        {
            if (AlbumsFromOneDriveMessage(result) is { } message) window.DispatcherQueue?.TryEnqueue(() => window.ShowStatus(message));
        };

        Task signIn = _services.OneDrive.TrySignInSilentAsync();
        if (!_services.BackgroundWork.TryTake()) _ = TakeOverBackgroundWorkAsync(_services, signIn);
        else if (_services.Sharing.OfferToJoin() is { } offer) _ = OfferToJoinAsync(_services, offer, signIn);
        else _ = StartBackgroundWorkAsync(_services, signIn, settle: TimeSpan.FromMinutes(1));
    }

    /// <summary>
    /// A library shared in this library's photo folder, before anything is indexed here: a new computer joins it (the
    /// library brings its photo folders with it), and starts again to use it. Then the background work starts as usual.
    /// </summary>
    private static async Task OfferToJoinAsync(AppServices services, Services.SharingService.JoinOffer offer, Task signIn)
    {
        await JoinIfWantedAsync(services, offer);
        await StartBackgroundWorkAsync(services, signIn, settle: TimeSpan.FromMinutes(1));
    }

    /// <summary>
    /// Joins a shared library found in the photo folders: at once on a new computer (nothing indexed here to lose), else
    /// once asked (and not asked again if not). Joined, the app starts again to use it.
    /// </summary>
    private static async Task JoinIfWantedAsync(AppServices services, Services.SharingService.JoinOffer offer)
    {
        if (_window is not { } window) return;
        if (offer.Empty)
            window.ShowStatus($"Getting the library from {offer.From} ready on this computer: Settings shows how far it is. Photo Gallery starts again when it's done.", sticky: true);
        else if (!await window.AskToJoinAsync(offer))
        {
            services.Settings.JoinDeclined = offer.Folder;
            services.SaveSettings();
            return;
        }
        try
        {
            await services.Sharing.JoinAsync(offer.Folder);
            services.SaveSettings();
            Restart();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException
                                      or System.Text.Json.JsonException or Microsoft.Data.Sqlite.SqliteException)
        {
            _window?.ShowStatus($"Joining the shared library didn't work: {e.Message}", sticky: true);
        }
    }

    private static bool _restarting;

    /// <summary>
    /// Starts the app again. The everyday copy closes (as if closed by hand, so its work is put away as usual), and the
    /// launcher starts it once it has gone, bringing it up to date first when a newer Photo Gallery is in OneDrive. Any
    /// other copy starts again as it is.
    /// </summary>
    public static void Restart()
    {
        _services?.SaveSettings();
        if (_services?.Updates.Launcher is not null && _window is { } window)
        {
            _restarting = true;
            window.CloseWithoutAsking(); // the launcher starts once it's closed, in Closed
            return;
        }
        // A copy with its own data folder names it, so the new one can't open the usual data instead.
        Microsoft.Windows.AppLifecycle.AppInstance.Restart(PhotoGallery.Core.AppPaths.RestartArguments);
    }

    /// <summary>The launcher, told to wait for this copy to end: its files can't be replaced while it runs.</summary>
    /// <summary>
    /// Started by itself with a newer Photo Gallery waiting (see <see cref="PhotoGallery.Core.InstalledCopy.HandOver"/>):
    /// starts the launcher, which takes it once this copy has ended and starts that.
    /// </summary>
    private static bool HandedOverForUpdate()
    {
        try
        {
            if (PhotoGallery.Core.InstalledCopy.HandOver(AppContext.BaseDirectory, Environment.GetEnvironmentVariable) is not { } launcher) return false;
            var arguments = $"--after {Environment.ProcessId} {PhotoGallery.Core.AppPaths.RestartArguments}".TrimEnd();
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(launcher, arguments) { UseShellExecute = true })?.Dispose();
            return true;
        }
        catch (Exception) // whatever it is, this copy starts as it is
        {
            return false;
        }
    }

    private static void Quietly(string what, Action step)
    {
        try { step(); }
        catch (Exception e) { PhotoGallery.Core.Log.Error($"Closing: {what} failed", e); }
    }

    private static void StartAgain(string launcher)
    {
        var arguments = $"--after {Environment.ProcessId} {PhotoGallery.Core.AppPaths.RestartArguments}".TrimEnd();
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(launcher, arguments) { UseShellExecute = true })?.Dispose();
            PhotoGallery.Core.Log.Info($"Starting again through {launcher}, which takes a newer Photo Gallery if there is one");
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            PhotoGallery.Core.Log.Error($"Couldn't start {launcher}: starting this copy again as it is", e);
            Microsoft.Windows.AppLifecycle.AppInstance.Restart(PhotoGallery.Core.AppPaths.RestartArguments);
        }
    }

    /// <summary>What to say when albums came from OneDrive or were deleted there (null: only photos in them changed).</summary>
    private static string? AlbumsFromOneDriveMessage(Core.Cloud.AlbumSyncResult result)
    {
        var came = result.Added.Count switch
        {
            0 => null,
            1 => $"“{result.Added[0].Name}” came from OneDrive: it's in Albums now, linked, so what you change in it here or there shows in both.",
            var n => $"{n:N0} albums came from OneDrive: they're in Albums now, linked, so what you change in them here or there shows in both.",
        };
        var went = result.Deleted.Count switch
        {
            0 => null,
            1 => $"“{result.Deleted[0].Name}” was deleted in OneDrive, so it's gone here too (its photos stay).",
            var n => $"{n:N0} albums were deleted in OneDrive, so they're gone here too (their photos stay).",
        };
        return came is null ? went : went is null ? came : $"{came} {went}";
    }

    private static async Task StartBackgroundWorkAsync(AppServices services, Task signIn, TimeSpan settle)
    {
        // A shared library's folder arriving later (OneDrive still bringing the photo folder): joined, or asked about.
        services.Sharing.JoinOffered += offer => _window?.DispatcherQueue?.TryEnqueue(() => _ = JoinIfWantedAsync(services, offer));
        services.Sharing.Start(); // what the other computers did meanwhile, and this one's changes from now on
        // Taking charge of a shared library: the jobs only one computer does start here (and stop on the one that let go).
        services.Sharing.ChargeChanged += () =>
        {
            if (!services.Sharing.InCharge) return;
            services.Indexing.RequestIndex(); // removing photos that are gone
            services.CloudSync.SyncIfStale();
            services.PeopleChanges.Nudge();
            services.Publishing.Nudge();
            services.PlacesOnline.Nudge();
            services.Compression.Nudge();
            services.DateWriting.Nudge();
        };
        services.Indexing.Start();
        // Dates set by hand go into their files as they're set, here or (arriving with its changes) on another computer.
        services.DateWriting.Start();
        services.Indexing.LibraryChanged += services.DateWriting.Nudge;
        if (services.Settings.RemoteEnabled) _ = services.Remote.ApplyAsync();
        await signIn;
        // Tags need the Graph sign-in, people the web session (which loads OneDrive in a hidden view): give the
        // window a minute to settle first.
        await Task.Delay(settle);
        services.CloudSync.SyncIfStale();
        services.PeopleChanges.Start();
        services.Publishing.Start();
        services.Transcription.Start();
        services.PhotoText.Start();
        services.Sharpness.Start();
        services.Similar.Start();
        services.PlacesOnline.Start();
        services.Compression.Start();
    }

    /// <summary>Another copy of the app open on the same data does the background work: this one takes over when it closes.</summary>
    private static async Task TakeOverBackgroundWorkAsync(AppServices services, Task signIn)
    {
        PhotoGallery.Core.Log.Info("Another copy of Photo Gallery is open: it does the background work until it closes");
        _window?.ShowStatus("Another copy of Photo Gallery is open, and does the background work until it closes.");
        if (services.Settings.RemoteEnabled) _ = services.Remote.ApplyAsync(); // so Settings says why it's not on here
        while (!services.BackgroundWork.TryTake()) await Task.Delay(TimeSpan.FromSeconds(30));
        PhotoGallery.Core.Log.Info("The other copy of Photo Gallery closed: this one does the background work now");
        _window?.DispatcherQueue?.TryEnqueue(() => _window.ShowStatus("The other copy of Photo Gallery closed: this one does the background work now."));
        services.Transcription.SkipCrashedVideo(); // if the other copy went down mid-video
        await StartBackgroundWorkAsync(services, signIn, settle: TimeSpan.Zero);
        // Already started for what was asked on screen: wake them for the backlog.
        services.Transcription.Nudge();
        services.PhotoText.Nudge();
    }
}
