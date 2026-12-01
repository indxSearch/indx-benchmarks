using System.Diagnostics;
using Indx.Api;

namespace IndxBenchmarkHarness;

public sealed record BuildCost(double Seconds, long WorkingSetMb);

/// <summary>A search system under test: built once from the corpus, then asked for keys in rank order.</summary>
public interface ISystem : IDisposable
{
    string Name { get; }
    /// <summary>What a reader needs to know to reproduce the setup, in one line.</summary>
    string Setup { get; }
    /// <summary>False for an "exact words only" row: it cannot find a misspelled word, so the speed
    /// runs measure it on the queries as typed and leave the typo sets out (20 Nov 2026).</summary>
    bool ToleratesTypos => true;
    BuildCost Build(Corpus corpus);
    long[] Search(string text, int limit);
}

/// <summary>A system that can search as a search box does while a word is typed: the last word as
/// the start of a word (Indx's typing mode; a prefix query in Lucene, Elasticsearch's
/// match_bool_prefix). Set before each query set; a system without it does not run the typing sets.</summary>
public interface ITyping
{
    bool Typing { set; }
}

public static class Cost
{
    /// <summary>Index time, and what the build added to the process's footprint (in RAM or compressed,
    /// the reading the JVM and the servers get). A delta, because the systems are built one after
    /// another in one process. Before and after, the aggressive collection, which hands freed memory
    /// back to the OS: with a plain one the runtime kept what the system before had freed, the next
    /// grew into it, and Lucene.NET's reading after Indx's was -246 MB on MusicBrainz 5M (26 Nov 2026).</summary>
    public static BuildCost Measure(Action build)
    {
        long before = Settled();
        var clock = Stopwatch.StartNew();
        build();
        clock.Stop();
        return new BuildCost(clock.Elapsed.TotalSeconds, Settled() - before);
    }

    // Until two readings in a row agree within 16 MB (at most ten, half a second apart): memory the
    // system before let go of is not always back with the OS at the first reading (finalizers, the
    // allocator's own lag), and what came back during the next build read as a negative growth (Indx's
    // BM25F row after Indx, -52 MB on MusicBrainz 1M, 26 Nov 2026).
    private static long Settled()
    {
        long last = long.MinValue;
        for (int i = 0; i < 10; i++)
        {
            GC.Collect(); GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            long now = Footprint.Mb(Environment.ProcessId);
            if (Math.Abs(now - last) <= 16) return now;
            last = now;
            Thread.Sleep(500);
        }
        return last;
    }
}

