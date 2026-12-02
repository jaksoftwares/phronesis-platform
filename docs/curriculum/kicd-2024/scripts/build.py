"""Build the Phronesis curriculum workbook (structure only, D-024) from the KICD designs.

Run from the working folder that holds raw/ and merged.json (see ../README.md). Inputs: merged.json (automatic
extraction), ../curated/*.txt (hand-checked outlines that replace the extraction for a design, name corrections,
and review notes), raw/ (for editions). Output: ../phronesis-curriculum-kicd-g7-10.xlsx, and final.json here.
"""
import json
import pathlib
import re
import sys
from collections import defaultdict

from openpyxl import Workbook
from openpyxl.styles import Alignment, Font, PatternFill
from openpyxl.utils import get_column_letter

DATASET = pathlib.Path(__file__).resolve().parent.parent
CURATED = DATASET / 'curated'

HEADERS = ['Grade', 'Subject code', 'Subject', 'Strand no.', 'Strand', 'Sub-strand no.', 'Sub-strand', 'Lessons',
           'Prerequisites', 'Learning outcome', 'Source']

JUNIOR_PAGE = 'https://kicd.ac.ke/cbc-materials/curriculum-designs/junior-school-designs/'
SENIOR_PAGE = 'https://kicd.ac.ke/cbc-materials/curriculum-designs/senior-school-designs/'

# design stem (without -Grade-N / -Gredi-N) -> (subject code, subject name as KICD's design titles it)
SUBJECTS = {
    'Agriculture': ('agriculture', 'Agriculture'),
    'Arabic': ('arabic', 'Arabic'),
    'Aviation-Technology': ('aviation_technology', 'Aviation Technology'),
    'Biology': ('biology', 'Biology'),
    'Building-Construction': ('building_construction', 'Building Construction'),
    'Business-Studies': ('business_studies', 'Business Studies'),
    'CRE': ('christian_religious_education', 'Christian Religious Education'),
    'CSL': ('community_service_learning', 'Community Service Learning'),
    'Chemistry': ('chemistry', 'Chemistry'),
    'Computer-Science': ('computer_studies', 'Computer Science'),
    'Creative-Arts-Sports': ('creative_arts_and_sports', 'Creative Arts and Sports'),
    'Electrical-Technology': ('electrical_technology', 'Electrical Technology'),
    'English': ('english', 'English'),
    'Fasihi-ya-Kiswahili': ('fasihi_ya_kiswahili', 'Fasihi ya Kiswahili'),
    'Fine-Arts': ('fine_arts', 'Fine Arts'),
    'French': ('french', 'French'),
    'General-Science': ('general_science', 'General Science'),
    'Geography': ('geography', 'Geography'),
    'German': ('german', 'German'),
    'HRE': ('hindu_religious_education', 'Hindu Religious Education'),
    'Hindu-Religious-Education': ('hindu_religious_education', 'Hindu Religious Education'),
    'History-and-Citizenship': ('history_and_citizenship', 'History and Citizenship'),
    'Home-Science': ('home_science', 'Home Science'),
    'ICT': ('ict', 'Information and Communication Technology (ICT)'),
    'IRE': ('islamic_religious_education', 'Islamic Religious Education'),
    'Islamic-Religious-Education': ('islamic_religious_education', 'Islamic Religious Education'),
    'Indigenous-Language': ('indigenous_languages', 'Indigenous Languages'),
    'Indigenous-Languages': ('indigenous_languages', 'Indigenous Languages'),
    'Integrated-Science': ('integrated_science', 'Integrated Science'),
    'Kiswahili': ('kiswahili', 'Kiswahili'),
    'Kiswahili-Lugha': ('kiswahili', 'Kiswahili'),
    'Literature-in-English': ('literature_in_english', 'Literature in English'),
    'Mandarin': ('mandarin', 'Mandarin Chinese'),
    'Mathematics': ('mathematics', 'Mathematics'),
    'Metal-Technology': ('metal_technology', 'Metal Technology'),
    'Music-Dance': ('music_and_dance', 'Music and Dance'),
    'Physical-Education': ('physical_education', 'Physical Education'),
    'Physics': ('physics', 'Physics'),
    'Power-Mechanics': ('power_mechanics', 'Power Mechanics'),
    'Pre-Technical-Studies': ('pre_technical_studies', 'Pre-Technical Studies'),
    'Social-Studies': ('social_studies', 'Social Studies'),
    'Sports-Recreation': ('sports_and_recreation', 'Sports and Recreation'),
    'Theatre-Film': ('theatre_and_film', 'Theatre and Film'),
    'Wood-Technology': ('wood_technology', 'Wood Technology'),
}
# Junior-school Agriculture keeps the existing Phase 3 code; Grade 10 Mathematics is KICD's Core Mathematics.
OVERRIDES = {
    ('Agriculture', 7): ('agriculture_and_nutrition', 'Agriculture'),
    ('Agriculture', 8): ('agriculture_and_nutrition', 'Agriculture'),
    ('Agriculture', 9): ('agriculture_and_nutrition', 'Agriculture'),
    ('Mathematics', 10): ('core_mathematics', 'Core Mathematics'),
}
DESIGN_NOTES = {
    'Mathematics-Grade-10': 'The design is titled "Mathematics" and describes the advanced course; KICD lists it as Grade 10 Core Mathematics.',
    'Computer-Science-Grade-10': 'KICD\'s design list calls the subject Computer Studies; the design itself is titled Computer Science, used here.',
    'Agriculture-Grade-7': 'Junior-school Agriculture keeps the code agriculture_and_nutrition from the Phase 3 subject list.',
}


