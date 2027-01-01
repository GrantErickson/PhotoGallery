using Microsoft.UI.Dispatching;
using Microsoft.Web.WebView2.Core;
using PhotoGallery.Core;
using PhotoGallery.Core.Cloud;

namespace PhotoGallery.App.Services;

/// <summary>
/// The user's OneDrive web session, used only to download Live Photo videos and read people and face positions. The web app's own requests carry an
/// Authorization header; we read it from a WebView2 (the Connect page, or a hidden one that reloads onedrive.live.com
/// with the saved sign-in cookies when the header expires, ~1 hour). A hidden page (visibilityState "hidden") skips the
/// my.microsoftpersonalcontent.com/_api calls but still calls api.onedrive.com, whose token works for the video API too.
/// The header is kept in memory only: never logged, persisted, or shown. The sign-in cookies live in the app's
/// WebView2 profile under %LocalAppData%\PhotoGallery\webview.
/// </summary>
public sealed class OneDriveWebSession(AppServices services) : IOneDriveWebToken
{
    public const string StartUrl = "https://onedrive.live.com/?view=8";
    private static readonly string[] ApiFilters = ["https://my.microsoftpersonalcontent.com/_api/*", "https://api.onedrive.com/*"];
    /// <summary>Every request is looked at, to say where a page's signed requests went when none went to the API (names of hosts only).</summary>
    private const string Everything = "*";
    private readonly HashSet<string> _otherSigned = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan Fresh = TimeSpan.FromMinutes(40);
    private static readonly TimeSpan RefreshTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(5);
    private DateTime _renewFailedAt;

    private readonly SemaphoreSlim _refreshGate = new(1);
    private string? _authorization;
    private DateTime _capturedAt;

    /// <summary>Raised (on the UI thread) the first time a header is captured after connecting.</summary>
    public event Action? Connected;

    /// <summary>Raised (on the UI thread) whenever a page's request shows the sign-in works: often, so handlers act once.</summary>
    public event Action? Captured;

    /// <summary>Raised (on the UI thread) when the sign-in works again after renewing it had failed.</summary>
    public event Action? SignedInAgain;

    public bool IsConnected => services.Settings.OneDriveWebConnected;

    /// <summary>Connected once, but renewing the sign-in in the background failed (its cookies expired): the user has to sign in again.</summary>
    public bool NeedsSignIn => IsConnected && _renewFailedAt != default;

