using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace IndxBenchmarkHarness;

/// <summary>
/// IndxServer's vector and hybrid search, over HTTP as its text rows are: the records loaded in one
/// request with their vectors, the vector field Embeddable and everything else as shipped. A vector
/// search is POST search/vector; a hybrid one is POST search with the vector beside the text.
/// </summary>
public sealed class IndxServerVectors(IndxServerSystem server) : IVectorSystem
{
    private string _version = "?";
    public HttpClient Http => server.Http;
    public string Name => $"IndxServer {_version}";
    public string Setup => $"IndxServer on Indx {_version} (Release), started fresh, statistics off; every record loaded in one request (Indx:MaxUploadBytes raised from its 2 GB, which a million vectors as JSON pass), " +
        "the vector field Embeddable and every setting as shipped (the graph's vectors as 16-bit integers, all in memory)";

    public IEnumerable<VectorStage> Build(VectorCorpus corpus, bool hybrid)
    {
        Environment.SetEnvironmentVariable("Indx__MaxUploadBytes", "40000000000");
        server.Open();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        string route = server.Route;
        Http.DeleteAsync(route).Result.Dispose();
        IndxServerSystem.Check(Http.PutAsync(route, null).Result, "create");
        // The fields are found from the first thousand records: every record has the same ones.
        string sample = "[" + string.Join(",", corpus.Records().Take(1000).Select(r => r.Json)) + "]";
        IndxServerSystem.Check(Http.PostAsync($"{route}/analyze", new StringContent(sample, System.Text.Encoding.UTF8, "application/json")).Result, "analyze");
        IndxServerSystem.Check(Http.PutAsJsonAsync($"{route}/fields/key", "id").Result, "key field");
        var roles = new List<object> { new { fieldName = corpus.Field, embeddable = true } };
        // A dataset has at least one searched field: with vectors alone, the record's id.
        if (hybrid) roles.AddRange(corpus.TextFields.Select(f => new { fieldName = f.Name, wordMatching = true, weight = f.Weight }));
        else roles.Add(new { fieldName = "id", wordMatching = true });
        server.Settle(Http.PutAsJsonAsync($"{route}/fields/configuration", roles).Result, "field roles");
        using (var file = File.OpenRead(corpus.ProductsFile))
            IndxServerSystem.Check(Http.PostAsync($"{route}/load", new StreamContent(file)).Result, "load");
        server.Settle(Http.PostAsync($"{route}/index", null).Result, "index");
        server.WaitReady();
        clock.Stop();
        var status = Http.GetFromJsonAsync<JsonObject>($"{route}/status").Result!;
        _version = status["version"]?.GetValue<string>() ?? "?";
        long docs = status["documentCount"]?.GetValue<long>() ?? 0;
        if (docs != corpus.Count) throw new RunRefused($"IndxServer indexed {docs:N0} of {corpus.Count:N0} records in {corpus.Name} (AGENTS.md, Licence).");
        yield return new VectorStage("as loaded", clock.Elapsed.TotalSeconds, IndxServerSystem.ServerMb(), 0);
    }

    public VectorMode Nearest(VectorCorpus corpus, int width) => new(width == 0 ? "default" : width.ToString(CultureInfo.InvariantCulture),
        i => ($"{server.Route}/search/vector", JsonSerializer.SerializeToUtf8Bytes(new { fieldName = corpus.Field, vector = corpus.Queries[i], maxResults = VectorCorpus.K, searchWidth = width })), width);

    public IEnumerable<VectorMode> Hybrid(VectorCorpus corpus)
    {
        string Text(int i) => corpus.Text!.Queries[i].Text;
        VectorMode Merged(string name, string merge) => new(name, i => ($"{server.Route}/search",
            JsonSerializer.SerializeToUtf8Bytes(new { text = Text(i), maxNumberOfRecordsToReturn = VectorCorpus.K, match = new { cursorAt = 0 }, vector = corpus.Queries[i], merge })));
        yield return new("text alone", i => ($"{server.Route}/search", JsonSerializer.SerializeToUtf8Bytes(new { text = Text(i), maxNumberOfRecordsToReturn = VectorCorpus.K, match = new { cursorAt = 0 } })), Vector: false);
        yield return Nearest(corpus, 0) with { Name = "vectors alone" };
        yield return Merged("hybrid, wordsFirst (the default)", "wordsFirst");
        yield return Merged("hybrid, mixed", "mixed");
    }

    public long[] Keys(JsonElement answer) =>
        (answer.ValueKind == JsonValueKind.Array ? answer : answer.GetProperty("records")).EnumerateArray().Select(r => r.GetProperty("documentKey").GetInt64()).ToArray();

    public void Dispose() => server.Dispose();
}