/// <summary>
/// Indx as the NuGet package ships it: the default configuration, the corpus's fields searchable
/// with the corpus's weights, a plain text query with everything else at its default. The second
/// mode turns off Coverage, the stage that judges which matches are whole enough to show and cuts
/// the list there: one flag on the query, and the one lever a reader of the result should know
/// about, since on this catalogue it decides the outcome.
/// </summary>
public sealed partial class IndxSystem(string licenseFile, bool coverage = true, bool dense = false, bool hiRes = false, int? depth = null, string[]? patternFields = null, string? strictness = null) : ISystem, ITyping
{
    private SearchEngine? _engine;
    /// <summary>The last word as it is being typed (Match.CursorAt left at the end), for the typing sets.</summary>
    public bool Typing { private get; set; }
    /// <summary>The version the rows are named by (--label), since each version runs in its own process.</summary>
    public static string Label { get; set; } = "";
#if INDX_V6
    // 6.0: the Coverage switch is the reranker (BM25F alone is Bm25f mode, not reranked) and the
    // depth is the candidate bound.
    public string Name => "Indx" + (Label.Length > 0 ? " " + Label : "") + (patternFields is { } p ? $", pattern on {string.Join("+", p)}" : "") + $", {Tolerance}" + (coverage ? "" : ", BM25F alone") + (depth is { } d ? $", {d} candidates" : "");
    public static string Version => typeof(SearchEngine).Assembly.GetName().Version?.ToString(3) ?? "?";
    /// <summary>Every field's typos: two unless --strictness names another, what Lucene's
    /// FuzzyQuery allows and what the 31 Oct runs used (Ldd2). A field's own default in 6.0 is one.</summary>
    private Tolerance Tolerance => strictness == null ? Tolerance.TwoEdits
        : strictness.ToLowerInvariant() switch { "ldd0" or "exact" => Tolerance.Exact, "ldd1" or "oneedit" => Tolerance.OneEdit, _ => Tolerance.TwoEdits };
    /// <summary>At Exact it finds no misspelled word, so it runs on the queries as typed alone, as
    /// the other engines' exact rows do.
    /// Mode Bm25f without patterns is an exact search too: only the word lookup has edits.</summary>
    public bool ToleratesTypos => Tolerance != Tolerance.Exact && (coverage || patternFields == null || patternFields.Any(f => f != "none"));
    public string Setup => $"Indx {Version} {IndxBuildName}, ConfigurationParameters.Default, every field matched by its words at Tolerance {Tolerance}" +
        (patternFields is { } pf ? $", by pattern as well on {string.Join(", ", pf)}" : ", and by pattern") + ", the corpus weights, new Query(text, limit) with the text finished (Match.CursorAt 0; in the typing sets the last word open, as typed)" +
        (coverage ? (AsLucene ? (ExactMode != null ? ", Mode Exact and Ranking.Rerank off, words from one letter (TokenizerSetup minimumWordSize 1)" : ", EditDistance, Candidates.Fallback, Ranking.Rerank and Match.JoinedWords off, CompoundSetup(Compounds: false) and words from one letter (TokenizerSetup minimumWordSize 1)") + ": every word required, whole, in BM25F's order, as Lucene's exact row" : ", EditDistance reranked") : ", Mode Bm25f and Ranking.Rerank off") + (depth is { } dd ? $", Candidates.MaxCandidates {dd}" : ", the default candidate bound") + EnvSwitches;
    /// <summary>The exact row does Lucene's job (30 Nov 2026): no fallback, since an AND search gives an
    /// empty list when no record has every word, and no reranking, since Lucene ranks by BM25 alone.
    /// With them on, Indx answers more queries and reranks, and the rows are not like for like.
    /// The same day, comparing the lists query by query on WANDS: Indx still found more, through its word
    /// links ("table" in "comfortable"), joined words ("fire pit" in "firepit") and by leaving out one-letter
    /// words ("4"); those go too, so both return the same records. (Lucene's exact row folds accents, as Indx does.)
    /// INDX_EXACT_AS_SHIPPED=1 keeps all of it as shipped, to measure what it costs.</summary>
    private bool AsLucene => Tolerance == Tolerance.Exact && Environment.GetEnvironmentVariable("INDX_EXACT_AS_SHIPPED") != "1";
    /// <summary>The INDX_* switches this run was given, so a result file says what was measured.</summary>
    private static string EnvSwitches
    {
        get
        {
            var set = new[] { "INDX_REST", "INDX_FILL_MOST_WORDS", "INDX_FILL_REACH", "INDX_NO_FALLBACK", "INDX_NO_RERANK",
                "INDX_ONE_EDIT_FROM", "INDX_TWO_EDITS_FROM", "INDX_TRAILING_SPACE", "INDX_OPEN_LAST_WORD", "INDX_EXACT_AS_SHIPPED" }
                .Where(n => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(n)))
                .Select(n => $"{n}={Environment.GetEnvironmentVariable(n)}").ToArray();
            return set.Length == 0 ? "" : $"; switches {string.Join(", ", set)}";
        }
    }
#else
    public string Name => "Indx" + (Label.Length > 0 ? " " + Label : "") + (dense ? " dense" : "") + (hiRes ? " hi-res" : "") + (patternFields is { } p ? $", pattern on {string.Join("+", p)}" : "") + (strictness is { } st ? $", {st}" : "") + (coverage ? "" : ", coverage off") + (depth is { } d ? $", depth {d}" : "");
    public static string Version => typeof(SearchEngine).Assembly.GetName().Version?.ToString(3) ?? "?";
    public string Setup => $"IndxSearchLib {Version}, " + (dense ? "ConfigurationParameters(IndexerSetup.Dense) (2- and 3-grams)" : "ConfigurationParameters.Default") + FieldSetup + (hiRes ? " and HighResolution" : "") + ", new Query(text, limit)" + (coverage ? "" : " with EnableCoverage = false") + (depth is { } dd ? $" and CoverageDepth = {dd}" : $", CoverageDepth {new Indx.Api.Query().CoverageDepth} (the default)");
