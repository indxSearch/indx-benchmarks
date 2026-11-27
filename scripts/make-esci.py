"""Amazon's Shopping Queries Dataset (ESCI, Apache 2.0, github.com/amazon-science/esci-data) as a
rig corpus: the US products, and real customer queries from the same set.

Products are {id, asin, title, brand, color, bullets}: every product with locale 'us', the title,
brand and colour as listed and the bullet points whole. The description is left out (often empty,
often HTML). ESCI keys products by ASIN; the rig wants a number, so the products are numbered in
ASIN order and the ASIN kept beside the number.

Queries are a seeded sample of the US queries, each with its judgements from the set as it ships:
Exact, Substitute, Complement, Irrelevant, with the gains of the ESCI paper (1, 0.1, 0.01, 0). The
rig's speed runs judge nothing; the labels are there so the same folder serves a quality run.

    make-esci.py ESCI-DIR OUT-DIR [QUERIES]

ESCI-DIR holds shopping_queries_dataset_products.parquet and shopping_queries_dataset_examples.parquet.
QUERIES is 1000 by default. Needs pyarrow (data/.venv)."""
import json, os, random, sys
import pyarrow.parquet as pq

src, out = sys.argv[1:3]
QUERIES = int(sys.argv[3]) if len(sys.argv) > 3 else 1000
def say(*a): print(*a, flush=True)

products = pq.read_table(os.path.join(src, 'shopping_queries_dataset_products.parquet'),
                         columns=['product_id', 'product_locale', 'product_title', 'product_brand', 'product_color', 'product_bullet_point'],
                         filters=[('product_locale', '=', 'us')]).to_pylist()
products.sort(key=lambda p: p['product_id'])
ids = {p['product_id']: i + 1 for i, p in enumerate(products)}
say(f'{len(products):,} US products')

os.makedirs(out, exist_ok=True)
with open(os.path.join(out, 'products.json'), 'w', encoding='utf-8') as f:
    f.write('[\n')
    for i, p in enumerate(products):
        rec = {'id': ids[p['product_id']], 'asin': p['product_id'], 'title': p['product_title'] or '', 'brand': p['product_brand'] or '',
               'color': p['product_color'] or '', 'bullets': p['product_bullet_point'] or ''}
        f.write(('' if i == 0 else ',\n') + json.dumps(rec, ensure_ascii=False))
    f.write('\n]\n')
del products

grade = {'E': 'Exact', 'S': 'Substitute', 'C': 'Complement', 'I': 'Irrelevant'}
examples = pq.read_table(os.path.join(src, 'shopping_queries_dataset_examples.parquet'),
                         columns=['query_id', 'query', 'product_id', 'product_locale', 'esci_label'],
                         filters=[('product_locale', '=', 'us')]).to_pylist()
queries = {}
for e in examples:
    if e['product_id'] not in ids: continue
    q = queries.setdefault(e['query_id'], {'id': str(e['query_id']), 'text': e['query'].strip(), 'labels': {}})
    q['labels'][str(ids[e['product_id']])] = grade[e['esci_label']]
say(f'{len(queries):,} US queries')
picked = sorted(queries.values(), key=lambda q: int(q['id']))
random.Random(20261120).shuffle(picked)
picked = [q for q in picked if q['text']][:QUERIES]
with open(os.path.join(out, 'queries.json'), 'w', encoding='utf-8') as f:
    json.dump(picked, f, ensure_ascii=False)

with open(os.path.join(out, 'corpus.json'), 'w', encoding='utf-8') as f:
    json.dump({
        'name': 'esci-us',
        'source': f'Amazon Shopping Queries Dataset (ESCI, Apache 2.0), locale us: {len(ids):,} products (title, brand, colour, bullet points), '
                  f'{len(picked):,} customer queries sampled with seed 20261120 from {len(queries):,}, with the set\'s own judgements',
        'grades': [{'name': 'Exact', 'gain': 1}, {'name': 'Substitute', 'gain': 0.1}, {'name': 'Complement', 'gain': 0.01}, {'name': 'Irrelevant', 'gain': 0}],
        'fields': [{'fieldName': 'title', 'weight': 3}, {'fieldName': 'brand', 'weight': 2}, {'fieldName': 'color', 'weight': 1}, {'fieldName': 'bullets', 'weight': 1}],
    }, f, ensure_ascii=False, indent=2)
say(f'written to {out}')
