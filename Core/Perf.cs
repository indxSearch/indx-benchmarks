using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;

namespace IndxBenchmarkHarness;

/// <summary>
/// A system that times its own searches, because the rig's clock would time the wrong thing: Java
/// Lucene runs in a JVM of its own, and a search sent to it over a pipe would carry the pipe. It
/// warms up, times each query and runs the throughput test inside its own process, by the same
/// rules the rig uses for the others (<see cref="Perf"/>).
/// </summary>
public interface ISelfTimed
{
    /// <summary>Per query, in the order given: milliseconds and the number of hits.</summary>
    (double[] Times, int[] Hits) Latency(IReadOnlyList<string> texts, int limit, double warmSeconds);
    double Throughput(IReadOnlyList<string> texts, int limit, int threads, double seconds);
}

/// <summary>A system whose index lives in a server process: its memory and disk are read there.</summary>
public interface IServerSystem
{
    /// <summary>The server's memory after the build (macOS footprint), in MB.</summary>
    long ServerMb();
    /// <summary>What the index takes on disk, in MB; 0 where it lives in memory only.</summary>
    long DiskMb();
}

/// <summary>One query set of a speed run. Typos: misspelt queries, which an exact-words row is not run
/// on. Typing: the last word half typed, run on systems with a typing mode (<see cref="ITyping"/>).
/// From: the queries each was made from, for the report's examples.</summary>
public sealed record PerfSet(string Name, IReadOnlyList<string> Texts, bool Typos = false, bool Typing = false, IReadOnlyList<string>? From = null);

public static class Perf
{
    /// <summary>
    /// Searches a second, <paramref name="threads"/> at once, for <paramref name="seconds"/>: every
    /// thread loops over the set from its own starting point and the searches finished are counted.
    /// The client is on the same machine, so for a server it shares the cores with it; that is said
    /// beside the numbers.
    /// </summary>
    public static double Throughput(ISystem system, IReadOnlyList<string> texts, int limit, int threads, double seconds)
    {
        if (system is ISelfTimed self) return self.Throughput(texts, limit, threads, seconds);
        long done = 0;
        var clock = Stopwatch.StartNew();
        var until = TimeSpan.FromSeconds(seconds);
        var workers = Enumerable.Range(0, threads).Select(t => new Thread(() =>
        {
            long n = 0;
            for (int i = t * (texts.Count / threads + 1); clock.Elapsed < until; i++, n++) system.Search(texts[i % texts.Count], limit);
            Interlocked.Add(ref done, n);
        }) { IsBackground = true }).ToList();
        workers.ForEach(w => w.Start());
        workers.ForEach(w => w.Join());
        return done / clock.Elapsed.TotalSeconds;
    }

    // Texts: the set's queries in the order of Times, so a slow query can be read from the report (26 Nov 2026).
    private sealed record SetSpeed(string Name, double[] Times, int[] Hits, Dictionary<int, double> Qps, IReadOnlyList<string> Texts);
    private sealed record SystemSpeed(string Name, string Setup, BuildCost Cost, long DiskMb, List<SetSpeed?> Sets);

