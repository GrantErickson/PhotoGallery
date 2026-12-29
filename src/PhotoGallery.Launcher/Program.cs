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
            if (Update(release) is { } failed)
            {
                if (haveCopy) return Start(args);
                Tell($"Photo Gallery couldn't be copied to this computer: {failed.Message}");
                return 1;
            }
            return Start(args);
        }
        catch (Exception e)
        {
            Tell($"Photo Gallery couldn't start: {e.Message}");
            return 1;
        }
    }

    /// <summary>
    /// Copies what changed into a folder beside this computer's copy (the slow part, as OneDrive may download it), then
    /// moves it all into place and drops what the release no longer has. Until the end, the copy from before is intact.
    /// </summary>
    private static Exception? Update(ReleaseFile release)
    {
        var changed = release.Files.Where(f => !f.Matches(Path.Combine(Local, f.Path))).ToList();
        var total = changed.Sum(f => f.Size);
        Exception? failed = null;
        using var window = new ProgressWindow(release.Build, total);
        var worker = new Thread(() =>
        {
            try
            {
                if (Directory.Exists(Staging)) Directory.Delete(Staging, recursive: true);
                long done = 0;
                foreach (var file in changed)
                {
                    var staged = Path.Combine(Staging, file.Path);
                    Directory.CreateDirectory(Path.GetDirectoryName(staged)!);
                    File.Copy(Path.Combine(Release, file.Path), staged, overwrite: true);
                    File.SetLastWriteTimeUtc(staged, new DateTime(file.Modified, DateTimeKind.Utc));
                    window.Report(done += file.Size);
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
                Directory.Delete(Staging, recursive: true);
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

    private static int Start(string[] args)
    {
        var arguments = string.Join(" ", args.Select(a => a.Length > 0 && a.IndexOfAny([' ', '\t', '"']) < 0 ? a : "\"" + a.Replace("\"", "\\\"") + "\""));
        Process.Start(new ProcessStartInfo(LocalExe, arguments) { WorkingDirectory = Local, UseShellExecute = false })?.Dispose();
        return 0;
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

/// <summary>Shows how far an update has come, when it takes more than a moment.</summary>
internal sealed class ProgressWindow : Form
{
    private readonly ProgressBar _bar = new() { Dock = DockStyle.Bottom, Height = 18, Maximum = 1000 };
    private readonly Label _label = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };
    private readonly long _total;
    private readonly string _build;
    private long _done;
    private volatile bool _finished;

    public ProgressWindow(string build, long total)
    {
        _build = build;
        _total = Math.Max(1, total);
        Text = "Photo Gallery";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(440, 96);
        Padding = new Padding(16);
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        Controls.Add(_label);
        Controls.Add(_bar);
        ShowProgress(0);
        var timer = new System.Windows.Forms.Timer { Interval = 150 };
        timer.Tick += (_, _) =>
        {
            if (_finished) Close();
            else ShowProgress(Interlocked.Read(ref _done));
        };
        timer.Start();
    }

    public void Report(long done) => Interlocked.Exchange(ref _done, done);

    public void Done() => _finished = true;

    private void ShowProgress(long done)
    {
        _bar.Value = (int)Math.Min(1000, 1000 * done / _total);
        _label.Text = $"Updating Photo Gallery on this computer to {_build}: {done / 1048576:N0} of {_total / 1048576:N0} MB";
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        if (_finished) Close();
    }
}
