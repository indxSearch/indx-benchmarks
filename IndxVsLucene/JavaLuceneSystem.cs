using System.Diagnostics;
using System.Globalization;

namespace IndxBenchmarkHarness;

/// <summary>
/// Java Lucene 10, the Lucene that Elasticsearch and Solr are built on, beside Lucene.NET's 4.8.
/// It cannot run in this process, so java/LuceneBench.java runs in a JVM of its own (the JDK that
/// ships with Elasticsearch, Lucene 10 needs Java 21) and times itself there: the setup is the
/// Lucene.NET one (<see cref="LuceneSystem"/>), the warm-up and throughput rules the rig's. The
/// catalogue reaches it as a TSV and every query set as a file. Heap up to 8 GB, as the index is
/// held in it (ByteBuffersDirectory); no fixed minimum, which made the memory read as the whole 8 GB.
/// </summary>
public sealed class JavaLuceneSystem(bool fuzzy, bool allWords = false, bool autoEdits = true) : ISystem, ISelfTimed, IServerSystem, ITyping
{
    /// <summary>The last word a PrefixQuery in the JVM (TYPING), the others as always.</summary>
    public bool Typing { set => Ask($"TYPING\t{(value ? 1 : 0)}", "OK"); }
    public bool ToleratesTypos => fuzzy;
    private Process? _jvm;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"java-lucene-{Environment.ProcessId}-{fuzzy}");
    private int _sets;

    public string Name => (fuzzy ? "Java Lucene fuzzy" : "Java Lucene, exact words only") + (allWords ? ", every word required" : "");
    public string Setup => $"Lucene {Version} on Java {_javaVersion}, heap up to 8 GB, " + (fuzzy ? "StandardAnalyzer" : "StandardAnalyzer's tokenizer and lower case, and ASCIIFoldingFilter") + ", BM25Similarity, ByteBuffersDirectory merged to one segment, every field stored as well as indexed, " +
        (fuzzy ? (autoEdits ? "a FuzzyQuery with Elasticsearch's AUTO edits (a TermQuery up to two letters, one edit up to five, two from six)" : "a FuzzyQuery (two edits)") : "a TermQuery") + " per term and field boosted by the corpus weights, " + (allWords ? "every term required (MUST)" : "OR between terms") + "; timed inside the JVM";

    private static string Jars => Path.Combine(LocalServer.Engines, "lucene");
    private static string Version => Path.GetFileNameWithoutExtension(Directory.GetFiles(Jars, "lucene-core-*.jar").Single())["lucene-core-".Length..];
    private static string Java => Path.Combine(Directory.GetDirectories(LocalServer.Engines, "elasticsearch-*").Single(), "jdk.app", "Contents", "Home", "bin", "java");
    private string _javaVersion = "?";

    public BuildCost Build(Corpus corpus)
    {
        Directory.CreateDirectory(_dir);
        string tsv = Path.Combine(_dir, "products.tsv");
        using (var w = new StreamWriter(tsv))
            foreach (var p in corpus.EnumerateProducts())
                w.WriteLine(p.Id.ToString(CultureInfo.InvariantCulture) + "\t" + string.Join('\t', corpus.Fields.Select(f => Clean(p.Fields.GetValueOrDefault(f.Name, "")))));
        _jvm = Process.Start(new ProcessStartInfo(Java, $"-Xmx8g -cp \"{Jars}/*\" \"{Path.Combine(LocalServer.Root(), "IndxVsLucene", "java", "LuceneBench.java")}\"")
            { RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false })!;
        var answer = Ask($"BUILD\t{tsv}\t{(!fuzzy ? "0" : autoEdits ? "A" : "1")}\t" + string.Join(',', corpus.Fields.Select(f => $"{f.Name}:{f.Weight.ToString(CultureInfo.InvariantCulture)}")) + $"\t{(allWords ? 1 : 0)}\t{(fuzzy ? 0 : 1)}", "BUILT");
        var parts = answer.Split(' ');
        _javaVersion = parts[3];
        if (long.Parse(parts[2], CultureInfo.InvariantCulture) != corpus.ProductCount) Out.Write($" ({parts[2]} documents of {corpus.ProductCount:N0})");
        return new BuildCost(double.Parse(parts[1], CultureInfo.InvariantCulture), ServerMb());
    }

    private static string Clean(string s) => s.Replace('\t', ' ').Replace('\n', ' ').Replace('\r', ' ');

    private string Write(IReadOnlyList<string> texts)
    {
        string file = Path.Combine(_dir, $"queries-{_sets++}.txt");
        File.WriteAllLines(file, texts.Select(Clean));
        return file;
    }

    public (double[] Times, int[] Hits) Latency(IReadOnlyList<string> texts, int limit, double warmSeconds)
    {
        var answer = Ask($"LATENCY\t{Write(texts)}\t{limit}\t{warmSeconds.ToString(CultureInfo.InvariantCulture)}", "TIMES");
        var halves = answer["TIMES ".Length..].Split(";HITS ");
        return (halves[0].Split(',').Select(t => double.Parse(t, CultureInfo.InvariantCulture)).ToArray(),
                halves[1].Split(',').Select(h => int.Parse(h, CultureInfo.InvariantCulture)).ToArray());
    }

    public double Throughput(IReadOnlyList<string> texts, int limit, int threads, double seconds) =>
        double.Parse(Ask($"THROUGHPUT\t{Write(texts)}\t{limit}\t{threads}\t{seconds.ToString(CultureInfo.InvariantCulture)}", "QPS")[4..], CultureInfo.InvariantCulture);

    public long[] Search(string text, int limit) => throw new NotSupportedException("Java Lucene times itself (ISelfTimed)");

    private string Ask(string command, string expect)
    {
        _jvm!.StandardInput.WriteLine(command);
        _jvm.StandardInput.Flush();
        string? line = _jvm.StandardOutput.ReadLine();
        if (line == null || !line.StartsWith(expect, StringComparison.Ordinal)) throw new InvalidOperationException($"Java Lucene: {line ?? "exited"}");
        return line;
    }

    public long ServerMb() => _jvm == null ? 0 : Footprint.Mb(_jvm.Id);
    public long DiskMb() => 0;

    public void Dispose()
    {
        if (_jvm is { HasExited: false })
        {
            try { _jvm.StandardInput.WriteLine("QUIT"); _jvm.StandardInput.Flush(); } catch (IOException) { }
            if (!_jvm.WaitForExit(5000)) _jvm.Kill(entireProcessTree: true);
        }
        _jvm?.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }
}