#endif

#if INDX_V4
    // 4.x: no IndexerSetup, no TrySetFieldConfiguration; fields are set on the engine after Init,
    // a float weight through WeightAsFloat. Default configuration (400) and default query.
    public BuildCost Build(Corpus corpus) => Cost.Measure(() =>
    {
        if (dense || hiRes || patternFields != null) throw new InvalidOperationException("IndxSearchLib 4 has the default setup only here");
        var engine = new SearchEngine(licenseFile);
        RefuseIfCapped(engine.Status.LicenseInfo, corpus);
        Step(corpus, m => engine.Init(File.OpenRead(corpus.ProductsFile), "id", m));
        foreach (var f in corpus.Fields)
        {
            var field = engine.GetField(f.Name) ?? throw new InvalidOperationException($"No field {f.Name}");
            field.Searchable = true;
            field.WeightAsFloat = f.Weight;
        }
        Step(corpus, m => engine.Load(File.OpenRead(corpus.ProductsFile), m));
        Step(corpus, engine.Index);
        _engine = engine;
    });

    private string FieldSetup => ", fields searchable with the corpus weights (WeightAsFloat)";

    public string Describe() => $"{_engine!.Status.DocumentCount:N0} documents, {_engine.Status.SystemState}, licence: " + string.Join(", ", _engine.Status.LicenseInfo?.GetType().GetProperties().Select(p => $"{p.Name} {p.GetValue(_engine.Status.LicenseInfo)}") ?? []);
#else
    // Looked up rather than named: 5.0.5 publishes IndexerSetup.Dense, the dev branch does not.
    private static IndexerSetup DenseSetup => typeof(IndexerSetup).GetProperty("Dense")?.GetValue(null) as IndexerSetup
        ?? throw new InvalidOperationException($"IndexerSetup.Dense is not in IndxSearchLib {Version}");

    public BuildCost Build(Corpus corpus) => Cost.Measure(() =>
    {
#if INDX_V6
        var engine = new SearchEngine(null, null, Configuration, licenseFile);
#else
        var engine = dense ? new SearchEngine(null, null, new ConfigurationParameters(DenseSetup), licenseFile) : new SearchEngine(licenseFile);
#endif
        RefuseIfCapped(engine.Status.LicenseInfo, corpus);
        Step(corpus, m => engine.Init(File.OpenRead(corpus.ProductsFile), "id", m));
        var fields = corpus.Fields.Select(f => Field(f.Name, f.Weight)).ToArray();
        if (!engine.TrySetFieldConfiguration(fields, out var error)) throw new InvalidOperationException(error);
        Step(corpus, m => engine.Load(File.OpenRead(corpus.ProductsFile), m));
        Step(corpus, engine.Index);
        _engine = engine;
    });

    public string Describe()
    {
        var st = _engine!.Status;
        return $"{st.DocumentCount:N0} documents, {st.SystemState}, licence: found {st.LicenseInfo?.LicenseFileFound}, valid {st.LicenseInfo?.ValidLicense}, type {st.LicenseInfo?.Type}, limit {st.LicenseInfo?.DocumentLimit:N0}, exceeded {st.LicenseInfo?.DocumentLimitExceeded}, expires {st.LicenseInfo?.ExpirationDate:yyyy-MM-dd}, truncated {st.IndexedTextTruncated}";
    }

