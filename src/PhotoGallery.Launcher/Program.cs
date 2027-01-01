using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace PhotoGallery.Launcher;

/// <summary>
/// "Photo Gallery.exe" in the folder the app is installed to in OneDrive (OneDrive\Apps\Photo Gallery: its "app" folder
/// and "release.txt", the list of its files). Starts this computer's own copy of the app, in
/// %LocalAppData%\Programs\PhotoGallery, after bringing it in step with the folder. The app never runs from OneDrive
/// itself: an update arriving there would swap files under a copy open on that computer, and the app's first start would
/// wait on OneDrive for each file. Also keeps Photo Gallery in the Start menu, pointing here.
/// </summary>
internal static class Program
{
    private static readonly string Here = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
    private static string Release => Path.Combine(Here, "app");
    private static string ReleaseList => Path.Combine(Here, "release.txt");

    /// <summary>This computer's copy. PHOTOGALLERY_INSTALL names another folder, for a test (which leaves the Start menu alone).</summary>
    private static readonly string? TestFolder = Environment.GetEnvironmentVariable("PHOTOGALLERY_INSTALL") is { Length: > 0 } test ? Path.GetFullPath(test) : null;
    private static readonly string Local = TestFolder ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "PhotoGallery");
    private static string LocalExe => Path.Combine(Local, "PhotoGallery.exe");
    private static string LocalList => Path.Combine(Local, "release.txt");
    private static string Staging => Local + ".update";

    [STAThread]
    private static int Main(string[] args)
    {
        Application.EnableVisualStyles();
        try
        {
            // The app starting again (its Restart now): once it has ended, as its files can't be replaced while it runs.
            if (args.Length >= 2 && args[0] == "--after" && int.TryParse(args[1], out var app))
            {
                WaitForExit(app);
                args = args.Skip(2).ToArray();
            }
            var release = ReleaseFile.Read(ReleaseList);
            var mine = ReleaseFile.Read(LocalList);
            var haveCopy = mine is not null && File.Exists(LocalExe);
            if (release is null)
            {
                if (haveCopy) return Start(args);
                Tell($"There's no Photo Gallery in {Here} yet.");
                return 1;
            }
            if (TestFolder is null) Shortcuts.PointAt(Path.Combine(Here, "Photo Gallery.exe"), LocalExe);
            if (haveCopy && mine!.Build == release.Build) return Start(args);
            // Its files can't be replaced while it's open: the update waits for the next start.
            if (haveCopy && IsRunning()) return Start(args);

            KeepDownloaded(Release); // so later updates arrive ahead of the start that needs them
            if (release.FirstMissing(Release) is { } missing)
            {
                if (haveCopy) return Start(args); // the update hasn't all arrived yet: the copy from before, this time
                Tell($"Photo Gallery is still on its way to this computer through OneDrive ({missing} isn't here yet). Try again in a few minutes.");
                return 1;
            }

            var changed = release.Files.Where(f => !f.Matches(Path.Combine(Local, f.Path))).ToList();
            var coming = changed.Where(f => OnlineOnly(Source(f))).ToList();
            if (coming.Count > 0)
            {
                KeepDownloaded(coming);
                if (haveCopy)
                {
                    // OneDrive is downloading the update: the copy from before, this time.
                    Log($"{release.Build}: OneDrive hasn't downloaded {coming.Count} of its files yet ({MB(coming.Sum(f => f.Size))}); starting {mine!.Build} meanwhile.");
                    return Start(args);
                }
            }
            Log($"Copying {release.Build} to this computer: {changed.Count} files ({MB(changed.Sum(f => f.Size))}), {coming.Count} of them not downloaded yet.");
            switch (Update(release, changed, coming))
            {
                case null:
                    Log($"{release.Build} is ready.");
                    return Start(args);
                case OperationCanceledException:
                    Log("Stopped from its window.");
                    return haveCopy ? Start(args) : 1;
                case var failed:
                    Log($"Couldn't copy {release.Build}: {failed}");
                    if (haveCopy) return Start(args);
                    Tell(failed is DownloadException download
                        ? $"OneDrive couldn't download {download.File}, part of Photo Gallery, to this computer ({download.InnerException!.Message}).\n\n" +
                          "Check that OneDrive is running, signed in and not paused, and that the Photo Gallery folder shows green ticks, then start Photo Gallery again."
                        : $"Photo Gallery couldn't be copied to this computer: {failed.Message}\n\nThe details are in {LogFile}.");
                    return 1;
            }
        }
        catch (Exception e)
        {
            Log($"Couldn't start: {e}");
            Tell($"Photo Gallery couldn't start: {e.Message}");
            return 1;
        }
    }

    private static string Source(ReleaseFile.Entry file) => Path.Combine(Release, file.Path);

    /// <summary>
    /// Copies what changed into a folder beside this computer's copy, then moves it all into place and drops what the
    /// release no longer has. Until the end, the copy from before is intact. First it waits for OneDrive to download the
    /// files <paramref name="coming"/>, as copying a file that isn't downloaded yet would have it download right then, and
    /// that can fail while OneDrive is busy. Closing the window stops it (an <see cref="OperationCanceledException"/>).
    /// </summary>
    private static Exception? Update(ReleaseFile release, List<ReleaseFile.Entry> changed, List<ReleaseFile.Entry> coming)
    {
        var total = changed.Sum(f => f.Size);
        Exception? failed = null;
        using var window = new ProgressWindow();
        var worker = new Thread(() =>
        {
            try
            {
                if (coming.Count > 0) Download(coming, window);

                if (Directory.Exists(Staging)) Directory.Delete(Staging, recursive: true);
                long done = 0;
                foreach (var file in changed)
                {
                    window.ThrowIfStopped();
                    var staged = Path.Combine(Staging, file.Path);
                    Directory.CreateDirectory(Path.GetDirectoryName(staged)!);
                    Copy(file, staged, window);
                    File.SetLastWriteTimeUtc(staged, new DateTime(file.Modified, DateTimeKind.Utc));
                    done += file.Size;
                    window.Report($"Copying Photo Gallery {release.Build} to this computer: {done / 1048576:N0} of {total / 1048576:N0} MB", done, total);
                }

                Directory.CreateDirectory(Local);
                if (File.Exists(LocalList)) File.Delete(LocalList); // until it's all in place, neither this release nor the last
                foreach (var file in changed)
                {
                    var target = Path.Combine(Local, file.Path);
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    if (File.Exists(target)) File.Delete(target);
                    File.Move(Path.Combine(Staging, file.Path), target);
                }
                var keep = new HashSet<string>(release.Files.Select(f => f.Path), StringComparer.OrdinalIgnoreCase) { "release.txt" };
                foreach (var path in Directory.GetFiles(Local, "*", SearchOption.AllDirectories))
                    if (!keep.Contains(path.Substring(Local.Length + 1)))
                        File.Delete(path);
                release.Write(LocalList);
                if (Directory.Exists(Staging)) Directory.Delete(Staging, recursive: true); // none when no file changed
            }
            catch (Exception e)
            {
                failed = e;
                try { if (Directory.Exists(Staging)) Directory.Delete(Staging, recursive: true); } catch (Exception) { }
            }
            finally { window.Done(); }
        }) { IsBackground = true };
        worker.Start();
        if (!worker.Join(700)) Application.Run(window); // a window only when it takes a while
        worker.Join();
        return failed;
    }

    /// <summary>How long OneDrive may go without bringing one of the files before it's asked for one itself.</summary>
    private static readonly TimeSpan Stalled = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Waits for OneDrive to download the files (each is set to "Always keep on this device"). If none arrives for a while,
    /// asks for them one after another, as opening each would. When that fails (OneDrive closed, paused or busy), the
    /// window says so, and it goes back to waiting, until the window is closed.
    /// </summary>
    private static void Download(List<ReleaseFile.Entry> coming, ProgressWindow window)
    {
        var total = coming.Sum(f => f.Size);
        var waiting = new List<ReleaseFile.Entry>(coming);
        var started = DateTime.UtcNow;
        var lastArrived = started;
        var asking = false;
        string? trouble = null;
        while (true)
        {
            window.ThrowIfStopped();
            if (waiting.RemoveAll(f => !OnlineOnly(Source(f))) > 0)
            {
                lastArrived = DateTime.UtcNow;
                trouble = null;
            }
            if (waiting.Count == 0)
            {
                Log($"OneDrive downloaded {coming.Count} files ({MB(total)}) in {(DateTime.UtcNow - started).TotalSeconds:N0} s{(asking ? ", some of them asked for" : "")}.");
                return;
            }
            var here = total - waiting.Sum(f => f.Size);
            window.Report($"Downloading Photo Gallery through OneDrive: {here / 1048576:N0} of {total / 1048576:N0} MB" + trouble, here, total);
            if (!asking && DateTime.UtcNow - lastArrived > Stalled)
            {
                Log($"Nothing arrived for {Stalled.TotalSeconds:N0} s, with {waiting.Count} files to come: asking OneDrive for them.");
                asking = true;
            }
            if (!asking)
            {
                Thread.Sleep(500);
                continue;
            }
            var next = waiting[0];
            try
            {
                using (var stream = new FileStream(Source(next), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20))
                    stream.CopyTo(Stream.Null);
                waiting.Remove(next); // read through once, it's here, whatever its attributes say
            }
            catch (IOException e) when (IsCloudError(e))
            {
                Log($"OneDrive couldn't download {next.Path}: 0x{e.HResult:X8} {e.Message} (attributes 0x{Attributes(Source(next)):X})");
                trouble = $"\n\nOneDrive hasn't been able to download {next.Path} yet: {e.Message} Check that OneDrive is running and not paused.";
                asking = false; // waits again before the next try
                lastArrived = DateTime.UtcNow;
            }
        }
    }

    /// <summary>Copies one of the release's files, trying again a few times if OneDrive has to download it and can't.</summary>
    private static void Copy(ReleaseFile.Entry file, string target, ProgressWindow window)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Copy(Source(file), target, overwrite: true);
                return;
            }
            catch (IOException e) when (IsCloudError(e))
            {
                Log($"Copying {file.Path}, try {attempt}: 0x{e.HResult:X8} {e.Message} (attributes 0x{Attributes(Source(file)):X})");
                if (attempt == 4) throw new DownloadException(file.Path, e);
                for (var wait = 0; wait < 10 * attempt; wait++)
                {
                    window.ThrowIfStopped();
                    Thread.Sleep(500);
                }
            }
        }
    }

    /// <summary>One of OneDrive's errors (the Windows cloud file errors, ERROR_CLOUD_FILE_PROVIDER_NOT_RUNNING to ERROR_CLOUD_FILE_REQUEST_TIMEOUT).</summary>
    private static bool IsCloudError(IOException e) => unchecked((uint)e.HResult) is >= 0x8007016A and <= 0x800701AA;

    private sealed class DownloadException(string file, IOException inner) : IOException(inner.Message, inner)
    {
        public string File { get; } = file;
    }

    private const FileAttributes RecallOnDataAccess = (FileAttributes)0x400000;
    private const FileAttributes Pinned = (FileAttributes)0x80000;
    private const FileAttributes Unpinned = (FileAttributes)0x100000;

    private static int Attributes(string path)
    {
        try { return (int)File.GetAttributes(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return -1; }
    }

    /// <summary>OneDrive has only a placeholder for it on this computer: it downloads when something reads it.</summary>
    private static bool OnlineOnly(string path)
    {
        var attributes = Attributes(path);
        return attributes != -1 && ((FileAttributes)attributes & (RecallOnDataAccess | FileAttributes.Offline)) != 0;
    }

    /// <summary>"Always keep on this device" for each of the files, so OneDrive downloads them now.</summary>
    private static void KeepDownloaded(List<ReleaseFile.Entry> files)
    {
        foreach (var file in files)
        {
            try
            {
                var attributes = File.GetAttributes(Source(file));
                if ((attributes & Pinned) == 0) File.SetAttributes(Source(file), (attributes | Pinned) & ~Unpinned);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log($"Couldn't set \"Always keep on this device\" on {file.Path}: {e.Message}");
            }
        }
    }

    private static readonly string LogFile = Path.Combine(
        Environment.GetEnvironmentVariable("PHOTOGALLERY_DATA") is { Length: > 0 } data ? Path.GetFullPath(data)
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PhotoGallery"),
        "launcher.log");

    private static readonly object LogLock = new();

    /// <summary>A line in launcher.log, beside the app's own log; it starts over past 1 MB.</summary>
    private static void Log(string line)
    {
        lock (LogLock)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogFile)!);
                if (File.Exists(LogFile) && new FileInfo(LogFile).Length > 1 << 20) File.Delete(LogFile);
                File.AppendAllText(LogFile, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {line}{Environment.NewLine}");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    private static string MB(long bytes) => $"{bytes / 1048576.0:N0} MB";

    private static int Start(string[] args)
    {
        var arguments = string.Join(" ", args.Select(a => a.Length > 0 && a.IndexOfAny([' ', '\t', '"']) < 0 ? a : "\"" + a.Replace("\"", "\\\"") + "\""));
        var start = new ProcessStartInfo(LocalExe, arguments) { WorkingDirectory = Local, UseShellExecute = false };
        // Where the newer releases come, for the app to say when one has arrived, and to start again through here.
        start.EnvironmentVariables["PHOTOGALLERY_LAUNCHER"] = Application.ExecutablePath;
        Process.Start(start)?.Dispose();
        return 0;
    }

    /// <summary>How long the app may take to put its work away and end, when it starts again.</summary>
    private static readonly TimeSpan Closing = TimeSpan.FromMinutes(2);

    private static void WaitForExit(int id)
    {
        try
        {
            using var process = Process.GetProcessById(id);
            if (!process.WaitForExit((int)Closing.TotalMilliseconds))
                Log($"Photo Gallery (process {id}) was still closing after {Closing.TotalMinutes:N0} minutes; going on without it.");
        }
        catch (ArgumentException) { } // ended already
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Log($"Couldn't wait for Photo Gallery (process {id}) to close: {e.Message}");
        }
    }

    private static bool IsRunning()
    {
        foreach (var process in Process.GetProcessesByName("PhotoGallery"))
        {
            try
            {
                if (string.Equals(process.MainModule?.FileName, LocalExe, StringComparison.OrdinalIgnoreCase)) return true;
            }
            catch (Exception) { } // another user's, or one that just ended
            finally { process.Dispose(); }
        }
        return false;
    }

    /// <summary>"Always keep on this device" in OneDrive (attrib +P), for the folder and what's in it.</summary>
    private static void KeepDownloaded(string folder)
    {
        const FileAttributes pinned = (FileAttributes)0x80000;
        if (!Directory.Exists(folder) || (File.GetAttributes(folder) & pinned) != 0) return;
        foreach (var target in new[] { $"\"{folder}\"", $"\"{folder}\\*\" /S /D" })
        {
            using var attrib = Process.Start(new ProcessStartInfo("attrib.exe", "+P -U " + target) { CreateNoWindow = true, UseShellExecute = false });
            attrib?.WaitForExit(60_000);
        }
    }

    private static void Tell(string message) => MessageBox.Show(message, "Photo Gallery", MessageBoxButtons.OK, MessageBoxIcon.Information);
}

