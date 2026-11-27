"""WANDS, the Wayfair ANnotation DataSet (MIT, github.com/wayfair/WANDS), as a corpus: 42,994
furniture products, 480 real queries and 233,448 judgements graded Exact, Partial or Irrelevant.

Products are {id, name, class, category, description, features} with the ratings beside them (not
searched); ids are the dataset's plus one. In features the attribute pairs are separated by spaces
instead of bars, since the bar is no word delimiter and would join the last word of one pair to the
first of the next. Fields are weighted name 2, class and category 1, description and features 0.5.

    git clone --depth 1 https://github.com/wayfair/WANDS.git data/wands-source
    python3 scripts/make-wands.py data/wands-source/dataset data/corpus

(On macOS, do not clone into data/wands: the file system folds case and the corpus would land in
it.) Until 26 Nov 2026 the corpus was written by an internal tool that also added a text field for
embeddings, which no comparison searches; this script leaves it out."""
import csv, json, os, sys

src, out = sys.argv[1:3]
os.makedirs(out, exist_ok=True)
csv.field_size_limit(sys.maxsize)
GRADES = ["Exact", "Partial", "Irrelevant"]


def rows(name):
    with open(os.path.join(src, name), encoding="utf-8", newline="") as f:
        yield from csv.DictReader(f, delimiter="\t")


def key(product_id):
    return int(product_id) + 1


def write_array(path, elements):
    with open(path, "w", encoding="utf-8") as f:
        f.write("[")
        for i, element in enumerate(elements):
            f.write(("\n" if i == 0 else ",\n") + element)
        f.write("\n]\n")


def product(row):
    p = {
        "id": key(row["product_id"]),
        "name": row["product_name"],
        "class": row["product_class"],
        "category": row["category hierarchy"],
        "description": row["product_description"],
        "features": row["product_features"].replace("|", " "),
    }
    for column, name in (("rating_count", "ratingCount"), ("average_rating", "averageRating"), ("review_count", "reviewCount")):
        try:
            p[name] = float(row[column])
        except (TypeError, ValueError):
            pass
    return json.dumps(p, ensure_ascii=False, separators=(",", ":"))


count = 0
def products():
    global count
    for row in rows("product.csv"):
        count += 1
        yield product(row)
write_array(os.path.join(out, "products.json"), products())

queries = {row["query_id"]: {"id": row["query_id"], "text": row["query"], "labels": {}} for row in rows("query.csv")}
labels = 0
for row in rows("label.csv"):
    if row["label"] not in GRADES:
        sys.exit(f"label.csv has a label '{row['label']}' that is none of {', '.join(GRADES)}")
    queries[row["query_id"]]["labels"][str(key(row["product_id"]))] = row["label"]
    labels += 1
write_array(os.path.join(out, "queries.json"), (json.dumps(q, ensure_ascii=False, separators=(",", ":")) for q in queries.values()))

with open(os.path.join(out, "corpus.json"), "w", encoding="utf-8") as f:
    json.dump({
        "name": "wands",
        "source": "Wayfair WANDS (MIT), github.com/wayfair/WANDS. Product ids are the dataset's plus one.",
        "grades": [{"name": "Exact", "gain": 1}, {"name": "Partial", "gain": 0.5}, {"name": "Irrelevant", "gain": 0}],
        # The name carries the weight, as a title does; class and category are short and curated;
        # description and features are long and say much beside the point.
        "fields": [{"fieldName": "name", "weight": 2}, {"fieldName": "class", "weight": 1}, {"fieldName": "category", "weight": 1},
                   {"fieldName": "description", "weight": 0.5}, {"fieldName": "features", "weight": 0.5}],
    }, f, indent=2)

print(f"WANDS: {count:,} products, {len(queries)} queries, {labels:,} judgements written to {out}")