#if INDX_V6
    private string FieldSetup => "";

    /// <summary>The exact row's index: no word links, and words from one letter, as Lucene indexes and requires them.</summary>
    private ConfigurationParameters Configuration => !AsLucene ? ConfigurationParameters.Default
        : ExactMode != null ? ConfigurationParameters.Default.With(tokenizerSetup: new TokenizerSetup(TokenizerSetup.Default.Delimiters, minimumWordSize: 1))
        : ConfigurationParameters.Default.With(tokenizerSetup: new TokenizerSetup(TokenizerSetup.Default.Delimiters, minimumWordSize: 1), compoundSetup: new CompoundSetup(Compounds: false));
    /// <summary>SearchMode.Exact where the build has it (6.0.0-rc3 on; looked up by name, so an older build still compiles).</summary>
    private static SearchMode? ExactMode => Enum.TryParse<SearchMode>("Exact", out var m) ? m : null;

    private FieldProxy Field(string name, float weight)
    {
        if (hiRes || dense) throw new InvalidOperationException("dense and hi-res are not 6.0 setups here");
        return new FieldProxy
        {
            FieldName = name, WordMatching = true, PatternMatching = patternFields == null || patternFields.Contains(name), Weight = weight,
            Tolerance = Tolerance,
        };
    }
#elif INDX_SOURCE
    // The dev branch since 28 Oct 2026: a field is searched by its words, by pattern, or both, and
    // Searchable and HighResolution are gone. Every field by both is what Searchable gave in 5.1;
    // with patternFields, the named fields by both and the rest by their words alone.
    private string FieldSetup => patternFields is { } p
        ? $", every field matched by its words, by pattern as well on {string.Join(", ", p)}, with the corpus weights" + (strictness is { } st ? $", CoverageStrictness {st} on every field" : "")
        : ", every field matched by its words and by pattern, with the corpus weights";

    private FieldProxy Field(string name, float weight)
    {
        if (hiRes) throw new InvalidOperationException("HighResolution is not in this branch of Indx");
        return new FieldProxy
        {
            FieldName = name, WordMatching = true, PatternMatching = patternFields == null || patternFields.Contains(name), Weight = weight,
            // --strictness: every field's typos (Ldd0/Ldd1/Ldd2/None), which the word lookup's edits follow.
            CoverageStrictness = strictness == null ? null : Enum.Parse<CoverageStrictness>(strictness, ignoreCase: true),
        };
    }
#else
    private string FieldSetup => ", fields searchable with the corpus weights";

    private FieldProxy Field(string name, float weight)
    {
        if (patternFields != null) throw new InvalidOperationException($"IndxSearchLib {Version} has no field matched by its words alone; --pattern needs a source build");
        return new FieldProxy { FieldName = name, Searchable = true, Weight = weight, HighResolution = hiRes };
    }
