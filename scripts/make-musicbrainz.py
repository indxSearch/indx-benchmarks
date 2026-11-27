"""MusicBrainz recordings at several sizes, for finding how far Indx scales: products are
{id, title, artist, release}, one per recording (the core dump's ~35 million), the artist its
credit as printed, the release the first one a track of it sits on.

The sizes are nested random subsets of one ordering, by a hash of the recording id: the 1M corpus
is inside the 5M, the 5M inside the 10M, and so on. The queries are the same in every size,
drawn from inside the smallest: "title artist" of a recording whose title has a word of five
letters or more. Every recording in the corpus with the same title and artist (lowercased,
spaces folded) is Exact, since MusicBrainz holds a song once per recording of it; queries with
more than ten such in the full set are left out, as too common to judge.

    make-musicbrainz.py MBDUMP-DIR OUT-PARENT [SIZES]

MBDUMP-DIR holds the extracted tables recording, artist_credit, track, medium, release (the
PostgreSQL COPY text of mbdump.tar.bz2). SIZES is comma separated, 'all' for everything; by
default 1000000,5000000,10000000,20000000,all. Writes OUT-PARENT/musicbrainz-<size>/."""
import json, sys, os, re
from array import array

src, out = sys.argv[1:3]
sizes = (sys.argv[3] if len(sys.argv) > 3 else '1000000,5000000,10000000,20000000,all').split(',')
QUERIES = 1000

ESC = re.compile(r'\\(.)')
def unescape(s):
    # COPY text: \N is null, backslash escapes \\ \t \n \r.
    if s == '\\N': return ''
    if '\\' not in s: return s
    return ESC.sub(lambda m: {'t': '\t', 'n': ' ', 'r': ' ', '\\': '\\'}.get(m.group(1), m.group(1)), s)

def rows(table):
    with open(os.path.join(src, table), encoding='utf-8') as f:
        for line in f:
            yield line.rstrip('\n').split('\t')

def say(*a): print(*a, flush=True)

credits = {}
for r in rows('artist_credit'): credits[int(r[0])] = unescape(r[1])
say(f'{len(credits):,} artist credits')
releases = {}
for r in rows('release'): releases[int(r[0])] = unescape(r[2])
say(f'{len(releases):,} releases')
medium_release = {}
for r in rows('medium'): medium_release[int(r[0])] = int(r[1])
say(f'{len(medium_release):,} media')

max_rec = 0; total = 0
for r in rows('recording'):
    total += 1; max_rec = max(max_rec, int(r[0]))
first_release = array('i', bytes(4 * (max_rec + 1)))
tracks = 0
for r in rows('track'):
    tracks += 1
    rec = int(r[2])
    if rec <= max_rec and first_release[rec] == 0:
        first_release[rec] = medium_release.get(int(r[3]), 0)
del medium_release
say(f'{tracks:,} tracks, {total:,} recordings')

def frac(rid): return ((rid * 2654435761) & 0xFFFFFFFF) / 4294967296.0
def limit(size): return 1.0 if size == 'all' else int(size) / total
names = {s: ('all' if s == 'all' else f'{int(s) // 1_000_000}m') for s in sizes}
smallest = min(limit(s) for s in sizes)
norm = lambda t: re.sub(r'\s+', ' ', t.strip().lower())

# Pass 1: the products of every size, and query candidates from inside the smallest.
files = {}
for s in sizes:
    d = os.path.join(out, f'musicbrainz-{names[s]}'); os.makedirs(d, exist_ok=True)
    files[s] = [open(os.path.join(d, 'products.json'), 'w', encoding='utf-8'), 0]
    files[s][0].write('[\n')
band = smallest * min(1.0, 30 * QUERIES / max(1, smallest * total))
candidates = []
for r in rows('recording'):
    rid = int(r[0]); f = frac(rid)
    title = unescape(r[2]); artist = credits.get(int(r[3]), '')
    rel = first_release[rid]
    p = json.dumps({'id': rid, 'title': title, 'artist': artist, 'release': releases.get(rel, '') if rel else ''}, ensure_ascii=False)
    for s in sizes:
        if f < limit(s):
            o = files[s]; o[0].write((',\n' if o[1] else '') + p); o[1] += 1
    if f < band and title and artist and artist.lower() not in ('[unknown]', 'various artists') \
            and max((len(w) for w in title.split()), default=0) >= 5:
        candidates.append((f, title, artist))
for s in sizes: files[s][0].write('\n]\n'); files[s][0].close()
say('products: ' + ', '.join(f'{names[s]} {files[s][1]:,}' for s in sizes))

# Pass 2: every recording with a candidate's title and artist, with its place in the ordering.
candidates.sort()
keys = {}
for f, t, a in candidates: keys.setdefault((norm(t), norm(a)), (t, a))
holders = {k: [] for k in keys}
for r in rows('recording'):
    k = (norm(unescape(r[2])), norm(credits.get(int(r[3]), '')))
    if k in holders: holders[k].append(int(r[0]))
chosen = [(k, keys[k]) for k in keys if len(holders[k]) <= 10][:QUERIES]
say(f'{len(candidates):,} candidates, {len(chosen)} queries')

for s in sizes:
    d = os.path.join(out, f'musicbrainz-{names[s]}')
    with open(os.path.join(d, 'queries.json'), 'w', encoding='utf-8') as q:
        q.write('[\n' + ',\n'.join(json.dumps({'id': str(i), 'text': f'{t} {a}', 'labels': {str(h): 'Exact' for h in holders[k] if frac(h) < limit(s)}},
                                              ensure_ascii=False) for i, (k, (t, a)) in enumerate(chosen)) + '\n]\n')
    json.dump({'name': f'musicbrainz-{names[s]}',
               'source': f'MusicBrainz core dump ({src}), recordings: {files[s][1]:,} of {total:,}, a nested random subset by id hash; '
                         'queries "title artist" from inside the smallest size, every recording with that title and artist Exact',
               'grades': [{'name': 'Exact', 'gain': 1}, {'name': 'Irrelevant', 'gain': 0}],
               'fields': [{'fieldName': 'title', 'weight': 3}, {'fieldName': 'artist', 'weight': 2}, {'fieldName': 'release', 'weight': 1}]},
              open(os.path.join(d, 'corpus.json'), 'w'), indent=2)