    public async Task<string?> GetAsync(bool forceRefresh, CancellationToken ct)
    {
        if (!IsConnected) return null;
        if (!forceRefresh && IsFresh) return _authorization;
        // Just failed to renew: don't load OneDrive in the background again for every Live Photo viewed meanwhile.
        if (DateTime.UtcNow - _renewFailedAt < RetryAfter) return null;

        var before = _capturedAt;
        await _refreshGate.WaitAsync(ct);
        try
        {
            // Another caller may have refreshed while we waited.
            if (_capturedAt > before && IsFresh) return _authorization;
            return await OnUiThreadAsync(RefreshHiddenAsync);
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private bool IsFresh => _authorization is not null && DateTime.UtcNow - _capturedAt < Fresh;

    /// <summary>Starts reading Authorization headers from a WebView2's requests to the OneDrive API.</summary>
    public void Attach(CoreWebView2 core)
    {
        core.AddWebResourceRequestedFilter(Everything, CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
        core.WebResourceRequested += OnWebResourceRequested;
    }

    public void Detach(CoreWebView2 core)
    {
        core.WebResourceRequested -= OnWebResourceRequested;
        core.RemoveWebResourceRequestedFilter(Everything, CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
    }

    private void OnWebResourceRequested(CoreWebView2 sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        var headers = e.Request.Headers;
        if (!headers.Contains("Authorization")) return;
        var value = headers.GetHeader("Authorization");
        if (string.IsNullOrWhiteSpace(value) || !value.StartsWith("bearer ", StringComparison.OrdinalIgnoreCase)) return;
        if (!ApiFilters.Any(f => e.Request.Uri.StartsWith(f.TrimEnd('*'), StringComparison.OrdinalIgnoreCase)))
        {
            // Signed, but not to the API this reads: only where it went is kept, for the log when a sign-in doesn't take.
            if (Uri.TryCreate(e.Request.Uri, UriKind.Absolute, out var other) && _otherSigned.Count < 20) _otherSigned.Add(other.Host);
            return;
        }

        _authorization = value;
        _capturedAt = DateTime.UtcNow;
        var wasFailing = _renewFailedAt != default;
        _renewFailedAt = default;
        if (!services.Settings.OneDriveWebConnected)
        {
            services.Settings.OneDriveWebConnected = true;
            services.SaveSettings();
            Log.Info("OneDrive web session connected");
            Connected?.Invoke();
        }
        else if (wasFailing)
        {
            Log.Info("OneDrive web session signed in again");
            SignedInAgain?.Invoke();
        }
        Captured?.Invoke();
    }

    // The hidden view is made once and kept until the app closes, showing a blank page between renewals, and every part
    // of it is held here. Since WebView2 runtime 158 the app crashed inside WebView2 (Microsoft.Web.WebView2.Core) when a
    // callback on its way reached a view object already freed: one closed after a renewal, even with nothing listening,
    // or one let go of while the page was still loading (the controller was kept, the CoreWebView2 it gave wasn't).
    private (CoreWebView2Environment Environment, CoreWebView2Controller Controller, CoreWebView2 View)? _hidden;

    /// <summary>The hidden view (made on first use, on the UI thread, with <see cref="_refreshGate"/> held).</summary>
    private async Task<CoreWebView2> HiddenViewAsync()
    {
        var environment = await WebViewHost.EnvironmentAsync(); // shared with the map and the Connect page
        // A new environment means the old one's browser process has gone, and the view with it.
        if (_hidden is { } hidden && hidden.Environment == environment) return hidden.View;
        var controller = await environment.CreateCoreWebView2ControllerAsync(
            CoreWebView2ControllerWindowReference.CreateFromWindowHandle((ulong)App.MainWindow.Handle));
        // Hidden but full-sized, so the web app lays out and loads like a normal (background) tab.
        controller.Bounds = new Windows.Foundation.Rect(0, 0, 1280, 800);
        controller.IsVisible = false;
        var view = controller.CoreWebView2;
        Attach(view);
        _hidden = (environment, controller, view);
        return view;
    }

    /// <summary>Loads OneDrive in the invisible WebView2 (saved cookies) and waits for the page's first API call.</summary>
    private async Task<string?> RefreshHiddenAsync()
    {
        var before = _capturedAt;
        // Completed from inside WebView2's request callback: the code after the await must not run inside that callback.
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnCaptured() => captured.TrySetResult();
        Captured += OnCaptured;
        CoreWebView2? view = null;
        try
        {
            view = await HiddenViewAsync();
            view.Navigate(StartUrl);
            await Task.WhenAny(captured.Task, Task.Delay(RefreshTimeout));
            if (_capturedAt <= before) Log.Info($"OneDrive web session: no signed request to OneDrive's API. {Where(view.Source)}");
            // OneDrive's web app stops until the next renewal, rather than running on in the background.
            view.Navigate("about:blank");
        }
        catch (Exception ex)
        {
            Log.Error($"Refreshing the OneDrive web session failed: {ex.GetType().Name} 0x{ex.HResult:X8}");
            // Not closed (see above): its browser has most likely gone. A new view next time.
            if (_hidden?.View == view) _hidden = null;
        }
        finally
        {
            Captured -= OnCaptured;
        }

        if (_capturedAt > before) return _authorization;
        Log.Info("OneDrive web session needs signing in again");
        _renewFailedAt = DateTime.UtcNow;
        return null;
    }

    /// <summary>
    /// For the log, when a page didn't sign in to the API: where the page ended up (a sign-in page means the cookies
    /// expired; OneDrive itself means it signed in but called something else) and the hosts its signed requests went to.
    /// Never a header, a query or a fragment.
    /// </summary>
    public string Where(string? pageUrl)
    {
        var page = Uri.TryCreate(pageUrl, UriKind.Absolute, out var uri) ? uri.Host + uri.AbsolutePath : "nowhere";
        var signed = _otherSigned.Count == 0 ? "none" : string.Join(", ", _otherSigned.Order());
        _otherSigned.Clear();
        return $"The page ended at {page}; signed requests went elsewhere to: {signed}.";
    }

    /// <summary>Forgets the session: the in-memory header and the WebView2 profile's cookies.</summary>
    public async Task DisconnectAsync()
    {
        _authorization = null;
        _capturedAt = default;
        services.Settings.OneDriveWebConnected = false;
        services.SaveSettings();
        await _refreshGate.WaitAsync();
        try
        {
            await OnUiThreadAsync(async () =>
            {
                try
                {
                    // Through the hidden view, which stays: making a view just for this and closing it could crash (above).
                    var view = await HiddenViewAsync();
                    await view.Profile.ClearBrowsingDataAsync();
                }
                catch (Exception ex)
                {
                    Log.Error($"Clearing the OneDrive web session failed: {ex.GetType().Name}");
                }
                return (string?)null;
            });
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private static Task<string?> OnUiThreadAsync(Func<Task<string?>> work)
    {
        var queue = App.MainWindow.DispatcherQueue;
        if (queue.HasThreadAccess) return work();
        var result = new TaskCompletionSource<string?>();
        if (!queue.TryEnqueue(DispatcherQueuePriority.Normal, async () =>
            {
                try
                {
                    result.SetResult(await work());
                }
                catch (Exception ex)
                {
                    result.SetException(ex);
                }
            }))
            result.SetResult(null);
        return result.Task;
    }
}
