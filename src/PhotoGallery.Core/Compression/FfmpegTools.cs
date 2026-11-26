using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace PhotoGallery.Core.Compression;

/// <summary>
/// FFmpeg on this PC (it isn't shipped with the app): a folder or exe from settings, else PATH, else where winget installs
/// it (<c>winget install Gyan.FFmpeg</c>).
/// </summary>
public sealed record FfmpegTools(string Ffmpeg, string Ffprobe)
{
    public const string InstallCommand = "winget install Gyan.FFmpeg";

    public static FfmpegTools? Find(string? configured = null)
    {
        foreach (var dir in Candidates(configured))
        {
            try
            {
                var ffmpeg = Path.Combine(dir, "ffmpeg.exe");
                var ffprobe = Path.Combine(dir, "ffprobe.exe");
                if (File.Exists(ffmpeg) && File.Exists(ffprobe)) return new FfmpegTools(ffmpeg, ffprobe);
            }
            catch (ArgumentException)
            {
                // A PATH entry that isn't a valid path.
            }
        }
        return null;
    }

    private static IEnumerable<string> Candidates(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
            yield return configured.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(configured) ?? "" : configured;
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            yield return dir.Trim('"');
        // An app started before winget added FFmpeg to PATH doesn't see it there yet.
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        yield return Path.Combine(local, "Microsoft", "WinGet", "Links");
        var packages = Path.Combine(local, "Microsoft", "WinGet", "Packages");
        if (!Directory.Exists(packages)) yield break;
        foreach (var package in Directory.EnumerateDirectories(packages, "*FFmpeg*"))
            foreach (var bin in Directory.EnumerateDirectories(package, "bin", SearchOption.AllDirectories))
                yield return bin;
    }

    private bool? _hasX265;

    /// <summary>Whether this build of FFmpeg has the x265 encoder (the gyan.dev "essentials" and "full" builds do).</summary>
    public async Task<bool> HasX265Async(CancellationToken ct)
    {
        if (_hasX265 is { } known) return known;
        var (exit, output, _) = await RunAsync(Ffmpeg, ["-hide_banner", "-encoders"], null, ct);
        return (_hasX265 = exit == 0 && output.Contains(" libx265 ", StringComparison.Ordinal)).Value;
    }

    /// <summary>
    /// Runs a tool to the end, below normal priority (the app comes first) and tied to the app so it can't outlive it.
    /// Returns its exit code, its output (unless each line goes to <paramref name="onLine"/>) and the end of its error text.
    /// </summary>
    internal static async Task<(int ExitCode, string Output, string Errors)> RunAsync(string exe, IEnumerable<string> args,
        Action<string>? onLine, CancellationToken ct)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            },
        };
        foreach (var arg in args) process.StartInfo.ArgumentList.Add(arg);
        var output = new StringBuilder();
        var errors = new StringBuilder();
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            if (onLine is not null) onLine(e.Data);
            else lock (output) output.AppendLine(e.Data);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (errors)
            {
                errors.AppendLine(e.Data);
                if (errors.Length > 8000) errors.Remove(0, errors.Length - 4000); // the end says what went wrong
            }
        };
        process.Start();
        ChildProcesses.Add(process);
        try
        {
            process.PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Already finished.
        }
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try
        {
            await process.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException)
            {
            }
            throw;
        }
        lock (output)
        lock (errors)
            return (process.ExitCode, output.ToString(), errors.ToString().Trim());
    }
}

/// <summary>
/// Processes the app starts that must end with it, even when it ends by crashing: they're in a job object that Windows
/// closes (killing them) when the app's process goes.
/// </summary>
internal static class ChildProcesses
{
    private static readonly Lazy<IntPtr> Job = new(CreateJob);

    public static void Add(Process process)
    {
        try
        {
            if (Job.Value != IntPtr.Zero) AssignProcessToJobObject(Job.Value, process.Handle);
        }
        catch (InvalidOperationException)
        {
            // Already finished.
        }
    }

    private static IntPtr CreateJob()
    {
        var job = CreateJobObject(IntPtr.Zero, null);
        if (job == IntPtr.Zero) return IntPtr.Zero;
        var info = new JobObjectExtendedLimitInformation();
        info.BasicLimitInformation.LimitFlags = JobObjectLimitKillOnJobClose;
        var size = Marshal.SizeOf<JobObjectExtendedLimitInformation>();
        var pointer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(info, pointer, false);
            SetInformationJobObject(job, JobObjectExtendedLimitInformationClass, pointer, (uint)size);
        }
        finally
        {
            Marshal.FreeHGlobal(pointer);
        }
        return job; // kept open for the life of the process
    }

    private const uint JobObjectLimitKillOnJobClose = 0x2000;
    private const int JobObjectExtendedLimitInformationClass = 9;

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);

    [DllImport("kernel32.dll")]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);

    [DllImport("kernel32.dll")]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
}
