"""Merge body and summary extractions per design, and flag what needs a manual look."""
import json
import re


def key(n):
    return [int(x) for x in n.split('.')]


body = json.load(open('extracted.json', encoding='utf-8'))
summ = json.load(open('summary.json', encoding='utf-8'))
merged, report = {}, []
for name in sorted(body):
    raw = open(f'raw/{name}-Curriculum-Designs.txt', encoding='latin-1').read()
    tot = re.search(r'(?:Total\s+(?:Number\s+of\s+)?Lessons|Jumla\s+ya\s+vipindi)\s*[:=]?\s*(\d{2,3})', raw, re.I)
    stated = int(tot.group(1)) if tot else None
    b = {r['subNo']: r for r in body[name]['rows']}
    s = {r['subNo']: r for r in summ.get(name, [])}
    s_total = sum(r['lessons'] for r in s.values())
    use_summary_lessons = bool(s) and stated is not None and s_total == stated
    strand_names = {}
    for src in (s.values(), b.values()):
        for r in src:
            if r.get('strand') and r['strandNo'] and r['strandNo'] not in strand_names:
                strand_names[r['strandNo']] = r['strand']
    # The design's summary table is authoritative for structure and lessons; the body fills in only where
    # the summary couldn't be read, or where a summary name is garbled (it then contains other numbers).
    numbers = list(s) if s else list(b)
    rows = []
    for n in sorted(numbers, key=key):
        sb, ss = b.get(n), s.get(n)
        strand_no = n.split('.')[0] + '.0'
        sub_name = ss['sub'] if ss and not re.search(r'\d+\.\d+', ss['sub']) else (sb or ss)['sub']
        rows.append({
            'strandNo': strand_no,
            'strand': strand_names.get(strand_no),
            'subNo': n,
            'sub': sub_name,
            'lessons': (ss or sb)['lessons'],
            'from': ('both' if sb and ss else 'summary' if ss else 'body'),
        })
    total = sum(r['lessons'] for r in rows)
    flags = []
    if stated and total != stated:
        flags.append(f'total {total} vs stated {stated}')
    if any(not r['strand'] for r in rows):
        flags.append('strand names missing')
    if not rows:
        flags.append('nothing extracted')
    merged[name] = {'stated': stated, 'rows': rows}
    report.append(f'{name:40} {len(rows):3} subs  {"; ".join(flags) or "OK"}')
json.dump(merged, open('merged.json', 'w', encoding='utf-8'), indent=1, ensure_ascii=False)
print('\n'.join(report))
