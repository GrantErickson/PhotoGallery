namespace PhotoGallery.Core.Media;

/// <summary>
/// OneDrive Files On-Demand: a cloud-only placeholder downloads the whole file as soon as anything reads its
/// content. The gallery must never do that on its own (a new 600 MB video would be pulled down just to index it).
/// </summary>
public static class CloudFiles
{
    private const FileAttributes RecallOnDataAccess = (FileAttributes)0x400000;

    public static bool IsOnlineOnly(FileAttributes attributes) =>
        (attributes & (RecallOnDataAccess | FileAttributes.Offline)) != 0;

    public static bool IsOnlineOnly(string path)
    {
        try
        {
            return IsOnlineOnly(File.GetAttributes(path));
        }
        catch (IOException)
        {
            return false;
        }
    }

    private const FileAttributes Pinned = (FileAttributes)0x80000;

    /// <summary>OneDrive's "Always keep on this device" is set on the file or folder (<c>attrib +p</c>).</summary>
    public static bool IsPinned(string path)
    {
        try
        {
            return (File.GetAttributes(path) & Pinned) != 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Sets "Always keep on this device" on a folder and what's in it (as <c>attrib +p /s /d</c>), so OneDrive downloads
    /// it all and keeps what arrives later; files OneDrive doesn't manage are left as they are. False if it couldn't.
    /// </summary>
    public static bool Pin(string folder)
    {
        try
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(folder, "*", SearchOption.AllDirectories).Prepend(folder))
            {
                var attributes = File.GetAttributes(path);
                if ((attributes & Pinned) == 0) File.SetAttributes(path, (attributes | Pinned) & ~Unpinned);
            }
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Error($"Couldn't set \"Always keep on this device\" on {folder}", e);
            return false;
        }
    }

    private const FileAttributes Unpinned = (FileAttributes)0x100000;
}
