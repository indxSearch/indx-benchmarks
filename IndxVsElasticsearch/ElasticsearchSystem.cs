using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace IndxBenchmarkHarness;

/// <summary>
/// Elasticsearch 9 as a single node on localhost, started from engines/elasticsearch-* for the run
/// with a throwaway data folder and stopped after. Security off (plain HTTP, as Typesense is
/// measured), the disk thresholds off (a full disk on the rig's machine would otherwise refuse the
/// index), heap 4 GB.
///
/// One index, one shard, no replica, every field <c>text</c> with the standard analyzer, the key
/// as the document id. A search is a <c>multi_match</c> over every field with the corpus weights as
/// boosts (its default, best_fields), OR between terms; <paramref name="fuzzy"/> adds
/// <c>fuzziness: AUTO</c>, the setting Elastic's documentation recommends (one edit from three
/// letters, two from six). Only the id comes back (<c>_source: false</c>).
/// </summary>
public sealed class ElasticsearchSystem(bool fuzzy, bool allWords = false, bool merge = false) : ISystem, IServerSystem, ITyping
{
    /// <summary>The typing sets: the last word a prefix, Elasticsearch's bool_prefix (match_bool_prefix over
    /// the fields), the other words as always; fuzziness is not applied to the prefix, as Elasticsearch does.</summary>
    public bool Typing { private get; set; }
    public bool ToleratesTypos => fuzzy;
    private const string Index = "products";
    private const int Port = 9211;
    private LocalServer? _server;
    private string[] _fields = [];
    private string _version = "?";

    public string Name => (fuzzy ? "Elasticsearch, fuzziness AUTO" : "Elasticsearch, exact words only") + (allWords ? ", every word required" : "");
    public string Setup => $"Elasticsearch {_version} single node on localhost, security off, heap 4 GB, one shard" + (merge ? " force-merged to one segment" : "") + ", every field text with the standard analyzer, " +
        (allWords ? "a bool query with one must multi_match (best_fields) per word, so every word is in some field" : "multi_match (best_fields)") + " with the corpus weights as boosts" + (allWords ? "" : ", OR between terms") + (fuzzy ? ", fuzziness AUTO" : "") + ", _source false, total hits tracked to its default 10 000";

    private static string Home => Directory.GetDirectories(LocalServer.Engines, "elasticsearch-*").Single();

    public BuildCost Build(Corpus corpus)
    {
        string data = Path.Combine(Path.GetTempPath(), $"es-{Environment.ProcessId}-{fuzzy}");
        _server = new LocalServer(Path.Combine(Home, "bin", "elasticsearch"),
            $"-E discovery.type=single-node -E xpack.security.enabled=false -E xpack.ml.enabled=false -E http.port={Port} -E transport.port={Port + 100} " +
            $"-E path.data=\"{data}/data\" -E path.logs=\"{data}/logs\" -E cluster.routing.allocation.disk.threshold_enabled=false",
            data, $"http://127.0.0.1:{Port}", new() { ["ES_JAVA_OPTS"] = "-Xms4g -Xmx4g" });
        _server.WaitFor("", "Elasticsearch");
        var http = _server.Http;
        _version = _server.Json(http.GetAsync("").Result, "version").GetProperty("version").GetProperty("number").GetString()!;

        var clock = System.Diagnostics.Stopwatch.StartNew();
        _fields = corpus.Fields.Select(f => $"{f.Name}^{f.Weight.ToString(CultureInfo.InvariantCulture)}").ToArray();
        var properties = corpus.Fields.ToDictionary(f => f.Name, _ => (object)new { type = "text" });
        LocalServer.Check(http.PutAsJsonAsync(Index, new
        {
            settings = new { number_of_shards = 1, number_of_replicas = 0, refresh_interval = "-1" },
            mappings = new { dynamic = "strict", properties },
        }).Result, "create index");

        // Bulk in batches of 5 000, the size Elastic's tuning guide starts from.
        var body = new StringBuilder();
        int inBatch = 0, failed = 0;
        void Send()
        {
            if (inBatch == 0) return;
            var r = _server.Json(http.PostAsync($"{Index}/_bulk", new StringContent(body.ToString(), Encoding.UTF8, "application/x-ndjson")).Result, "bulk");
            if (r.GetProperty("errors").GetBoolean())
                failed += r.GetProperty("items").EnumerateArray().Count(i => i.GetProperty("index").TryGetProperty("error", out _));
            body.Clear(); inBatch = 0;
        }
        foreach (var p in corpus.EnumerateProducts())
        {
            body.Append("{\"index\":{\"_id\":\"").Append(p.Id.ToString(CultureInfo.InvariantCulture)).Append("\"}}\n");
            body.Append(JsonSerializer.Serialize(p.Fields)).Append('\n');
            if (++inBatch == 5_000) Send();
        }
        Send();
        if (failed > 0) Out.Write($" ({failed} documents refused)");
        // Searchable as it stands after the load: refreshed, its segments as Elasticsearch's own merging
        // left them. A force merge to one segment took over 14 minutes on 1.2 million products (20 Nov 2026).
        LocalServer.Check(http.PutAsJsonAsync($"{Index}/_settings", new { index = new { refresh_interval = "1s" } }).Result, "settings");
        LocalServer.Check(http.PostAsync($"{Index}/_refresh", null).Result, "refresh");
        // --merge: one segment, as the in-process Lucenes are; in the index time, as theirs is.
        if (merge) LocalServer.Check(http.PostAsync($"{Index}/_forcemerge?max_num_segments=1", null).Result, "force merge");
        clock.Stop();
        long count = _server.Json(http.GetAsync($"{Index}/_count").Result, "count").GetProperty("count").GetInt64();
        if (count != corpus.ProductCount) Out.Write($" ({count:N0} documents of {corpus.ProductCount:N0})");
        return new BuildCost(clock.Elapsed.TotalSeconds, ServerMb());
    }

    public long[] Search(string text, int limit)
    {
        object multiMatch = Typing
            ? (fuzzy ? new { query = text, fields = _fields, fuzziness = "AUTO", type = "bool_prefix" } : (object)new { query = text, fields = _fields, type = "bool_prefix" })
            : fuzzy ? new { query = text, fields = _fields, fuzziness = "AUTO" } : new { query = text, fields = _fields };
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // --all-words: every word must be met in some field, as Indx and Typesense require. operator
        // "and" on best_fields would want every word in one field, so one multi_match per word.
        object query = allWords
            ? new { @bool = new { must = words.Select((w, k) => (object)new { multi_match = Typing && k == words.Length - 1 ? (object)new { query = w, fields = _fields, type = "bool_prefix" }
                : fuzzy ? new { query = w, fields = _fields, fuzziness = "AUTO" } : new { query = w, fields = _fields } }).ToArray() } }
            : new { multi_match = multiMatch };
        using var response = _server!.Http.PostAsJsonAsync($"{Index}/_search", new { size = limit, _source = false, query }).Result;
        LocalServer.Check(response, "search");
        using var doc = JsonDocument.Parse(response.Content.ReadAsStream());
        var hits = doc.RootElement.GetProperty("hits").GetProperty("hits");
        var keys = new long[hits.GetArrayLength()];
        int i = 0;
        foreach (var h in hits.EnumerateArray()) keys[i++] = long.Parse(h.GetProperty("_id").GetString()!, CultureInfo.InvariantCulture);
        return keys;
    }

    public long ServerMb() => _server?.Mb() ?? 0;
    public long DiskMb() => _server == null ? 0 : Perf.DirectoryMb(Path.Combine(_server.DataDir, "data"));

    public void Dispose() => _server?.Dispose();
}
