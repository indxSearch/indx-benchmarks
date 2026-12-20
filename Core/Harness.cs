namespace IndxBenchmarkHarness;

/// <summary>Which Indx a comparison runs: the library in process, or IndxServer over HTTP.</summary>
public enum IndxSide { Library, Server }

/// <summary>
/// One comparison, as each IndxVsX project defines it: the competitor's rows, the Indx it meets
/// (a library against libraries, IndxServer against servers), and the typo thresholds that make it
/// apples to apples: the shortest word given one edit, and two, as the competitor has them. What
/// Indx does beyond them is said in the text of a published result, not measured here.
/// </summary>
public sealed record Competition(
    string Key, string Name, IndxSide Side, string Thresholds, string Why, string Needs,
    Action<RigArgs, List<Func<ISystem>>> Rows)
{
    /// <summary>The competitor's rows in a vector or hybrid run (--vectors, --hybrid); null when it has none here.</summary>
    public Action<RigArgs, List<Func<IVectorSystem>>>? VectorRows { get; init; }

    /// <summary>The project that runs it headless: what a published command line names.</summary>
    public string Project => Key == "indx" || Key == "indxserver" ? "IndxBenchmarks" : "IndxVs" + Name.Split(' ')[0].Split('.')[0];

    /// <summary>Indx alone, as the library or as IndxServer: no competitor rows.</summary>
    public static readonly Competition IndxLibrary = new("indx", "Indx alone (library)", IndxSide.Library, "3/6", "its defaults", "", (_, _) => { });
    public static readonly Competition IndxServer = new("indxserver", "Indx alone (IndxServer)", IndxSide.Server, "3/6", "its defaults",
        "IndxServer on :5101, bench-server.local.json", (_, _) => { });
}

/// <summary>The run's arguments as a comparison's rows read them, with the options they share.</summary>
public sealed class RigArgs(string[] args)
{
    public string[] All => args;
    public bool Has(string flag) => args.Contains(flag);
    public string Option(string name, string fallback) { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback; }
    /// <summary>--perf: speed only.</summary>
    public bool Perf => Has("--perf");
    /// <summary>--no-exact leaves out every "exact words only" row, so only the typo-tolerant ones are measured.</summary>
    public bool ExactRows => !Has("--no-exact");
    /// <summary>Every word of the query required in some field, on both sides, as Indx does.</summary>
    public bool AllWords => true;
    /// <summary>--merge: Elasticsearch and Solr force-merged to one segment after the load, as the in-process Lucenes are.</summary>
    public bool Merge => Has("--merge");
}

/// <summary>
/// The entry point every comparison shares: its <c>Program.cs</c> is one call to <see cref="Main"/>.
/// Fills in what the comparison implies and the command line left out (the Indx side, the typo
/// thresholds), then runs it.
/// </summary>
public static class Harness
{
    /// <summary>The comparison running, for the report's title.</summary>
    public static string Title { get; private set; } = "Indx";

    public static int Main(string[] args, Competition competition)
    {
        Title = competition.Key is "indx" or "indxserver" ? "Indx" : $"Indx vs {competition.Name}";
        // A run that cannot be what it says is refused in one line, not a stack trace.
        try
        {
            if (args.Contains("--vectors") || args.Contains("--hybrid")) return Vectors(args, competition);
            args = WithDefaults(args, competition);
            return Rig.Run(args, new ConsoleProgress(), competition.Rows);
        }
        catch (Exception e) when (e is RunRefused or ArgumentException || (e is InvalidOperationException && e.StackTrace?.Contains(nameof(WithDefaults)) == true))
        {
            Console.Error.WriteLine();
            Console.Error.WriteLine("Refused: " + e.Message);
            return 2;
        }
    }

    /// <summary>--vectors, --hybrid: IndxServer, always started fresh, then the competitor's rows. --skip-indx leaves Indx out.</summary>
    private static int Vectors(string[] args, Competition competition)
    {
        if (competition.VectorRows == null && competition.Key != "indxserver") throw new RunRefused($"no vector rows for {competition.Name} here: Elasticsearch has them (and --run indxserver, Indx alone).");
        var a = new RigArgs(args);
        string root = LocalServer.Root(), login = a.Option("--server-login", Path.Combine(root, "bench-server.local.json"));
        var systems = new List<Func<IVectorSystem>>();
        if (!a.Has("--skip-indx"))
        {
            if (!File.Exists(login)) throw new RunRefused($"no {login}: the account IndxServer is started with (README, speed only).");
            string folder = IndxServerSystem.ServerFolder(root);
            systems.Add(() => new IndxServerVectors(new IndxServerSystem(a.Option("--indxserver", "http://localhost:5101"), a.Option("--server-team", "bench"), "", "bench-vectors", [], "TwoEdits", freshFolder: folder, loginFile: login)));
        }
        competition.VectorRows?.Invoke(a, systems);
        return VectorPerf.Run(args, systems);
    }

