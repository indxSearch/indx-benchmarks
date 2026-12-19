using IndxBenchmarkHarness;

return Harness.Main(args, LuceneCompetition.Value);

/// <summary>
/// Indx against Lucene, library against library: Lucene.NET in this process, Java Lucene in a JVM of
/// its own (timed there, speed runs only). Indx at its default 3/6, and
/// Lucene's FuzzyQuery at the same rule, Elasticsearch's AUTO (one edit from three letters, two from
/// six): what a Lucene user meets through Elasticsearch or Solr. Until 26 Nov 2026 both were at two
/// edits at any length (FuzzyQuery's default, Indx at 1/1), which nobody runs and which gives odd
/// matches on short words; --lucene-fuzziness 2 --indx-thresholds 1/1 repeats it.
/// </summary>
public static class LuceneCompetition
{
    public static readonly Competition Value = new("lucene", "Lucene (Lucene.NET and Java Lucene)", IndxSide.Library, "3/6",
        "Elasticsearch's AUTO: one edit from three letters, two from six", "engines/lucene, the JDK in engines/elasticsearch-*", Rows);

    // --lucene-fuzziness 2: FuzzyQuery's two edits at any length in place of AUTO.
    // --no-lucene leaves out Lucene.NET, --no-java-lucene Java Lucene.
    private static bool Auto(RigArgs a) => a.Option("--lucene-fuzziness", "auto") != "2";

    private static void Rows(RigArgs a, List<Func<ISystem>> systems)
    {
        if (!a.Has("--no-lucene"))
        {
            if (a.ExactRows) systems.Add(() => new LuceneSystem(fuzzy: false, a.AllWords));
            systems.Add(() => new LuceneSystem(fuzzy: true, a.AllWords, Auto(a)));
        }
        // Java Lucene times itself and returns no lists to judge: speed runs only.
        if (a.Perf && !a.Has("--no-java-lucene"))
        {
            if (a.ExactRows) systems.Add(() => new JavaLuceneSystem(fuzzy: false, a.AllWords));
            systems.Add(() => new JavaLuceneSystem(fuzzy: true, a.AllWords, Auto(a)));
        }
    }
}
