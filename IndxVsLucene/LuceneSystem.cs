using Indx.Api;
using Lucene.Net.Analysis;
using Lucene.Net.Analysis.Core;
using Lucene.Net.Analysis.Miscellaneous;
using Lucene.Net.Analysis.Standard;
using Lucene.Net.Analysis.TokenAttributes;
using Lucene.Net.Analysis.Util;
using Lucene.Net.Documents;
using Lucene.Net.Index;
using Lucene.Net.QueryParsers.Classic;
using Lucene.Net.Search;
using Lucene.Net.Search.Similarities;
using Lucene.Net.Store;
using Lucene.Net.Util;

namespace IndxBenchmarkHarness;

/// <summary>
/// Lucene.NET with the setup its documentation leads a .NET developer to: StandardAnalyzer, one
/// TextField per searchable field, BM25 scoring (set explicitly, since 4.8 still defaults to
/// classic TF-IDF), and MultiFieldQueryParser with the corpus's weights as field boosts and OR
/// between terms. The <c>fuzzy</c> mode is the answer to "Lucene has fuzzy search too": every
/// term becomes a FuzzyQuery, by default with Elasticsearch's AUTO edits (none up to two letters,
/// one up to five, two from six: Indx's own 3/6), or at FuzzyQuery's default of two edits at any
/// length with <c>autoEdits</c> false (--lucene-fuzziness 2; the runs until 26 Nov 2026).
/// </summary>
public sealed class LuceneSystem(bool fuzzy, bool allWords = false, bool autoEdits = true) : ISystem, ITyping
{
    /// <summary>The last word as a PrefixQuery (no edits), the others as always: Elasticsearch's match_bool_prefix.</summary>
    public bool Typing { private get; set; }
    public bool ToleratesTypos => fuzzy;
    private const LuceneVersion Version = LuceneVersion.LUCENE_48;
    private readonly RAMDirectory _directory = new();
    // No stop words: 4.8's StandardAnalyzer drops English ones by default ("the", "and", "for"),
    // where Java Lucene 10's, Elasticsearch's standard analyzer and Solr's text_general keep every
    // word. Left in, Lucene.NET searched fewer words than the others (23 Nov 2026).
    // The exact row folds accents as well (ASCIIFoldingFilter, Elasticsearch's asciifolding), as Indx
    // does: compared list by list on WANDS (30 Nov 2026), "decor" missed every "décor" here.
    private readonly Analyzer _analyzer = fuzzy ? new StandardAnalyzer(Version, CharArraySet.EMPTY_SET) : Folding();
    private static Analyzer Folding() => Analyzer.NewAnonymous((field, reader) =>
    {
        var source = new StandardTokenizer(Version, reader);
        TokenStream stream = new StandardFilter(Version, source);
        stream = new LowerCaseFilter(Version, stream);
        stream = new ASCIIFoldingFilter(stream);
        return new TokenStreamComponents(source, stream);
    });
    private IndexSearcher? _searcher;
    private string[] _fields = [];
    private Dictionary<string, float> _boosts = [];

    // Plain Lucene matches whole words only: no typo, no part of a word. It is in the table as the
    // speed of doing less, not as a system that does what Indx does, and its name says so.
    public string Name => (fuzzy ? "Lucene.NET fuzzy" : "Lucene.NET, exact words only") + (allWords ? ", every word required" : "");
    public string Setup => "Lucene.NET 4.8.0-beta00018, " + (fuzzy ? "StandardAnalyzer without stop words" : "StandardAnalyzer's tokenizer and lower case without stop words, and ASCIIFoldingFilter") + ", BM25Similarity, RAMDirectory merged to one segment, every field stored as well as indexed, " +
        (fuzzy ? $"a FuzzyQuery ({(autoEdits ? "Elasticsearch's AUTO: a TermQuery up to two letters, one edit up to five, two from six" : "two edits")}) per term and field, boosted by the corpus weights, " + (allWords ? "every term required (MUST)" : "OR between terms")
               : "MultiFieldQueryParser with the corpus weights as boosts, " + (allWords ? "AND between terms" : "OR between terms"));

    public BuildCost Build(Corpus corpus) => Cost.Measure(() =>
    {
        _fields = corpus.Fields.Select(f => f.Name).ToArray();
        _boosts = corpus.Fields.ToDictionary(f => f.Name, f => f.Weight);
        var config = new IndexWriterConfig(Version, _analyzer) { Similarity = new BM25Similarity() };
        using (var writer = new IndexWriter(_directory, config))
        {
            foreach (var p in corpus.EnumerateProducts())
            {
                var doc = new Document { new StoredField("id", p.Id) };
                // Stored as well as indexed, as an application would, so the record comes back from a hit and the memory figure is fair.
                foreach (var (field, text) in p.Fields) doc.Add(new TextField(field, text, Lucene.Net.Documents.Field.Store.YES));
                writer.AddDocument(doc);
            }
            // One segment, as the Java Lucene, Elasticsearch and Solr indexes are merged (20 Nov 2026).
            writer.ForceMerge(1);
            writer.Commit();
        }
        _searcher = new IndexSearcher(DirectoryReader.Open(_directory)) { Similarity = new BM25Similarity() };
    });

    public long[] Search(string text, int limit)
    {
        var query = fuzzy || Typing ? FuzzyQuery(text) : Parse(text);
        var hits = _searcher!.Search(query, limit).ScoreDocs;
        var keys = new long[hits.Length];
        for (int i = 0; i < hits.Length; i++)
            keys[i] = _searcher.Doc(hits[i].Doc).GetField("id").GetInt64Value()!.Value;
        return keys;
    }

    private Lucene.Net.Search.Query Parse(string text)
    {
        var parser = new MultiFieldQueryParser(Version, _fields, _analyzer, _boosts) { DefaultOperator = allWords ? Operator.AND : Operator.OR };
        return parser.Parse(QueryParserBase.Escape(text));
    }

    private Lucene.Net.Search.Query FuzzyQuery(string text)
    {
        var query = new BooleanQuery();
        var tokens = Tokens(text);
        for (int k = 0; k < tokens.Count; k++)
        {
            string term = tokens[k];
            bool prefix = Typing && k == tokens.Count - 1;
            var perField = new BooleanQuery();
            foreach (string field in _fields)
            {
                int edits = !fuzzy ? 0 : !autoEdits ? 2 : term.Length <= 2 ? 0 : term.Length <= 5 ? 1 : 2;
                Lucene.Net.Search.Query q = prefix ? new PrefixQuery(new Term(field, term))
                    : edits == 0 ? new TermQuery(new Term(field, term)) : new Lucene.Net.Search.FuzzyQuery(new Term(field, term), edits);
                q.Boost = _boosts[field];
                perField.Add(q, Occur.SHOULD);
            }
            query.Add(perField, allWords ? Occur.MUST : Occur.SHOULD);
        }
        return query;
    }

    private List<string> Tokens(string text)
    {
        var tokens = new List<string>();
        using var stream = _analyzer.GetTokenStream("name", text);
        var term = stream.AddAttribute<ICharTermAttribute>();
        stream.Reset();
        while (stream.IncrementToken()) tokens.Add(term.ToString());
        stream.End();
        return tokens;
    }

    public void Dispose()
    {
        _searcher?.IndexReader.Dispose();
        _analyzer.Dispose();
        _directory.Dispose();
    }
}