/// <summary>
/// release.txt: "Photo Gallery &lt;build&gt;", then a line for each of the app's files: its size, when it was last
/// written (UTC ticks) and its path in the app folder, separated by tabs. Written last, so a list of files that aren't
/// all there yet means OneDrive is still bringing them.
/// </summary>
internal sealed class ReleaseFile
{
    private const string Heading = "Photo Gallery ";

    public string Build { get; set; } = "";
    public List<Entry> Files { get; set; } = [];

    public sealed class Entry
    {
        public string Path { get; set; } = "";
        public long Size { get; set; }
        public long Modified { get; set; }

        /// <summary>The file at <paramref name="path"/> is this one (OneDrive may round its time to the second).</summary>
        public bool Matches(string path)
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length == Size && Math.Abs(info.LastWriteTimeUtc.Ticks - Modified) <= 2 * TimeSpan.TicksPerSecond;
        }
    }

    public static ReleaseFile? Read(string path)
    {
        try
        {
            var lines = File.ReadAllLines(path);
            if (lines.Length < 2 || !lines[0].StartsWith(Heading, StringComparison.Ordinal)) return null;
            var files = new List<Entry>();
            foreach (var line in lines.Skip(1).Where(l => l.Length > 0))
            {
                var parts = line.Split(['\t'], 3);
                if (parts.Length != 3 || parts[2].Contains("..") || System.IO.Path.IsPathRooted(parts[2])) return null;
                files.Add(new Entry { Size = long.Parse(parts[0]), Modified = long.Parse(parts[1]), Path = parts[2] });
            }
            return new ReleaseFile { Build = lines[0].Substring(Heading.Length), Files = files };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or OverflowException)
        {
            return null;
        }
    }

    public string? FirstMissing(string folder) => Files.FirstOrDefault(f => !f.Matches(System.IO.Path.Combine(folder, f.Path)))?.Path;

    public void Write(string path)
    {
        var temp = path + ".partial";
        File.WriteAllLines(temp, new[] { Heading + Build }.Concat(Files.Select(f => $"{f.Size}\t{f.Modified}\t{f.Path}")));
        if (File.Exists(path)) File.Delete(path);
        File.Move(temp, path);
    }
}

