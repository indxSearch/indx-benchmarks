using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace IndxBenchmarkHarness;

/// <summary>
/// Solr 10 in user-managed (standalone) mode on localhost, started from engines/solr-* for the run
/// with a throwaway home and stopped after, on the JDK Elasticsearch ships (Solr 10 needs Java 21,
/// the machine has 17). Heap 4 GB, as Elasticsearch's.
///
/// One core from the _default configset with the schema guessing off and every field declared
/// <c>text_general</c>, stored. The query result cache is taken out of the copied solrconfig.xml:
/// the rig repeats its queries (warm-up, then the timed pass, then the throughput test), and a
/// cache hit would time a lookup, not a search. A search is edismax over every field with the
/// corpus weights in <c>qf</c>, AND or OR between terms; <paramref name="fuzzy"/> writes every term
/// as <c>term~1</c> or <c>term~2</c> by Elasticsearch's AUTO (none up to two letters, one up to five,
/// two from six: Indx's own 3/6), the rule the Lucene comparison uses since 26 Nov 2026; with
/// <c>autoEdits</c> false <c>term~</c>, two edits at any length (the runs before). The typing sets
/// write the last word <c>word*</c>, a prefix with no edits, as Elasticsearch's bool_prefix. Only the id comes back.
/// The clause limit is raised (solr.max.booleanClauses): a fuzzy term expands to up to 50 terms per
/// field, and at Solr's default of 1 024 a six-word query over four fields is refused with a 500.
/// </summary>
public sealed class SolrSystem(bool fuzzy, bool allWords = false, bool merge = false, bool autoEdits = true) : ISystem, IServerSystem, ITyping
{
    /// <summary>The last word a prefix (word*), the others as always.</summary>
    public bool Typing { private get; set; }
    public bool ToleratesTypos => fuzzy;
    private const string Core = "products";
    private const int Port = 8994;
    private LocalServer? _server;
    private string _qf = "";
    private string _version = "?";

    public string Name => (fuzzy ? (autoEdits ? "Solr, fuzzy (term~ by AUTO)" : "Solr, fuzzy (term~)") : "Solr, exact words only") + (allWords ? ", every word required" : "");
    public string Setup => $"Solr {_version} standalone on localhost, heap 4 GB" + (merge ? ", optimized to one segment" : "") + ", the _default configset with the query result cache removed and every field " + (fuzzy ? "text_general" : "a text type of StandardTokenizer, LowerCaseFilter and ASCIIFoldingFilter (text_general without its stop filter and synonyms, which are empty, and with accents folded)") + ", " +
        "maxBooleanClauses raised to 100 000 (the default 1 024 refuses a fuzzy query of six words over four fields), edismax with the corpus weights in qf, q.op " + (allWords ? "AND" : "OR") + (fuzzy ? (autoEdits ? ", every term written term~1 or term~2 by Elasticsearch's AUTO (none up to two letters, one up to five, two from six)" : ", every term written term~ (two edits)") : "") + ", fl=id";

    private static string Home => Directory.GetDirectories(LocalServer.Engines, "solr-*").Single();
    private static string Jdk => Path.Combine(Directory.GetDirectories(LocalServer.Engines, "elasticsearch-*").Single(), "jdk.app", "Contents", "Home");

