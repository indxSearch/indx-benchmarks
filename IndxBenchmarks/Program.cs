using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using IndxBenchmarkHarness;

// Several comparisons on several datasets, one after another, and one summary across them:
//
//   dotnet run -c Release --project IndxBenchmarks -- --run lucene,meilisearch --data data/esci-us,data/corpus --perf <options>
//   dotnet run -c Release --project IndxBenchmarks -- --run indx --perf --data data/esci-us     Indx alone (or indxserver)
//
// Every dataset with every comparison is one run, in that order: the comparison's own program
// (IndxVsLucene, ...; the build puts them beside this one) in a process of its own, with the other
// options as given, its output passed through. Then results/summary-<time>.md: one table per
// dataset, every system's p50 and p95 per query set, throughput at the most clients, index time
// and memory, and the report each figure came from. One comparison on one dataset runs in this
// process instead, which is how Indx alone runs.
Competition[] all =
[
    LuceneCompetition.Value, ElasticsearchCompetition.Value, MeilisearchCompetition.Value, SolrCompetition.Value,
    TypesenseCompetition.Value, Competition.IndxLibrary, Competition.IndxServer,
];
string Option(string name, string fallback) { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback; }
Competition Find(string key) => all.FirstOrDefault(c => c.Key == key)
    ?? throw new ArgumentException($"no comparison '{key}'; there are {string.Join(", ", all.Select(c => c.Key))}");

// --summarize <dataset>=<report.md>,...: the summary of reports already written, nothing run.
if (Option("--summarize", "") is { Length: > 0 } written)
{
    var from = written.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(w => w.Split('=', 2))
        .Select(w => (w[0], Find(Option("--as", "lucene")), (string?)Path.GetFullPath(w[1]), 0)).ToList();
    string text = Summary(from);
    string target = Option("--out", ResultFile.Next(Path.Combine(LocalServer.Root(), "results"), "summary"));
    File.WriteAllText(target, text);
    Console.WriteLine($"{text}\nSummary written to {target}");
    return 0;
}
if (Option("--run", "") is not { Length: > 0 } run)
{
    Console.Error.WriteLine($"--run <comparisons>: {string.Join(", ", all.Select(c => c.Key))}, comma-separated; --data <folders>, comma-separated. AGENTS.md says how to run them fairly.");
    return 2;
}
var competitions = run.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(Find).ToList();
var datasets = Option("--data", "data/corpus").Split(',', StringSplitOptions.RemoveEmptyEntries).ToList();
// The options every run shares: all but --run and --data, which the queue sets per run.
var shared = args.Where((a, i) => a is not ("--run" or "--data") && (i == 0 || args[i - 1] is not ("--run" or "--data"))).ToArray();

if (competitions.Count == 1 && datasets.Count == 1)
    return Harness.Main([.. shared, "--data", datasets[0]], competitions[0]);

