namespace PhotoGallery.Core.Tests;

/// <summary>A newer release of the everyday copy, in the folder the launcher updates it from (tools/Install.ps1).</summary>
public sealed class AppReleaseTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"pg-release-{Guid.NewGuid():N}");
    private string Installed => Path.Combine(_root, "Apps", "Photo Gallery");
    private string Launcher => Path.Combine(Installed, AppRelease.LauncherName);
    private string Local => Path.Combine(_root, "Programs", "PhotoGallery");

    public AppReleaseTests()
    {
        Directory.CreateDirectory(Path.Combine(Installed, "app", "runtimes"));
        Directory.CreateDirectory(Local);
        File.WriteAllText(Launcher, "");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    /// <summary>Puts files in a folder and writes the list of them beside it, as Install.ps1 does.</summary>
    private static void WriteRelease(string listFolder, string build, string filesFolder, params (string Path, string Text)[] files)
    {
        var lines = new List<string> { $"Photo Gallery {build}" };
        foreach (var (path, text) in files)
        {
            var full = Path.Combine(filesFolder, path);
            File.WriteAllText(full, text);
            var info = new FileInfo(full);
            lines.Add($"{info.Length}\t{info.LastWriteTimeUtc.Ticks}\t{path}");
        }
        File.WriteAllLines(Path.Combine(listFolder, AppRelease.ListName), lines);
    }

    private Func<string, string?> Environment(bool launcher = true) => name => name switch
    {
        "PHOTOGALLERY_INSTALL" => Local,
        InstalledCopy.LauncherVariable => launcher ? Launcher : null,
        _ => null,
    };

    [Fact]
    public void A_release_is_ready_only_once_each_of_its_files_is_here_as_listed()
    {
        var app = Path.Combine(Installed, "app");
        WriteRelease(Installed, "2026-12-31 14:05 (abc1234)", app, ("PhotoGallery.exe", "the app"), (Path.Combine("runtimes", "onnx.dll"), "a library"));
        var release = AppRelease.Read(Path.Combine(Installed, AppRelease.ListName))!;
        Assert.Equal("2026-12-31 14:05 (abc1234)", release.Build);
        Assert.Null(release.FirstNotIn(app));

        File.SetLastWriteTimeUtc(Path.Combine(app, "PhotoGallery.exe"), DateTime.UtcNow.AddMinutes(-5)); // the one before, still
        Assert.Equal("PhotoGallery.exe", release.FirstNotIn(app));
        WriteRelease(Installed, "2026-12-31 14:05 (abc1234)", app, ("PhotoGallery.exe", "the app"), (Path.Combine("runtimes", "onnx.dll"), "a library"));
        release = AppRelease.Read(Path.Combine(Installed, AppRelease.ListName))!;

        var library = Path.Combine(app, "runtimes", "onnx.dll");
        var written = File.GetLastWriteTimeUtc(library);
        File.WriteAllText(library, "a library, longer");
        File.SetLastWriteTimeUtc(library, written); // another size, the same time
        Assert.Equal(Path.Combine("runtimes", "onnx.dll"), release.FirstNotIn(app));
        File.Delete(library);
        Assert.Equal(Path.Combine("runtimes", "onnx.dll"), release.FirstNotIn(app));
    }

    [Fact]
    public void A_list_that_isnt_one_is_no_release()
    {
        var list = Path.Combine(Installed, AppRelease.ListName);
        Assert.Null(AppRelease.Read(list)); // none
        File.WriteAllLines(list, ["Photo Gallery 2026-12-31 14:05 (abc1234)"]);
        Assert.Null(AppRelease.Read(list)); // no files: written while the install was still going
        File.WriteAllLines(list, ["Photo Gallery 2026-12-31 14:05 (abc1234)", @"12	34	..\..\elsewhere.exe"]);
        Assert.Null(AppRelease.Read(list));
        File.WriteAllLines(list, ["Something else", "12	34	PhotoGallery.exe"]);
        Assert.Null(AppRelease.Read(list));
    }

    [Fact]
    public void Only_the_launchers_copy_is_the_everyday_one_and_a_newer_release_is_one_with_another_build()
    {
        WriteRelease(Local, "2026-12-30 09:00 (1111111)", Local, ("PhotoGallery.exe", "old"));
        WriteRelease(Installed, "2026-12-30 09:00 (1111111)", Path.Combine(Installed, "app"), ("PhotoGallery.exe", "old"));

        var copy = InstalledCopy.Find(Local, Environment())!;
        Assert.Equal("2026-12-30 09:00 (1111111)", copy.Build);
        Assert.Equal(Path.GetFullPath(Launcher), copy.Launcher);
        Assert.Equal(Path.Combine(Installed, "app"), copy.Releases);
        Assert.Null(copy.Newer()); // the same one

        WriteRelease(Installed, "2026-12-31 14:05 (2222222)", Path.Combine(Installed, "app"), ("PhotoGallery.exe", "new"));
        Assert.Equal("2026-12-31 14:05 (2222222)", copy.Newer()?.Build);
        // The launcher started this copy, so it has seen to the update: nothing to hand over to (or they'd go round).
        Assert.Null(InstalledCopy.HandOver(Local, Environment()));

        // A copy somewhere else (the dev build, or a copy of the app's folder), even with a list beside it.
        var elsewhere = Path.Combine(_root, "elsewhere");
        Directory.CreateDirectory(elsewhere);
        WriteRelease(elsewhere, "2026-12-30 09:00 (1111111)", elsewhere, ("PhotoGallery.exe", "old"));
        Assert.Null(InstalledCopy.Find(elsewhere, Environment()));
        // Not started by a launcher, in a test (so never the real one in OneDrive).
        Assert.Null(InstalledCopy.Find(Local, Environment(launcher: false)));
        // No list: not put there by the launcher.
        File.Delete(Path.Combine(Local, AppRelease.ListName));
        Assert.Null(InstalledCopy.Find(Local, Environment()));
    }
}