    public BuildCost Build(Corpus corpus)
    {
        string data = Path.Combine(Path.GetTempPath(), $"solr-{Environment.ProcessId}-{fuzzy}");
        string home = Path.Combine(data, "home");
        string conf = Path.Combine(home, Core, "conf");
        // Solr's home before it starts: solr.xml, and the core's configuration copied from _default.
        void Prepare()
        {
            Directory.CreateDirectory(home);
            File.Copy(Path.Combine(Home, "server", "solr", "solr.xml"), Path.Combine(home, "solr.xml"));
            CopyDirectory(Path.Combine(Home, "server", "solr", "configsets", "_default", "conf"), conf);
            string config = Path.Combine(conf, "solrconfig.xml");
            File.WriteAllText(config, Regex.Replace(File.ReadAllText(config), @"<queryResultCache[^>]*/>", ""));
        }
        _server = new LocalServer(Path.Combine(Home, "bin", "solr"), $"start -f --user-managed -p {Port} --host 127.0.0.1 -m 4g --solr-home \"{home}\"",
            data, $"http://127.0.0.1:{Port}/solr", new() { ["JAVA_HOME"] = Jdk, ["SOLR_ULIMIT_CHECKS"] = "false", ["SOLR_OPTS"] = "-Dsolr.max.booleanClauses=100000", ["SOLR_LOGS_DIR"] = Path.Combine(data, "logs") }, Prepare);
        _server.WaitFor("admin/info/system?wt=json", "Solr");
        var http = _server.Http;
        _version = _server.Json(http.GetAsync("admin/info/system?wt=json").Result, "version").GetProperty("lucene").GetProperty("solr-spec-version").GetString()!;

        var clock = System.Diagnostics.Stopwatch.StartNew();
        LocalServer.Check(http.GetAsync($"admin/cores?action=CREATE&name={Core}&instanceDir={Core}").Result, "create core");
        LocalServer.Check(http.PostAsJsonAsync($"{Core}/config", new Dictionary<string, object> { ["set-user-property"] = new Dictionary<string, string> { ["update.autoCreateFields"] = "false" } }).Result, "schemaless off");
        // The exact row folds accents (ASCIIFoldingFilter), as Indx does and as the Lucene rows' exact rows do (30 Nov 2026).
        if (!fuzzy)
            LocalServer.Check(http.PostAsJsonAsync($"{Core}/schema", new Dictionary<string, object> { ["add-field-type"] = new
            {
                name = "text_folded", @class = "solr.TextField", positionIncrementGap = "100",
                analyzer = new { tokenizer = new { @class = "solr.StandardTokenizerFactory" }, filters = new object[] { new { @class = "solr.LowerCaseFilterFactory" }, new { @class = "solr.ASCIIFoldingFilterFactory" } } },
            } }).Result, "field type");
        string type = fuzzy ? "text_general" : "text_folded";
        var add = corpus.Fields.Select(f => new { name = f.Name, type, stored = true, indexed = true, multiValued = false }).ToArray();
        LocalServer.Check(http.PostAsJsonAsync($"{Core}/schema", new Dictionary<string, object> { ["add-field"] = add }).Result, "schema");

        var batch = new List<Dictionary<string, string>>(5_000);
        void Send()
        {
            if (batch.Count == 0) return;
            LocalServer.Check(http.PostAsync($"{Core}/update", new StringContent(JsonSerializer.Serialize(batch), Encoding.UTF8, "application/json")).Result, "update");
            batch.Clear();
        }
        foreach (var p in corpus.EnumerateProducts())
        {
            var doc = new Dictionary<string, string>(p.Fields) { ["id"] = p.Id.ToString(CultureInfo.InvariantCulture) };
            batch.Add(doc);
            if (batch.Count == 5_000) Send();
        }
        Send();
        // Committed, its segments as Solr's own merging left them, as Elasticsearch's are.
        LocalServer.Check(http.GetAsync($"{Core}/update?commit=true&waitSearcher=true").Result, "commit");
        // --merge: one segment, as the in-process Lucenes are; in the index time, as theirs is.
        if (merge) LocalServer.Check(http.GetAsync($"{Core}/update?optimize=true&maxSegments=1&waitSearcher=true").Result, "optimize");
        clock.Stop();
        _qf = string.Join(' ', corpus.Fields.Select(f => $"{f.Name}^{f.Weight.ToString(CultureInfo.InvariantCulture)}"));
        long count = _server.Json(http.GetAsync($"{Core}/select?q=*:*&rows=0&wt=json").Result, "count").GetProperty("response").GetProperty("numFound").GetInt64();
        if (count != corpus.ProductCount) Out.Write($" ({count:N0} documents of {corpus.ProductCount:N0})");
        return new BuildCost(clock.Elapsed.TotalSeconds, ServerMb());
    }

    // Lucene's query syntax: every special character escaped, so a query is words and nothing else.
    private static readonly Regex Special = new(@"([+\-!(){}\[\]^""~*?:\\/&|])", RegexOptions.Compiled);

    public long[] Search(string text, int limit)
    {
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string q = string.Join(' ', words.Select((w, k) =>
        {
            string e = Special.Replace(w, @"\$1");
            if (Typing && k == words.Length - 1) return e + "*";
            if (!fuzzy) return e;
            if (!autoEdits) return e + "~";
            return w.Length <= 2 ? e : w.Length <= 5 ? e + "~1" : e + "~2";
        }));
        var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["q"] = q, ["defType"] = "edismax", ["qf"] = _qf, ["q.op"] = allWords ? "AND" : "OR", ["rows"] = limit.ToString(CultureInfo.InvariantCulture), ["fl"] = "id", ["wt"] = "json",
        });
        using var response = _server!.Http.PostAsync($"{Core}/select", form).Result;
        LocalServer.Check(response, "search");
        using var doc = JsonDocument.Parse(response.Content.ReadAsStream());
        var docs = doc.RootElement.GetProperty("response").GetProperty("docs");
        var keys = new long[docs.GetArrayLength()];
        int i = 0;
        foreach (var d in docs.EnumerateArray()) keys[i++] = long.Parse(d.GetProperty("id").GetString()!, CultureInfo.InvariantCulture);
        return keys;
    }

    public long ServerMb() => _server?.Mb() ?? 0;
    public long DiskMb() => _server == null ? 0 : Perf.DirectoryMb(Path.Combine(_server.DataDir, "home", Core, "data"));

    private static void CopyDirectory(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var f in Directory.GetFiles(from)) File.Copy(f, Path.Combine(to, Path.GetFileName(f)));
        foreach (var d in Directory.GetDirectories(from)) CopyDirectory(d, Path.Combine(to, Path.GetFileName(d)));
    }

    public void Dispose() => _server?.Dispose();
}
