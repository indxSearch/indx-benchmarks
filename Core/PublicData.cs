using System.Text.Json;

namespace IndxBenchmarkHarness;

/// <summary>
/// Only publicly available data is measured (26 Nov 2026): a corpus must be listed in
/// datasets.json at the repository root, with its source and licence. Anything else, a customer's
/// catalogue or data whose terms do not allow it, runs only with --private-data, and its report says
/// in its first lines that it is not for publishing.
/// </summary>
public static class PublicData
{
    /// <summary>The listing of the corpus being run, or null for a private run.</summary>
    public static Listing? Current { get; private set; }

    public sealed record Listing(string Name, string Title, string Licence, string Source, string Script, int RamGb);

    /// <summary>Set when the run went ahead below the dataset's RAM (--below-ram): said in the report.</summary>
    public static string? BelowRam { get; private set; }

    /// <summary>The machine's physical memory in GB, as .NET reads it (container limits included).</summary>
    public static double MachineGb => GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024.0 * 1024 * 1024);

    /// <summary>Refuses a corpus not listed, unless --private-data; then the report is marked.</summary>
    /// <summary>Read before the corpus is loaded (a large one takes minutes): its name is in corpus.json.</summary>
    public static void Check(string dataDirectory, string[] args, string root)
    {
        string corpusFile = Path.Combine(dataDirectory, "corpus.json");
        if (!File.Exists(corpusFile)) throw new RunRefused($"{dataDirectory} holds no corpus.json: not a corpus (README, Data).");
        using var description = JsonDocument.Parse(File.ReadAllText(corpusFile));
        var corpus = new { Name = description.RootElement.GetProperty("name").GetString()! };
        var listed = Read(root).FirstOrDefault(d => d.Name == corpus.Name);
        Current = listed;
        BelowRam = null;
        if (listed != null)
        {
            // Below the memory the dataset needs a run swaps, and measures the disk, not the engine.
            if (Math.Round(MachineGb) >= listed.RamGb) return;
            string what = $"{corpus.Name} needs {listed.RamGb} GB of RAM for a fair run, and this machine has {MachineGb:0} GB";
            if (!args.Contains("--below-ram"))
                throw new RunRefused($"{what}: the engines would swap, and the figures would measure the disk. " +
                    $"Use a smaller dataset ({string.Join(", ", Read(root).Where(d => d.RamGb <= Math.Round(MachineGb)).Select(d => d.Name))}) or a larger machine. " +
                    "--below-ram runs it anyway, its report marked.");
            BelowRam = what;
            Out.WriteLine(what + ": run anyway (--below-ram), the report is marked.");
            return;
        }
        if (args.Contains("--private-data"))
        {
            Out.WriteLine($"{corpus.Name} is not a public dataset (datasets.json): the report is marked not for publishing.");
            return;
        }
        throw new RunRefused($"'{corpus.Name}' is not one of the publicly available datasets in datasets.json ({string.Join(", ", Read(root).Select(d => d.Name))}). " +
            "Benchmarks are run on public data. To measure it for yourself anyway, pass --private-data; its report is marked not for publishing.");
    }

    /// <summary>The report's line about the data: its source and licence, or that it is private.</summary>
    public static string ReportLine(Corpus corpus) => DataLine(corpus.Name);
    public static string DataLine(string name) => (Current is { } d
        ? $"Data: {d.Title} ({d.Source}, licence {d.Licence}), made into a corpus by {d.Script}. Needs {d.RamGb} GB of RAM; this machine has {MachineGb:0} GB."
        : $"**Private data ({name}): not a public dataset, not for publishing.**")
        + (BelowRam is { } below ? $"\n\n**Below the RAM it needs ({below}): it may have swapped; not for publishing.**" : "");

    private static List<Listing> Read(string root)
    {
        string file = Path.Combine(root, "datasets.json");
        if (!File.Exists(file)) throw new RunRefused("datasets.json is missing from the repository root: it lists the public datasets the harness runs on.");
        using var doc = JsonDocument.Parse(File.ReadAllText(file));
        return doc.RootElement.GetProperty("datasets").EnumerateArray().Select(d => new Listing(
            d.GetProperty("name").GetString()!, d.GetProperty("title").GetString()!, d.GetProperty("licence").GetString()!,
            d.GetProperty("source").GetString()!, d.GetProperty("script").GetString()!,
            d.TryGetProperty("ramGb", out var ram) ? ram.GetInt32() : 0)).ToList();
    }
}