def split_design(design):
    m = re.match(r'(.+?)-(?:Grade|Gredi)-(\d+)$', design)
    return m.group(1), int(m.group(2))


def edition(design):
    text = open(f'raw/{design}-Curriculum-Designs.txt', encoding='latin-1').read()[:8000]
    first = re.search(r'(?:First\s+published(?:\s+in)?|Toleo\s+la\s+Kwanza)\s+(20\d\d)', text, re.I)
    first_year = int(first.group(1)) if first else None
    revised = [int(y) for y in re.findall(r'(?:Revised|Iliyorekebishwa|Kimerekebishwa)\s+(?:in\s+)?(20\d\d)', text, re.I)]
    revised = [y for y in revised if first_year and y > first_year]
    if first_year and revised:
        return f'first published {first_year}, revised {max(revised)}'
    if first_year:
        return f'first published {first_year}'
    return None


def tidy(name):
    name = name.replace('\xad', ' - ').replace('\x96', ' - ').replace('\x92', "'").replace('\xb7', '')
    name = re.sub(r'(?<=[A-Za-z])- (?=[A-Za-z])', '-', name)          # line-break hyphens: "Self- Esteem"
    name = re.sub(r'\s+', ' ', name).strip(' :-,;.')
    return name[:1].upper() + name[1:]


def lesson_differences(design, strands, body):
    """Sub-strands whose body label "(N lessons)" differs from the figure used (the summary's).

    Thematic language designs label lessons per theme, not per sub-strand, so they are not compared; nor is a body
    reading whose name ran into other numbers (it came from a total line, not a sub-strand label)."""
    if split_design(design)[0] in ('Mandarin', 'English', 'Kiswahili', 'Kiswahili-Lugha', 'Fasihi-ya-Kiswahili', 'Literature-in-English'):
        return []
    labels = {r['subNo']: r for r in body[design]['rows'] if not re.search(r'\d', r['sub'])}
    out = []
    for s in strands:
        for b in s['subs']:
            r = labels.get(b['subNo'])
            if r and b['lessons'] is not None and r['lessons'] != b['lessons']:
                out.append(f"{b['subNo']} {b['sub']} (summary {b['lessons']}, body {r['lessons']})")
    return out


def read_curated(paths):
    blocks, renames, notes = {}, defaultdict(dict), defaultdict(list)
    current = None
    for path in paths:
        for raw in open(path, encoding='utf-8').read().split('\n'):
            line = raw.rstrip()
            if not line.strip() or line.lstrip().startswith('#'):
                continue
            if line.startswith('@ '):
                current = line[2:].strip()
                blocks[current] = []
            elif line.startswith('~ '):
                design, number, name = line[2:].split(' ', 2)
                renames[design][number] = name
            elif line.startswith('! '):
                notes[current].append(line[2:].strip())
            else:
                m = re.match(r'^(\s*)(\d{1,2}(?:\.\d{1,2}){1,2})\s+(.+?)\s*(?:\|\s*(\d*)\s*)?$', line)
                if not m:
                    sys.exit(f'Cannot read curated line in {current}: {line!r}')
                indent, number, name, lessons = m.groups()
                if not indent:
                    blocks[current].append({'strandNo': number, 'strand': name, 'subs': []})
                else:
                    blocks[current][-1]['subs'].append({'subNo': number, 'sub': name, 'lessons': int(lessons) if lessons else None})
    return blocks, renames, notes