    /// <summary>
    /// The --perf run: every system built in turn, then per query set the latency of each query on
    /// one thread after the warm-up, and the throughput at each client count. No list is judged:
    /// the hits per search are counted only to show the engines did comparable work.
    /// </summary>
    public static void Run(List<Func<ISystem>> systems, Corpus corpus, PerfSet[] sets, int limit, int warmUp,
        int[] threadCounts, double tpSeconds, string root, string label, double warmSeconds, IPerfProgress progress, bool warmEach = false)
    {
        // The whole warm-up before a system's first set: its code is then compiled and its server settled.
        // Each set after it gets the WarmUp searches and LaterWarmSeconds of its own (1 Dec 2026: the same
        // 20 s before each of six sets was a sixth of a run), unless warmEach.
        double laterWarm = warmEach ? warmSeconds : Math.Min(LaterWarmSeconds, warmSeconds);
        var results = new List<SystemSpeed>();
        var inProcess = new List<int>();
        foreach (var make in systems)
        {
            using var system = make();
            // IndxServer is a server too: its memory is read in its own process, never by building it again here.
            if (system is not IServerSystem and not IndxServerSystem) inProcess.Add(results.Count);
            progress.SystemStarted(system.Name);
            BuildCost cost;
            // The index time is a reported figure, so the build is a measured phase too: nothing drawn.
            progress.Timed("building (the index time is measured)");
            cost = system.Build(corpus);
            if (system is IndxSystem built) built.RefuseIfCapped(corpus);
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            long disk = system is IServerSystem server ? server.DiskMb() : 0;
            progress.Built(system.Name, cost, disk);
            var perSet = new List<SetSpeed?>();
            bool warmed = false;
            foreach (var set in sets)
            {
                var (name, texts) = (set.Name, set.Texts);
                // An exact-words row on misspelled queries would time an engine finding nothing; a
                // system with no typing mode would time finished words as if typed.
                if ((set.Typos && !system.ToleratesTypos) || (set.Typing && system is not ITyping)) { perSet.Add(null); progress.SetSkipped(system.Name, name); continue; }
                if (system is ITyping typing) typing.Typing = set.Typing;
                double setWarm = warmed ? laterWarm : warmSeconds;
                warmed = true;
                double[] times; int[] hits;
                if (system is ISelfTimed self) { progress.Timed($"{name}: warm-up and timing inside its own process"); (times, hits) = self.Latency(texts, limit, setWarm); }
                else
                {
                    var warm = Stopwatch.StartNew();
                    using (progress.Untimed($"{name}: warming up ({setWarm:0} s)"))
                        for (int w = 0; w < warmUp || warm.Elapsed.TotalSeconds < setWarm; w++) system.Search(texts[w % texts.Count], limit);
                    // From here to SetMeasured nothing is drawn or printed (IPerfProgress.Timed).
                    progress.Timed($"{name}: timing {texts.Count} queries");
                    times = new double[texts.Count]; hits = new int[texts.Count];
                    for (int i = 0; i < texts.Count; i++)
                    {
                        var clock = Stopwatch.StartNew();
                        hits[i] = system.Search(texts[i], limit).Length;
                        times[i] = clock.Elapsed.TotalMilliseconds;
                    }
                }
                var qps = threadCounts.ToDictionary(t => t, t => { progress.Timed($"{name}: throughput, {t} clients for {tpSeconds:0} s"); return Throughput(system, texts, limit, t, tpSeconds); });
                perSet.Add(new SetSpeed(name, times, hits, qps, texts));
                progress.SetMeasured(system.Name, name, new SetFigures(Metrics.Percentile(times, 0.5), Metrics.Percentile(times, 0.95),
                    Metrics.Percentile(times, 0.99), times.Average(), hits.Average(), qps));
            }
            results.Add(new SystemSpeed(system.Name, system.Setup, cost, disk, perSet));
        }

        // A .NET library's memory, read after another was built in this process, comes out low or
        // negative (AGENTS.md, rule 8): every in-process system but the first is built again alone, in a
        // process of its own, and its memory read there.
        foreach (int i in inProcess.Skip(1))
        {
            progress.Timed($"{results[i].Name}: memory, built again alone in a process of its own");
            if (MemoryAlone(i) is { } mb) results[i] = results[i] with { Cost = results[i].Cost with { WorkingSetMb = mb } };
        }

        var report = new System.Text.StringBuilder();
        report.AppendLine($"# {Harness.Title}: speed on {corpus.Name}");
        report.AppendLine();
        report.AppendLine(PublicData.ReportLine(corpus));
        report.AppendLine();
        report.AppendLine($"{DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC, {Environment.MachineName}, {System.Runtime.InteropServices.RuntimeInformation.OSDescription}, " +
            $"{System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}, .NET {Environment.Version}, {Environment.ProcessorCount} cores.");
        report.AppendLine($"{corpus.ProductCount:N0} records, fields {string.Join(", ", corpus.Fields.Select(f => $"{f.Name} x{f.Weight}"))}. " +
            $"{string.Join(", ", sets.Select(s => $"{s.Name} {s.Texts.Count:N0}"))} queries, {limit} results asked for. Speed only: no list is judged.");
        report.AppendLine();
        string warmText = laterWarm == warmSeconds ? $"{warmSeconds:0} seconds" : $"{warmSeconds:0} seconds before a system's first set, {laterWarm:0} before each set after it";
        report.AppendLine($"- **Latency**: each query once on one thread, wall clock, after at least {warmUp} warm-up searches and {warmText}. In process for a library " +
            "(Java Lucene timed inside its JVM), the whole HTTP round trip on localhost for a server.");
        if (threadCounts.Length > 0) report.AppendLine($"- **Throughput**: searches finished per second with N clients searching at once for {tpSeconds:0} s each, every client looping over the set. " +
            "A server's clients run on the same machine and share its cores.");
        report.AppendLine("- **Memory**: a server's footprint after the build (macOS footprint: in RAM or compressed); for a .NET library, what its build added to the footprint of a process holding it alone, read once it settles after the collections that hand freed memory back to the OS (a Java library's is its JVM's footprint).");
        report.AppendLine("- **Typing** sets: the last word half typed, as a search box sends it while a word is being typed: Indx's typing mode, the last word a prefix query in the others (Elasticsearch's match_bool_prefix). A system without such a mode is not run on them.");
        if (IndxServerSystem.StartedFresh) report.AppendLine("- **IndxServer** was started fresh for each of its rows (--server-fresh) and stopped after it: each row's memory is its own.");
        else report.AppendLine("- **IndxServer rows after the first** run in the same server: their memory includes what the dataset before had not yet given back, and is not for quoting; the first row's is.");
        report.AppendLine("- **Hits**: the mean list length, shown only so a fast row that found nothing is visible.");
        report.AppendLine("- **Exact words only** rows run on the queries as typed and nowhere else: they cannot find a misspelled word.");
        report.AppendLine();
        foreach (var r in results) report.AppendLine($"- **{r.Name}**: {r.Setup}.");
        report.AppendLine();
        report.AppendLine("## Build");
        report.AppendLine();
        report.AppendLine("| system | index time | memory | disk |");
        report.AppendLine("|---|---|---|---|");
        foreach (var r in results) report.AppendLine($"| {r.Name} | {r.Cost.Seconds:0.0} s | {r.Cost.WorkingSetMb:N0} MB | {(r.DiskMb > 0 ? $"{r.DiskMb:N0} MB" : "-")} |");
        for (int s = 0; s < sets.Length; s++)
        {
            report.AppendLine();
            report.AppendLine($"## Queries: {sets[s].Name} ({sets[s].Texts.Count:N0})");
            report.AppendLine();
            report.AppendLine("| system | p50 ms | p95 ms | p99 ms | mean ms | hits |" + string.Concat(threadCounts.Select(t => $" /s at {t} |")));
            report.AppendLine("|---|---|---|---|---|---|" + string.Concat(threadCounts.Select(_ => "---|")));
            foreach (var r in results)
            {
                var x = r.Sets[s];
                if (x == null) { report.AppendLine($"| {r.Name} | - | - | - | - | - |" + string.Concat(threadCounts.Select(_ => " - |"))); continue; }
                report.AppendLine($"| {r.Name} | {Metrics.Percentile(x.Times, 0.5):0.00} | {Metrics.Percentile(x.Times, 0.95):0.00} | {Metrics.Percentile(x.Times, 0.99):0.00} | " +
                    $"{x.Times.Average():0.00} | {x.Hits.Average():0.0} |" + string.Concat(threadCounts.Select(t => " " + x.Qps[t].ToString("N0", System.Globalization.CultureInfo.InvariantCulture) + " |")));
            }
        }
        foreach (var set in sets.Where(s => s.From != null))
        {
            report.AppendLine();
            report.AppendLine($"Examples, {set.Name}: " + string.Join(", ", set.Texts.Zip(set.From!).Take(6).Select(p => $"\"{p.Second}\" → \"{p.First}\"")) + ".");
        }

        string outDir = Path.Combine(root, "results");
        Directory.CreateDirectory(outDir);
        string file = ResultFile.Next(outDir, $"{corpus.Name.Replace(' ', '-').Replace('(', '-').Replace(")", "")}-perf{(label.Length > 0 ? "-" + label : "")}");
        File.WriteAllText(file, report.ToString());
        File.WriteAllText(Path.ChangeExtension(file, ".json"), JsonSerializer.Serialize(results));
        progress.Finished(file, report.ToString());
    }

    /// <summary>
    /// The memory of system <paramref name="index"/> of this run, built alone: this program again with
    /// the same arguments and --memory-only, which builds that one system, prints MEMORY and stops.
    /// </summary>
    private static long? MemoryAlone(int index)
    {
        var argv = Environment.GetCommandLineArgs();
        var info = new ProcessStartInfo(Environment.ProcessPath!) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet") info.ArgumentList.Add(argv[0]);
        foreach (var a in argv.Skip(1)) info.ArgumentList.Add(a);
        info.ArgumentList.Add("--memory-only"); info.ArgumentList.Add(index.ToString(System.Globalization.CultureInfo.InvariantCulture));
        using var child = Process.Start(info)!;
        child.ErrorDataReceived += (_, _) => { };
        child.BeginErrorReadLine();
        string output = child.StandardOutput.ReadToEnd();
        child.WaitForExit();
        var m = System.Text.RegularExpressions.Regex.Match(output, @"^MEMORY (-?\d+)", System.Text.RegularExpressions.RegexOptions.Multiline);
        return m.Success ? long.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : null;
    }

    /// <summary>--memory-only: one system built in this process, its memory printed, nothing timed.</summary>
    public static void MemoryOnly(ISystem system, Corpus corpus)
    {
        var cost = system.Build(corpus);
        Console.Out.WriteLine($"MEMORY {cost.WorkingSetMb}");
        Console.Out.Flush();
    }

    /// <summary>The warm-up before each set after a system's first, in seconds (the WarmUp searches too).</summary>
    public const double LaterWarmSeconds = 2;

    /// <summary>A directory's size in MB, 0 when it is not there.</summary>
    public static long DirectoryMb(string path) =>
        Directory.Exists(path) ? new DirectoryInfo(path).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length) / (1024 * 1024) : 0;
}

