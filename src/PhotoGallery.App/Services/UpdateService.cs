using PhotoGallery.Core;
using PhotoGallery.Core.Media;

namespace PhotoGallery.App.Services;

/// <summary>
/// A newer Photo Gallery installed in OneDrive (PhotoGallery.bat install, on the computer it's built on) while this copy
/// is open: once all its files are on this computer, <see cref="ReadyChanged"/>, and the status bar offers Restart now, which
/// starts the app again through the launcher, which takes it (<see cref="App.Restart"/>). Otherwise it's taken at the
/// next start as before. Looked for a minute after the app starts, then every few minutes. Only in the everyday copy.
/// </summary>
public sealed class UpdateService
{
    private static readonly TimeSpan First = TimeSpan.FromMinutes(1), Every = TimeSpan.FromMinutes(5);

    private readonly InstalledCopy? _copy = InstalledCopy.Find(AppContext.BaseDirectory, Environment.GetEnvironmentVariable);
    private string? _told; // the release last logged as on its way

    /// <summary>The launcher that starts this copy again and brings it up to date; null in any copy but the everyday one.</summary>
    public string? Launcher => _copy?.Launcher;

    /// <summary>This copy's build, "2026-12-31 14:05 (14df64d)"; null in any copy but the everyday one.</summary>
    public string? Build => _copy?.Build;

    /// <summary>The release ready to be taken by starting again, once one is.</summary>
    public string? ReadyBuild { get; private set; }

    /// <summary>
    /// A newer release is all on this computer: its build; or null, when one ready before has been replaced by another
    /// still on its way (starting again now would only start this one). On a background thread.
    /// </summary>
    public event Action<string?>? ReadyChanged;

    public void Start()
    {
        if (_copy is null) return;
        _ = Task.Run(async () =>
        {
            await Task.Delay(First);
            using var timer = new PeriodicTimer(Every);
            do
            {
                try
                {
                    Check(_copy);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    Log.Error("Couldn't look for a newer Photo Gallery", e);
                }
            } while (await timer.WaitForNextTickAsync());
        });
    }

    private void Check(InstalledCopy copy)
    {
        if (copy.Newer() is not { } release || release.Build == ReadyBuild) return;
        if (release.FirstNotIn(copy.Releases) is { } missing)
        {
            // Downloaded as it comes (the launcher does the same as it starts), so it's all here when it's wanted.
            if (!CloudFiles.IsPinned(copy.Releases)) CloudFiles.Pin(copy.Releases);
            if (_told != release.Build) Log.Info($"Photo Gallery {release.Build} is on its way through OneDrive ({missing} isn't here yet)");
            _told = release.Build;
            if (ReadyBuild is null) return;
            ReadyBuild = null;
            ReadyChanged?.Invoke(null);
            return;
        }
        Log.Info($"Photo Gallery {release.Build} is on this computer: Restart now, in the status bar, starts it (this is {copy.Build})");
        ReadyBuild = release.Build;
        ReadyChanged?.Invoke(release.Build);
    }
}
