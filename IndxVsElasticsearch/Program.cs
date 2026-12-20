using IndxBenchmarkHarness;

return Harness.Main(args, ElasticsearchCompetition.Value);

/// <summary>
/// IndxServer against Elasticsearch, server against server over HTTP on localhost. Indx at 3/6, its
/// own default: Elasticsearch's fuzziness AUTO gives one edit from 3 letters and two from 6.
/// --merge force-merges the index to one segment after the load.
/// </summary>
public static class ElasticsearchCompetition
{
    public static readonly Competition Value = new("elasticsearch", "Elasticsearch", IndxSide.Server, "3/6",
        "AUTO, 1 edit from 3 letters, 2 from 6", "engines/elasticsearch-*", (a, systems) =>
        {
            if (a.ExactRows) systems.Add(() => new ElasticsearchSystem(fuzzy: false, a.AllWords, a.Merge));
                systems.Add(() => new ElasticsearchSystem(fuzzy: true, a.AllWords, a.Merge));
        })
    {
        // --vectors: its default index and int8_hnsw, each as loaded and merged; --es-index default or int8_hnsw for one.
        // --hybrid: its default index, as loaded.
        VectorRows = (a, systems) =>
        {
            string only = a.Option("--es-index", "");
            if (only is "" or "default") systems.Add(() => new ElasticsearchVectors(null, merge: !a.Has("--hybrid")));
            if (only == "int8_hnsw" || (only == "" && !a.Has("--hybrid"))) systems.Add(() => new ElasticsearchVectors("int8_hnsw", merge: true));
        },
    };
}
