using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace IndxBenchmarkHarness;

/// <summary>
/// Typesense, a C++ engine that runs only as a server: typesense/typesense-server on 127.0.0.1,
/// started for the run with a throwaway data folder and stopped after. A search is one HTTP
/// request over a kept-alive localhost connection, so its time includes HTTP and JSON that the
/// in-process systems do not pay; Typesense's own search_time_ms is kept beside it.
///
/// Defaults are Typesense's own: up to two typos (one from 4 letters, two from 7), the last word
/// a prefix, and typos tried only when the exact words find fewer than one hit
/// (typo_tokens_threshold 1), and every word required unless nothing is found (drop_tokens_threshold 1).
/// <paramref name="alwaysTypos"/> raises both to the list length asked for, so the list is filled
/// with typo matches and then with matches of fewer words, the way Lucene's OR and Indx fill theirs.
/// <paramref name="typosOnly"/> (7 Nov 2026) is the like-for-like for Indx with typos looked for on
/// every search and the text finished: typo_tokens_threshold at the list length, but words never
/// dropped (drop_tokens_threshold left at 1) and the last word not a prefix (prefix=false).
/// <paramref name="allWords"/> (26 Nov 2026, the two-pass protocol) sets drop_tokens_threshold 0, so
/// no word is ever dropped: every word required. The last word is a prefix in the typing sets only
/// (prefix=true, Typesense's default), and whole in the others, where the text is finished, as
/// Elasticsearch's bool_prefix and Indx's cursor are.
/// </summary>
public sealed class TypesenseSystem(bool alwaysTypos, int? numTypos = null, bool typosOnly = false, bool allWords = false) : ISystem, ITyping
{
    public bool Typing { private get; set; }
    private const string Key = "rig";
    private const string Collection = "products";
    private static readonly string Binary = Path.Combine(Root(), "typesense", "typesense-server");
    private readonly string _data = Path.Combine(Path.GetTempPath(), $"typesense-{Environment.ProcessId}-{alwaysTypos}-{typosOnly}-{numTypos}-{allWords}");
    private readonly int _port = numTypos == 0 ? 8111 : typosOnly ? 8110 : alwaysTypos ? 8109 : 8108;
    /// <summary>num_typos 0 finds no misspelled word: the queries as typed alone.</summary>
    public bool ToleratesTypos => numTypos != 0;
    private Process? _server;
    private HttpClient? _http;
    private string _queryBy = "", _weights = "";
    private readonly List<double> _engineMs = [];

    public string Name => (typosOnly ? "Typesense, typos to fill, no dropping, no prefix" : alwaysTypos ? "Typesense, typos always" : "Typesense") + (numTypos is { } n ? $", num_typos {n}" : "") + (allWords ? ", every word required" : "");
    public string Setup => "Typesense 30.2 server on localhost, every field a string, query_by every field with the corpus weights x10 as query_by_weights, " +
        (typosOnly ? "typo_tokens_threshold at the 100 asked for (typos tried until the list is full), drop_tokens_threshold left at 1 (no words dropped), prefix=false (the last word whole, as Indx's finished text)"
            : alwaysTypos ? "typo_tokens_threshold and drop_tokens_threshold at the 100 asked for (typos tried, then words dropped, until the list is full)" : allWords ? "its default typo settings, drop_tokens_threshold 0 (every word required), the last word a prefix in the typing sets only" : "its default typo settings (all words required unless nothing is found)") +
        "; time is the HTTP round trip, memory the server's working set after the import" + (_engineMs.Count > 0 ? $", of which Typesense reported {_engineMs.Average():0.00} ms on average in search_time_ms (whole ms)" : "");

    // The server's own memory after the import, not this process's: the index lives there.
    public BuildCost Build(Corpus corpus)
    {
        var cost = Cost.Measure(() => Load(corpus));
        return cost with { WorkingSetMb = Footprint.Mb(_server!.Id) };
    }

