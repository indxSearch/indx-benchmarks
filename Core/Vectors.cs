using System.Diagnostics;
using System.Globalization;
using System.Numerics.Tensors;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace IndxBenchmarkHarness;

// Vector search, server against server (19 Dec 2026): --vectors and --hybrid.
//
//   --vectors   the ten nearest of each query vector (ESCI with vectors by default). An approximate index
//               trades time for recall, so each system is run at several search widths and compared at
//               the same recall.
//   --hybrid    text and vector in one search (WANDS with vectors by default), judged: nDCG@10 beside the time.
//
// The vectors are multilingual-e5-small's, the embedding model Elasticsearch ships, made by
// scripts/make-vectors.py and given to every engine alike.
//
// No embedding is timed: every vector, the queries' too, is made beforehand and is in the corpus folder:
//   corpus.json    name, fields (as a text corpus), "vectors": { "field": "emb", "dims": 768 }
//   vectors.f32    the records' vectors, raw 32-bit floats, in the order of vectors.ids (64-bit)
//   queries.f32    the queries' vectors
//   queries.json   hybrid only: the queries' text and judgements, in the order of queries.f32
//   products.json  the records with their vectors, a record a line; made from the raw files when missing

/// <summary>A corpus with vectors, and the true ten nearest of each query by a scan of every vector.</summary>
public sealed class VectorCorpus
{
    public const int K = 10;
    public required string Name { get; init; }
    public required string Field { get; init; }
    public required int Dims { get; init; }
    public required int Count { get; init; }
    public required string ProductsFile { get; init; }
    public required FieldWeight[] TextFields { get; init; }
    public required float[][] Queries { get; init; }
    /// <summary>Per query, the ids of its ten nearest by cosine over the whole corpus.</summary>
    public required HashSet<long>[] Truth { get; init; }
    /// <summary>The text corpus of a hybrid run (its queries and judgements); null for vectors alone.</summary>
    public Corpus? Text { get; init; }

