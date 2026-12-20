"""A text corpus with a vector a record, for the vector and hybrid runs (--vectors, --hybrid): the
records and the queries of a corpus made by one of the other scripts, embedded with
multilingual-e5-small, the embedding model Elasticsearch ships (.multilingual-e5-small), 384 numbers.

Every engine is given these same vectors, the queries' too, so the runs measure the vector index and
the search, not a model: no embedding is timed.

    pip install sentence-transformers numpy
    python3 scripts/make-vectors.py data/corpus data/wands-e5        # WANDS, a few minutes
    python3 scripts/make-vectors.py data/esci-us data/esci-us-e5     # ESCI, 1.2 million: hours on a CPU

A record's text is its searched fields (corpus.json) in their order, a line each, behind "passage: ";
a query's is its text behind "query: ": the prefixes the model was trained with, and Elasticsearch's
own for it. The model reads the first 512 tokens. Vectors are of unit length.

Writes OUT/corpus.json (the source's, named <name>-e5, with "vectors"), products.json (each record
with its vector in "emb", a record a line), queries.json (the source's), vectors.f32 and vectors.ids
(the records' vectors and ids as raw arrays, for the harness's scan of the true nearest) and
queries.f32. Stopped and started again it goes on where it was."""
import argparse, json, os, shutil, sys
import numpy as np

ap = argparse.ArgumentParser()
ap.add_argument("source"); ap.add_argument("out")
ap.add_argument("--model", default="intfloat/multilingual-e5-small")
ap.add_argument("--batch", type=int, default=64)
a = ap.parse_args()
FIELD, BLOCK = "emb", 20_000


def records(path):
    """The records of a products.json written a record a line, or as one JSON array."""
    with open(path, encoding="utf-8") as f:
        if f.readline().strip() != "[":
            f.seek(0)
            yield from json.load(f)
            return
        for line in f:
            line = line.strip().rstrip(",")
            if line.endswith("}]"): line = line[:-1]
            if line.startswith("{"): yield json.loads(line)


corpus = json.load(open(os.path.join(a.source, "corpus.json"), encoding="utf-8"))
fields = [f["fieldName"] for f in corpus["fields"]]
os.makedirs(a.out, exist_ok=True)

from sentence_transformers import SentenceTransformer
model = SentenceTransformer(a.model)
dims = model.get_sentence_embedding_dimension()


def text_of(value):
    return " ".join(str(v) for v in value) if isinstance(value, list) else "" if value is None else str(value)


def embed(texts):
    v = model.encode(texts, batch_size=a.batch, normalize_embeddings=True, convert_to_numpy=True, show_progress_bar=False)
    # Six decimals, as products.json has them: the scan for the truth and the engines read the same numbers.
    return np.round(v.astype("<f4"), 6)


vectors, idfile = os.path.join(a.out, "vectors.f32"), os.path.join(a.out, "vectors.ids")
done = min(os.path.getsize(vectors) // (4 * dims), os.path.getsize(idfile) // 8) if os.path.exists(vectors) and os.path.exists(idfile) else 0
if done: print(f"going on from record {done:,}", flush=True)
with open(vectors, "r+b" if done else "wb") as v, open(idfile, "r+b" if done else "wb") as k:
    v.truncate(done * 4 * dims); v.seek(0, 2); k.truncate(done * 8); k.seek(0, 2)
    ids, texts, n = [], [], 0

    def flush():
        global ids, texts
        if not ids: return
        embed(texts).tofile(v); np.array(ids, dtype="<i8").tofile(k); v.flush(); k.flush()
        ids, texts = [], []
        print(f"{n:,} records", flush=True)

    for r in records(os.path.join(a.source, "products.json")):
        n += 1
        if n <= done: continue
        ids.append(int(r["id"]))
        texts.append("passage: " + "\n".join(t for t in (text_of(r.get(f)) for f in fields) if t))
        if len(ids) == BLOCK: flush()
    flush()

queries = json.load(open(os.path.join(a.source, "queries.json"), encoding="utf-8"))
embed(["query: " + q["text"] for q in queries]).tofile(os.path.join(a.out, "queries.f32"))
shutil.copy(os.path.join(a.source, "queries.json"), os.path.join(a.out, "queries.json"))

all_vectors = np.memmap(vectors, dtype="<f4", mode="r").reshape(-1, dims)
part = os.path.join(a.out, "products.json.part")
with open(part, "w", encoding="utf-8") as out:
    out.write("[\n")
    for i, r in enumerate(records(os.path.join(a.source, "products.json"))):
        record = {"id": int(r["id"]), **{key: value for key, value in r.items() if key != "id"}, FIELD: "\0"}
        emb = "[" + ",".join(f"{x:.6f}".rstrip("0").rstrip(".") for x in all_vectors[i].tolist()) + "]"
        line = json.dumps(record, ensure_ascii=False, separators=(",", ":"))
        out.write(line[:line.rindex('"\\u0000"')] + emb + ("},\n" if i + 1 < len(all_vectors) else "}\n"))
    out.write("]\n")
if i + 1 != len(all_vectors): sys.exit(f"{i + 1:,} records and {len(all_vectors):,} vectors: delete {a.out} and start again")
os.replace(part, os.path.join(a.out, "products.json"))

corpus["name"] += "-e5"
corpus["source"] = corpus.get("source", "") + f"; each record and query embedded with {a.model} ({dims} numbers) by scripts/make-vectors.py"
corpus["vectors"] = {"field": FIELD, "dims": dims, "model": a.model}
json.dump(corpus, open(os.path.join(a.out, "corpus.json"), "w", encoding="utf-8"), indent=2, ensure_ascii=False)
print(f"{a.out}: {len(all_vectors):,} records and {len(queries):,} queries, vectors of {dims}")
