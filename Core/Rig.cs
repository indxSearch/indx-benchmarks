using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace IndxBenchmarkHarness;

// One run of a comparison: Indx's rows and the competitor's on the same corpus, the same machine
// and the same queries. One query set per edit level: the queries as they are, then with 1, 2, 3
// letters replaced in the longest word.
//
//   dotnet run -c Release --project IndxVsX -- [--data DIR] [--fields a,b] [--records N] [--edits 0,1,2,3] [--queries N] [--limit N] [--license FILE] [--variants dense,hires,dense+hires] [--depths 100,500] [--pattern a,b] [--label 4.1.2] [--no-default] [--strictness ldd2] [--misspelled-records] [--dump] [--indx-thresholds 1/1]
//   speed only: --perf [--threads 1,4,14] [--tp-seconds 5] [--warm-seconds 20] [--min-longest 9]
//   IndxServer: --indxserver URL [--server-login FILE | --server-key KEY] [--server-team T] [--server-dataset D]
//   each comparison's own options: its README
public static class Rig
{
    /// <summary>One run, as the command line asks for it: Indx's rows and the comparison's.</summary>
    public static int Run(string[] args, IPerfProgress progress, Action<RigArgs, List<Func<ISystem>>>? competitorRows = null)
    {
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        string Option(string name, string fallback) { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback; }
        string root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "IndxBenchmarks.slnx"))) root = Path.GetDirectoryName(root)!;
        string data = Option("--data", Path.Combine(root, "data", "corpus"));
        int queryCount = int.Parse(Option("--queries", "0"));
        int limit = int.Parse(Option("--limit", "100"));
        string license = Option("--license", "");
        int[] edits = Option("--edits", "0,1,2").Split(',').Select(int.Parse).ToArray();
        // .NET runs a method as quick unoptimised code until it is hot, and the first system measured
        // paid for that with 20: its first set came out several times slower than its last (24 Oct
        // 2026). 300 searches, cycling through the set, is what IndxWorkbench's benchmark uses.
        const int WarmUp = 300;

        IndxSystem.Label = Option("--label", "");
        // Public data only, unless --private-data, and enough RAM for it (datasets.json): before the load.
        PublicData.Check(data, args, root);
        var corpus = Corpus.Load(data);
        if (Option("--fields", "") is { Length: > 0 } only) corpus = corpus.OnlyFields(only.Split(','));
        // --records N: the first N records only, the queries unchanged (a size ladder, Corpus.FirstRecords).
        if (int.Parse(Option("--records", "0"), CultureInfo.InvariantCulture) is var records and > 0) corpus = corpus.FirstRecords(records);
        var eligible = corpus.Eligible(edits.Max());
        // --min-longest N: only queries whose longest word has N letters or more, so every engine may
        // correct the edits made (Meilisearch gives two typos only from 9 letters).
        if (int.Parse(Option("--min-longest", "0")) is var minLongest and > 0)
            eligible = eligible.Where(q => q.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Max(w => w.Length) >= minLongest).ToList();
        Out.WriteLine($"{eligible.Count:N0} of {corpus.Queries.Count:N0} queries have a word long enough for {edits.Max()} edits; fields: {string.Join(", ", corpus.Fields.Select(f => $"{f.Name} x{f.Weight}"))}");
        var sets = edits.Select(e => (Name: e == 0 ? "as they are" : $"{e} edit{(e > 1 ? "s" : "")} in one word", Queries: Corpus.WithEdits(eligible, e))).ToArray();
        if (queryCount > 0) sets = sets.Select(s => (s.Name, s.Queries.Take(queryCount).ToList())).ToArray();
        // Speed runs: the queries as typed are all of them (the typo sets need a word long enough for
        // their edits, --min-longest; the queries as typed do not), unless --as-typed eligible; then,
        // unless --kinds none, the kinds of search the benchmark page shows: the last word half typed
        // (a search box while a word is typed), two words, and six words or more (26 Nov 2026).
        var perfSets = new List<PerfSet>();
        {
            static int Words(string q) => q.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
            List<string> Take(IEnumerable<string> q) => (queryCount > 0 ? q.Take(queryCount) : q).ToList();
            var typed = Take((Option("--as-typed", "all") == "eligible" ? eligible : corpus.Queries).Select(q => q.Text));
            perfSets.Add(new PerfSet("as they are", typed));
            if (Option("--kinds", "all") != "none")
            {
                var all = corpus.Queries.Select(q => q.Text).ToList();
                // The last word cut to half its letters (at least two), from queries whose last word has four or more.
                static string HalfTyped(string q) { var w = q.Split(' ', StringSplitOptions.RemoveEmptyEntries); w[^1] = w[^1][..Math.Max(2, (w[^1].Length + 1) / 2)]; return string.Join(' ', w); }
                var typing = Take(all.Where(q => q.Split(' ', StringSplitOptions.RemoveEmptyEntries) is { Length: > 0 } w && w[^1].Length >= 4).Select(HalfTyped));
                perfSets.Add(new PerfSet("as you type (the last word half typed)", typing, Typing: true));
                if (Take(all.Where(q => Words(q) == 2)) is { Count: > 0 } two) perfSets.Add(new PerfSet("two words", two));
                if (Take(all.Where(q => Words(q) >= 6)) is { Count: > 0 } longOnes) perfSets.Add(new PerfSet("six words or more", longOnes));
            }
            foreach (var s in sets.Where(s => s.Name != "as they are"))
                perfSets.Add(new PerfSet(s.Name, s.Queries.Select(q => q.Text).ToList(), Typos: true, From: (queryCount > 0 ? eligible.Take(queryCount) : eligible).Select(q => q.Text).ToList()));
        }
        // --misspelled-records: only the sets with typos, each query's typo also in a record of its own
        // (Corpus.WithMisspelledRecords). Does an engine still find the correctly spelled records?
        if (args.Contains("--misspelled-records"))
        {
            sets = sets.Where(s => s.Name != "as they are").Select(s => (s.Name + ", also in a record", s.Queries)).ToArray();
            corpus = corpus.WithMisspelledRecords(sets.Select(s => s.Queries));
        }

        // A speed run takes the machine to itself: no other run of the harness (a lock in results/),
        // and the machine near idle (refused above a load of 3 a minute, unless --busy-ok). A memory
        // child of a run holds its parent's lock.
        bool memoryOnly = Option("--memory-only", "") is { Length: > 0 };
        using var runLock = args.Contains("--perf") && !memoryOnly ? RunLock.Take(root, args.Contains("--busy-ok")) : null;

        // --skip-indx: Indx rows already measured on this dataset by an earlier comparison of the same queue,
        // which the competitor does not change (IndxBenchmarks sets it): typos, and the internal rows' names.
        var skip = Option("--skip-indx", "").Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
        // --no-default leaves out the two rows with every field by pattern, so --pattern's rows lead.
        var systems = args.Contains("--no-default") ? new List<Func<ISystem>>() : new List<Func<ISystem>> { () => new IndxSystem(license), () => new IndxSystem(license, coverage: false) };
        foreach (var v in Option("--variants", "").Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            bool dense = v.Contains("dense"), hiRes = v.Contains("hires");
            systems.Add(() => new IndxSystem(license, dense: dense, hiRes: hiRes));
            systems.Add(() => new IndxSystem(license, coverage: false, dense: dense, hiRes: hiRes));
        }
        foreach (var d in Option("--depths", "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse))
            systems.Add(() => new IndxSystem(license, depth: d));
        // Pattern matching on the named fields only, every field by its words (a source build of the dev branch).
        if (Option("--pattern", "") is { Length: > 0 } patterned)
        {
            var named = patterned.Split(',', StringSplitOptions.RemoveEmptyEntries);
            // --strictness ldd2: the same rows with every field at that strictness (a source build of dev).
            var strictness = Option("--strictness", "") is { Length: > 0 } st ? st : null;
            if (strictness != null || !skip.Contains("typos")) systems.Add(() => new IndxSystem(license, patternFields: named, strictness: strictness));
            // --indx-exact: a row at Tolerance Exact as well, beside a competitor's exact-words rows.
            if (args.Contains("--indx-exact") && strictness == null && !skip.Contains("exact")) systems.Add(() => new IndxSystem(license, patternFields: named, strictness: "exact"));
        }
        // --indxserver URL: IndxServer as a server, over HTTP like Typesense (a running server, in Release;
        // --server-key, --server-team, --server-dataset, --server-pattern; the typos from --strictness).
        if (Option("--indxserver", "") is { Length: > 0 } serverUrl)
        {
            var serverKey = Option("--server-key", Environment.GetEnvironmentVariable("INDX_SERVER_KEY") ?? "");
            // --server-login FILE: sign in with the account in a local JSON file ({email, password}, git-ignored as
            // *.local.json) and use the token, as the bench server on 5101 is set up (README, speed only).
            string loginFile = Option("--server-login", "");
            // --server-fresh: the harness starts the bench server itself before each IndxServer row and stops it
            // after (IndxServerSystem.StartFresh), so every row's memory is its own, not what the row before left.
            string? fresh = args.Contains("--server-fresh") ? IndxServerSystem.ServerFolder(root) : null;
            var serverPattern = Option("--server-pattern", "none").Split(',', StringSplitOptions.RemoveEmptyEntries).Where(f => f != "none").ToArray();
            var serverTolerance = Option("--strictness", "TwoEdits");
            string serverTeam = Option("--server-team", "bench"), serverDataset = Option("--server-dataset", $"bench-{corpus.Name}");
            var rows = new List<(string Tolerance, bool Bm25f)>();
            if (Option("--strictness", "") is { Length: > 0 } || !skip.Contains("typos")) rows.Add((serverTolerance, false));
            // As on the library side: beside the competitor's exact rows (--indx-exact).
            if (args.Contains("--indx-exact") && !skip.Contains("exact")) rows.Add(("Exact", false));
            // Signed in up front only when the server is already running; a fresh one signs in once started.
            if (rows.Count > 0 && fresh == null)
            {
                if (serverKey.Length == 0 && loginFile.Length > 0) serverKey = IndxServerSystem.Login(serverUrl, loginFile);
                if (serverKey.Length == 0) throw new InvalidOperationException("--indxserver needs --server-key, INDX_SERVER_KEY or --server-login");
            }
            if (fresh != null && serverKey.Length == 0 && loginFile.Length == 0) throw new InvalidOperationException("--server-fresh needs --server-login (the account the server is seeded with)");
            foreach (var (tolerance, bm25f) in rows)
                systems.Add(() => new IndxServerSystem(serverUrl, serverTeam, serverKey, serverDataset, serverPattern, tolerance, bm25f, fresh, loginFile));
        }
        // The competitor's rows, from the comparison being run (IndxVsLucene, IndxVsElasticsearch, ...).
        competitorRows?.Invoke(new RigArgs(args), systems);
        // --perf: speed only, no relevance: latency per query, throughput at --threads clients for
        // --tp-seconds each, index time, memory and disk. Java Lucene runs only here (it times itself).
        bool perf = args.Contains("--perf");
        // --threads none: latency only, no throughput (a machine too busy for load numbers to mean anything).
        // The default is one client and one per core: the two ends (1 Dec 2026; the curve between them cost a
        // quarter of a run). --threads curve: 1, 2, 4, 8 and the core count, as the benchmark page draws them.
        string threadOption = Option("--threads", "ends");
        int cores = Environment.ProcessorCount;
        int[] threadCounts = threadOption switch
        {
            "none" => [],
            "ends" => new[] { 1, cores }.Distinct().ToArray(),
            "curve" => new[] { 1, 2, 4, 8 }.Where(t => t < cores).Append(cores).ToArray(),
            _ => threadOption.Split(',').Select(int.Parse).ToArray(),
        };
        double tpSeconds = double.Parse(Option("--tp-seconds", "5"), CultureInfo.InvariantCulture);
        if (memoryOnly)
        {
            using var alone = systems[int.Parse(Option("--memory-only", "0"), CultureInfo.InvariantCulture)]();
            Perf.MemoryOnly(alone, corpus);
            return 0;
        }
        if (perf)
        {
            Perf.Run(systems, corpus, perfSets.ToArray(), limit, WarmUp, threadCounts, tpSeconds, root, IndxSystem.Label,
                // --warm-seconds: the least warm-up per set; a server just built is still optimising its code at 2 s.
                double.Parse(Option("--warm-seconds", "2"), CultureInfo.InvariantCulture), progress,
                // --warm-each: the whole --warm-seconds before every query set, as before 1 Dec 2026.
                warmEach: args.Contains("--warm-each"));
            return 0;
        }
        var results = new List<SystemResult>();

        foreach (var make in systems)
        {
            using var system = make();
            Out.Write($"\n{system.Name}: building ...");
            var cost = system.Build(corpus);
            if (system is IndxSystem built) built.RefuseIfCapped(corpus);
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            Out.WriteLine($" {cost.Seconds:0.0} s, footprint +{cost.WorkingSetMb:N0} MB, footprint {Footprint.Mb(Environment.ProcessId):N0} MB{(system is IndxSystem ix ? $", {ix.Describe()}" : "")}");
            if (Option("--debug", "") == "1")
            {
                int shown = 0, index = 0;
                foreach (var q in sets[0].Queries)
                {
                    index++;
                    var keys = system.Search(q.Text, 3);
                    if (q.Labels.ContainsKey(keys.FirstOrDefault(-1)) || shown++ >= 12) continue;
                    var titles = keys.Select(k => corpus.Products.FirstOrDefault(p => p.Id == k)?.Fields.Values.FirstOrDefault() ?? "?");
                    Out.WriteLine($"    MISS #{index} \"{q.Text}\" (want {string.Join(",", q.Labels.Keys)}) -> {string.Join(" | ", keys)} : {string.Join(" | ", titles)}");
                }
            }
            // --probe FILE: each line a query, searched five times as typed; prints the total, the word
            // lookup (INDX_TIMING=1) and the gen-2 collections in the search, then stops.
            if (Option("--probe", "") is { Length: > 0 } probeFile)
            {
                foreach (var text in File.ReadAllLines(probeFile).Where(l => l.Trim().Length > 0))
                    for (int r = 0; r < 5; r++)
                    {
                        int gc2 = GC.CollectionCount(2);
                        var clock = Stopwatch.StartNew();
                        var keys = system.Search(text, limit);
                        clock.Stop();
                        Out.WriteLine($"    {clock.Elapsed.TotalMilliseconds,8:0.0} ms  lookup {IndxSystem.LastLookupMs,8:0.0} ({IndxSystem.LastLookupHits:N0} docs)  gen2 +{GC.CollectionCount(2) - gc2}  {keys.Length} hits  {text}");
                    }
                return 0;
            }
            var perSet = new List<SetResult>();
            foreach (var (name, queries) in sets)
            {
                // At least WarmUp searches and at least two seconds: the first system measured still came out
                // four times slower than the same search measured last after 300 (24 Oct 2026), since .NET
                // recompiles hot methods in the background and the build has just left a heap to collect.
                var warm = Stopwatch.StartNew();
                for (int w = 0; w < WarmUp || warm.Elapsed.TotalSeconds < 2; w++) system.Search(queries[w % queries.Count].Text, limit);
                var scores = new List<QueryScore?>(queries.Count);
                var times = new List<double>(queries.Count);
                var lists = new Dictionary<string, long[]>();
                foreach (var q in queries)
                {
                    var clock = Stopwatch.StartNew();
                    var keys = system.Search(q.Text, limit);
                    clock.Stop();
                    times.Add(clock.Elapsed.TotalMilliseconds);
                    scores.Add(Metrics.Score(corpus, q, keys));
                    lists[q.Id] = keys;
                }
                perSet.Add(new SetResult(name, scores, times, lists));
                Out.WriteLine($"  {name}: nDCG@10 {scores.Where(s => s != null).Average(s => s!.Ndcg10):0.000}, p50 {Metrics.Percentile(times, 0.5):0.00} ms, p95 {Metrics.Percentile(times, 0.95):0.00} ms");
            }
            results.Add(new SystemResult(system.Name, system.Setup, cost, perSet));
        }

        // The report: one table per query set, every system against Indx with a resampled interval.
        var report = new StringBuilder();
        report.AppendLine($"# {Harness.Title} on {corpus.Name}");
        report.AppendLine();
        report.AppendLine(PublicData.ReportLine(corpus));
        report.AppendLine();
        report.AppendLine($"Fields: {string.Join(", ", corpus.Fields.Select(f => $"{f.Name} (weight {f.Weight})"))}. Edits replace a letter after the first in the query's longest word; only queries with room for the most edits are run, the same {eligible.Count:N0} at every level.");
        report.AppendLine();
        report.AppendLine($"{DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC, {Environment.MachineName}, {RuntimeInformation.OSDescription}, {RuntimeInformation.ProcessArchitecture}, .NET {Environment.Version}, {Environment.ProcessorCount} cores.");
        report.AppendLine($"{corpus.ProductCount:N0} products, {sets[0].Queries.Count:N0} queries per set, {limit} results asked for per search, at least {WarmUp} warm-up searches and two seconds per set. Latency is one search on one thread, wall clock, in process.");
        report.AppendLine();
        foreach (var r in results) report.AppendLine($"- **{r.Name}**: {r.Setup}. Indexed in {r.Cost.Seconds:0.0} s, the footprint grew by about {r.Cost.WorkingSetMb:N0} MB.");
        foreach (var (setName, _) in sets)
        {
            int index = Array.FindIndex(sets, s => s.Name == setName);
            report.AppendLine();
            report.AppendLine($"## Queries: {setName}");
            report.AppendLine();
            report.AppendLine("| system | nDCG@10 | vs Indx (95% interval) | Exact@1 | Exact@10 | p50 ms | p95 ms |");
            report.AppendLine("|---|---|---|---|---|---|---|");
            var baseline = results[0].Sets[index];
            foreach (var r in results)
            {
                var s = r.Sets[index];
                var judged = s.Scores.Select((score, i) => (score, i)).Where(x => x.score != null).ToArray();
                double ndcg = judged.Average(x => x.score!.Ndcg10);
                double exact1 = judged.Average(x => x.score!.ExactAt1 ? 1.0 : 0), exact10 = judged.Average(x => x.score!.ExactAt10 ? 1.0 : 0);
                string delta = "baseline";
                if (r != results[0])
                {
                    var (mean, low, high) = Metrics.MeanWithInterval(judged.Select(x => x.score!.Ndcg10 - baseline.Scores[x.i]!.Ndcg10).ToArray());
                    delta = $"{mean:+0.000;-0.000} ({low:+0.000;-0.000} to {high:+0.000;-0.000})";
                }
                report.AppendLine($"| {r.Name} | {ndcg:0.000} | {delta} | {exact1:P1} | {exact10:P1} | {Metrics.Percentile(s.Times, 0.5):0.00} | {Metrics.Percentile(s.Times, 0.95):0.00} |");
            }
        }
        report.AppendLine();
        report.AppendLine("A positive 'vs Indx' means the system scored higher than Indx on the same queries; an interval that spans zero means the difference was not measured.");

        if (sets.Length > 1)
        {
            var last = sets[^1].Queries.Zip(sets[0].Queries).Take(6);
            report.AppendLine();
            report.AppendLine($"Examples at {sets[^1].Name}: " + string.Join(", ", last.Select(p => $"\"{p.Second.Text}\" → \"{p.First.Text}\"")) + ".");
        }

        string outDir = Path.Combine(root, "results");
        System.IO.Directory.CreateDirectory(outDir);
        string file = ResultFile.Next(outDir, $"{corpus.Name.Replace(' ', '-').Replace('(', '-').Replace(")", "")}{(IndxSystem.Label is { Length: > 0 } lb ? "-" + lb : "")}");
        File.WriteAllText(file, report.ToString());
        // Per query, for pairing systems measured in separate runs (one Indx version per process).
        if (args.Contains("--dump"))
            File.WriteAllText(Path.ChangeExtension(file, ".json"), System.Text.Json.JsonSerializer.Serialize(results.Select(r => new
            {
                r.Name, r.Setup, r.Cost.Seconds, r.Cost.WorkingSetMb,
                Sets = r.Sets.Select(x => new { x.Name, Ndcg = x.Scores.Select(q => q?.Ndcg10), x.Times, x.Lists }),
            })));
        Out.WriteLine($"\n{report}\nWritten to {file}");
        return 0;
    }
}

sealed record SetResult(string Name, List<QueryScore?> Scores, List<double> Times, Dictionary<string, long[]> Lists);
sealed record SystemResult(string Name, string Setup, BuildCost Cost, List<SetResult> Sets);
