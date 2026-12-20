"""Cohere 1M for the vector runs (--vectors): VectorDBBench's cohere_medium_1m, a million passages of
Wikipedia as Cohere embeddings of 768 numbers, and 1,000 query embeddings. Made into raw arrays the
harness reads; it writes products.json (about 9 GB) from them on the first run, and finds the true
nearest itself, so the published neighbours are not needed.

    pip install pyarrow numpy
    python3 scripts/make-cohere.py data/cohere-1m

Downloads train.parquet (3.1 GB) and test.parquet from assets.zilliz.com/benchmark/cohere_medium_1m
unless they are in the folder already."""
import json, os, sys, urllib.request
import numpy as np
import pyarrow.parquet as pq

BASE = "https://assets.zilliz.com/benchmark/cohere_medium_1m/"
out = sys.argv[1]
os.makedirs(out, exist_ok=True)

def convert(name, vectors, ids=None):
    path = os.path.join(out, name)
    if not os.path.exists(path):
        print("downloading", name)
        urllib.request.urlretrieve(BASE + name, path + ".part")
        os.replace(path + ".part", path)
    rows = 0
    with open(os.path.join(out, vectors), "wb") as v, open(os.path.join(out, ids) if ids else os.devnull, "wb") as k:
        for batch in pq.ParquetFile(path).iter_batches(batch_size=20_000, columns=["id", "emb"]):
            emb = batch.column("emb").flatten().to_numpy(zero_copy_only=False).astype("<f4")
            assert emb.size == batch.num_rows * 768, f"{name}: {emb.size} numbers for {batch.num_rows} rows"
            emb.tofile(v)
            batch.column("id").to_numpy(zero_copy_only=False).astype("<i8").tofile(k)
            rows += batch.num_rows
    print(f"{name}: {rows:,} vectors")

convert("train.parquet", "vectors.f32", "vectors.ids")
convert("test.parquet", "queries.f32")
with open(os.path.join(out, "corpus.json"), "w") as f:
    json.dump({"name": "cohere-1m", "source": "VectorDBBench cohere_medium_1m (Cohere embeddings of Wikipedia)",
               "vectors": {"field": "emb", "dims": 768}}, f, indent=2)
