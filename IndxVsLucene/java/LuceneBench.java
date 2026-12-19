import java.io.*;
import java.nio.charset.StandardCharsets;
import java.nio.file.*;
import java.util.*;
import java.util.concurrent.*;
import java.util.concurrent.atomic.AtomicLong;

import org.apache.lucene.analysis.Analyzer;
import org.apache.lucene.analysis.LowerCaseFilter;
import org.apache.lucene.analysis.miscellaneous.ASCIIFoldingFilter;
import org.apache.lucene.analysis.standard.StandardTokenizer;
import org.apache.lucene.analysis.TokenStream;
import org.apache.lucene.analysis.standard.StandardAnalyzer;
import org.apache.lucene.analysis.tokenattributes.CharTermAttribute;
import org.apache.lucene.document.*;
import org.apache.lucene.index.*;
import org.apache.lucene.search.*;
import org.apache.lucene.search.similarities.BM25Similarity;
import org.apache.lucene.store.ByteBuffersDirectory;

/**
 * Java Lucene for the rig (JavaLuceneSystem.cs), run with the source launcher: java -cp 'jars/*' LuceneBench.java.
 * It is the in-process Lucene.NET setup, in Lucene 10: StandardAnalyzer, BM25, an index in memory
 * (ByteBuffersDirectory), every field stored as well as indexed, merged to one segment, and per
 * term a SHOULD over the fields boosted by the corpus weights, the term a FuzzyQuery or a TermQuery:
 * fuzzy 0 a TermQuery, 1 a FuzzyQuery of two edits, A Elasticsearch's AUTO (a TermQuery up to two
 * letters, one edit up to five, two from six). It times itself, so no pipe is in the numbers.
 *
 * Commands, one per line on stdin, one answer line on stdout:
 *   BUILD tsv fuzzy name:weight,... allWords fold -> BUILT seconds documents java-version
 *     (fold 1: accents folded, ASCIIFoldingFilter, as the exact row does since 30 Nov 2026)
 *   LATENCY queries limit [warm s]    -> TIMES ms,ms,...;HITS n,n,...   (after the warm-up)
 *   THROUGHPUT queries limit threads seconds -> QPS x
 *   TYPING 1|0                        -> OK   (the last word a PrefixQuery: match_bool_prefix)
 *   QUIT
 */
public class LuceneBench {
    static Analyzer analyzer = new StandardAnalyzer();
    static Analyzer folding() {
        return new Analyzer() {
            @Override protected TokenStreamComponents createComponents(String field) {
                var source = new StandardTokenizer();
                TokenStream stream = new ASCIIFoldingFilter(new LowerCaseFilter(source));
                return new TokenStreamComponents(source, stream);
            }
        };
    }
    static IndexSearcher searcher;
    static String[] fields;
    static float[] boosts;
    static boolean fuzzy;
    static boolean auto;
    static boolean typing;
    static boolean allWords;

    public static void main(String[] args) throws Exception {
        IndexSearcher.setMaxClauseCount(1 << 20);
        var in = new BufferedReader(new InputStreamReader(System.in, StandardCharsets.UTF_8));
        var out = new PrintStream(new FileOutputStream(FileDescriptor.out), true, StandardCharsets.UTF_8);
        for (String line; (line = in.readLine()) != null; ) {
            String[] a = line.split("\t");
            switch (a[0]) {
                case "BUILD" -> { allWords = a.length > 4 && a[4].equals("1"); if (a.length > 5 && a[5].equals("1")) analyzer = folding(); auto = a[2].equals("A"); out.println(build(a[1], !a[2].equals("0"), a[3])); }
                case "LATENCY" -> out.println(latency(read(a[1]), Integer.parseInt(a[2]), a.length > 3 ? Double.parseDouble(a[3]) : 2));
                case "TYPING" -> { typing = a[1].equals("1"); out.println("OK"); }
                case "THROUGHPUT" -> out.println("QPS " + throughput(read(a[1]), Integer.parseInt(a[2]), Integer.parseInt(a[3]), Double.parseDouble(a[4])));
                case "QUIT" -> { return; }
                default -> out.println("ERROR unknown command " + a[0]);
            }
        }
    }

    static List<String> read(String file) throws IOException { return Files.readAllLines(Path.of(file), StandardCharsets.UTF_8); }

