"""Extract strands, sub-strands and suggested lessons from KICD curriculum designs (reading-order text).

In the body of each design, every sub-strand row carries the strand and sub-strand cells and a lesson count,
e.g. "1.0 Numbers 1.1 Whole Numbers" / "(20 lessons)". Only structure is taken (D-024): no learning outcomes.
"""
import glob
import json
import os
import re
from collections import Counter

LESSONS = re.compile(r'\(\s*(\d+)\s*(?:lessons?|lesson)\s*\)|\(\s*vipindi\s*(\d+)\s*\)|^\s*(\d+)\s*lessons?\s*$', re.I)
SUB = re.compile(r'(?<![\d.])(\d{1,2}\.[1-9]\d?(?:\.\d{1,2})?)\.?\s*(?=[A-Za-z(\'"‘“])')
STRAND = re.compile(r'(?<![\d.])(\d{1,2})\.0\.?\s*(?=[A-Za-z(\'"‘“])')
STOP = re.compile(r'(Question\(?s\)?|Inquiry|Swali|Maswali|Experiences|Outcomes|Matokeo|Resources|Activities)\s*$', re.I)


def clean(s):
    s = s.replace('\xad', ' - ').replace('\xb7', '').replace('\x96', '-').replace('\x97', '-').replace('\x92', "'")
    s = re.sub(r'\s+', ' ', s)
    return s.strip(' :-,;.')


def lessons_in(line):
    m = LESSONS.search(line)
    if not m:
        return None
    return int(next(g for g in m.groups() if g))


def extract(path):
    lines = [l.strip() for l in open(path, encoding='latin-1').read().split('\n')]
    entries, problems = [], []
    for i, line in enumerate(lines):
        n = lessons_in(line)
        if n is None or 'per week' in line.lower() or 'total' in line.lower():
            continue
        before = LESSONS.split(line)[0] if LESSONS.search(line) else ''
        window = [before] if before.strip() else []
        j = i - 1
        while j >= 0 and len(window) < 14:
            prev = lines[j]
            if lessons_in(prev) is not None:
                break
            if STOP.search(prev) and window:
                break
            window.insert(0, prev)
            if STOP.search(prev):
                window.pop(0)
                break
            j -= 1
        text = clean(' '.join(window))
        subs = list(SUB.finditer(text))
        if not subs:
            problems.append({'line': i + 1, 'text': text[-160:], 'lessons': n})
            continue
        m = subs[-1]
        name = clean(text[m.end():])
        strand_no, strand_name = None, None
        strands = list(STRAND.finditer(text[:m.start()]))
        if strands:
            s = strands[-1]
            strand_no = s.group(1) + '.0'
            strand_name = clean(text[s.end():m.start()])
        entries.append({'strandNo': strand_no, 'strand': strand_name or None, 'subNo': m.group(1), 'sub': name,
                        'lessons': n, 'line': i + 1})
    return entries, problems


def outline(entries):
    """Strands with their sub-strands, in order; strand names taken from any row that carries them."""
    names = {}
    for e in entries:
        if e['strandNo'] and e['strand']:
            names.setdefault(e['strandNo'], Counter())[e['strand']] += 1
    seen, result = set(), []
    for e in entries:
        key = e['subNo']
        if key in seen:
            continue
        seen.add(key)
        strand_no = e['subNo'].split('.')[0] + '.0'
        result.append({'strandNo': strand_no, 'strand': names[strand_no].most_common(1)[0][0] if strand_no in names else None,
                       'subNo': e['subNo'], 'sub': e['sub'], 'lessons': e['lessons']})
    return result


if __name__ == '__main__':
    out = {}
    for p in sorted(glob.glob('raw/*-Designs.txt')):
        name = os.path.basename(p).replace('-Curriculum-Designs.txt', '')
        entries, problems = extract(p)
        rows = outline(entries)
        missing = sum(1 for r in rows if not r['strand'])
        out[name] = {'rows': rows, 'problems': problems}
        print(f'{name:40} {len(rows):3} sub-strands  {len(problems):2} unparsed  {missing:2} without strand name  {sum(r["lessons"] for r in rows):4} lessons')
    json.dump(out, open('extracted.json', 'w', encoding='utf-8'), indent=1, ensure_ascii=False)
