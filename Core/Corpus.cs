using System.Text.Json;
using System.Text.Json.Nodes;

namespace IndxBenchmarkHarness;

/// <summary>One product as both engines see it: its key and the searchable fields' text.</summary>
public sealed record Product(long Id, Dictionary<string, string> Fields);

/// <summary>A query with its judgements: product id to grade index, 0 the best.</summary>
public sealed record Judged(string Id, string Text, Dictionary<long, int> Labels);

public sealed record FieldWeight(string Name, float Weight);

/// <summary>
/// A corpus folder as SearchQuality's <c>convert</c> writes it: <c>products.json</c> (the
/// catalogue, a JSON array with a numeric <c>id</c>), <c>queries.json</c> (text and labels)
/// and <c>corpus.json</c> (grades best first with their nDCG gains, searchable fields with
/// weights). Both engines read the same three files, so neither sees anything the other does not.
/// </summary>
public sealed class Corpus
{
    public required string Name { get; init; }
    public required string Directory { get; init; }
    public required string[] GradeNames { get; init; }
    public required double[] Gains { get; init; }
    public required FieldWeight[] Fields { get; init; }
    /// <summary>The catalogue in memory; empty for a large one (<see cref="Streamed"/>), which
    /// <see cref="EnumerateProducts"/> reads from the file instead.</summary>
    public required List<Product> Products { get; init; }
    /// <summary>How many products: the list's, or the count read once from a streamed file.</summary>
    public int ProductCount => Streamed ? StreamedCount : Products.Count;
    public int StreamedCount { get; init; }
    /// <summary>Too large to hold (over 500 MB on disk): read when asked.</summary>
    public bool Streamed { get; init; }
    public required List<Judged> Queries { get; init; }

    /// <summary>The catalogue as a file, for the engines that read it themselves (Indx).</summary>
    public required string ProductsFile { get; init; }
    public int IrrelevantGrade => GradeNames.Length - 1;

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private sealed record Grade(string Name, double Gain);
    private sealed record FieldRole(string FieldName, float Weight);
    private sealed record Description(string Name, string Source, Grade[] Grades, FieldRole[] Fields);
    private sealed record QueryEntry(string Id, string Text, Dictionary<string, string> Labels);

    /// <summary>The catalogue, from memory or, for a streamed one, from the file.</summary>
    public IEnumerable<Product> EnumerateProducts() => Streamed ? Read(ProductsFile, Fields) : Products;

    /// <summary>products.json one record at a time: a top-level array read as a stream.</summary>
    private static IEnumerable<Product> Read(string file, FieldWeight[] fields)
    {
        using var stream = File.OpenRead(file);
        foreach (var element in JsonSerializer.DeserializeAsyncEnumerable<JsonElement>(stream).ToBlockingEnumerable())
        {
            var texts = new Dictionary<string, string>();
            foreach (var f in fields)
                if (element.TryGetProperty(f.Name, out var value) && value.ValueKind == JsonValueKind.String)
                    texts[f.Name] = value.GetString()!;
            yield return new Product(element.GetProperty("id").GetInt64(), texts);
        }
    }

    public static Corpus Load(string directory)
    {
        var description = JsonSerializer.Deserialize<Description>(File.ReadAllText(Path.Combine(directory, "corpus.json")), Web)!;
        var grades = description.Grades.Select(g => g.Name).ToArray();
        var fields = description.Fields.Select(f => new FieldWeight(f.FieldName, f.Weight)).ToArray();

        var productsFile = Path.Combine(directory, "products.json");
        bool streamed = new FileInfo(productsFile).Length > 500_000_000;
        var products = new List<Product>();
        int productCount = 0;
        foreach (var p in Read(productsFile, fields)) { if (!streamed) products.Add(p); productCount++; }

        var queries = new List<Judged>();
        using (var stream = File.OpenRead(Path.Combine(directory, "queries.json")))
            foreach (var entry in JsonSerializer.Deserialize<List<QueryEntry>>(stream, Web)!)
            {
                var labels = new Dictionary<long, int>(entry.Labels.Count);
                foreach (var (key, grade) in entry.Labels)
                    labels[long.Parse(key)] = Array.IndexOf(grades, grade);
                queries.Add(new Judged(entry.Id, entry.Text, labels));
            }

        Out.WriteLine($"{description.Name}: {productCount:N0} products{(streamed ? " (read from the file when needed)" : "")}, {queries.Count:N0} queries, {queries.Sum(q => q.Labels.Count):N0} judgements");
        return new Corpus
        {
            StreamedCount = productCount,
            Streamed = streamed,
            Name = description.Name, Directory = directory, ProductsFile = Path.Combine(directory, "products.json"), GradeNames = grades,
            Gains = description.Grades.Select(g => g.Gain).ToArray(), Fields = fields,
            Products = products, Queries = queries,
        };
    }

    /// <summary>Only the fields named, in the corpus's order and with its weights: a single-field run.</summary>
    public Corpus OnlyFields(string[] names) => new()
    {
        Name = $"{Name} ({string.Join("+", names)})", Directory = Directory, ProductsFile = ProductsFile, GradeNames = GradeNames, Gains = Gains,
        Fields = Fields.Where(f => names.Contains(f.Name)).ToArray(),
        Products = Products.Select(p => p with { Fields = p.Fields.Where(kv => names.Contains(kv.Key)).ToDictionary() }).ToList(),
        Queries = Queries,
    };