    static String build(String tsv, boolean fz, String fieldSpec) throws IOException {
        fuzzy = fz;
        String[] specs = fieldSpec.split(",");
        fields = new String[specs.length]; boosts = new float[specs.length];
        for (int i = 0; i < specs.length; i++) {
            int at = specs[i].lastIndexOf(':');
            fields[i] = specs[i].substring(0, at); boosts[i] = Float.parseFloat(specs[i].substring(at + 1));
        }
        long start = System.nanoTime();
        var dir = new ByteBuffersDirectory();
        var config = new IndexWriterConfig(analyzer).setSimilarity(new BM25Similarity());
        int docs = 0;
        try (var writer = new IndexWriter(dir, config); var reader = Files.newBufferedReader(Path.of(tsv), StandardCharsets.UTF_8)) {
            for (String line; (line = reader.readLine()) != null; ) {
                String[] cols = line.split("\t", -1);
                var doc = new Document();
                doc.add(new StoredField("id", Long.parseLong(cols[0])));
                for (int i = 0; i < fields.length; i++)
                    if (!cols[i + 1].isEmpty()) doc.add(new TextField(fields[i], cols[i + 1], Field.Store.YES));
                writer.addDocument(doc);
                docs++;
            }
            writer.forceMerge(1);
            writer.commit();
        }
        searcher = new IndexSearcher(DirectoryReader.open(dir));
        searcher.setSimilarity(new BM25Similarity());
        return "BUILT " + (System.nanoTime() - start) / 1e9 + " " + docs + " " + Runtime.version().feature();
    }

    static Query query(String text) throws IOException {
        var outer = new BooleanQuery.Builder();
        try (TokenStream ts = analyzer.tokenStream("f", text)) {
            var term = ts.addAttribute(CharTermAttribute.class);
            ts.reset();
            var tokens = new java.util.ArrayList<String>();
            while (ts.incrementToken()) tokens.add(term.toString());
            ts.end();
            for (int k = 0; k < tokens.size(); k++) {
                String t = tokens.get(k);
                boolean prefix = typing && k == tokens.size() - 1;
                var perField = new BooleanQuery.Builder();
                for (int i = 0; i < fields.length; i++) {
                    Term lt = new Term(fields[i], t);
                    int edits = !fuzzy ? 0 : !auto ? 2 : t.length() <= 2 ? 0 : t.length() <= 5 ? 1 : 2;
                    Query q = prefix ? new PrefixQuery(lt) : edits == 0 ? new TermQuery(lt) : new FuzzyQuery(lt, edits);
                    perField.add(new BoostQuery(q, boosts[i]), BooleanClause.Occur.SHOULD);
                }
                outer.add(perField.build(), allWords ? BooleanClause.Occur.MUST : BooleanClause.Occur.SHOULD);
            }
        }
        return outer.build();
    }

    static int search(String text, int limit) throws IOException {
        var hits = searcher.search(query(text), limit).scoreDocs;
        StoredFields stored = searcher.storedFields();
        long sum = 0;
        for (ScoreDoc h : hits) sum += stored.document(h.doc).getField("id").numericValue().longValue();
        if (sum == Long.MIN_VALUE) System.err.print("");
        return hits.length;
    }

    // The rig's warm-up rule: at least 300 searches and at least the seconds given, cycling through the set.
    static String latency(List<String> texts, int limit, double warmSeconds) throws IOException {
        long warmUntil = System.nanoTime() + (long) (warmSeconds * 1e9);
        for (int w = 0; w < 300 || System.nanoTime() < warmUntil; w++) search(texts.get(w % texts.size()), limit);
        var times = new StringBuilder(); var hits = new StringBuilder();
        for (String t : texts) {
            long s = System.nanoTime();
            int n = search(t, limit);
            double ms = (System.nanoTime() - s) / 1e6;
            if (times.length() > 0) { times.append(','); hits.append(','); }
            times.append(ms); hits.append(n);
        }
        return "TIMES " + times + ";HITS " + hits;
    }

    static double throughput(List<String> texts, int limit, int threads, double seconds) throws Exception {
        var done = new AtomicLong();
        long start = System.nanoTime(), until = start + (long) (seconds * 1e9);
        var pool = Executors.newFixedThreadPool(threads);
        var futures = new ArrayList<Future<?>>();
        for (int t = 0; t < threads; t++) {
            int from = t * (texts.size() / threads + 1);
            futures.add(pool.submit(() -> {
                long n = 0;
                for (int i = from; System.nanoTime() < until; i++, n++) search(texts.get(i % texts.size()), limit);
                done.addAndGet(n);
                return null;
            }));
        }
        for (var f : futures) f.get();
        pool.shutdown();
        return done.get() / ((System.nanoTime() - start) / 1e9);
    }
}
