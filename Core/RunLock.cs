using System.Diagnostics;
using System.Globalization;

namespace IndxBenchmarkHarness;

/// <summary>
/// A speed run's hold on the machine: one run of the harness at a time (results/.run.lock, the
/// process holding it), and a machine near idle when it starts. Two sessions benchmarked at once on
/// 26 Nov 2026 and a build during a run would skew it unseen. A queue (IndxBenchmarks) takes the
/// lock once and hands it to its runs through INDX_BENCH_LOCK, which then neither take it nor read
/// the load, since the load is the run before them.
/// </summary>
public sealed class RunLock : IDisposable
{
    private const double MostLoad = 3.0;
    private readonly string _file;
    private RunLock(string file) => _file = file;

    public static RunLock? Take(string root, bool busyOk)
    {
        if (Environment.GetEnvironmentVariable("INDX_BENCH_LOCK") is { } holder && Alive(holder)) return null;
        string dir = Path.Combine(root, "results");
        Directory.CreateDirectory(dir);
        string file = Path.Combine(dir, ".run.lock");
        if (File.Exists(file) && File.ReadAllText(file).Trim() is { Length: > 0 } other && other != Environment.ProcessId.ToString(CultureInfo.InvariantCulture) && Alive(other))
            throw new RunRefused($"another benchmark run is going (process {other}, results/.run.lock). Runs take turns: wait for it, or end it.");
        if (Load() is { } load && load > MostLoad && !busyOk)
            throw new RunRefused($"the machine is busy (load {load:0.0} over the last minute, more than {MostLoad:0}): a build, a test run or another benchmark skews every figure. " +
                "Wait for it to settle, or --busy-ok to run anyway (not for quoting).");
        File.WriteAllText(file, Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        Environment.SetEnvironmentVariable("INDX_BENCH_LOCK", Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        return new RunLock(file);
    }

    public void Dispose()
    {
        try { if (File.ReadAllText(_file).Trim() == Environment.ProcessId.ToString(CultureInfo.InvariantCulture)) File.Delete(_file); } catch (IOException) { }
    }

    private static bool Alive(string pid)
    {
        if (!int.TryParse(pid, out int id)) return false;
        try { using var p = Process.GetProcessById(id); return !p.HasExited; } catch (ArgumentException) { return false; }
    }

    /// <summary>The load average over the last minute: sysctl on macOS, /proc/loadavg on Linux; null elsewhere.</summary>
    public static double? Load()
    {
        try
        {
            if (File.Exists("/proc/loadavg")) return double.Parse(File.ReadAllText("/proc/loadavg").Split(' ')[0], CultureInfo.InvariantCulture);
            var p = Process.Start(new ProcessStartInfo("sysctl", "-n vm.loadavg") { RedirectStandardOutput = true, UseShellExecute = false })!;
            string text = p.StandardOutput.ReadToEnd(); p.WaitForExit();
            return double.Parse(text.Trim('{', '}', ' ', '\n').Split(' ', StringSplitOptions.RemoveEmptyEntries)[0], CultureInfo.InvariantCulture);
        }
        catch (Exception) { return null; }
    }
}