    public static VectorCorpus Load(string directory, bool hybrid, int records)
    {
        using var description = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "corpus.json")));
        var root = description.RootElement;
        if (!root.TryGetProperty("vectors", out var v)) throw new RunRefused($"{directory} has no vectors (\"vectors\" in corpus.json): --vectors and --hybrid need a corpus with them (README, Vector search).");
        string name = root.GetProperty("name").GetString()!, field = v.GetProperty("field").GetString()!;
        int dims = v.GetProperty("dims").GetInt32();
        var ids = MemoryMarshal.Cast<byte, long>(File.ReadAllBytes(Path.Combine(directory, "vectors.ids"))).ToArray();
        int count = records > 0 ? Math.Min(records, ids.Length) : ids.Length;
        if (count < ids.Length) { ids = ids[..count]; name += $"-first-{count}"; }

        string products = Path.Combine(directory, "products.json");
        bool part = count < new FileInfo(Path.Combine(directory, "vectors.ids")).Length / 8;
        if (hybrid && part) throw new RunRefused("--records is for --vectors: a hybrid run is judged, and its judgements are of every record");
        if (!hybrid && (part || !File.Exists(products)))
        {
            if (part) products = Path.Combine(Path.GetTempPath(), $"vectors-first-{count}.json");
            WriteProducts(products, Path.Combine(directory, "vectors.f32"), ids, field, dims);
        }

        var queries = MemoryMarshal.Cast<byte, float>(File.ReadAllBytes(Path.Combine(directory, "queries.f32"))).ToArray().Chunk(dims).ToArray();
        // Unit length, which Indx asks of a query vector; by cosine it changes no order, for either engine.
        foreach (var q in queries) TensorPrimitives.Divide(q, TensorPrimitives.Norm(q), q);
        var truth = Nearest(Path.Combine(directory, "vectors.f32"), ids, queries, dims);
        Out.WriteLine($"{name}: {count:N0} vectors of {dims}, {queries.Length:N0} query vectors; the true ten nearest of each found by a scan of every vector");
        var fields = root.TryGetProperty("fields", out var f)
            ? f.EnumerateArray().Select(x => new FieldWeight(x.GetProperty("fieldName").GetString()!, x.GetProperty("weight").GetSingle())).ToArray() : [];
        var text = hybrid ? Corpus.Load(directory) : null;
        if (text != null && text.Queries.Count != queries.Length) throw new RunRefused($"{text.Queries.Count} queries and {queries.Length} query vectors in {directory}");
        return new VectorCorpus { Name = name, Field = field, Dims = dims, Count = count, ProductsFile = products, TextFields = fields, Queries = queries, Truth = truth, Text = text };
    }

    /// <summary>The records as JSON, {"id": n, "emb": [...]}, one a line: the same file for every engine.</summary>
    private static void WriteProducts(string file, string vectors, long[] ids, string field, int dims)
    {
        using (Ticker.Start("writing products.json from the vectors"))
        {
            string part = file + ".part";
            using (var input = File.OpenRead(vectors))
            using (var output = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
            {
                output.Write("[\n"u8);
                const int Block = 8192;
                var floats = new float[Block * dims];
                for (int at = 0; at < ids.Length; at += Block)
                {
                    int n = Math.Min(Block, ids.Length - at), start = at;
                    input.ReadExactly(MemoryMarshal.AsBytes(floats.AsSpan(0, n * dims)));
                    var lines = new string[n];
                    Parallel.For(0, n, i =>
                    {
                        var s = new StringBuilder(dims * 12).Append("{\"id\":").Append(ids[start + i]).Append(",\"").Append(field).Append("\":[");
                        for (int d = 0; d < dims; d++) { if (d > 0) s.Append(','); s.Append(floats[i * dims + d].ToString("R", CultureInfo.InvariantCulture)); }
                        lines[i] = s.Append(start + i < ids.Length - 1 ? "]},\n" : "]}\n").ToString();
                    });
                    foreach (var line in lines) output.Write(Encoding.ASCII.GetBytes(line));
                }
                output.Write("]\n"u8);
            }
            File.Move(part, file, overwrite: true);
        }
    }

    private static HashSet<long>[] Nearest(string file, long[] ids, float[][] queries, int dims)
    {
        using var ticking = Ticker.Start("the true nearest, by a scan of every vector");
        var best = queries.Select(_ => new PriorityQueue<long, float>()).ToArray();
        using var input = File.OpenRead(file);
        const int Block = 16_384;
        var floats = new float[Block * dims];
        for (int at = 0; at < ids.Length; at += Block)
        {
            int n = Math.Min(Block, ids.Length - at), start = at;
            input.ReadExactly(MemoryMarshal.AsBytes(floats.AsSpan(0, n * dims)));
            Parallel.For(0, n, i => { var row = floats.AsSpan(i * dims, dims); float norm = TensorPrimitives.Norm(row); if (norm > 0) TensorPrimitives.Divide(row, norm, row); });
            Parallel.For(0, queries.Length, q =>
            {
                var mine = best[q];
                for (int i = 0; i < n; i++)
                {
                    float c = TensorPrimitives.Dot(floats.AsSpan(i * dims, dims), queries[q]);
                    if (mine.Count < K) mine.Enqueue(ids[start + i], c);
                    else if (mine.TryPeek(out _, out float worst) && c > worst) mine.DequeueEnqueue(ids[start + i], c);
                }
            });
        }
        return best.Select(b => b.UnorderedItems.Select(x => x.Element).ToHashSet()).ToArray();
    }

    /// <summary>The records one at a time as JSON, as the file has them, for an engine fed in batches.</summary>
    public IEnumerable<(long Id, string Json)> Records()
    {
        foreach (var line in File.ReadLines(ProductsFile))
        {
            string json = line.Trim().TrimEnd(',');
            if (json.StartsWith('[') && json.Length > 1) json = json[1..];
            if (json.EndsWith("}]", StringComparison.Ordinal)) json = json[..^1];
            if (!json.StartsWith('{')) continue;
            int colon = json.IndexOf(':'), comma = json.IndexOf(',');
            if (!json.StartsWith("{\"id\":", StringComparison.Ordinal)) throw new InvalidOperationException("products.json: a record a line, id first");
            yield return (long.Parse(json.AsSpan(colon + 1, comma - colon - 1), CultureInfo.InvariantCulture), json);
        }
    }
}

