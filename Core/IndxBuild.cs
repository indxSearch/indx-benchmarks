namespace IndxBenchmarkHarness;

/// <summary>What this build of Indx can do, where the API differs between the lines it can be built against.</summary>
public sealed partial class IndxSystem
{
    /// <summary>
    /// Whether the Indx row can be set to a competitor's typo thresholds: Match.OneEditFrom and
    /// TwoEditsFrom are 6.0's. A 5.x or 4.x build has its own typo rules and no such setting, so a
    /// library comparison refuses to run at another engine's thresholds there rather than say it does.
    /// </summary>
#if INDX_V6
    public static bool SetsEditThresholds => true;
#else
    public static bool SetsEditThresholds => false;
    // The word lookup's own timing (--probe, INDX_TIMING) is 6.0's.
    public static double LastLookupMs => 0;
    public static int LastLookupHits => 0;
#endif

    /// <summary>
    /// Refuses a run in which Indx would index only part of the corpus. Without a licence the package
    /// takes the first 100,000 records and searches only those, faster than the whole would be, while
    /// the other engines index everything: a figure from that is not a comparison. Read before the
    /// build, from the engine's licence (by name, as the licence API differs between the lines).
    /// </summary>
    /// <summary>Where this Indx came from, for the report: a source build or the package, by the build's own record.</summary>
    public static string IndxBuildName
    {
        get
        {
            string Meta(string key) => typeof(IndxSystem).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false)
                .Cast<System.Reflection.AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == key)?.Value ?? "";
            if (Meta("IndxSource").Length == 0) return $"({Meta("IndxPackageId")} {Meta("IndxPackage")} from NuGet)";
            return Meta("IndxSourceCommit") is { Length: > 0 } commit ? $"from source, commit {commit}" : "from source";
        }
    }

    /// <summary>After the build, on the engine's own word: whether it took fewer records than the corpus has.
    /// The licence's limit is not always known when the engine is made; this is certain.</summary>
    public void RefuseIfCapped(Corpus corpus) => RefuseIfCapped(_engine?.Status.LicenseInfo, corpus, afterBuild: true);

    private static void RefuseIfCapped(object? licence, Corpus corpus, bool afterBuild = false)
    {
        bool exceeded = afterBuild && licence?.GetType().GetProperty("DocumentLimitExceeded")?.GetValue(licence) is true;
        if (licence?.GetType().GetProperty("DocumentLimit")?.GetValue(licence) is not int limit || (corpus.ProductCount <= limit && !exceeded)) return;
        bool found = licence.GetType().GetProperty("LicenseFileFound")?.GetValue(licence) is true;
        throw new RunRefused($"{corpus.Name} has {corpus.ProductCount:N0} records, and this Indx would index only {limit:N0} of them: " +
            (found ? "the licence file was read but does not lift the limit (expired, or not valid for this version)." : "no licence was found.") +
            " A free licence lifts it: " + Licence.HowTo);
    }
}

/// <summary>A run that cannot be what it says: refused in one line before it measures anything.</summary>
public sealed class RunRefused(string message) : Exception(message);

/// <summary>Where the harness looks for an Indx licence, and how to get one.</summary>
public static class Licence
{
    public const string HowTo =
        "get one at https://license.indx.co (the free extended licence), save the .license file in the repository root " +
        "(it is git-ignored) or pass --license <file> or set INDX_LICENSE, and run again. AGENTS.md, Licence.";

    /// <summary>--license, else INDX_LICENSE, else the one *.license file in the repository root; null if none.</summary>
    public static string? Find(string[] args, string root)
    {
        int i = Array.IndexOf(args, "--license");
        if (i >= 0 && i + 1 < args.Length) return args[i + 1];
        if (Environment.GetEnvironmentVariable("INDX_LICENSE") is { Length: > 0 } fromEnvironment) return fromEnvironment;
        var files = Directory.Exists(root) ? Directory.GetFiles(root, "*.license") : [];
        if (files.Length > 1)
            throw new RunRefused($"{files.Length} .license files in the repository root ({string.Join(", ", files.Select(Path.GetFileName))}): keep one, or pass --license <file>.");
        return files.Length == 1 ? files[0] : null;
    }
}
