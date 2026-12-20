# Indx Benchmark Harness

Indx against other search engines on public datasets, with typo tolerance on both sides. The same
machine, the same data, the same queries and the same field weights for every engine: a library
against libraries (Lucene.NET, Java Lucene) and a server against servers (Elasticsearch, Solr,
Meilisearch, Typesense). It measures latency (p50, p95, p99 and the mean), throughput with one
client and with as many clients as the machine has cores searching at once, index time and memory.

These are the runs behind [indx.co/benchmarks](https://indx.co/benchmarks).

> **Indx needs a licence file for every dataset here but WANDS.** Without one, Indx indexes only the
> first 100,000 records, and the harness refuses the run rather than measure part of the data. The
> licence is free for development: get the one for Indx 6.1 at https://license.indx.co (a licence for
> 6.0 or before is not read by 6.1), then put the `.license` file
> in the root of this repository (the library comparisons) and in the Indx server's `IndxData/`
> folder (the server comparisons). See Setup.

## What is compared, and what is not

Indx is a typo-tolerant search engine, so this harness measures typo-tolerant search: every engine
with its fuzzy matching on, set the same way on both sides.

- **The same typo rule on both sides.** Each comparison sets Indx to the competitor's own rule: the
  shortest word given one edit, and two. Elasticsearch's `fuzziness: AUTO` is one edit from three
  letters and two from six, which is Indx's default (3/6). Lucene's FuzzyQuery and Solr's `term~` are
  written by the same rule. Meilisearch is 5/9 and Typesense 4/7, and Indx is set to match.
- **Every word of the query required** on both sides, in some field. That is how Indx searches; the
  Lucene engines take any word by default, and with it they are slower still.
- **Each engine otherwise as it ships**: its default analyzer and scoring, the field weights as its
  boosts, nothing tuned.

Beside the typo-tolerant search, each comparison measures **exact words**: Indx at exact words, the
competitor with its fuzzy matching off, every word required on both sides. An engine is faster that
way on words spelt right, and finds no misspelt word, so these rows run on the queries as typed and
not on the ones with edits. `--no-exact` leaves them out.

## The searches

The queries of each dataset, timed set by set:

- **as they are**: the dataset's own queries (real shoppers' queries for ESCI and WANDS, typos kept;
  known-item queries for GeoNames and MusicBrainz);
- **as you type**: the last word cut in half, read as the start of a word (Elasticsearch's
  `bool_prefix`, Solr's `word*`, Typesense's prefix; Meilisearch always reads the last word so);
- **two words** and **six words or more**: the queries of that length;
- **1 edit in one word** and **2 edits in one word**: the queries whose longest word has at least
  `--min-longest` letters, with letters replaced in it, seeded, so the sets are the same on every run.

Each system is warmed up before its first set (at least 300 searches and `--warm-seconds`), and
each set after it for 300 searches and two seconds; then the set is timed on one thread. Throughput
is measured with one client and with as many as the machine has cores (`--threads curve` for 1, 2,
4, 8 and the cores, as indx.co/benchmarks draws them; `--warm-each` for the whole warm-up before
every set).

## Data

Only publicly available data, each dataset from its own project under its own licence, listed in
`datasets.json` with the script in `scripts/` that makes it into a corpus (a folder in `data/` holding
`corpus.json`, `products.json` and `queries.json`):

