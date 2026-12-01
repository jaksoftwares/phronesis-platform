"""Show a design's raw summary table and the merged extraction, for manual review."""
import json
import re
import sys

merged = json.load(open('merged.json', encoding='utf-8'))
for name in sys.argv[1:]:
    lines = open(f'raw/{name}-Curriculum-Designs.txt', encoding='latin-1').read().split('\n')
    start = next((i for i, l in enumerate(lines) if re.search(r'(Suggested\s+Number\s+of\s+Lessons|Idadi\s+ya\s+Vipindi|Number of lessons)\s*$', l, re.I)
                  and 'week' not in l.lower()), None)
    print(f'===== {name} (stated total {merged[name]["stated"]})')
    if start is not None:
        end = start + 1
        while end < len(lines) and end < start + 110 and not re.match(r'^\s*(Total|Jumla|Note)', lines[end], re.I):
            end += 1
        print('  --- summary')
        for l in lines[start + 1:end + 1]:
            if l.strip():
                print('  ' + l[:110])
    print('  --- extracted')
    for r in merged[name]['rows']:
        print(f"  {r['strandNo']} {r['strand'] or '?'} | {r['subNo']} {r['sub'][:70]} | {r['lessons']} [{r['from']}]")