#endif
#endif

    private static void Step(Corpus corpus, Action<ProcessMonitor> step)
    {
        var monitor = new ProcessMonitor();
        step(monitor);
        monitor.WaitForCompletion();
        if (!monitor.Succeeded) throw new InvalidOperationException(monitor.ErrorMessage);
    }

    public long[] Search(string text, int limit)
    {
        // INDX_CLOSED_LAST_WORD=1: a trailing space, so the last word is not an open prefix (a measurement).
#if INDX_V6
        // INDX_TIMING=1: the word lookup's own time and hits per search, through the engine's
        // experimental sink, printed by the number of query words when the system is disposed.
        if (Environment.GetEnvironmentVariable("INDX_TIMING") == "1" && !_timing)
        {
            _timing = true;
            AppContext.SetData("Indx.Experimental.WordLookupTimingSink", (Action<double, int>)((ms, hits) => { _lookupMs = ms; _lookupHits = hits; }));
            // The lookup's time apart (25 Nov 2026): the trie, the postings read (Sources.Read), the fallback's set.
            AppContext.SetData("Indx.Experimental.WordLookupSplitSink", (Action<double, double, double>)((trie, read, fallback) => { _trieMs = trie; _readMs = read; _fallbackMs = fallback; }));
        }
        _lookupMs = 0; _lookupHits = 0; _trieMs = 0; _readMs = 0; _fallbackMs = 0;
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var keys6 = SearchV6(text, limit);
        timer.Stop();
        if (_timing) _timings.Add((text, text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length, timer.Elapsed.TotalMilliseconds, _lookupMs, _lookupHits, _trieMs, _readMs, _fallbackMs));
        return keys6;
    }

    private static bool _timing;
    private static double _lookupMs;
    public static double LastLookupMs => _lookupMs;
    public static int LastLookupHits => _lookupHits;
    private static int _lookupHits;
    private static double _trieMs, _readMs, _fallbackMs;
    private readonly List<(string Text, int Words, double Total, double Lookup, int Hits, double Trie, double Read, double Fallback)> _timings = [];

    private long[] SearchV6(string text, int limit)
    {
        // The benchmark's queries are finished (Lucene has no prefix form): no word is being typed.
        // INDX_OPEN_LAST_WORD=1 leaves the last word open, as a search box sends it.
        // INDX_TRAILING_SPACE=1: the text sent with a space after the last word, as a search box does
        // once the word is finished (23 Nov 2026: the rig's last word was met as a prefix).
        var query = new Indx.Api.Query(Environment.GetEnvironmentVariable("INDX_TRAILING_SPACE") == "1" ? text + " " : text, limit);
        if (!Typing && Environment.GetEnvironmentVariable("INDX_OPEN_LAST_WORD") != "1") query.Match.CursorAt = 0;
        if (!coverage) { query.Mode = SearchMode.Bm25f; query.Ranking.Rerank = false; }
        if (depth is { } d) query.Candidates.MaxCandidates = d;
        // SearchMode.Exact (since 6.0.0-rc3) is the exact search in one setting: every word whole, the
        // word being typed by its start, no edits, word links, joined words, synonyms or fallback. A build
        // without it (6.0.0-rc2 and before) gets the same by the settings, and the index without word links.
        if (AsLucene)
        {
            query.Ranking.Rerank = false;
            if (ExactMode is { } exact) query.Mode = exact;
            else { query.Candidates.Fallback = false; query.Match.JoinedWords = false; }
        }
        // INDX_REST=1: BM25F's best below the counted set as well (Candidates.Rest), a measurement.
        if (Environment.GetEnvironmentVariable("INDX_REST") == "1") query.Candidates.Rest = true;
        // INDX_FILL_MOST_WORDS=1: a short page filled with the records holding the most words (Candidates.FillWithMostWords).
        if (Environment.GetEnvironmentVariable("INDX_FILL_MOST_WORDS") == "1") query.Candidates.FillWithMostWords = true;
        // INDX_FILL_REACH=n: a short page filled from n rungs past the counted one (Candidates.FillReach).
        if (int.TryParse(Environment.GetEnvironmentVariable("INDX_FILL_REACH"), out var fillReach)) query.Candidates.FillReach = fillReach;
        // INDX_NO_FALLBACK=1: no fallback when no record holds every word, an empty list as an AND search gives.
        if (Environment.GetEnvironmentVariable("INDX_NO_FALLBACK") == "1") query.Candidates.Fallback = false;
        // INDX_NO_RERANK=1: the word lookup's set in BM25F's order, not reranked (Ranking.Rerank).
        if (Environment.GetEnvironmentVariable("INDX_NO_RERANK") == "1") query.Ranking.Rerank = false;
        // INDX_ONE_EDIT_FROM=n / INDX_TWO_EDITS_FROM=n: the shortest word given one or two edits
        // (Match.OneEditFrom 3, TwoEditsFrom 6 by default; Meilisearch's defaults are 5 and 9).
        if (int.TryParse(Environment.GetEnvironmentVariable("INDX_ONE_EDIT_FROM"), out var oneFrom)) query.Match.OneEditFrom = oneFrom;
        if (int.TryParse(Environment.GetEnvironmentVariable("INDX_TWO_EDITS_FROM"), out var twoFrom)) query.Match.TwoEditsFrom = twoFrom;
#else
        var query = new Indx.Api.Query(Environment.GetEnvironmentVariable("INDX_CLOSED_LAST_WORD") == "1" ? text + " " : text, limit);
        if (!coverage) { query.EnableCoverage = false; query.CoverageSetup = null; }
        if (depth is { } d) query.CoverageDepth = d;
#endif
        var result = _engine!.Search(query);
#if !INDX_V4
        if (result.Reason != null) throw new InvalidOperationException($"Refused: {result.Reason}");
#endif
        return [.. result.Records.Select(r => r.DocumentKey)];
    }

    public void Dispose()
    {
#if INDX_V6
        if (_timings.Count > 0)
        {
            Out.WriteLine($"\n  {Name}: time by query words (median ms over every search measured, warm-up included)");
            double P(IEnumerable<double> v, double q) { var a = v.OrderBy(x => x).ToArray(); return a[Math.Min(a.Length - 1, (int)(a.Length * q))]; }
            Out.WriteLine($"    all     : {_timings.Count,6} searches  total p50 {P(_timings.Select(t => t.Total), .5),6:0.00} p95 {P(_timings.Select(t => t.Total), .95),6:0.00}  word lookup p50 {P(_timings.Select(t => t.Lookup), .5),6:0.00} p95 {P(_timings.Select(t => t.Lookup), .95),6:0.00}  rest p50 {P(_timings.Select(t => t.Total - t.Lookup), .5),6:0.00} p95 {P(_timings.Select(t => t.Total - t.Lookup), .95),6:0.00}");
            string Pp(Func<(string Text, int Words, double Total, double Lookup, int Hits, double Trie, double Read, double Fallback), double> f) => $"p50 {P(_timings.Select(f), .5),6:0.00} p95 {P(_timings.Select(f), .95),6:0.00} mean {_timings.Average(f),6:0.00}";
            Out.WriteLine($"    split   : trie {Pp(t => t.Trie)}  read {Pp(t => t.Read)}  fallback {Pp(t => t.Fallback)}  other {Pp(t => t.Lookup - t.Trie - t.Read - t.Fallback)}");
            var slow = _timings.OrderByDescending(t => t.Total).Take(Math.Max(1, _timings.Count / 20)).ToList();
            Out.WriteLine($"    slowest 5%: {slow.Count} searches, mean total {slow.Average(t => t.Total):0.00}  lookup {slow.Average(t => t.Lookup):0.00} = trie {slow.Average(t => t.Trie):0.00} read {slow.Average(t => t.Read):0.00} fallback {slow.Average(t => t.Fallback):0.00} other {slow.Average(t => t.Lookup - t.Trie - t.Read - t.Fallback):0.00}  rest {slow.Average(t => t.Total - t.Lookup):0.00}");
            // The slowest queries by text (each one's worst search), with the lookup's time apart: what a note on a slow query names.
            Out.WriteLine("    slowest queries (each one's median search; worst total beside it): total, lookup = trie + read + fallback + other, rest, lookup hits, worst");
            foreach (var (t, worst) in _timings.GroupBy(t => t.Text).Select(g => { var a = g.OrderBy(t => t.Total).ToArray(); return (a[a.Length / 2], a[^1].Total); }).OrderByDescending(p => p.Item1.Total).Take(20))
                Out.WriteLine($"      {t.Total,7:0.0}  {t.Lookup,7:0.0} = {t.Trie,6:0.0} + {t.Read,6:0.0} + {t.Fallback,6:0.0} + {t.Lookup - t.Trie - t.Read - t.Fallback,6:0.0}  {t.Total - t.Lookup,6:0.0}  {t.Hits,9:N0}  worst {worst,6:0.0}  \"{t.Text}\"");
            foreach (var g in _timings.GroupBy(t => Math.Min(t.Words, 8)).OrderBy(g => g.Key))
            {
                double Med(IEnumerable<double> v) { var a = v.OrderBy(x => x).ToArray(); return a[a.Length / 2]; }
                Out.WriteLine($"    {(g.Key < 8 ? g.Key.ToString() : "8+"),2} words: {g.Count(),6} searches  total {Med(g.Select(t => t.Total)),7:0.0}  word lookup {Med(g.Select(t => t.Lookup)),7:0.0}  rest {Med(g.Select(t => t.Total - t.Lookup)),7:0.0}  trie {Med(g.Select(t => t.Trie)),5:0.00} read {Med(g.Select(t => t.Read)),5:0.00} fallback {Med(g.Select(t => t.Fallback)),5:0.00}  lookup hits {Med(g.Select(t => (double)t.Hits)),9:N0}");
            }
        }
#endif
        _engine?.Dispose();
    }
}
