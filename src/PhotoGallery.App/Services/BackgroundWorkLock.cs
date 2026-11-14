namespace PhotoGallery.App.Services;

/// <summary>
/// Which open copy of the app does the background work. The installed app and one being worked on can be open at once
/// on the same library data: the first to open indexes, syncs, transcribes and so on, and the other only does what's
/// asked of it on screen until the first closes. The lock is an open file, so it goes with the process, crash or not.
/// </summary>
public sealed class BackgroundWorkLock(string directory)
{
    private FileStream? _file;

    public bool IsHeld => _file is not null;

    /// <summary>Takes the lock if no other copy holds it; true if this copy has it.</summary>
    public bool TryTake()
    {
        if (_file is not null) return true;
        try
        {
            _file = new FileStream(Path.Combine(directory, "background.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }
}
