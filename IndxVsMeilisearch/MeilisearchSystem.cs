using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace IndxBenchmarkHarness;

/// <summary>
/// Meilisearch, a Rust engine that runs only as a server: engines/meilisearch on localhost, started
/// for the run with a throwaway database and stopped after, in development mode (no key) with
/// analytics off.
///
/// Its defaults throughout: typo tolerance on (one typo from five letters, two from nine), the last
/// word a prefix, its ranking rules. Meilisearch has no field weights; the order of
/// searchableAttributes ranks the fields instead, so they are listed heaviest first. Only the id
/// comes back (attributesToRetrieve). <paramref name="allWords"/> sets matchingStrategy all (every
/// word required); without it Meilisearch's default, last (words dropped from the end until
/// something is found). Meilisearch always reads the last word as a prefix and has no switch per
/// search, so the typing sets are searched as every other set is.
/// </summary>
public sealed class MeilisearchSystem(bool typos = true, bool allWords = false) : ISystem, IServerSystem, ITyping
{
    /// <summary>Nothing to set: the last word is always a prefix in Meilisearch.</summary>
    public bool Typing { private get; set; }
    private const string Index = "products";
    private const int Port = 7711;
    private LocalServer? _server;
    private string _version = "?";

    public string Name => (typos ? "Meilisearch" : "Meilisearch, typo tolerance off") + (allWords ? ", every word required" : "");
    public bool ToleratesTypos => typos;
    public string Setup => $"Meilisearch {_version} on localhost, development mode, " + (typos ? "its default typo tolerance" : "typo tolerance off") + " and its default ranking rules, " + (allWords ? "matchingStrategy all (every word required), " : "matchingStrategy last (its default), ") + "the last word always a prefix (its default), " +
        "searchableAttributes heaviest field first (it has no weights), attributesToRetrieve id";

    public BuildCost Build(Corpus corpus)
    {
        string data = Path.Combine(Path.GetTempPath(), $"meili-{Environment.ProcessId}");
        _server = new LocalServer(Path.Combine(LocalServer.Engines, "meilisearch"),
            $"--db-path \"{data}/db\" --dump-dir \"{data}/dumps\" --http-addr 127.0.0.1:{Port} --env development --no-analytics",
            data, $"http://127.0.0.1:{Port}");
        _server.WaitFor("health", "Meilisearch");
        var http = _server.Http;
        _version = _server.Json(http.GetAsync("version").Result, "version").GetProperty("pkgVersion").GetString()!;

        var clock = System.Diagnostics.Stopwatch.StartNew();
        Wait(http.PostAsJsonAsync("indexes", new { uid = Index, primaryKey = "id" }).Result, "create index");
        Wait(http.PatchAsJsonAsync($"indexes/{Index}/settings", new
        {
            searchableAttributes = corpus.Fields.OrderByDescending(f => f.Weight).Select(f => f.Name).ToArray(),
            displayedAttributes = new[] { "*" },
            typoTolerance = new { enabled = typos },
        }).Result, "settings");

        // NDJSON in batches of 20 000; Meilisearch queues each as a task and indexes them in order.
        var lines = new StringBuilder();
        int inBatch = 0;
        var tasks = new List<long>();
        void Send()
        {
            if (inBatch == 0) return;
            var r = _server.Json(http.PostAsync($"indexes/{Index}/documents", new StringContent(lines.ToString(), Encoding.UTF8, "application/x-ndjson")).Result, "documents");
            tasks.Add(r.GetProperty("taskUid").GetInt64());
            lines.Clear(); inBatch = 0;
        }
        foreach (var p in corpus.EnumerateProducts())
        {
            var doc = new Dictionary<string, object>(p.Fields.Select(kv => KeyValuePair.Create(kv.Key, (object)kv.Value))) { ["id"] = p.Id };
            lines.Append(JsonSerializer.Serialize(doc)).Append('\n');
            if (++inBatch == 20_000) Send();
        }
        Send();
        foreach (var t in tasks) WaitTask(t);
        clock.Stop();
        long count = _server.Json(http.GetAsync($"indexes/{Index}/stats").Result, "stats").GetProperty("numberOfDocuments").GetInt64();
        if (count != corpus.ProductCount) Out.Write($" ({count:N0} documents of {corpus.ProductCount:N0})");
        return new BuildCost(clock.Elapsed.TotalSeconds, ServerMb());
    }

    public long[] Search(string text, int limit)
    {
        using var response = _server!.Http.PostAsJsonAsync($"indexes/{Index}/search", new { q = text, limit, attributesToRetrieve = new[] { "id" }, matchingStrategy = allWords ? "all" : "last" }).Result;
        LocalServer.Check(response, "search");
        using var doc = JsonDocument.Parse(response.Content.ReadAsStream());
        var hits = doc.RootElement.GetProperty("hits");
        var keys = new long[hits.GetArrayLength()];
        int i = 0;
        foreach (var h in hits.EnumerateArray()) keys[i++] = h.GetProperty("id").GetInt64();
        return keys;
    }

    private void Wait(HttpResponseMessage response, string what) => WaitTask(_server!.Json(response, what).GetProperty("taskUid").GetInt64());

    private void WaitTask(long uid)
    {
        for (var waited = System.Diagnostics.Stopwatch.StartNew(); waited.Elapsed < TimeSpan.FromHours(2); Thread.Sleep(200))
        {
            var task = _server!.Json(_server.Http.GetAsync($"tasks/{uid.ToString(CultureInfo.InvariantCulture)}").Result, "task");
            switch (task.GetProperty("status").GetString())
            {
                case "succeeded": return;
                case "failed" or "canceled": throw new InvalidOperationException($"Meilisearch task {uid}: {task.GetProperty("error")}");
            }
        }
        throw new TimeoutException($"Meilisearch task {uid} did not finish");
    }

    public long ServerMb() => _server?.Mb() ?? 0;
    public long DiskMb() => _server == null ? 0 : Perf.DirectoryMb(Path.Combine(_server.DataDir, "db"));

    public void Dispose() => _server?.Dispose();
}
