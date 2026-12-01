"""Parse the 'Summary of strands and sub-strands' table from the reading-order text of each design."""
import glob
import json
import os
import re

START = re.compile(r'(Suggested\s+Lesson\s+Allocation|Suggested\s+Number\s+of\s+Lessons|Idadi\s+ya\s+Vipindi|Number\s+of\s+lessons)\s*$', re.I)
END = re.compile(r'^\s*(Total|Jumla|Note\b|Kumbuka|Grand Total)', re.I)
ENTRY = re.compile(
    r'(?:(?<![\d.])(\d{1,2})(?:\.0)?\.?\s+([A-Z][^\d]*?)\s+)?'      # optional strand: "1.0 Numbers" or "3 Statistics"
    r'(?<![\d.])(\d{1,2}\.[1-9]\d?(?:\.\d{1,2})?)\.?\s*'          # sub-strand number
    r'([A-Za-z(\'"‘“][^\n]*?)'                           # sub-strand name
    r'\s+(\d{1,3})(?:\s*lessons?)?\s*$', re.I)


def parse(path):
    lines = [l.strip() for l in open(path, encoding='latin-1').read().split('\n')]
    starts = [i for i, l in enumerate(lines) if START.search(l) and 'per week' not in l.lower()]
    if not starts:
        return []
    i = starts[0] + 1
    rows, pending = [], ''
    while i < len(lines) and not END.match(lines[i]) and i < starts[0] + 200:
        line = lines[i]
        i += 1
        if not line or re.fullmatch(r'[ivxlc\d]+', line, re.I):
            continue
        text = (pending + ' ' + line).strip() if pending else line
        m = ENTRY.match(text) or ENTRY.search(text)
        if m:
            rows.append({'strandNo': (m.group(1) + '.0') if m.group(1) else None, 'strand': m.group(2).strip() if m.group(2) else None,
                         'subNo': m.group(3), 'sub': re.sub(r'\s+', ' ', m.group(4)).strip(' -:'), 'lessons': int(m.group(5))})
            pending = ''
        else:
            pending = text[-200:]
    return rows


if __name__ == '__main__':
    out = {}
    for p in sorted(glob.glob('raw/*-Designs.txt')):
        name = os.path.basename(p).replace('-Curriculum-Designs.txt', '')
        out[name] = parse(p)
    json.dump(out, open('summary.json', 'w', encoding='utf-8'), indent=1, ensure_ascii=False)
    for k, v in out.items():
        print(f'{k:40} {len(v):3} rows {sum(r["lessons"] for r in v):4} lessons')