/// <summary>One query set's figures on one system, as the report gives them.</summary>
public sealed record SetFigures(double P50, double P95, double P99, double Mean, double Hits, IReadOnlyDictionary<int, double> Qps);

/// <summary>
/// What a speed run tells whoever is watching. The rule that matters: between <see cref="Timed"/> and
/// the next call of anything else, nothing may be printed or drawn, since the timed loop and the
/// throughput test share the machine with whatever shows them. A call to <see cref="Timed"/> returns
/// once the watcher has gone still. The untimed phases (a build, a warm-up) may tick.
/// </summary>
public interface IPerfProgress
{
    void SystemStarted(string name);
    /// <summary>A phase that is not measured: it may show a clock until disposed.</summary>
    IDisposable Untimed(string what);
    /// <summary>A measured phase starts; returns when nothing will be drawn until the next call.</summary>
    void Timed(string what);
    void Built(string name, BuildCost cost, long diskMb);
    void SetMeasured(string system, string set, SetFigures figures);
    void SetSkipped(string system, string set);
    void Finished(string file, string report);
}

/// <summary>The command line: lines on stdout, the status line on stderr (<see cref="Ticker"/>).</summary>
public sealed class ConsoleProgress : IPerfProgress
{
    public void SystemStarted(string name) => Out.WriteLine($"\n{name}:");
    public IDisposable Untimed(string what) => Ticker.Start(what);
    public void Timed(string what) => Ticker.Say(what);
    public void Built(string name, BuildCost cost, long diskMb) =>
        Out.WriteLine($"  built in {cost.Seconds:0.0} s, memory {cost.WorkingSetMb:N0} MB{(diskMb > 0 ? $", disk {diskMb:N0} MB" : "")}");
    public void SetSkipped(string system, string set) { }
    public void SetMeasured(string system, string set, SetFigures f)
    {
        Ticker.Clear();
        Out.WriteLine($"  {set}: p50 {f.P50:0.00} ms, p95 {f.P95:0.00} ms, {f.Hits:0.0} hits, " + string.Join(", ", f.Qps.Select(kv => $"{kv.Value:N0}/s at {kv.Key}")));
    }
    public void Finished(string file, string report) => Out.WriteLine($"\n{report}\nWritten to {file}");
}