/// <summary>
/// Start menu and taskbar shortcuts to Photo Gallery go through the launcher, so each start can update. They carry the
/// app's taskbar id (App.TaskbarId in the app), so its windows group under them and pinning one pins the shortcut.
/// </summary>
internal static class Shortcuts
{
    private const string TaskbarId = "PhotoGallery";

    public static void PointAt(string launcher, string app)
    {
        var start = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Photo Gallery.lnk");
        var taskbar = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar\Photo Gallery.lnk");
        if (Read(start) is not { } current || !Same(current.Target, launcher) || current.Id != TaskbarId) Write(start, launcher);
        // Pinned before, when it pointed at the app itself.
        if (Read(taskbar) is { } pin && (Same(pin.Target, app) || Same(pin.Target, launcher)) && !(Same(pin.Target, launcher) && pin.Id == TaskbarId))
            Write(taskbar, launcher);
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static (string Target, string? Id)? Read(string path)
    {
        if (!File.Exists(path)) return null;
        var link = (IShellLinkW)new ShellLink();
        try
        {
            ((IPersistFile)link).Load(path, 0);
            var target = new StringBuilder(1024);
            link.GetPath(target, target.Capacity, IntPtr.Zero, 0);
            var key = AppIdKey;
            ((IPropertyStore)link).GetValue(ref key, out var value);
            try
            {
                return (target.ToString(), value.Type == VarTypeString ? Marshal.PtrToStringUni(value.Pointer) : null);
            }
            finally { PropVariantClear(ref value); }
        }
        catch (COMException) { return null; }
        finally { Marshal.FinalReleaseComObject(link); }
    }

    private static void Write(string path, string launcher)
    {
        var link = (IShellLinkW)new ShellLink();
        var id = new PropVariant { Type = VarTypeString, Pointer = Marshal.StringToCoTaskMemUni(TaskbarId) };
        try
        {
            link.SetPath(launcher);
            link.SetWorkingDirectory(Path.GetDirectoryName(launcher)!);
            link.SetDescription("Photo Gallery");
            link.SetIconLocation(launcher, 0);
            var key = AppIdKey;
            var store = (IPropertyStore)link;
            store.SetValue(ref key, ref id);
            store.Commit();
            ((IPersistFile)link).Save(path, true);
        }
        finally
        {
            PropVariantClear(ref id);
            Marshal.FinalReleaseComObject(link);
        }
    }

    // ---------- The shell's shortcut objects ----------

    private const ushort VarTypeString = 31; // VT_LPWSTR

    /// <summary>PKEY_AppUserModel_ID.</summary>
    private static PropertyKey AppIdKey => new() { FormatId = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), PropertyId = 5 };

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink { }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int size, IntPtr findData, uint flags);
        void GetIDList(out IntPtr idList);
        void SetIDList(IntPtr idList);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder name, int size);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder dir, int size);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string dir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder args, int size);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string args);
        void GetHotkey(out short hotkey);
        void SetHotkey(short hotkey);
        void GetShowCmd(out int showCmd);
        void SetShowCmd(int showCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder iconPath, int size, out int icon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string iconPath, int icon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string relativePath, uint reserved);
        void Resolve(IntPtr window, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
    private interface IPropertyStore
    {
        void GetCount(out uint count);
        void GetAt(uint index, out PropertyKey key);
        void GetValue(ref PropertyKey key, out PropVariant value);
        void SetValue(ref PropertyKey key, ref PropVariant value);
        void Commit();
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PropertyKey
    {
        public Guid FormatId;
        public int PropertyId;
    }

    /// <summary>A PROPVARIANT holding a string: its full size (24 bytes on 64-bit), so the shell can write a whole one.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public IntPtr Pointer;
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant value);
}