string root = LocalServer.Root();
// The queue holds the machine for all its runs (RunLock), and hands the lock to each through INDX_BENCH_LOCK.
using var queueLock = shared.Contains("--perf") ? RunLock.Take(root, shared.Contains("--busy-ok")) : null;
var reports = new List<(string Dataset, Competition Competition, string? File, int Exit)>();
int index = 0, count = datasets.Count * competitions.Count;
// An Indx row that does not depend on the competitor is measured once per dataset, in the first
// comparison that has it, and left out of the later ones (--skip-indx). The typo row depends on the
// thresholds only, so Solr and Elasticsearch (both 3/6) share it. Not when the Indx rows are chosen by hand.
bool handPicked = shared.Any(a => a is "--no-default" or "--pattern" or "--variants" or "--depths" or "--strictness" or "--no-bm25f" or "--skip-indx");
handPicked |= shared.Contains("--indx-exact");
string? thresholds = Option("--indx-thresholds", "") is { Length: > 0 } t ? t : null;
foreach (var dataset in datasets)
{
    var measured = new HashSet<string>();
    foreach (var c in competitions)
    {
        index++;
        // The Indx rows this comparison makes (Harness.WithDefaults), each with what makes it the same row elsewhere.
        bool alone = c.Key is "indx" or "indxserver";
        var rows = new List<(string Row, string Same)> { ("typos", $"{c.Side}:typos:{thresholds ?? c.Thresholds}") };
        if (!shared.Contains("--no-exact") && !alone) rows.Add(("exact", $"{c.Side}:exact"));
        var skipped = handPicked ? [] : rows.Where(r => measured.Contains(r.Same)).Select(r => r.Row).ToList();
        Console.Error.WriteLine($"\n== {index} of {count}: {Path.GetFileName(dataset.TrimEnd('/'))}, {c.Name} ==");
        string own = Path.Combine(AppContext.BaseDirectory, c.Project + (OperatingSystem.IsWindows() ? ".exe" : ""));
        bool self = c.Project == "IndxBenchmarks" || !File.Exists(own);
        var info = new ProcessStartInfo(self ? Environment.ProcessPath! : own) { UseShellExecute = false, RedirectStandardOutput = true, WorkingDirectory = root };
        // Started as `dotnet IndxBenchmarks.dll`, the process is dotnet itself: the program goes first.
        if (self && Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet") info.ArgumentList.Add(typeof(Harness).Assembly.Location.Replace("IndxBenchmarkHarness.Core.dll", "IndxBenchmarks.dll"));
        if (self) { info.ArgumentList.Add("--run"); info.ArgumentList.Add(c.Key); }
        foreach (var a in shared) info.ArgumentList.Add(a);
        info.ArgumentList.Add("--data"); info.ArgumentList.Add(dataset);
        if (skipped.Count > 0)
        {
            info.ArgumentList.Add("--skip-indx"); info.ArgumentList.Add(string.Join(',', skipped));
            Console.Error.WriteLine($"   Indx's {string.Join(" and ", skipped)} row{(skipped.Count > 1 ? "s" : "")} measured earlier on this dataset: not again.");
        }
        using var child = Process.Start(info)!;
        string? file = null, line;
        // Its report on stdout, passed through; the status line on stderr goes straight to the terminal.
        while ((line = child.StandardOutput.ReadLine()) != null)
        {
            Console.WriteLine(line);
            if (line.StartsWith("Written to ", StringComparison.Ordinal)) file = line["Written to ".Length..].Trim();
        }
        child.WaitForExit();
        reports.Add((dataset, c, file, child.ExitCode));
        // A run that fails is said and the queue goes on: a missing engine should not cost the rest.
        if (child.ExitCode != 0) Console.Error.WriteLine($"   {c.Name} on {dataset} ended with exit code {child.ExitCode}; no figures from it.");
        else if (!handPicked) measured.UnionWith(rows.Select(r => r.Same));
    }
}

string summary = Summary(reports);
string summaryFile = ResultFile.Next(Path.Combine(root, "results"), "summary");
Directory.CreateDirectory(Path.GetDirectoryName(summaryFile)!);
File.WriteAllText(summaryFile, summary);
Console.WriteLine($"\n{summary}\nSummary written to {summaryFile}");
return reports.Any(r => r.Exit != 0) ? 1 : 0;

// One table per dataset from the runs' own .json, so every figure is the report's: nothing measured here.
static string Summary(List<(string Dataset, Competition Competition, string? File, int Exit)> reports)
{
    var inv = CultureInfo.InvariantCulture;
    var s = new StringBuilder();
    s.AppendLine($"# Summary, {DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC");
    s.AppendLine();
    s.AppendLine("Latency p50 (the median) / p95 / p99 and the mean in ms on one thread (p99 from one run is noisy); throughput in searches a second at the most clients the run used. " +
                 "Each comparison ran in a process of its own, Indx at the competitor's own typo thresholds; the reports linked have the setups. " +
                 "An Indx row the competitor does not change (the typo row at the same thresholds" +
                 ", exact words" +
                 ") is measured once per dataset, in the first comparison above that has it.");
    foreach (var group in reports.GroupBy(r => r.Dataset))
    {
        s.AppendLine();
        s.AppendLine($"## {Path.GetFileName(group.Key.TrimEnd('/'))}");
        s.AppendLine();
        s.AppendLine("| comparison | system | index time | memory | query set | p50 | p95 | p99 | mean | hits | /s |");
        s.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|");
        foreach (var (_, c, file, exit) in group)
        {
            string json = file is null ? "" : Path.ChangeExtension(file, ".json");
            if (exit != 0 || !File.Exists(json)) { s.AppendLine($"| {c.Name} | not measured (exit code {exit}) | | | | | | | | | |"); continue; }
            using var doc = JsonDocument.Parse(File.ReadAllText(json));
            foreach (var system in doc.RootElement.EnumerateArray())
            {
                var cost = system.GetProperty("Cost");
                string build = $"{cost.GetProperty("Seconds").GetDouble().ToString("0.0", inv)} s";
                string memory = $"{cost.GetProperty("WorkingSetMb").GetInt64().ToString("N0", inv)} MB";
                bool first = true;
                foreach (var set in system.GetProperty("Sets").EnumerateArray())
                {
                    if (set.ValueKind == JsonValueKind.Null) continue;
                    var times = set.GetProperty("Times").EnumerateArray().Select(t => t.GetDouble()).ToList();
                    double hits = set.GetProperty("Hits").EnumerateArray().Average(h => h.GetInt32());
                    var qps = set.GetProperty("Qps").EnumerateObject().Select(q => (Clients: int.Parse(q.Name, inv), Value: q.Value.GetDouble())).OrderBy(q => q.Clients).ToList();
                    string tp = qps.Count > 0 ? $"{qps[^1].Value.ToString("N0", inv)} at {qps[^1].Clients}" : "-";
                    s.AppendLine($"| {(first ? c.Name : "")} | {(first ? system.GetProperty("Name").GetString() : "")} | {(first ? build : "")} | {(first ? memory : "")} | " +
                                 $"{set.GetProperty("Name").GetString()} | {Metrics.Percentile(times, 0.5).ToString("0.00", inv)} | {Metrics.Percentile(times, 0.95).ToString("0.00", inv)} | {Metrics.Percentile(times, 0.99).ToString("0.00", inv)} | {times.Average().ToString("0.00", inv)} | " +
                                 $"{hits.ToString("0.0", inv)} | {tp} |");
                    first = false;
                }
            }
        }
    }
    s.AppendLine();
    s.AppendLine("Reports:");
    foreach (var (dataset, c, file, exit) in reports) s.AppendLine($"- {Path.GetFileName(dataset.TrimEnd('/'))}, {c.Name}: {(file is null ? $"none (exit code {exit})" : Path.GetFileName(file))}");
    return s.ToString();
}