def from_merged(rows, renames):
    strands = []
    for r in rows:
        if not strands or strands[-1]['strandNo'] != r['strandNo']:
            strands.append({'strandNo': r['strandNo'], 'strand': renames.get(r['strandNo'], r['strand']), 'subs': []})
        strands[-1]['subs'].append({'subNo': r['subNo'], 'sub': renames.get(r['subNo'], r['sub']), 'lessons': r['lessons']})
    return strands


def main():
    merged = json.load(open('merged.json', encoding='utf-8'))
    body = json.load(open('extracted.json', encoding='utf-8'))
    blocks, renames, notes = read_curated([CURATED / 'outlines.txt', CURATED / 'languages.txt', CURATED / 'thematic.txt'])
    unknown = set(blocks) - set(merged)
    if unknown:
        sys.exit(f'Curated designs not in the extraction: {sorted(unknown)}')
    for design in renames:
        if design in blocks:
            sys.exit(f'{design} is both curated and renamed')

    outlines, sources, review = [], [], []
    for design in sorted(merged, key=lambda d: (split_design(d)[1], split_design(d)[0])):
        stem, grade = split_design(design)
        code, subject = OVERRIDES.get((stem, grade)) or SUBJECTS[stem]
        strands = blocks[design] if design in blocks else from_merged(merged[design]['rows'], renames.get(design, {}))
        for s in strands:
            s['strand'] = tidy(s['strand'])
            for b in s['subs']:
                b['sub'] = tidy(b['sub'])
        level = 'Junior School' if grade <= 9 else 'Senior School'
        ed = edition(design)
        kicd_subject = 'Mathematics' if code == 'core_mathematics' else subject
        source = f'KICD {level} Curriculum Design, {kicd_subject}, Grade {grade}' + (f' ({ed})' if ed else '')
        outlines.append({'design': design, 'grade': grade, 'code': code, 'subject': subject, 'source': source, 'strands': strands,
                         'curated': design in blocks})
        page = JUNIOR_PAGE if grade <= 9 else SENIOR_PAGE
        sources.append((grade, subject, code, source, page, 'Checked by hand' if design in blocks else 'Extracted'))
        for n in ([DESIGN_NOTES[design]] if design in DESIGN_NOTES else []) + notes.get(design, []):
            review.append((grade, subject, n))
        differ = lesson_differences(design, strands, body)
        if differ:
            review.append((grade, subject, 'The design gives different lessons in its summary and in its body for: ' + '; '.join(differ)
                           + '. The summary\'s figures are used.'))
        if design in renames:
            review.append((grade, subject, 'Sub-strand names were shortened to their headings; the design\'s cell runs on into its key topics.'))

    seen = defaultdict(list)
    for o in outlines:
        seen[(o['grade'], o['code'])].append(o['design'])
    dupes = {k: v for k, v in seen.items() if len(v) > 1}
    if dupes:
        sys.exit(f'Two designs for one grade and subject: {dupes}')

    rows = []
    for o in outlines:
        for s in o['strands']:
            if not s['subs']:
                rows.append([o['grade'], o['code'], o['subject'], s['strandNo'], s['strand'], None, None, None, None, None, o['source']])
            for b in s['subs']:
                rows.append([o['grade'], o['code'], o['subject'], s['strandNo'], s['strand'], b['subNo'], b['sub'], b['lessons'],
                             None, None, o['source']])
    json.dump(outlines, open('final.json', 'w', encoding='utf-8'), indent=1, ensure_ascii=False)
    write_workbook(rows, sources, review, outlines)
    subjects = sorted({(o['code'], o['subject']) for o in outlines})
    print(f'{len(outlines)} designs, {len(subjects)} subjects, {len(rows)} rows, {len(review)} review notes')


