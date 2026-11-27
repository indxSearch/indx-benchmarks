using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace IndxBenchmarkHarness;

/// <summary>
/// What a server process holds, in MB, as macOS's footprint tool (and Activity Monitor) reports it:
/// in RAM or compressed. The resident size alone undercounts a process the system has packed away;
/// it read 193 MB of an IndxServer holding 3.9 GB (5 Nov 2026). The working set where the tool is
/// missing.
/// </summary>
public static class Footprint
{
    public static long Mb(int pid)
    {
        try
        {
            var p = Process.Start(new ProcessStartInfo("footprint", pid.ToString(CultureInfo.InvariantCulture)) { RedirectStandardOutput = true, RedirectStandardError = true })!;
            var text = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            var m = Regex.Match(text, @"Footprint:\s*([0-9.]+)\s*(KB|MB|GB)");
            if (m.Success)
            {
                double v = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                return (long)(m.Groups[2].Value switch { "GB" => v * 1024, "KB" => v / 1024, _ => v });
            }
        }
        catch (Exception) { }
        try { using var proc = Process.GetProcessById(pid); return proc.WorkingSet64 / (1024 * 1024); } catch (Exception) { return 0; }
    }
}
