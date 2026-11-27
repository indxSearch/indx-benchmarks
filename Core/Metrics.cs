namespace IndxBenchmarkHarness;

public sealed record QueryScore(double Ndcg10, bool ExactAt1, bool ExactAt10);

public static class Metrics
{
    private const int Depth = 10;

    /// <summary>nDCG@10 and whether an Exact product came first or in the top ten. Null when
    /// the query has nothing judged worth finding, so it cannot be ranked well or badly.</summary>
    public static QueryScore? Score(Corpus corpus, Judged truth, long[] keys)
    {
        double ideal = 0;
        int rank = 0;
        foreach (double gain in truth.Labels.Values.Select(g => corpus.Gains[g]).OrderByDescending(g => g).Take(Depth))
            ideal += gain / Math.Log2(rank++ + 2);
        if (ideal <= 0) return null;

        double dcg = 0;
        int firstExact = -1;
        for (int i = 0; i < Math.Min(keys.Length, Depth); i++)
        {
            if (!truth.Labels.TryGetValue(keys[i], out int grade)) continue;
            dcg += corpus.Gains[grade] / Math.Log2(i + 2);
            if (grade == 0 && firstExact < 0) firstExact = i;
        }
        return new QueryScore(dcg / ideal, firstExact == 0, firstExact >= 0);
    }

    public static double Percentile(IEnumerable<double> values, double p)
    {
        var sorted = values.OrderBy(v => v).ToArray();
        return sorted.Length == 0 ? 0 : sorted[Math.Min(sorted.Length - 1, (int)(p * sorted.Length))];
    }

    /// <summary>The mean of paired differences and a 95% interval from resampling the queries.
    /// An interval that spans zero says the difference was not measured.</summary>
    public static (double Mean, double Low, double High) MeanWithInterval(double[] differences, int seed = 1)
    {
        if (differences.Length == 0) return (0, 0, 0);
        const int Resamples = 2000;
        var random = new Random(seed);
        var means = new double[Resamples];
        for (int r = 0; r < Resamples; r++)
        {
            double sum = 0;
            for (int i = 0; i < differences.Length; i++) sum += differences[random.Next(differences.Length)];
            means[r] = sum / differences.Length;
        }
        Array.Sort(means);
        return (differences.Average(), means[(int)(0.025 * Resamples)], means[(int)(0.975 * Resamples)]);
    }
}
