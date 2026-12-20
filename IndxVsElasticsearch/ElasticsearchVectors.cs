using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace IndxBenchmarkHarness;

/// <summary>
/// Elasticsearch's vector and hybrid search: a <c>dense_vector</c> field by cosine, as Elasticsearch
/// indexes one when nothing else is said (9.5: bbq_hnsw, one bit a number in the graph, the best rescored
/// with the full vectors), or the <paramref name="index"/> named (int8_hnsw). One shard, no replica, heap
/// 4 GB, security off, as the text rows. Loaded by eight bulk clients at once, as its tuning guide says.
/// With <paramref name="merge"/> measured twice: as its own merging leaves the index, then force-merged to one segment.
///
/// Hybrid is a query and a knn in one search, their scores added: what the free licence has. Its RRF
/// and linear retrievers answer 403 without a paid licence (read from 9.5.6, 19 Dec 2026).
/// </summary>
public sealed class ElasticsearchVectors(string? index, bool merge) : IVectorSystem
{
    private const string Index = "vectors";
    private const int Port = 9211;
    private LocalServer? _server;
    private string _version = "?", _options = "";
    public HttpClient Http => _server!.Http;
    public string Name => $"Elasticsearch, {index ?? "its default vector index"}";
    public string Setup => $"Elasticsearch {_version} single node on localhost, the free licence, security off, heap 4 GB, one shard, a dense_vector field by cosine with index_options {_options}, " +
        "loaded by eight bulk clients; a vector search is knn with k 10, _source false; default is num_candidates left out";

    public IEnumerable<VectorStage> Build(VectorCorpus corpus, bool hybrid)
    {
        string data = Path.Combine(Path.GetTempPath(), $"es-vectors-{Environment.ProcessId}");
        _server = new LocalServer(Path.Combine(Directory.GetDirectories(LocalServer.Engines, "elasticsearch-*").Single(), "bin", "elasticsearch"),
            $"-E discovery.type=single-node -E xpack.security.enabled=false -E xpack.ml.enabled=false -E http.port={Port} -E transport.port={Port + 100} " +
            $"-E path.data=\"{data}/data\" -E path.logs=\"{data}/logs\" -E cluster.routing.allocation.disk.threshold_enabled=false",
            data, $"http://127.0.0.1:{Port}", new() { ["ES_JAVA_OPTS"] = "-Xms4g -Xmx4g" });
        _server.WaitFor("", "Elasticsearch");
        _version = _server.Json(Http.GetAsync("").Result, "version").GetProperty("version").GetProperty("number").GetString()!;

        var clock = Stopwatch.StartNew();
        var properties = new Dictionary<string, object>
        {
            [corpus.Field] = index == null ? new { type = "dense_vector", dims = corpus.Dims, similarity = "cosine" }
                : new { type = "dense_vector", dims = corpus.Dims, similarity = "cosine", index_options = new { type = index } },
        };
        if (hybrid) foreach (var f in corpus.TextFields) properties[f.Name] = new { type = "text" };
        LocalServer.Check(Http.PutAsJsonAsync(Index, new { settings = new { number_of_shards = 1, number_of_replicas = 0, refresh_interval = "-1" }, mappings = new { dynamic = false, properties } }).Result, "create index");
        _options = _server.Json(Http.GetAsync($"{Index}/_mapping").Result, "mapping").GetProperty(Index).GetProperty("mappings").GetProperty("properties").GetProperty(corpus.Field).GetProperty("index_options").GetRawText();

        long failed = 0;
        // 1 000 records a request: about 9 MB of vectors as JSON, inside the 5 to 15 MB its guide gives.
        Parallel.ForEach(corpus.Records().Chunk(1000), new ParallelOptions { MaxDegreeOfParallelism = 8 }, batch =>
        {
            var body = new StringBuilder();
            foreach (var (id, json) in batch) body.Append("{\"index\":{\"_id\":\"").Append(id).Append("\"}}\n").Append(json).Append('\n');
            var r = _server.Json(Http.PostAsync($"{Index}/_bulk", new StringContent(body.ToString(), Encoding.UTF8, "application/x-ndjson")).Result, "bulk");
            if (r.GetProperty("errors").GetBoolean()) Interlocked.Add(ref failed, r.GetProperty("items").EnumerateArray().Count(i => i.GetProperty("index").TryGetProperty("error", out _)));
        });
        LocalServer.Check(Http.PutAsJsonAsync($"{Index}/_settings", new { index = new { refresh_interval = "1s" } }).Result, "settings");
        LocalServer.Check(Http.PostAsync($"{Index}/_refresh", null).Result, "refresh");
        double searchable = clock.Elapsed.TotalSeconds;
        // Its own merging goes on after the load and would share the cores with the searches: waited for, and in the time.
        for (int quiet = 0; quiet < 10; Thread.Sleep(500)) quiet = Merging() ? 0 : quiet + 1;
        double settled = clock.Elapsed.TotalSeconds - 5;
        long count = _server.Json(Http.GetAsync($"{Index}/_count").Result, "count").GetProperty("count").GetInt64();
        if (count != corpus.Count) throw new RunRefused($"Elasticsearch holds {count:N0} of {corpus.Count:N0} records ({failed:N0} refused)");
        yield return new VectorStage("as loaded", Math.Max(searchable, settled), _server.Mb(), Disk(), $"searchable after {searchable:N0} s, its merging done after {Math.Max(searchable, settled):N0}; {Segments()} segments");
        if (!merge || Segments() == 1) yield break;
        clock.Restart();
        LocalServer.Check(Http.PostAsync($"{Index}/_forcemerge?max_num_segments=1", null).Result, "force merge");
        LocalServer.Check(Http.PostAsync($"{Index}/_refresh", null).Result, "refresh");
        yield return new VectorStage("merged to one segment", Math.Max(searchable, settled) + clock.Elapsed.TotalSeconds, _server.Mb(), Disk(), $"{clock.Elapsed.TotalSeconds:N0} s of it the merge; {Segments()} segment");
    }

