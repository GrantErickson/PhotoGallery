namespace PhotoGallery.Core;

/// <summary>Minimal append-only diagnostics log (%LocalAppData%\PhotoGallery\app.log), rotated at 5 MB.</summary>
public static class Log
{
    private static readonly Lock Gate = new();
    private static string? _path;
    private static string _tag = "";

    /// <param name="tag">Marks this copy's lines ("dev"), when another copy of the app may write to the same log.</param>
    public static void Initialize(string directory, string? tag = null)
    {
        _path = Path.Combine(directory, "app.log");
        _tag = tag is null ? "" : $" [{tag}]";
        try
        {
            if (File.Exists(_path) && new FileInfo(_path).Length > 5 * 1024 * 1024)
                File.Move(_path, _path + ".old", overwrite: true);
        }
        catch (IOException)
        {
        }
    }

    public static void Info(string message) => Write("INFO", message);

    public static void Error(string message, Exception? ex = null) => Write("ERROR", ex is null ? message : $"{message}: {ex}");

    private static void Write(string level, string message)
    {
        if (_path is null) return;
        lock (Gate)
        {
            try
            {
                // Shared, so two copies of the app open at once can both write.
                using var file = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                file.Write(System.Text.Encoding.UTF8.GetBytes($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {level}{_tag} {message}{Environment.NewLine}"));
            }
            catch (IOException)
            {
            }
        }
    }
}