    /// <summary>
    /// The first <paramref name="count"/> records of the catalogue, the queries unchanged (--records):
    /// a size ladder on one dataset, for an engine whose search time grows with the records. Written to a file of its own, since Indx reads the file
    /// itself, so every system sees the same records.
    /// </summary>
    public Corpus FirstRecords(int count)
    {
        if (count >= ProductCount) return this;
        string file = Path.Combine(Path.GetTempPath(), $"first-records-{count}-{Environment.ProcessId}.json");
        var products = new List<Product>(count);
        using (var stream = File.OpenRead(ProductsFile))
        using (var w = new StreamWriter(file))
        {
            w.Write('[');
            foreach (var element in JsonSerializer.DeserializeAsyncEnumerable<JsonElement>(stream).ToBlockingEnumerable())
            {
                if (products.Count > 0) w.Write(",\n");
                w.Write(element.GetRawText());
                var texts = new Dictionary<string, string>();
                foreach (var f in Fields)
                    if (element.TryGetProperty(f.Name, out var value) && value.ValueKind == JsonValueKind.String)
                        texts[f.Name] = value.GetString()!;
                products.Add(new Product(element.GetProperty("id").GetInt64(), texts));
                if (products.Count == count) break;
            }
            w.Write(']');
        }
        Out.WriteLine($"The first {count:N0} of {ProductCount:N0} records (--records), the queries unchanged");
        return new Corpus
        {
            Name = $"{Name}-first-{count}", Directory = Directory, ProductsFile = file, GradeNames = GradeNames, Gains = Gains,
            Fields = Fields, Products = products, Queries = Queries,
        };
    }

    /// <summary>
    /// The misspelled-record test: for every query in the sets, one extra record whose first field
    /// (the heaviest, title or name) is exactly the query as typed with its typo, as a catalogue
    /// with "Kyling vinger" in it has. The records are judged by nothing, so they neither help nor
    /// hurt a score; what is measured is whether the correctly spelled records are still found
    /// beside the one that matches the typo exactly. Written to a copy of products.json, since
    /// Indx reads the file itself.
    /// </summary>
    public Corpus WithMisspelledRecords(IEnumerable<List<Judged>> sets)
    {
        var node = JsonNode.Parse(File.ReadAllText(ProductsFile))!.AsArray();
        var products = new List<Product>(Products);
        long id = 900_000_000_000;
        string field = Fields[0].Name;
        foreach (var q in sets.SelectMany(s => s).DistinctBy(q => q.Text))
        {
            id++;
            products.Add(new Product(id, new Dictionary<string, string> { [field] = q.Text }));
            node.Add(new JsonObject { ["id"] = id, [field] = q.Text });
        }
        string file = Path.Combine(Path.GetTempPath(), $"misspelled-records-{Environment.ProcessId}.json");
        File.WriteAllText(file, node.ToJsonString());
        Out.WriteLine($"{products.Count - Products.Count:N0} misspelled records added, each the query as typed in {field}");
        return new Corpus
        {
            Name = $"{Name} misspelled records", Directory = Directory, ProductsFile = file, GradeNames = GradeNames, Gains = Gains,
            Fields = Fields, Products = products, Queries = Queries,
        };
    }

    /// <summary>The queries whose longest word has room for that many edits (three letters left
    /// untouched), so every edit level runs the same queries.</summary>
    public List<Judged> Eligible(int maxEdits) => Queries.Where(q => LongestWord(q.Text).Length >= maxEdits + 3).ToList();

    /// <summary>
    /// The queries with <paramref name="edits"/> letters replaced in the longest word, at
    /// distinct positions after the first letter, each by the next letter of the alphabet. A
    /// substitution is one edit in both Levenshtein and Damerau-Levenshtein, so "n edits" means
    /// the same to every engine. Seeded by the query's position, so the set is the same on every
    /// run. Zero edits is the query as it is.
    /// </summary>
    public static List<Judged> WithEdits(List<Judged> queries, int edits)
    {
        var result = new List<Judged>(queries.Count);
        for (int i = 0; i < queries.Count; i++)
        {
            var q = queries[i];
            if (edits == 0) { result.Add(q); continue; }
            var words = q.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            int longest = Array.IndexOf(words, LongestWord(q.Text));
            var chars = words[longest].ToCharArray();
            var random = new Random(i);
            var positions = Enumerable.Range(1, chars.Length - 1).OrderBy(_ => random.Next()).Take(edits);
            foreach (int at in positions)
                chars[at] = chars[at] switch { 'z' => 'a', 'Z' => 'A', var c when char.IsLetter(c) => (char)(c + 1), _ => 'x' };
            words[longest] = new string(chars);
            result.Add(q with { Text = string.Join(' ', words) });
        }
        return result;
    }

    private static string LongestWord(string text) =>
        text.Split(' ', StringSplitOptions.RemoveEmptyEntries).OrderByDescending(w => w.Length).First();
}