/// <summary>
/// Something to look at while the rig works, on stderr so the report on stdout stays clean. Only the
/// phases that are not timed tick (a build, the warm-up): a thread that wakes every few seconds there
/// costs nothing measurable. A timed phase gets its name said once, before it starts, and is silent.
/// In a terminal the status line is rewritten in place; redirected, a line is added every 30 s.
/// </summary>
public sealed class Ticker : IDisposable
{
    private static readonly bool Live = !Console.IsErrorRedirected;
    private static readonly object Gate = new();
    private static int _width;
    private readonly string _what;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Timer _timer;
    private bool _done;

    private Ticker(string what)
    {
        _what = what;
        Show();
        var every = TimeSpan.FromSeconds(Live ? 1 : 30);
        _timer = new Timer(_ => Show(), null, every, every);
    }

    public static Ticker Start(string what) => new(what);

    /// <summary>A phase's name, once, with no clock: for the timed phases.</summary>
    public static void Say(string what) { lock (Gate) Status($"  {what} ..."); }

    /// <summary>Takes the status line away, before a result line is printed on stdout.</summary>
    public static void Clear()
    {
        lock (Gate) if (Live && _width > 0) { Console.Error.Write("\r" + new string(' ', _width) + "\r"); _width = 0; }
    }

    private static void Status(string line)
    {
        if (!Live) { Console.Error.WriteLine(line); return; }
        Console.Error.Write("\r" + line.PadRight(_width));
        _width = line.Length;
    }