/// <summary>One way of searching, its request for a query made before the clock starts.</summary>
public sealed record VectorMode(string Name, Func<int, (string Path, byte[] Body)> Request, int Width = 0, bool Vector = true);

/// <summary>An index ready to be searched: what it took, and whether it is the system's as loaded.</summary>
public sealed record VectorStage(string Name, double Seconds, long MemoryMb, long DiskMb, string Note = "");

/// <summary>A server with a vector index. Its stages are built as they are enumerated: each is measured
/// before the next is made (Elasticsearch as loaded, then merged to one segment).</summary>
public interface IVectorSystem : IDisposable
{
    string Name { get; }
    string Setup { get; }
    HttpClient Http { get; }
    IEnumerable<VectorStage> Build(VectorCorpus corpus, bool hybrid);
    /// <summary>The ten nearest at a search width, 0 its default.</summary>
    VectorMode Nearest(VectorCorpus corpus, int width);
    IEnumerable<VectorMode> Hybrid(VectorCorpus corpus);
    long[] Keys(JsonElement answer);
}

public static class VectorPerf
{
    private static readonly double[] Targets = [0.90, 0.95, 0.98];

    private sealed record Figures(string Mode, int Width, double Recall, double Ndcg, double[] Times, double Hits, Dictionary<int, double> Qps);
    private sealed record StageResult(string System, string Setup, VectorStage Stage, List<Figures> Figures);

