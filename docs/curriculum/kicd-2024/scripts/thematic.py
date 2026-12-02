"""Transcribe thematic language designs (English 7-9, Kiswahili 7-10, Fasihi 10) from their summary tables.

KICD numbers these sub-strands theme.strand.1 (e.g. 2.1.1 = theme 2, strand 1). Phronesis numbers a sub-strand
under its strand, so each becomes strand.theme (2.1.1 -> 1.2), in theme order. Output is curated.txt format.
The raw text is Latin-1 (pdftotext's default); KICD uses a soft hyphen (\xad) as a dash.
"""
import pathlib
import re

START = re.compile(r'(?<![\d.])\d{1,2}\s?\.\d\.1\b')
ENTRY = re.compile(r'(\d{1,2})\s?\.(\d)\.1\.?:?\s+(.+?)(?:\s+(\d{1,2}))?\s*$')
HEAD = re.compile(r'^(MUHTASARI WA MADA|SUMMARY OF STRANDS)', re.I)
END = re.compile(r'^(Jumla|Total|MADA NA MADA NDOGO|1\.0)', re.I)
NOISE = re.compile(r'^(Kumbuka|Note|\d+\s*Lessons?|Reading [12]( and 2)?( Reading 1)?$|and 2$|[ivxlc]{1,5}$|Mada Mada|STRAND SUB|Strand Sub|Vilivyopendekezwa|Lessons)', re.I)

DESIGNS = {
    'English-Grade-7': ['Listening and Speaking', 'Reading 1', 'Grammar', 'Reading 2', 'Writing'],
    'English-Grade-8': ['Listening and Speaking', 'Reading 1', 'Grammar', 'Reading 2', 'Writing'],
    'English-Grade-9': ['Listening and Speaking', 'Reading 1', 'Grammar', 'Reading 2', 'Writing'],
    'Kiswahili-Grade-7': ['Kusikiliza na Kuzungumza', 'Kusoma', 'Kuandika', 'Sarufi'],
    'Kiswahili-Grade-8': ['Kusikiliza na Kuzungumza', 'Kusoma', 'Kuandika', 'Sarufi'],
    'Kiswahili-Grade-9': ['Kusikiliza na Kuzungumza', 'Kusoma', 'Kuandika', 'Sarufi'],
    'Kiswahili-Lugha-Gredi-10': ['Kusikiliza na Kuzungumza', 'Kusoma', 'Kuandika', 'Matumizi ya Lugha'],
    'Fasihi-ya-Kiswahili-Gredi-10': ['Fasihi Simulizi', 'Ushairi', 'Bunilizi'],
}
STRAND_WORDS = re.compile(r'^((Listening and Speaking|Listening|and|Speaking|Reading 1 and 2|Reading 1|Reading 2|Grammar|Writing|'
                          r'Kusikiliza na|Kuzungumza|Kusikiliza|KUSIKILIZA|KUZUNGUMZA|Kusoma|KUSOMA|Kuandika|KUANDIKA|'
                          r'Sarufi|MATUMIZI|Fasihi Simulizi|Ushairi|Bunilizi)\s+)+')


def clean(s):
    s = s.replace('\xad', ' - ').replace('\x96', ' - ').replace('\x92', "'").replace('\xb7', '')
    s = re.sub(r'\s+', ' ', s)
    return s.strip(' :-,;.')


def parse(name):
    has_lessons = not name.startswith('English')
    lines = [l.strip() for l in open(f'raw/{name}-Curriculum-Designs.txt', encoding='latin-1').read().split('\n')]
    heads = [i for i, l in enumerate(lines) if HEAD.match(l) and '....' not in l]
    i = heads[-1] + 1
    items, notes = {}, []
    current = None
    while i < len(lines) and not END.match(lines[i]):
        line = lines[i]
        i += 1
        if re.fullmatch(r'\d{1,2}', line) and current is not None and current['lessons'] is None and has_lessons:
            current['lessons'] = int(line)
            continue
        if not line or re.fullmatch(r'\d{1,3}', line) or NOISE.match(line):
            continue
        if START.search(line):
            # Strand labels sit before the first entry on a line; a wrapped name can itself start with "and".
            line = STRAND_WORDS.sub('', line)
        line = re.sub(r'\s+[ivxlc]{1,5}$', '', line)
        starts = [m.start() for m in START.finditer(line)]
        if not starts:
            if current is not None and current['lessons'] is None and not line.isupper():
                tail = re.match(r'(.*?)(?:\s+(\d{1,2}))?$', line)
                current['name'] += ' ' + tail.group(1)
                if tail.group(2):
                    current['lessons'] = int(tail.group(2))
            continue
        for a, b in zip(starts, starts[1:] + [len(line)]):
            m = ENTRY.match(line[a:b].strip())
            if not m:
                continue
            theme, strand, text, lessons = int(m.group(1)), int(m.group(2)), m.group(3), m.group(4)
            key = (strand, theme)
            if key in items:
                notes.append(f'The summary lists {theme}.{strand}.1 twice; the second, "{clean(text)}", is left out.')
                current = None
                continue
            current = items[key] = {'name': text, 'lessons': int(lessons) if lessons else None}
    return items, notes


def block(name, strands):
    items, notes = parse(name)
    if name.startswith('English'):
        for it in items.values():
            it['lessons'] = 2
        notes.append('The summary gives lessons per strand (Listening and Speaking 30, Reading 1 and 2 60, Grammar 30, '
                     'Writing 30); each sub-strand in the body is labelled 2 lessons, used here.')
    out = [f'@ {name}']
    for s, sname in enumerate(strands, start=1):
        out.append(f'{s}.0 {sname}')
        for (strand, theme) in sorted(k for k in items if k[0] == s):
            it = items[(strand, theme)]
            out.append(f'  {s}.{theme} {clean(it["name"])} | {"" if it["lessons"] is None else it["lessons"]}')
    total = sum(it['lessons'] or 0 for it in items.values())
    out.append('! KICD numbers these sub-strands by theme then strand (e.g. 2.1.1 is theme 2 of strand 1); here each is '
               'numbered under its strand by theme (2.1.1 becomes 1.2).')
    out += [f'! {n}' for n in notes]
    return '\n'.join(out), len(items), total


if __name__ == '__main__':
    blocks = []
    for name, strands in DESIGNS.items():
        text, n, total = block(name, strands)
        blocks.append(text)
        print(f'{name:32} {n:3} items {total:4} lessons')
    open(pathlib.Path(__file__).resolve().parent.parent / 'curated' / 'thematic.txt', 'w', encoding='utf-8').write('\n\n'.join(blocks) + '\n')