    private JsonElement Stats(string what) => _server!.Json(Http.GetAsync($"{Index}/_stats/{what}").Result, "stats").GetProperty("_all").GetProperty("primaries");
    private bool Merging() => Stats("merge").GetProperty("merges").GetProperty("current").GetInt64() > 0;
    private long Segments() => Stats("segments").GetProperty("segments").GetProperty("count").GetInt64();
    private long Disk() => Stats("store").GetProperty("store").GetProperty("size_in_bytes").GetInt64() / (1024 * 1024);

    private static object Knn(VectorCorpus c, int i, int width) => width == 0
        ? new { field = c.Field, query_vector = c.Queries[i], k = VectorCorpus.K }
        : new { field = c.Field, query_vector = c.Queries[i], k = VectorCorpus.K, num_candidates = width };

    public VectorMode Nearest(VectorCorpus corpus, int width) => new(width == 0 ? "default" : width.ToString(CultureInfo.InvariantCulture),
        i => ($"{Index}/_search", JsonSerializer.SerializeToUtf8Bytes(new { size = VectorCorpus.K, _source = false, knn = Knn(corpus, i, width) })), width);

    public IEnumerable<VectorMode> Hybrid(VectorCorpus corpus)
    {
        var fields = corpus.TextFields.Select(f => $"{f.Name}^{f.Weight.ToString(CultureInfo.InvariantCulture)}").ToArray();
        // As the text rows: every word required, in some field; or its own OR, which fills the page.
        object Every(int i) => new { @bool = new { must = corpus.Text!.Queries[i].Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(w => new { multi_match = new { query = w, fields, fuzziness = "AUTO" } }).ToArray() } };
        object Any(int i) => new { multi_match = new { query = corpus.Text!.Queries[i].Text, fields, fuzziness = "AUTO" } };
        VectorMode Text(string name, Func<int, object> query) => new(name, i => ($"{Index}/_search", JsonSerializer.SerializeToUtf8Bytes(new { size = VectorCorpus.K, _source = false, query = query(i) })), Vector: false);
        VectorMode Both(string name, Func<int, object> query) => new(name, i => ($"{Index}/_search", JsonSerializer.SerializeToUtf8Bytes(new { size = VectorCorpus.K, _source = false, query = query(i), knn = Knn(corpus, i, 0) })));
        yield return Text("text alone, every word, fuzziness AUTO", Every);
        yield return Text("text alone, any word, fuzziness AUTO", Any);
        yield return Nearest(corpus, 0) with { Name = "vectors alone" };
        yield return Both("hybrid (query + knn), every word", Every);
        yield return Both("hybrid (query + knn), any word", Any);
    }

    public long[] Keys(JsonElement answer) => answer.GetProperty("hits").GetProperty("hits").EnumerateArray().Select(h => long.Parse(h.GetProperty("_id").GetString()!, CultureInfo.InvariantCulture)).ToArray();

    public void Dispose() => _server?.Dispose();
}
