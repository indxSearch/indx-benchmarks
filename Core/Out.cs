namespace IndxBenchmarkHarness;

/// <summary>
/// Where the rig's lines go: standard output, unless a caller collects them elsewhere.
/// Status lines on stderr (the <see cref="Ticker"/>) do not come here.
/// </summary>
public static class Out
{
    private static TextWriter? _writer;

    /// <summary>Null is the console.</summary>
    public static TextWriter Writer { get => _writer ?? Console.Out; set => _writer = value; }

    public static void Write(string text) => Writer.Write(text);
    public static void WriteLine(string text = "") => Writer.WriteLine(text);
}
