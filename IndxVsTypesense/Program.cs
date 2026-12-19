using IndxBenchmarkHarness;

return Harness.Main(args, TypesenseCompetition.Value);

/// <summary>
/// IndxServer against Typesense, server against server over HTTP on localhost. Indx at 4/7:
/// Typesense gives one typo from 4 letters and two from 7.
/// Every word required: Typesense with its typo rules and no word dropped (drop_tokens_threshold 0).
/// Its exact row: num_typos 0. --typesense-typos N sets num_typos.
/// </summary>
public static class TypesenseCompetition
{
    public static readonly Competition Value = new("typesense", "Typesense", IndxSide.Server, "4/7",
        "1 typo from 4 letters, 2 from 7", "typesense/typesense-server", (a, systems) =>
        {
            int? typos = a.Option("--typesense-typos", "") is { Length: > 0 } t ? int.Parse(t) : null;
            if (a.ExactRows) systems.Add(() => new TypesenseSystem(alwaysTypos: false, 0, allWords: true));
            systems.Add(() => new TypesenseSystem(alwaysTypos: false, typos, allWords: true));
        });
}
