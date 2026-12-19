using IndxBenchmarkHarness;

return Harness.Main(args, MeilisearchCompetition.Value);

/// <summary>
/// IndxServer against Meilisearch, server against server over HTTP on localhost. Indx at 5/9:
/// Meilisearch gives one typo from 5 letters and two from 9, so run it with --min-longest 9 for
/// every engine to have room to correct two edits.
/// </summary>
public static class MeilisearchCompetition
{
    public static readonly Competition Value = new("meilisearch", "Meilisearch", IndxSide.Server, "5/9",
        "1 typo from 5 letters, 2 from 9", "engines/meilisearch", (a, systems) =>
        {
            if (a.ExactRows) systems.Add(() => new MeilisearchSystem(typos: false, a.AllWords));
                systems.Add(() => new MeilisearchSystem(typos: true, a.AllWords));
        });
}