    public static int Run(string[] args, List<Func<IVectorSystem>> systems)
    {
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        string Option(string name, string fallback) { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback; }
        bool hybrid = args.Contains("--hybrid");
        string root = LocalServer.Root(), data = Option("--data", Path.Combine(root, "data", hybrid ? "wands-e5" : "esci-us-e5")), label = Option("--label", "");
        PublicData.Check(data, args, root);
        using var runLock = RunLock.Take(root, args.Contains("--busy-ok"));
        var corpus = VectorCorpus.Load(data, hybrid, int.Parse(Option("--records", "0"), CultureInfo.InvariantCulture));
        int[] widths = Option("--widths", "0,10,20,50,100,200,400,800").Split(',').Select(int.Parse).ToArray();
        double warm = double.Parse(Option("--warm-seconds", "20"), CultureInfo.InvariantCulture), tp = double.Parse(Option("--tp-seconds", "5"), CultureInfo.InvariantCulture);
        int[] clients = Option("--threads", $"1,{Environment.ProcessorCount}") is "none" ? [] : Option("--threads", $"1,{Environment.ProcessorCount}").Split(',').Select(int.Parse).Distinct().ToArray();
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();

        var results = new List<StageResult>();
        foreach (var make in systems)
        {
            using var system = make();
            Out.WriteLine($"\n{system.Name}:");
            Ticker.Say("building (the index time is measured)");
            foreach (var stage in system.Build(corpus, hybrid))
            {
                Out.WriteLine($"  {stage.Name}: {stage.Seconds:0.0} s, memory {stage.MemoryMb:N0} MB, disk {stage.DiskMb:N0} MB{(stage.Note.Length > 0 ? $" ({stage.Note})" : "")}");
                var modes = hybrid ? system.Hybrid(corpus).ToList() : widths.Select(w => system.Nearest(corpus, w)).ToList();
                var figures = new List<Figures>();
                for (int m = 0; m < modes.Count; m++)
                {
                    figures.Add(Measure(system, modes[m], corpus, m == 0 ? warm : Math.Min(warm, Perf.LaterWarmSeconds), clients, tp));
                    var f = figures[^1];
                    Out.WriteLine($"    {f.Mode}: {(modes[m].Vector && !hybrid ? $"recall@10 {f.Recall:0.000}" : $"nDCG@10 {f.Ndcg:0.000}")}, p50 {P(f, .5)} ms, p95 {P(f, .95)} ms, " + string.Join(", ", f.Qps.Select(q => $"{q.Value:N0}/s at {q.Key}")));
                }
                results.Add(new StageResult(system.Name, system.Setup, stage, figures));
                Ticker.Say("the next index state, if any");
            }
        }
        string report = Report(corpus, results, hybrid, clients, warm, tp);
        string file = Path.Combine(root, "results", $"{corpus.Name}-{(hybrid ? "hybrid" : "vectors")}{(label.Length > 0 ? "-" + label : "")}-{DateTime.UtcNow:yyyyMMdd-HHmm}.md");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, report);
        File.WriteAllText(Path.ChangeExtension(file, ".json"), JsonSerializer.Serialize(results));
        Out.WriteLine($"\n{report}\nWritten to {file}");
        return 0;
    }

    private static string P(Figures f, double p) => Metrics.Percentile(f.Times, p).ToString("0.00", CultureInfo.InvariantCulture);

    private static long[] Search(IVectorSystem system, (string Path, byte[] Body) request)
    {
        using var content = new ByteArrayContent(request.Body);
        content.Headers.ContentType = new("application/json");
        using var response = system.Http.PostAsync(request.Path, content).Result;
        LocalServer.Check(response, "search");
        using var doc = JsonDocument.Parse(response.Content.ReadAsStream());
        return system.Keys(doc.RootElement);
    }

    private static Figures Measure(IVectorSystem system, VectorMode mode, VectorCorpus corpus, double warmSeconds, int[] clients, double tpSeconds)
    {
        int n = corpus.Queries.Length;
        // The request bodies are made here, outside the clock: turning a vector into JSON is the client's work.
        var requests = Enumerable.Range(0, n).Select(mode.Request).ToArray();
        var warm = Stopwatch.StartNew();
        using (Ticker.Start($"{mode.Name}: warming up"))
            for (int w = 0; w < 300 || warm.Elapsed.TotalSeconds < warmSeconds; w++) Search(system, requests[w % n]);
        Ticker.Say($"{mode.Name}: timing");
        var times = new double[n]; var lists = new long[n][];
        for (int i = 0; i < n; i++)
        {
            long t = Stopwatch.GetTimestamp();
            lists[i] = Search(system, requests[i]);
            times[i] = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
        }
        var qps = clients.ToDictionary(c => c, c =>
        {
            long done = 0;
            var clock = Stopwatch.StartNew();
            var threads = Enumerable.Range(0, c).Select(t => new Thread(() =>
            {
                long mine = 0;
                for (int i = t * (n / c + 1); clock.Elapsed.TotalSeconds < tpSeconds; i++, mine++) Search(system, requests[i % n]);
                Interlocked.Add(ref done, mine);
            }) { IsBackground = true }).ToList();
            threads.ForEach(t => t.Start()); threads.ForEach(t => t.Join());
            return done / clock.Elapsed.TotalSeconds;
        });
        double recall = lists.Select((l, i) => l.Take(VectorCorpus.K).Count(corpus.Truth[i].Contains) / (double)VectorCorpus.K).Average();
        double ndcg = corpus.Text is { } text ? lists.Select((l, i) => Metrics.Score(text, text.Queries[i], l)?.Ndcg10).Where(x => x != null).Average() ?? 0 : 0;
        return new Figures(mode.Name, mode.Width, recall, ndcg, times, lists.Average(l => l.Length), qps);
    }

    private static string Report(VectorCorpus corpus, List<StageResult> results, bool hybrid, int[] clients, double warm, double tp)
    {
        var s = new StringBuilder();
        string Load(Figures f) => string.Concat(clients.Select(c => $" {f.Qps[c].ToString("N0", CultureInfo.InvariantCulture)} |"));
        string head = string.Concat(clients.Select(c => $" /s at {c} |")), rule = string.Concat(clients.Select(_ => "---|"));
        string Row(StageResult r) => $"{r.System}{(results.Count(x => x.System == r.System) > 1 ? $", {r.Stage.Name}" : "")}";
        s.AppendLine($"# {Harness.Title}: {(hybrid ? "hybrid search" : "vector search")} on {corpus.Name}").AppendLine();
        s.AppendLine(corpus.Text is { } t ? PublicData.ReportLine(t) : PublicData.DataLine(corpus.Name)).AppendLine();
        s.AppendLine($"{DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC, {Environment.MachineName}, {RuntimeInformation.OSDescription}, {RuntimeInformation.ProcessArchitecture}, .NET {Environment.Version}, {Environment.ProcessorCount} cores.");
        s.AppendLine($"{corpus.Count:N0} records with a vector of {corpus.Dims} numbers, {corpus.Queries.Length:N0} queries, the ten best asked for. No embedding is timed: every vector was made beforehand.").AppendLine();
        s.AppendLine($"- **Latency**: each query once on one thread, the whole HTTP round trip on localhost, after {warm:0} s of warm-up before a system's first row and {Math.Min(warm, Perf.LaterWarmSeconds):0} before each later one. The request's JSON is made before the clock starts.");
        if (clients.Length > 0) s.AppendLine($"- **Throughput**: searches a second with N clients at once for {tp:0} s, on the same machine as the server and sharing its cores.");
        s.AppendLine("- **Memory**: the server's footprint (macOS footprint). Elasticsearch also reads its index through the file system's cache, which is not in it; Indx searches from its own memory.");
        if (!hybrid) s.AppendLine("- **Recall@10**: the share of the true ten nearest found; the truth is a scan of every vector by cosine, made by this harness. **Width**: how many candidates the search keeps in view (Indx's searchWidth, Elasticsearch's num_candidates); the two are not the same work, so compare at the same recall, not the same width.");
        else s.AppendLine("- **nDCG@10** against the dataset's own judgements.");
        s.AppendLine();
        foreach (var g in results.GroupBy(r => r.System)) s.AppendLine($"- **{g.Key}**: {g.First().Setup}.");
        s.AppendLine().AppendLine("## Build").AppendLine().AppendLine("| system | index time | memory | disk |").AppendLine("|---|---|---|---|");
        foreach (var r in results) s.AppendLine($"| {Row(r)} | {r.Stage.Seconds:N0} s | {r.Stage.MemoryMb:N0} MB | {(r.Stage.DiskMb > 0 ? $"{r.Stage.DiskMb:N0} MB" : "-")} |{(r.Stage.Note.Length > 0 ? $" {r.Stage.Note}" : "")}");
        if (!hybrid)
        {
            s.AppendLine().AppendLine("## At the same recall").AppendLine().AppendLine("The narrowest width measured that reaches the recall; its own recall is beside it.");
            foreach (double target in Targets)
            {
                s.AppendLine().AppendLine($"### Recall@10 of {target:0.00} or more").AppendLine().AppendLine($"| system | width | recall | p50 ms | p95 ms |{head}").AppendLine($"|---|---|---|---|---|{rule}");
                foreach (var r in results)
                {
                    var f = r.Figures.Where(x => x.Width > 0 && x.Recall >= target).OrderBy(x => x.Width).FirstOrDefault();
                    s.AppendLine(f == null ? $"| {Row(r)} | not reached (best {r.Figures.Max(x => x.Recall):0.000}) | | | |{string.Concat(clients.Select(_ => " |"))}"
                        : $"| {Row(r)} | {f.Width} | {f.Recall:0.000} | {P(f, .5)} | {P(f, .95)} |{Load(f)}");
                }
            }
        }
        s.AppendLine().AppendLine(hybrid ? "## Searches" : "## Every width").AppendLine().AppendLine($"| system | {(hybrid ? "search | nDCG@10" : "width | recall@10")} | p50 ms | p95 ms | p99 ms | rows |{head}").AppendLine($"|---|---|---|---|---|---|---|{rule}");
        foreach (var r in results) foreach (var f in r.Figures)
            s.AppendLine($"| {Row(r)} | {f.Mode} | {(hybrid ? f.Ndcg : f.Recall):0.000} | {P(f, .5)} | {P(f, .95)} | {P(f, .99)} | {f.Hits:0.0} |{Load(f)}");
        return s.ToString();
    }
}
