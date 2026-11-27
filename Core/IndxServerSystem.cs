using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace IndxBenchmarkHarness;

/// <summary>
/// IndxServer as a server, the way Typesense is measured: a running server on localhost (started
/// by whoever runs the rig, in Release), every step over its HTTP API with an API key, a search one
/// POST over a kept-alive connection, so its time includes HTTP and JSON as Typesense's does.
/// The bench server on 5101 speaks plain HTTP, as every other server here does; a server on HTTPS pays a little per request.
///
/// The build makes the dataset from the corpus file: create, analyze, the key field, the field
/// roles (every field matched by its words, by pattern on the named ones), the field profiles
/// (typos and rerank weights, through PUT fields/profiles), load, index. The query text is
/// finished (Match.CursorAt 0), as Typesense's is a whole query. Afterwards the dataset is deleted,
/// so the next system has the memory.
/// </summary>
public sealed class IndxServerSystem(string baseUrl, string team, string key, string dataset, string[] patternFields, string tolerance, bool bm25f = false) : ISystem, ITyping
{
    /// <summary>At Exact it finds no misspelled word: the queries as typed alone. BM25F alone (mode Bm25f,
    /// not reranked: Indx's any-word search) is exact too, with words only.</summary>
    public bool ToleratesTypos => !bm25f && !tolerance.Equals("Exact", StringComparison.OrdinalIgnoreCase);
    /// <summary>The last word as it is being typed: match.cursorAt left out, so the server takes the last word as typed.</summary>
    public bool Typing { private get; set; }
    private readonly HttpClient _http = new(new SocketsHttpHandler
    {
        // The server's development certificate on localhost.
        SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true },
        PooledConnectionLifetime = TimeSpan.FromHours(2),
    })
    { BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/"), Timeout = TimeSpan.FromHours(2) };

    private string Route => $"api/teams/{Uri.EscapeDataString(team)}/datasets/{Uri.EscapeDataString(dataset)}";
    private string _version = "?";

    // INDX_ONE_EDIT_FROM / INDX_TWO_EDITS_FROM, as for the library: the shortest word given one or two
    // edits, sent as match.oneEditFrom / match.twoEditsFrom. Set to a competitor's own thresholds
    // (Meilisearch 5/9) so both engines do the same work; unset, the server's defaults (3/6).
    private readonly int? OneEditFrom = int.TryParse(Environment.GetEnvironmentVariable("INDX_ONE_EDIT_FROM"), out var o) ? o : null;
    private readonly int? TwoEditsFrom = int.TryParse(Environment.GetEnvironmentVariable("INDX_TWO_EDITS_FROM"), out var t) ? t : null;
    private string Thresholds => OneEditFrom is null && TwoEditsFrom is null ? "" : $", edits from {OneEditFrom?.ToString() ?? "3"}/{TwoEditsFrom?.ToString() ?? "6"}";

    public string Name => $"IndxServer {_version}, " + (patternFields.Length == 0 ? "words only" : $"pattern on {string.Join("+", patternFields)}") + $", {tolerance}{Thresholds}" + (bm25f ? ", BM25F alone" : "");
    public string Setup => $"IndxServer on Indx {_version} (Release) on {baseUrl}, dataset '{dataset}' made over HTTP: every field matched by its words, " +
        $"by pattern as well on {string.Join(", ", patternFields)}, the corpus weights as Weight, a profile per field with Tolerance {tolerance} and " +
        "RerankWeight the corpus weight over the heaviest (PUT fields/profiles); a search is POST search with the text finished (match.cursorAt 0; in the typing sets left out, the last word as typed)" + (bm25f ? ", mode Bm25f and ranking.rerank false" : "") +
        (OneEditFrom is { } one ? $", match.oneEditFrom {one}" : "") + (TwoEditsFrom is { } two ? $", match.twoEditsFrom {two}" : "");

    /// <summary>A sign-in token for the account in <paramref name="file"/> ({email, password}).</summary>
    public static string Login(string baseUrl, string file)
    {
        var account = JsonNode.Parse(File.ReadAllText(file))!;
        using var http = new HttpClient { BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/") };
        using var response = http.PostAsJsonAsync("api/login", new { userEmail = (string?)account["email"], userPassWord = (string?)account["password"] }).Result;
        Check(response, "login");
        return JsonNode.Parse(response.Content.ReadAsStream())!["token"]!.GetValue<string>();
    }

    public BuildCost Build(Corpus corpus)
    {
        _http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
        // The server holds what it held before the run too (memory freed by datasets put to sleep
        // stays in .NET's heap for reuse): its footprint before the build is said beside the after.
        long before = ServerMb();
        Out.Write($" (server footprint before: {before:N0} MB)");
        var clock = Stopwatch.StartNew();
        // A fresh dataset: an earlier run's goes first.
        _http.DeleteAsync(Route).Result.Dispose();
        Check(_http.PutAsync(Route, null).Result, "create");
        using (var file = File.OpenRead(corpus.ProductsFile))
            Check(_http.PostAsync($"{Route}/analyze", new StreamContent(file)).Result, "analyze");
        Check(_http.PutAsJsonAsync($"{Route}/fields/key", "id").Result, "key field");

        float heaviest = corpus.Fields.Max(f => f.Weight);
        var roles = corpus.Fields.Select(f => new { fieldName = f.Name, wordMatching = true, patternMatching = patternFields.Contains(f.Name), weight = f.Weight }).ToArray();
        Settle(_http.PutAsJsonAsync($"{Route}/fields/configuration", roles).Result, "field roles");
        var profiles = corpus.Fields.Select(f => new
        {
            id = "bench-" + f.Name.ToLowerInvariant(), name = $"Bench {f.Name}", tolerance,
            rerankWeight = Math.Round(f.Weight / heaviest, 2), indexSizes = new[] { 3 }, numberOfStartCharacters = 2, numberOfStopCharacters = 0,
        }).ToArray();
        var assignments = corpus.Fields.ToDictionary(f => f.Name, f => (string?)("bench-" + f.Name.ToLowerInvariant()));
        Settle(_http.PutAsJsonAsync($"{Route}/fields/profiles", new { profiles, assignments }).Result, "field profiles");

        using (var file = File.OpenRead(corpus.ProductsFile))
            Check(_http.PostAsync($"{Route}/load", new StreamContent(file)).Result, "load");
        Settle(_http.PostAsync($"{Route}/index", null).Result, "index");
        WaitReady();
        clock.Stop();

        MemoryReading("after the build");
        var status = _http.GetFromJsonAsync<JsonObject>($"{Route}/status").Result!;
        _version = status["version"]?.GetValue<string>() ?? "?";
        long docs = status["documentCount"]?.GetValue<long>() ?? 0;
        // Fewer records than the corpus: IndxServer's own licence limit (100,000 without one), or records refused.
        // Measured, that is not a comparison.
        if (docs < corpus.ProductCount)
            throw new RunRefused($"IndxServer indexed {docs:N0} of {corpus.ProductCount:N0} records in {corpus.Name}. " +
                (docs == 100_000 ? "That is its limit without a licence: put a licence from https://license.indx.co in the server's IndxData/ folder and restart it. AGENTS.md, Licence."
                                 : "Read the server's log for records it refused."));
        // The server's memory is its own process's, not this one's: read with ps.
        return new BuildCost(clock.Elapsed.TotalSeconds, ServerMb());
    }

    public long[] Search(string text, int limit)
    {
        var match = new Dictionary<string, int>();
        if (!Typing) match["cursorAt"] = 0;
        if (OneEditFrom is { } one) match["oneEditFrom"] = one;
        if (TwoEditsFrom is { } two) match["twoEditsFrom"] = two;
        // SearchMode.Bm25f is 0 over HTTP (no string enums on the server).
        object body = bm25f ? new { text, maxNumberOfRecordsToReturn = limit, match, mode = 0, ranking = new { rerank = false } }
                            : new { text, maxNumberOfRecordsToReturn = limit, match };
        using var response = _http.PostAsJsonAsync($"{Route}/search", body).Result;
        Check(response, "search");
        using var doc = JsonDocument.Parse(response.Content.ReadAsStream());
        var records = doc.RootElement.GetProperty("records");
        var keys = new long[records.GetArrayLength()];
        int i = 0;
        foreach (var r in records.EnumerateArray()) keys[i++] = r.GetProperty("documentKey").GetInt64();
        return keys;
    }

    /// <summary>A 202 starts work the status reports on; anything else must be a success.</summary>
    private void Settle(HttpResponseMessage response, string step)
    {
        Check(response, step);
        if (response.StatusCode == HttpStatusCode.Accepted) WaitReady();
    }

    private void WaitReady()
    {
        for (var waited = Stopwatch.StartNew(); waited.Elapsed < TimeSpan.FromHours(1); Thread.Sleep(500))
        {
            var s = _http.GetFromJsonAsync<JsonObject>($"{Route}/status").Result!;
            if (s["shadowBuildInProgress"]?.GetValue<bool>() == true) continue;
            if (s["shadowBuildError"]?.GetValue<string>() is { Length: > 0 } failed) throw new InvalidOperationException($"IndxServer: {failed}");
            if (s["systemState"]?.GetValue<string>() == "Ready") return;
        }
        throw new TimeoutException("IndxServer did not become Ready within an hour");
    }

    private static void Check(HttpResponseMessage response, string step)
    {
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"IndxServer {step}: {(int)response.StatusCode} {response.Content.ReadAsStringAsync().Result}");
    }

    private static long ServerMb()
    {
        try
        {
            var pgrep = Process.Start(new ProcessStartInfo("pgrep", "-x IndxServer") { RedirectStandardOutput = true })!;
            var pids = pgrep.StandardOutput.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
            pgrep.WaitForExit();
            return pids.Select(p => Footprint.Mb(int.Parse(p, CultureInfo.InvariantCulture))).DefaultIfEmpty(0).Max();
        }
        catch (Exception) { return 0; }
    }

    // INDX_SERVER_MEMORY=1 (25 Nov 2026): what of the server's memory is data and what is the
    // collector's reserve, read inside the process by the bench-only GET /bench/memory (the server
    // started with INDX_BENCH_MEMORY=1), with the macOS footprint beside it. Appended to
    // results/server-memory-<time>.jsonl and printed.
    private static readonly string? MemoryLog = Environment.GetEnvironmentVariable("INDX_SERVER_MEMORY") == "1"
        ? Path.Combine(LocalServer.Root(), "results", $"server-memory-{DateTime.UtcNow:yyyyMMdd-HHmm}.jsonl") : null;

    private void MemoryReading(string when, string query = "")
    {
        if (MemoryLog == null) return;
        try
        {
            var reading = _http.GetFromJsonAsync<JsonObject>($"bench/memory{query}").Result!;
            reading["when"] = when;
            reading["footprintMb"] = ServerMb();
            File.AppendAllText(MemoryLog, reading.ToJsonString() + "\n");
            Out.WriteLine($"\n  memory {when}: {reading.ToJsonString()}");
        }
        catch (Exception e) { Out.WriteLine($"\n  memory {when}: no reading ({e.GetBaseException().Message})"); }
    }

    public void Dispose()
    {
        // Deleted, not put to sleep: a dataset made with the default keep-alive is loaded again by
        // the server's warm-up when it restarts (6 Nov 2026, 3.8 GB at startup).
        MemoryReading("after the search rounds");
        MemoryReading("after two aggressive collections", "?collect=aggressive");
        try { _http.DeleteAsync(Route).Result.Dispose(); } catch (Exception) { }
        _http.Dispose();
    }
}
