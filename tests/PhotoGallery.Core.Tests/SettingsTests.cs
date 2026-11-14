namespace PhotoGallery.Core.Tests;

/// <summary>Two copies of the app open on the same data (the installed one and one being worked on) share settings.json.</summary>
public sealed class SettingsTests : IDisposable
{
    private readonly AppPaths _paths = new(Path.Combine(Path.GetTempPath(), $"pg-settings-{Guid.NewGuid():N}"));

    public SettingsTests() => _paths.EnsureCreated();

    public void Dispose() => Directory.Delete(_paths.Root, recursive: true);

    [Fact]
    public void Saving_keeps_what_another_open_copy_changed()
    {
        new AppSettings { LibraryRoots = [@"C:\Photos"], Theme = "Dark", TileSize = 220 }.Save(_paths);
        var installed = AppSettings.Load(_paths);
        var dev = AppSettings.Load(_paths);

        installed.Theme = "Light";
        installed.Save(_paths);
        dev.TileSize = 300;
        dev.RecentSearches = ["beach"];
        dev.Save(_paths); // doesn't put the theme back

        var after = AppSettings.Load(_paths);
        Assert.Equal("Light", after.Theme);
        Assert.Equal(300, after.TileSize);
        Assert.Equal(["beach"], after.RecentSearches);

        // Again, after each has saved once: the installed copy's own change goes in, the dev copy's tile size stays.
        installed.RecentSearches = ["dog", "beach"];
        installed.Save(_paths);
        after = AppSettings.Load(_paths);
        Assert.Equal(["dog", "beach"], after.RecentSearches);
        Assert.Equal(300, after.TileSize);
        Assert.Equal("Light", after.Theme);
    }

    [Fact]
    public void Saving_keeps_settings_only_a_newer_copy_knows()
    {
        File.WriteAllText(_paths.Settings, """{ "LibraryRoots": ["C:\\Photos"], "Theme": "Dark", "SomethingNewer": { "On": true } }""");
        var settings = AppSettings.Load(_paths);
        settings.Theme = "Light";
        settings.Save(_paths);

        Assert.Contains("SomethingNewer", File.ReadAllText(_paths.Settings));
        Assert.Equal("Light", AppSettings.Load(_paths).Theme);
    }

    [Fact]
    public void A_first_save_writes_everything()
    {
        var settings = new AppSettings { LibraryRoots = [@"C:\Photos"], TileSize = 260, Version = 2 };
        settings.Save(_paths);
        Assert.Equal(260, AppSettings.Load(_paths).TileSize);
    }
}
