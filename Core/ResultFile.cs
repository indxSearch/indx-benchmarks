using System.Globalization;

namespace IndxBenchmarkHarness;

/// <summary>
/// The name of a report: results/(name)-(UTC time).md, with -2, -3 after it when the minute already has
/// one. Two comparisons on a small dataset can finish within one minute, and the second report
/// then took the first one's place, its figures shown under both names in the summary.
/// </summary>
public static class ResultFile
{
    public static string Next(string directory, string name)
    {
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, $"{name}-{DateTime.UtcNow.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture)}");
        string free = path;
        for (int n = 2; File.Exists(free + ".md") || File.Exists(free + ".json"); n++) free = $"{path}-{n}";
        return free + ".md";
    }
}