def write_workbook(rows, sources, review, outlines):
    wb = Workbook()
    head_font = Font(bold=True, color='FFFFFF')
    head_fill = PatternFill('solid', fgColor='1F4E79')
    wrap = Alignment(wrap_text=True, vertical='top')

    readme = wb.active
    readme.title = 'Read me'
    grades = sorted({o['grade'] for o in outlines})
    intro = [
        ('Phronesis curriculum: KICD Competency-Based Curriculum, Grades 7 to 10', True),
        ('', False),
        ('What this is', True),
        ('The strands, sub-strands and suggested lessons of every KICD curriculum design for Grades '
         f'{grades[0]} to {grades[-1]} that could be read, one row per sub-strand, ready to import on the Curriculum page '
         '(Staff › Curriculum › Import). Each grade and subject names the design it comes from in the Source column '
         'and on the Sources sheet.', False),
        ('', False),
        ('What it leaves out', True),
        ('Learning outcomes, learning experiences and inquiry questions are not copied: the designs are KICD\'s '
         'copyright ("All rights reserved"), so Phronesis takes their structure only (decision D-024). Learning outcomes '
         'are written by Phronesis\' own academic team.', False),
        ('The 6 lessons for showcasing (exhibitions) in the Grade 7 to 9 language designs are not a sub-strand and are '
         'not included, so those outlines add up to 54 of the designs\' 60 lessons.', False),
        ('Grades 11 and 12: KICD publishes these designs for viewing only, so they are not included. Grade 10 Essential '
         'Mathematics, Marine and Fisheries Technology and Media Technology could not be obtained.', False),
        ('', False),
        ('How it was made', True),
        ('Each design\'s "Summary of strands and sub-strands" table was read; it is taken as authoritative for structure '
         'and suggested lessons, with the body of the design filling gaps. Designs whose tables could not be read reliably '
         'were transcribed and checked by hand (marked on the Sources sheet). Where a design is inconsistent with itself, '
         'the choice made is written on the Review notes sheet.', False),
        ('', False),
        ('Where the designs are', True),
        ('KICD publishes the designs at ' + JUNIOR_PAGE + ' (Grades 7 to 9) and ' + SENIOR_PAGE + ' (Grades 10 to 12). '
         "KICD's copies are view-only, so the text was read from copies of the same designs published by "
         'freeexams.co.ke; the edition in each Source is the one printed in the design. Reviewers should check against '
         "KICD's own copies.", False),
        ('', False),
        ('Before it is applied', True),
        ('Phronesis\' academic team reviews it against the designs and approves it (decision D-023). Applying it records '
         'the approver, the date and this file\'s fingerprint as a curriculum version.', False),
    ]
    for i, (text, bold) in enumerate(intro, start=1):
        c = readme.cell(row=i, column=1, value=text)
        c.alignment = wrap
        if bold:
            c.font = Font(bold=True, size=13 if i == 1 else 11)
    readme.column_dimensions['A'].width = 110

    sheet = wb.create_sheet('Curriculum')
    sheet.append(HEADERS)
    for r in rows:
        sheet.append(r)
    widths = [7, 26, 30, 10, 42, 13, 52, 9, 14, 30, 70]
    for i, w in enumerate(widths, start=1):
        col = get_column_letter(i)
        sheet.column_dimensions[col].width = w
        cell = sheet.cell(row=1, column=i)
        cell.font, cell.fill = head_font, head_fill
    for col in ('D', 'F'):
        for cell in sheet[col][1:]:
            cell.number_format = '@'
    sheet.freeze_panes = 'A2'
    sheet.auto_filter.ref = f'A1:{get_column_letter(len(HEADERS))}{len(rows) + 1}'

    src = wb.create_sheet('Sources')
    src.append(['Grade', 'Subject', 'Subject code', 'Source', 'Published at', 'Outline'])
    for s in sources:
        src.append(list(s))
    for i, w in enumerate([7, 34, 28, 80, 50, 16], start=1):
        src.column_dimensions[get_column_letter(i)].width = w
        src.cell(row=1, column=i).font, src.cell(row=1, column=i).fill = head_font, head_fill
    src.freeze_panes = 'A2'

    rev = wb.create_sheet('Review notes')
    rev.append(['Grade', 'Subject', 'Note'])
    for r in review:
        rev.append(list(r))
    for i, w in enumerate([7, 34, 120], start=1):
        rev.column_dimensions[get_column_letter(i)].width = w
        rev.cell(row=1, column=i).font, rev.cell(row=1, column=i).fill = head_font, head_fill
    for cell in rev['C'][1:]:
        cell.alignment = wrap
    rev.freeze_panes = 'A2'

    wb.save(DATASET / 'phronesis-curriculum-kicd-g7-10.xlsx')


if __name__ == '__main__':
    main()