    private void Load(Corpus corpus)
    {
        Directory.CreateDirectory(_data);
        _server = Process.Start(new ProcessStartInfo(Binary,
            $"--data-dir=\"{_data}\" --api-key={Key} --listen-address=127.0.0.1 --listen-port={_port} --enable-cors=false --log-dir=\"{_data}\"")
            { RedirectStandardOutput = true, RedirectStandardError = true })!;
        _server.OutputDataReceived += (_, _) => { }; _server.ErrorDataReceived += (_, _) => { };
        _server.BeginOutputReadLine(); _server.BeginErrorReadLine();
        _http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{_port}/"), Timeout = TimeSpan.FromMinutes(10) };
        _http.DefaultRequestHeaders.Add("X-TYPESENSE-API-KEY", Key);
        for (int i = 0; ; i++)
        {
            try { if (_http.GetAsync("health").Result.IsSuccessStatusCode) break; } catch (AggregateException) { }
            if (i > 300) throw new InvalidOperationException("Typesense did not come up");
            Thread.Sleep(100);
        }

        var fields = corpus.Fields.Select(f => new { name = f.Name, type = "string", optional = true }).ToArray();
        Check(_http.PostAsJsonAsync("collections", new { name = Collection, fields }).Result);
        // In batches of 20 000: one request with the whole catalogue does not fit in a string at
        // 2.2 million records, and Typesense's docs advise chunks for large imports.
        int failed = 0;
        var lines = new StringBuilder();
        int inBatch = 0;
        void Send()
        {
            if (inBatch == 0) return;
            var import = _http!.PostAsync($"collections/{Collection}/documents/import?action=create", new StringContent(lines.ToString(), Encoding.UTF8, "text/plain")).Result;
            Check(import);
            failed += import.Content.ReadAsStringAsync().Result.Split('\n').Count(l => l.Contains("\"success\":false"));
            lines.Clear(); inBatch = 0;
        }
        foreach (var p in corpus.EnumerateProducts())
        {
            var doc = new Dictionary<string, string> { ["id"] = p.Id.ToString(CultureInfo.InvariantCulture) };
            foreach (var (f, text) in p.Fields) doc[f] = text;
            lines.Append(JsonSerializer.Serialize(doc)).Append('\n');
            if (++inBatch == 20_000) Send();
        }
        Send();
        if (failed > 0) Out.Write($" ({failed} documents refused)");

        _queryBy = string.Join(',', corpus.Fields.Select(f => f.Name));
        _weights = string.Join(',', corpus.Fields.Select(f => Math.Max(1, (int)Math.Round(f.Weight * 10))));
    }

    public long[] Search(string text, int limit)
    {
        string url = $"collections/{Collection}/documents/search?q={Uri.EscapeDataString(text)}&query_by={_queryBy}&query_by_weights={_weights}" +
                     $"&per_page={limit}&include_fields=id&highlight_fields=none" + (typosOnly ? $"&typo_tokens_threshold={limit}&prefix=false" : alwaysTypos ? $"&typo_tokens_threshold={limit}&drop_tokens_threshold={limit}" : allWords ? "&drop_tokens_threshold=0&prefix=" + (Typing ? "true" : "false") : "")
                     + (numTypos is { } n ? $"&num_typos={n}" : "");
        using var response = _http!.GetAsync(url).Result;
        Check(response);
        using var doc = JsonDocument.Parse(response.Content.ReadAsStream());
        lock (_engineMs) _engineMs.Add(doc.RootElement.GetProperty("search_time_ms").GetDouble());
        var hits = doc.RootElement.GetProperty("hits");
        var keys = new long[hits.GetArrayLength()];
        int i = 0;
        foreach (var hit in hits.EnumerateArray()) keys[i++] = long.Parse(hit.GetProperty("document").GetProperty("id").GetString()!, CultureInfo.InvariantCulture);
        return keys;
    }

    private static void Check(HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Typesense: {(int)response.StatusCode} {response.Content.ReadAsStringAsync().Result}");
    }

    private static string Root()
    {
        string root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "IndxBenchmarks.slnx"))) root = Path.GetDirectoryName(root)!;
        return root;
    }

    public void Dispose()
    {
        _http?.Dispose();
        if (_server is { HasExited: false }) { _server.Kill(entireProcessTree: true); _server.WaitForExit(); }
        _server?.Dispose();
        try { Directory.Delete(_data, recursive: true); } catch (IOException) { }
    }
}
