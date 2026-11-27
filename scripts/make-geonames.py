"""GeoNames (CC BY 4.0, geonames.org) as a rig corpus: every place in allCountries.txt, the same
data Elastic's own benchmark tool (Rally) ships as its 'geonames' track.

Products are {id, name, asciiname, alternatenames, country}: the GeoNames id, the three name fields
Rally maps as text, and the country code (not searched). The sizes are nested random subsets of
one ordering, by a hash of the id, as for MusicBrainz: the 1M corpus is inside the full one.

The data has no query log, so the queries are known-item: a seeded sample of places from inside
the smallest size, the query the place's name as written. Every place with the same name
(lowercased, spaces folded) is Exact; names held by more than ten places are left out, as too
common to judge. The speed runs judge nothing; the labels are there for a quality run.

    make-geonames.py allCountries.txt OUT-PARENT [SIZES] [QUERIES]

SIZES is comma separated, 'all' for everything; 1000000,all by default. QUERIES 1000.
Writes OUT-PARENT/geonames-<size>/."""
import json, os, random, re, sys
from collections import defaultdict

src, out = sys.argv[1:3]
sizes = (sys.argv[3] if len(sys.argv) > 3 else '1000000,all').split(',')
QUERIES = int(sys.argv[4]) if len(sys.argv) > 4 else 1000
def say(*a): print(*a, flush=True)

def rows():
    with open(src, encoding='utf-8') as f:
        for line in f:
            c = line.rstrip('\n').split('\t')
            yield int(c[0]), c[1], c[2], c[3].replace(',', ', '), c[8]

total = sum(1 for _ in rows())
say(f'{total:,} places')
def frac(gid): return ((gid * 2654435761) & 0xFFFFFFFF) / 4294967296.0
def limit(size): return 1.0 if size == 'all' else int(size) / total
names = {s: ('all' if s == 'all' else f'{int(s) // 1_000_000}m') for s in sizes}
smallest = min(limit(s) for s in sizes)
norm = lambda t: re.sub(r'\s+', ' ', t.strip().lower())

files, counts = {}, {}
for s in sizes:
    d = os.path.join(out, f'geonames-{names[s]}'); os.makedirs(d, exist_ok=True)
    files[s] = open(os.path.join(d, 'products.json'), 'w', encoding='utf-8'); files[s].write('[\n'); counts[s] = 0
by_name = defaultdict(list)   # inside the smallest size: name -> ids, for the queries and their labels
for gid, name, ascii_, alt, country in rows():
    f = frac(gid)
    rec = json.dumps({'id': gid, 'name': name, 'asciiname': ascii_, 'alternatenames': alt, 'country': country}, ensure_ascii=False)
    for s in sizes:
        if f < limit(s):
            files[s].write((',\n' if counts[s] else '') + rec); counts[s] += 1
    if f < smallest: by_name[norm(name)].append((gid, name))
for s in sizes: files[s].write('\n]\n'); files[s].close()

# Queries from the smallest size; in a larger size the same name can have more places, which are
# Exact as well: they are found by name across the whole file.
candidates = sorted((v[0] for k, v in by_name.items() if len(v) <= 10 and len(k) >= 4), key=lambda x: x[0])
random.Random(20261120).shuffle(candidates)
picked = candidates[:QUERIES]
wanted = {norm(n) for _, n in picked}
exact = defaultdict(list)
for gid, name, *_ in rows():
    if norm(name) in wanted: exact[norm(name)].append(gid)

for s in sizes:
    d = os.path.join(out, f'geonames-{names[s]}')
    inside = lambda gid: frac(gid) < limit(s)
    queries = [{'id': str(gid), 'text': name, 'labels': {str(g): 'Exact' for g in exact[norm(name)] if inside(g)}} for gid, name in picked]
    with open(os.path.join(d, 'queries.json'), 'w', encoding='utf-8') as f: json.dump(queries, f, ensure_ascii=False)
    with open(os.path.join(d, 'corpus.json'), 'w', encoding='utf-8') as f:
        json.dump({
            'name': f'geonames-{names[s]}',
            'source': f'GeoNames allCountries.txt (CC BY 4.0, geonames.org): {counts[s]:,} of {total:,} places, a nested random subset by id hash; '
                      f'{len(queries):,} known-item queries, a place\'s name, sampled with seed 20261120 from inside the smallest size; every place with that name Exact',
            'grades': [{'name': 'Exact', 'gain': 1}, {'name': 'Irrelevant', 'gain': 0}],
            'fields': [{'fieldName': 'name', 'weight': 3}, {'fieldName': 'asciiname', 'weight': 2}, {'fieldName': 'alternatenames', 'weight': 1}],
        }, f, ensure_ascii=False, indent=2)
    say(f'geonames-{names[s]}: {counts[s]:,} places')
