using IndxBenchmarkHarness;

return Harness.Main(args, SolrCompetition.Value);

/// <summary>
/// IndxServer against Solr, server against server over HTTP on localhost. Indx at 3/6, its own
/// default, and Solr's fuzzy terms by Elasticsearch's AUTO, the same rule (term~1 from 3 letters,
/// term~2 from 6); --solr-fuzziness 2 is term~ at any length against Indx at 1/1, the runs before
/// 26 Nov 2026. Solr runs on the JDK that ships with Elasticsearch (engines/elasticsearch-*).
/// --merge force-merges the index to one segment.
/// </summary>
public static class SolrCompetition
{
    public static readonly Competition Value = new("solr", "Solr", IndxSide.Server, "3/6",
        "term~1 from 3 letters, term~2 from 6 (Elasticsearch's AUTO)", "engines/solr-*, the JDK in engines/elasticsearch-*", (a, systems) =>
        {
            bool auto = a.Option("--solr-fuzziness", "auto") != "2";
            if (a.ExactRows) systems.Add(() => new SolrSystem(fuzzy: false, a.AllWords, a.Merge, auto));
            systems.Add(() => new SolrSystem(fuzzy: true, a.AllWords, a.Merge, auto));
        });
}