    private void Show()
    {
        lock (Gate) if (!_done) Status($"  {_what} ... {_clock.Elapsed.TotalSeconds:0} s, {DateTime.Now:HH:mm:ss}");
    }

    public void Dispose()
    {
        lock (Gate) _done = true;
        _timer.Dispose();
        Clear();
    }
}

/// <summary>
/// A search server the rig starts for a run and stops after: a throwaway data folder, a port of its
/// own, and a wait until it answers. The engines live in <c>engines/</c> (git-ignored), as
/// downloaded from their projects.
/// </summary>
public sealed class LocalServer : IDisposable
{
    public Process Process { get; }
    public string DataDir { get; }
    public HttpClient Http { get; }

    public LocalServer(string file, string arguments, string dataDir, string baseUrl, Dictionary<string, string>? environment = null, Action? prepare = null)
    {
        DataDir = dataDir;
        if (Directory.Exists(dataDir)) Directory.Delete(dataDir, recursive: true);
        Directory.CreateDirectory(dataDir);
        // What the server needs in its folder before it starts (Solr's home).
        prepare?.Invoke();
        var info = new ProcessStartInfo(file, arguments) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var (k, v) in environment ?? []) info.Environment[k] = v;
        Process = Process.Start(info)!;
        var log = new System.Collections.Concurrent.ConcurrentQueue<string>();
        void Keep(string? line) { if (line == null) return; log.Enqueue(line); while (log.Count > 50) log.TryDequeue(out _); }
        Process.OutputDataReceived += (_, e) => Keep(e.Data); Process.ErrorDataReceived += (_, e) => Keep(e.Data);
        Process.BeginOutputReadLine(); Process.BeginErrorReadLine();
        Http = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromHours(2) })
            { BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/"), Timeout = TimeSpan.FromHours(1) };
        _log = log;
        Running[this] = 0;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<LocalServer, byte> Running = new();

    /// <summary>Stops every server a run started and has not stopped yet.</summary>
    public static void StopAll() { foreach (var server in Running.Keys) server.Dispose(); }

    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _log;

    /// <summary>Waits until <paramref name="path"/> answers with a success, up to two minutes.</summary>
    public void WaitFor(string path, string name)
    {
        for (var waited = Stopwatch.StartNew(); waited.Elapsed < TimeSpan.FromMinutes(2); Thread.Sleep(250))
        {
            if (Process.HasExited) break;
            try { using var r = Http.GetAsync(path).Result; if (r.IsSuccessStatusCode) return; } catch (AggregateException) { }
        }
        throw new InvalidOperationException($"{name} did not come up:\n  " + string.Join("\n  ", _log));
    }

    public static void Check(HttpResponseMessage response, string what)
    {
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"{what}: {(int)response.StatusCode} {response.Content.ReadAsStringAsync().Result}");
    }

    public JsonElement Json(HttpResponseMessage response, string what)
    {
        Check(response, what);
        using var doc = JsonDocument.Parse(response.Content.ReadAsStream());
        return doc.RootElement.Clone();
    }

    /// <summary>The memory of the process listening on the server's port: Elasticsearch's start script
    /// hands over to a JVM of its own, so the script's footprint read 25 MB (20 Nov 2026).</summary>
    public long Mb()
    {
        try
        {
            var lsof = System.Diagnostics.Process.Start(new ProcessStartInfo("lsof", $"-nP -iTCP:{Http.BaseAddress!.Port} -sTCP:LISTEN -t") { RedirectStandardOutput = true })!;
            var pids = lsof.StandardOutput.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
            lsof.WaitForExit();
            if (pids.Length > 0) return pids.Select(p => Footprint.Mb(int.Parse(p, System.Globalization.CultureInfo.InvariantCulture))).Max();
        }
        catch (Exception) { }
        return Footprint.Mb(Process.Id);
    }

    public static string Root()
    {
        string root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "IndxBenchmarks.slnx"))) root = Path.GetDirectoryName(root)!;
        return root;
    }

    public static string Engines => Path.Combine(Root(), "engines");

    public void Dispose()
    {
        if (!Running.TryRemove(this, out _)) return;
        Http.Dispose();
        if (!Process.HasExited) { Process.Kill(entireProcessTree: true); Process.WaitForExit(); }
        Process.Dispose();
        try { Directory.Delete(DataDir, recursive: true); } catch (IOException) { }
    }
}