/// <summary>
/// Shows how far an update has come, when it takes more than a moment. Closing it stops the update, which
/// <see cref="ThrowIfStopped"/> passes on to the thread doing it.
/// </summary>
internal sealed class ProgressWindow : Form
{
    private readonly ProgressBar _bar = new() { Dock = DockStyle.Bottom, Height = 18, Maximum = 1000 };
    private readonly Label _label = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, Text = "Getting Photo Gallery ready…" };
    private volatile Tuple<string, long, long>? _progress;
    private volatile bool _finished, _stopped;

    public ProgressWindow()
    {
        Text = "Photo Gallery";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(460, 132);
        Padding = new Padding(16);
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        Controls.Add(_label);
        Controls.Add(_bar);
        var timer = new System.Windows.Forms.Timer { Interval = 150 };
        timer.Tick += (_, _) =>
        {
            if (_finished) Close();
            else if (_progress is { } progress) Show(progress.Item1, progress.Item2, progress.Item3);
        };
        timer.Start();
    }

    /// <summary>From any thread: what it's doing, and how far through it is.</summary>
    public void Report(string text, long done, long total) => _progress = Tuple.Create(text, done, total);

    public void Done() => _finished = true;

    public void ThrowIfStopped()
    {
        if (_stopped) throw new OperationCanceledException();
    }

    private void Show(string text, long done, long total)
    {
        _bar.Value = (int)Math.Min(1000, 1000 * done / Math.Max(1, total));
        if (_label.Text != text) _label.Text = text;
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        if (_finished) Close();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_finished) _stopped = true;
        base.OnFormClosing(e);
    }
}
