using PhotoGallery.Core.Media;

namespace PhotoGallery.Core;

/// <summary>
/// A release of the everyday copy, as tools/Install.ps1 puts it in OneDrive\Apps\Photo Gallery: the app's files in
/// app\, release.txt listing them, and "Photo Gallery.exe", the launcher (src/PhotoGallery.Launcher), which copies a
/// newer release to this computer's copy, %LocalAppData%\Programs\PhotoGallery, as it starts it, and keeps the list
/// there too. release.txt: "Photo Gallery &lt;build&gt;", then a line for each file: its size, when it was last written
/// (UTC ticks) and its path in app\, separated by tabs. The launcher reads it the same way.
/// </summary>
public sealed class AppRelease
{
    private const string Heading = "Photo Gallery ";
    public const string ListName = "release.txt";
    public const string LauncherName = "Photo Gallery.exe";

    private AppRelease(string build, IReadOnlyList<Entry> files)
    {
        Build = build;
        Files = files;
    }

    /// <summary>When it was built, and from which commit: "2026-12-31 14:05 (14df64d)".</summary>
    public string Build { get; }

    public IReadOnlyList<Entry> Files { get; }

    public sealed record Entry(string Path, long Size, long Modified)
    {
        /// <summary>The file at <paramref name="path"/> is this one, whole on this computer (OneDrive may round its time to the second).</summary>
        public bool IsAt(string path)
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length == Size && Math.Abs(info.LastWriteTimeUtc.Ticks - Modified) <= 2 * TimeSpan.TicksPerSecond &&
                   !CloudFiles.IsOnlineOnly(info.Attributes);
        }
    }

    /// <summary>The list at <paramref name="path"/>; null if there's none, or it's not one.</summary>
    public static AppRelease? Read(string path)
    {
        try
        {
            var lines = File.ReadAllLines(path);
            if (lines.Length < 2 || !lines[0].StartsWith(Heading, StringComparison.Ordinal)) return null;
            var files = new List<Entry>();
            foreach (var line in lines.Skip(1).Where(l => l.Length > 0))
            {
                var parts = line.Split('\t', 3);
                if (parts.Length != 3 || parts[2].Contains("..") || System.IO.Path.IsPathRooted(parts[2])) return null;
                files.Add(new Entry(parts[2], long.Parse(parts[0]), long.Parse(parts[1])));
            }
            return new AppRelease(lines[0][Heading.Length..], files);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or OverflowException)
        {
            return null;
        }
    }

    /// <summary>The first of its files that isn't whole in <paramref name="folder"/> (not there, another one, or only in OneDrive); null: all are.</summary>
    public string? FirstNotIn(string folder) => Files.FirstOrDefault(f => !f.IsAt(System.IO.Path.Combine(folder, f.Path)))?.Path;
}

/// <summary>
/// This copy of the app, when it's the everyday one the launcher keeps (<see cref="AppRelease"/>): the release it is, and
/// the launcher, whose folder has the newest release.
/// </summary>
/// <param name="Build">The release this copy is.</param>
/// <param name="Launcher">"Photo Gallery.exe" in the folder releases are installed to.</param>
public sealed record InstalledCopy(string Build, string Launcher)
{
    /// <summary>The launcher tells the copy it starts where it is, in this.</summary>
    public const string LauncherVariable = "PHOTOGALLERY_LAUNCHER";

    /// <summary>The folder with the newest release: its list and its app\ folder.</summary>
    public string Folder => Path.GetDirectoryName(Launcher)!;

    public string Releases => Path.Combine(Folder, "app");

    /// <summary>
    /// This copy, if it's the one in the launcher's folder (%LocalAppData%\Programs\PhotoGallery, or PHOTOGALLERY_INSTALL's
    /// for a test) with a release list beside it, and a launcher is found: the one that started it, else the one in
    /// OneDrive\Apps\Photo Gallery. Null for any other copy (the dev one, or a copy elsewhere).
    /// </summary>
    public static InstalledCopy? Find(string appFolder, Func<string, string?> environment)
    {
        var test = environment("PHOTOGALLERY_INSTALL") is { Length: > 0 } install ? Path.GetFullPath(install) : null;
        var local = test ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "PhotoGallery");
        if (!string.Equals(Path.GetFullPath(appFolder).TrimEnd('\\'), local.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return null;
        if (AppRelease.Read(Path.Combine(appFolder, AppRelease.ListName)) is not { } mine) return null;
        var launcher = environment(LauncherVariable) is { Length: > 0 } given && File.Exists(given) ? Path.GetFullPath(given)
            : test is null && (environment("OneDriveConsumer") ?? environment("OneDrive")) is { Length: > 0 } oneDrive &&
              Path.Combine(oneDrive, "Apps", "Photo Gallery", AppRelease.LauncherName) is var usual && File.Exists(usual) ? usual
            : null;
        return launcher is null ? null : new InstalledCopy(mine.Build, launcher);
    }

    /// <summary>
    /// The launcher to start in this copy's place: for the everyday copy started by itself (a taskbar pin made from its
    /// open window starts PhotoGallery.exe, not the launcher) when a newer release is in the launcher's folder, which
    /// it would otherwise never take. Null when the launcher started it (which has seen to updates), or there's none.
    /// </summary>
    public static string? HandOver(string appFolder, Func<string, string?> environment) =>
        environment(LauncherVariable) is { Length: > 0 } ? null
        : Find(appFolder, environment) is { } copy && copy.Newer() is not null ? copy.Launcher : null;

    /// <summary>A release other than this one, in the launcher's folder: null if there's none, or the list isn't whole.</summary>
    public AppRelease? Newer() => AppRelease.Read(Path.Combine(Folder, AppRelease.ListName)) is { } release && release.Build != Build ? release : null;
}
