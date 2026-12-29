namespace PhotoGallery.Core.Sync;

/// <summary>
/// Translates file paths between this computer and the hub, whose paths start with a name for a folder that every
/// computer has in its own place, such as <c>{OneDrive}\Pictures\2024\a.jpg</c> for <c>D:\OneDrive\Pictures\2024\a.jpg</c>
/// here and <c>C:\Users\me\OneDrive\Pictures\2024\a.jpg</c> on the laptop. Paths under none of them go as they are.
/// </summary>
public sealed class SyncPaths
{
    private readonly List<(string Local, string Shared)> _map;

    /// <param name="map">Each folder here and the name it goes by in the hub, e.g. (<c>D:\OneDrive</c>, <c>{OneDrive}</c>).</param>
    public SyncPaths(IEnumerable<(string Local, string Shared)> map) =>
        // Longest first, so a folder inside another one mapped is matched by its own entry.
        _map = map.Select(m => (Path.TrimEndingDirectorySeparator(m.Local), m.Shared.TrimEnd('\\', '/')))
            .OrderByDescending(m => m.Item1.Length).ToList();

    public static SyncPaths None { get; } = new([]);

    /// <summary>This computer's OneDrive folder (the OneDrive environment variable), as <c>{OneDrive}</c>.</summary>
    /// <summary>The OneDrive folder the app uses here (Settings), as <c>{OneDrive}</c>.</summary>
    public static SyncPaths ForOneDrive(string? oneDrive) => oneDrive is { Length: > 0 } ? new([(oneDrive, "{OneDrive}")]) : None;

    public static SyncPaths ForThisComputer() =>
        Environment.GetEnvironmentVariable("OneDrive") is { Length: > 0 } oneDrive ? new([(oneDrive, "{OneDrive}")]) : None;

    public string ToShared(string path)
    {
        foreach (var (local, shared) in _map)
            if (Under(path, local)) return shared + path[local.Length..];
        return path;
    }

    public string ToLocal(string path)
    {
        foreach (var (local, shared) in _map.OrderByDescending(m => m.Shared.Length))
            if (Under(path, shared)) return local + path[shared.Length..];
        return path;
    }

    private static bool Under(string path, string folder) =>
        path.StartsWith(folder, StringComparison.OrdinalIgnoreCase) && (path.Length == folder.Length || path[folder.Length] is '\\' or '/');
}