| Dataset | Source | Licence | Script | Indx licence file |
|---|---|---|---|---|
| `esci-us` | Amazon Shopping Queries (ESCI): 1,215,854 US products, real queries | Apache 2.0 | `make-esci.py` | needed |
| `wands` (folder `corpus`) | Wayfair WANDS: 42,994 products, 480 real queries | MIT | `make-wands.py` | not needed |
| `geonames-1m`, `geonames-all` | GeoNames places (the data of Elastic Rally's geonames track) | CC BY 4.0 | `make-geonames.py` | needed |
| `musicbrainz-1m` to `-all` | MusicBrainz recordings, 1 to 40.8 million | CC0 | `make-musicbrainz.py` | needed |
| `wands-e5`, `esci-us-e5` | WANDS and ESCI with a vector a record (multilingual-e5-small), for `--hybrid` and `--vectors` | MIT, Apache 2.0 | `make-vectors.py` | `wands-e5` not needed, `esci-us-e5` needed |
| `cohere-1m` | A million Wikipedia passages as Cohere embeddings (VectorDBBench) | Apache 2.0 | `make-cohere.py` | needed |

`datasets.json` also says how much memory a machine needs for a fair run on each: below it the
engines swap, the figures measure the disk, and the run is refused.

## Setup

- **.NET 10 SDK.** The Indx library comes from NuGet (the Indx package).
- **An Indx licence file** for every dataset over 100,000 records, which is all of them but WANDS.
  It is free for development: get it at https://license.indx.co and put the `.license` file in the
  repository root, or name it with `--license FILE`; the server comparisons need the same file in the
  Indx server's `IndxData/` folder. Without it Indx indexes the first 100,000, and the
  run is refused rather than measure part of the data.
- **The engines**, in `engines/` (and `typesense/`), downloaded from their projects:
  - `engines/elasticsearch-9.5.6/`: the tarball for your platform. Its bundled JDK also runs Solr and
    Java Lucene, which need Java 21 or later.
  - `engines/solr-10.1.0-slim/`: the slim tarball, standalone mode.
  - `engines/meilisearch`: the release binary, 1.57.0.
  - `engines/lucene/`: lucene-core, -queryparser, -analysis-common and -queries 10.6.0 from Maven Central.
  - `typesense/typesense-server`: Typesense 30.2.

  Each server is started for its rows with a throwaway data folder and stopped after. Elasticsearch
  and Solr get a 4 GB heap, Java Lucene 8 GB (its index is on the heap). Solr's query result cache is
  removed, since the harness repeats its queries.
- **The Indx server** ([github.com/indxSearch/Indx](https://github.com/indxSearch/Indx)) for the server
  comparisons: cloned beside this repository as `../Indx` (or anywhere, named by `INDX_SERVER_DIR`)
  and built in Release against the same Indx package version. Put an admin account in
  `bench-server.local.json` at the root: `{"url": "http://localhost:5101", "email": "...", "password": "..."}`
  (git-ignored), and the licence in the server's `IndxData/` folder. With `--server-fresh` the harness
  starts the server itself for each of its rows, in Production on plain HTTP at
  `http://localhost:5101`, the admin seeded from that file and search statistics off (the other
  engines keep none), and stops it after, so each row's memory is its own; an Indx server already on
  the port is stopped first. Without it, run the server yourself on that address with a team named
  `bench`, and restart it before each comparison. The harness creates a dataset `bench-<corpus>` in
  that team and deletes it after.

## Run

From the repository root, in Release:

```bash
# A queue: every comparison on every dataset, then a summary across them
dotnet run -c Release --project IndxBenchmarks -- --run lucene,elasticsearch \
    --data data/esci-us,data/corpus --perf --min-longest 9 --warm-seconds 20

# One comparison
dotnet run -c Release --project IndxVsLucene -- --perf --data data/esci-us --min-longest 9 --warm-seconds 20
dotnet run -c Release --project IndxVsMeilisearch -- --perf --data data/esci-us --min-longest 9 --warm-seconds 20

# The servers, the Indx server started fresh for each of its rows
dotnet run -c Release --project IndxBenchmarks -- --run solr,elasticsearch,typesense,meilisearch \
    --data data/esci-us,data/corpus --perf --min-longest 9 --warm-seconds 20 --server-fresh
```

The runs behind indx.co/benchmarks add `--threads curve`, and `--merge` for Elasticsearch and Solr:
their index merged into one segment after the load, as both Lucenes' is here. It matters: Solr's
fuzzy searches take about twice as long on the segments its own merging leaves.

```bash
dotnet run -c Release --project IndxBenchmarks -- --run solr,elasticsearch --merge \
    --data data/esci-us --perf --min-longest 9 --warm-seconds 20 --threads curve --server-fresh
```

In a queue, an Indx row that the competitor does not change (the same typo rule: Solr and
Elasticsearch are both 3/6) is measured once per dataset, in the first comparison that has it.

A report is printed and written to `results/`: per system and set, p50, p95, p99, the mean, the
results found, and searches a second at each number of clients; per system the index time. The JSON
beside it holds every search's time.

A run refuses to start while the machine is busy (a load over 3 for the last minute) or while another
run holds `results/.run.lock`: a build or a second benchmark skews every figure. `--busy-ok` runs it
anyway, not for quoting.

Options every comparison takes: `--data DIR`, `--queries N`, `--limit N` (the rows a search asks
for), `--min-longest N`, `--indx-thresholds one/two`, `--threads 1,4,14` (or `curve`, or `none`),
`--tp-seconds 5`, `--warm-seconds 20`, `--warm-each`, `--server-fresh`, `--label`, `--license FILE`,
`--no-exact`. Per comparison: `--no-lucene`, `--no-java-lucene`,
`--lucene-fuzziness 2` (Lucene), `--solr-fuzziness 2` (Solr), `--merge` (Elasticsearch, Solr),
`--typesense-typos N`.

## Vector and hybrid search

`--vectors` and `--hybrid` compare the Indx server with Elasticsearch on vectors, over HTTP as the
text rows are. They are runs of their own, with a report of their own.

- **The same vectors on both sides.** Every record and every query is embedded beforehand with
  multilingual-e5-small, the embedding model Elasticsearch ships (`.multilingual-e5-small`, 384
  numbers), by `scripts/make-vectors.py`. Both engines load the same file and are asked with the
  same query vectors. No embedding is timed, so the run measures the vector index and the search.
- **Compared at the same recall.** An approximate index trades time for recall, so a time alone says
  little. Each system is searched at several widths (Indx's `searchWidth`, Elasticsearch's
  `num_candidates`), and the report puts the two side by side at the narrowest width that reaches a
  recall@10 of 0.90, 0.95 and 0.98. The truth is the harness's own scan of every vector by cosine.
- **Each index as it ships.** Indx with every setting as shipped. Elasticsearch with a
  `dense_vector` field by cosine and its default index, and a second row at `int8_hnsw`
  (`--es-index default` or `int8_hnsw` for one of them), each measured as its own merging leaves it
  and again merged to one segment.
- **Hybrid is judged.** `--hybrid` sends the text and the vector in one search and reports nDCG@10
  against the dataset's own judgements beside the time, with text alone and vectors alone as rows
  of their own. Elasticsearch's hybrid is a `query` and a `knn` in one search, which its free
  licence has; its RRF and linear retrievers need a paid one.

```bash
pip install sentence-transformers numpy
python3 scripts/make-vectors.py data/corpus data/wands-e5       # WANDS: a few minutes
python3 scripts/make-vectors.py data/esci-us data/esci-us-e5    # ESCI: about an hour on an Apple M4

dotnet run -c Release --project IndxVsElasticsearch -- --vectors --data data/esci-us-e5
dotnet run -c Release --project IndxVsElasticsearch -- --hybrid --data data/wands-e5
```

Both need the Indx server set up as for `--server-fresh` (Setup), which is started fresh for the run.
Options: `--widths 0,10,20,50,100,200,400,800` (0 is each engine's default), `--records N` (the first
N, `--vectors` only), `--threads`, `--tp-seconds`, `--warm-seconds`, `--skip-indx`, `--label`.

`cohere-1m` (`scripts/make-cohere.py`) is a second set for `--vectors`: a million Wikipedia passages
as Cohere embeddings of 768 numbers, widely used to compare vector indexes.

## Layout

| Project | What it is |
|---|---|
| `IndxVsLucene` | the Indx library against Lucene.NET (in process) and Java Lucene (its own JVM, timed there) |
| `IndxVsElasticsearch` | the Indx server against Elasticsearch, over HTTP on localhost |
| `IndxVsSolr` | the Indx server against Solr |
| `IndxVsMeilisearch` | the Indx server against Meilisearch |
| `IndxVsTypesense` | the Indx server against Typesense |
| `IndxBenchmarks` | several comparisons on several datasets as one queue, with a summary |
| `smoke` | a short check that the Indx package works on a machine, run on Windows, Linux and macOS by the workflow in `.github/workflows` |
| `Core` | what they share: the corpora and query sets, the timing loop, the throughput test, the reports |

## Licence

MIT. Each dataset and engine is under its own licence.
