"""Independent check: does every strand and sub-strand name in final.json occur in the design it cites?

Compares on letters and digits only (ignores case, punctuation, line breaks and hyphenation), so a name passes
if its words appear in that order anywhere in the design's text. Lessons: checks the number occurs in the
design's summary table region next to the name, or in the body as "(N lessons)" near the name.
"""
import json
import re


def norm(s):
    s = s.replace('\xad', ' ').replace('\x96', ' ').replace('\x92', "'")
    return re.sub(r'[^a-z0-9]', '', s.lower())


final = json.load(open('final.json', encoding='utf-8'))
total = found = 0
misses = []
for o in final:
    text = norm(open(f"raw/{o['design']}-Curriculum-Designs.txt", encoding='latin-1').read())
    for s in o['strands']:
        items = [('strand', s['strandNo'], s['strand'])] + [('sub', b['subNo'], b['sub']) for b in s['subs']]
        for kind, num, name in items:
            total += 1
            if norm(name) in text:
                found += 1
            else:
                misses.append((o['design'], kind, num, name))
print(f'{found}/{total} names found verbatim in their design ({100 * found / total:.1f}%)')

# Lessons: the count must appear within a short distance after an occurrence of the sub-strand's name, either in
# the summary table ("Name 12") or in the body ("Name (12 lessons)").
checked = ok = 0
lesson_misses = []
for o in final:
    text = norm(open(f"raw/{o['design']}-Curriculum-Designs.txt", encoding='latin-1').read())
    for s in o['strands']:
        for b in s['subs']:
            if b['lessons'] is None:
                continue
            checked += 1
            key, want = norm(b['sub']), str(b['lessons'])
            hits = [m.end() for m in re.finditer(re.escape(key), text)]
            if any(re.match(rf'^.{{0,40}}?(?<!\d){want}(?!\d)', text[h:h + 60]) for h in hits):
                ok += 1
            else:
                lesson_misses.append((o['design'], b['subNo'], b['sub'], b['lessons']))
print(f'{ok}/{checked} lesson counts found next to their sub-strand in the design ({100 * ok / checked:.1f}%)')
for d, n, name, l in lesson_misses:
    print(f'   lessons {d} {n} {name}: {l}')
by = {}
for m in misses:
    by.setdefault(m[0], []).append(m)
for d, ms in sorted(by.items()):
    print(f'== {d}: {len(ms)}')
    for _, kind, num, name in ms[:50]:
        print(f'   {kind:6} {num:7} {name}')