    /// <summary>
    /// What the comparison implies, where the command line says nothing: in a speed run the Indx row of
    /// the speed runs (the library, every field by its words, reranked), or IndxServer on the bench port with
    /// its login; and the competitor's own typo thresholds, unless --indx-thresholds or the
    /// INDX_ONE_EDIT_FROM / INDX_TWO_EDITS_FROM environment says otherwise.
    /// </summary>
    public static string[] WithDefaults(string[] args, Competition competition)
    {
        var a = args.ToList();
        bool Has(string flag) => a.Contains(flag);
        string root = LocalServer.Root();
        if (competition.Side == IndxSide.Library)
        {
            // Speed runs only: a relevance run keeps Indx's own default rows. Every word required: Indx as shipped.
            // Beside it at exact words, by the competitor's exact rows (unless --no-exact).
            if (Has("--perf") && !Has("--no-default") && !Has("--pattern") && !Has("--variants") && !Has("--depths"))
            {
                a.AddRange(["--no-default", "--pattern", "none"]);
                a.Add("--no-bm25f");
                if (!Has("--no-exact") && competition.Key != "indx") a.Add("--indx-exact");
            }
        }
        else
        {
            if (!Has("--no-default")) a.Add("--no-default");
            if (Has("--perf") && !Has("--no-exact") && competition.Key != "indxserver" && !Has("--indx-exact")) a.Add("--indx-exact");
            if (!Has("--indxserver")) a.AddRange(["--indxserver", "http://localhost:5101"]);
            string login = Path.Combine(root, "bench-server.local.json");
            if (!Has("--server-key") && !Has("--server-login") && Environment.GetEnvironmentVariable("INDX_SERVER_KEY") is null && File.Exists(login))
                a.AddRange(["--server-login", login]);
        }

        // The Indx licence: found and passed on, so a run on more than 100,000 records is whole (Licence).
        if (!Has("--license") && Licence.Find(args, root) is { } licence) a.AddRange(["--license", licence]);

        int i = a.IndexOf("--indx-thresholds");
        string? chosen = i >= 0 && i + 1 < a.Count ? a[i + 1] : null;
        bool fromEnvironment = Environment.GetEnvironmentVariable("INDX_ONE_EDIT_FROM") is not null || Environment.GetEnvironmentVariable("INDX_TWO_EDITS_FROM") is not null;
        if (chosen is not null || !fromEnvironment)
        {
            string thresholds = chosen ?? competition.Thresholds;
            var parts = thresholds.Split('/');
            if (parts.Length != 2 || !int.TryParse(parts[0], out var one) || !int.TryParse(parts[1], out var two))
                throw new ArgumentException($"--indx-thresholds takes one/two, the shortest word given one edit and two (3/6), not '{thresholds}'");
            // 3/6 is the library's own default: left unset, so the report names no switch.
            bool isDefault = one == 3 && two == 6;
            // The library's thresholds need 6.0; IndxServer takes them over HTTP whatever this build is.
            if (competition.Side == IndxSide.Library && !IndxSystem.SetsEditThresholds && !isDefault)
                throw new InvalidOperationException($"This Indx build cannot be set to {thresholds} (Match.OneEditFrom is 6.0's), so the comparison would not be " +
                    $"at {competition.Name}'s typo thresholds. Build against 6.0 or later: the default package (Indx 6.1.2), or a source build with -p:IndxFieldApi=v6.");
            Environment.SetEnvironmentVariable("INDX_ONE_EDIT_FROM", isDefault ? null : one.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Environment.SetEnvironmentVariable("INDX_TWO_EDITS_FROM", isDefault ? null : two.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Console.Error.WriteLine(chosen is null
                    ? $"Indx at {thresholds}, matched to {competition.Name} ({competition.Why}); --indx-thresholds to change."
                    : $"Indx at {thresholds}{(thresholds != competition.Thresholds ? $", not {competition.Name}'s own {competition.Thresholds}" : "")}.");
        }
        return a.ToArray();
    }
}
