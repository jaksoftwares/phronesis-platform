# KICD curriculum structure, Grades 7 to 10

`phronesis-curriculum-kicd-g7-10.xlsx` is the CBC taxonomy Phronesis launches with (P4.6). It holds the strands,
sub-strands and suggested lessons of 84 KICD curriculum designs, covering 42 subjects in Grades 7 to 10. It uses the
Phase 4 import format, so it is loaded the same way as any later update: **Staff › Curriculum › Import**, preview,
then apply.

It is **not approved yet.** Phronesis' academic team reviews it against the designs and approves it (D-023). The
approver's name and the date are entered when it is applied, and they are recorded with the curriculum version.

## What is in it

| Sheet | Contents |
|---|---|
| Read me | What the file is, what it leaves out and how it was made. |
| Curriculum | One row per sub-strand: grade, subject code and name, strand, sub-strand, suggested lessons, source. This is the sheet the import reads. |
| Sources | For each grade and subject, the design it comes from, with the edition printed in that design, and whether the outline was extracted or checked by hand. |
| Review notes | 69 notes on where a design contradicts itself or had to be interpreted, and what was done. 18 of them list sub-strands whose lessons differ between the design's summary and its body. **Read these first.** |

The import's preview on a freshly seeded curriculum gives 1,563 rows and 0 problems. It adds 1,943 items, including 17
new subjects and their offerings, and changes 56: two subject renames and the source of each existing offering.

## Decisions it follows

- **D-024, structure only.** The designs say "All rights reserved", so the file has no learning outcomes, learning
  experiences or inquiry questions. Phronesis' academic team writes its own learning outcomes in the Curriculum manager.
- **D-025, subject list follows KICD.** Subjects are named as KICD's designs title them, and existing codes are
  kept. Junior School "Agriculture and Nutrition" becomes Agriculture (code `agriculture_and_nutrition`), and Computer
  Studies becomes Computer Science (code `computer_studies`). Kenyan Sign Language stays: KICD's design pages list no
  separate KSL design, so it has no outline yet.
- **The summary table is authoritative.** Each design opens with a "Summary of strands and sub-strands". Where the body
  of the design disagrees with it, the summary wins and a review note records the difference.

## Gaps

- **Grades 11 and 12.** KICD publishes these designs for viewing only, so no outlines are included. Subjects stay
  offered in Grades 11 and 12 as seeded, and the 17 new subjects are offered only in the grades loaded here. A content
  manager can offer a new subject in Grades 11 and 12 from the Curriculum manager.
- **Grade 10 designs not obtained:** Essential Mathematics, Marine and Fisheries Technology, and Media Technology. Media
  Technology and Marine and Fisheries Technology are not added as subjects until their designs are loaded.
- **Grade 9 CRE.** KICD's Junior School page omits it, but the design exists and is included.
- **Lesson counts.** Some designs give lessons per strand only (French, German, Literature in English Fiction and
  Non-Fiction). Those sub-strands have no lesson count. The showcasing lessons in the Grade 7–9 language designs are not
  a sub-strand and are left out.

## How it was made

KICD's own copies are view-only, so the text was read from copies of the same designs published by freeexams.co.ke,
listed in `design-copies.txt`. The edition in each Source comes from the imprint printed in that design.

1. `pdftotext -raw` turns each design into reading-order text. On Windows the text is Latin-1, and KICD uses the soft
   hyphen (`\xad`) as a dash.
2. `scripts/extract.py` reads the body's sub-strand rows, and `scripts/summary_parse.py` reads the summary table.
   `scripts/merge.py` combines them, preferring the summary, and flags designs whose totals or names don't add up.
3. Every flagged design was transcribed by hand from its summary: `curated/outlines.txt` and `curated/languages.txt`.
   Lines starting `!` become review notes, and `~` lines correct a name.
4. The thematic language designs (English and Kiswahili 7–9, Kiswahili and Fasihi 10) number sub-strands
   theme.strand.1. `scripts/thematic.py` renumbers them strand.theme into `curated/thematic.txt`, so that every
   sub-strand sits under its strand.
5. `scripts/build.py` writes the workbook.

To regenerate it, download the designs in `design-copies.txt` into a working folder and convert each one with
`pdftotext -raw <name>.pdf raw/<name>.txt`. From that folder, run `extract.py`, `summary_parse.py`, `merge.py`,
`thematic.py` and `build.py` in that order. `scripts/view.py <design>` shows a design's summary next to what was
extracted. The KICD text itself is not kept in this repository.

## Accuracy checks

`scripts/verify.py` checks the workbook against the design text, independently of how the outlines were extracted.

- **Names:** 1,893 of the 1,894 strand and sub-strand names appear word for word in the design they cite, ignoring case
  and punctuation. The one exception is deliberate: Arabic Grade 10, 4.4 spells "Propositions", and "Prepositions" is
  used here, as the review notes say.
- **Lessons:** each design states lessons twice, in its summary table and as "(N lessons)" labels in its body.
  719 sub-strands can be compared, and the two agree for 636 of them. The thematic language designs are left out
  because they label lessons per theme, not per sub-strand. KICD's own figures differ for the other 83, in 18
  designs; each one is listed on the Review notes sheet with both figures. The summary's figure is used.
- **Totals:** each outline's lessons are compared with the total the design states. Every difference has a review
  note, for example where lessons are given per strand only, for optional sub-strands, or where KICD's own sums are off.
- **Import:** on a freshly seeded curriculum the file previews with 0 problems and applies cleanly.

These checks show the file says what KICD's designs say. They can't show the designs are right where they contradict
themselves; that judgement is the academic team's.

## For the reviewer

- Work through the Review notes sheet, then spot-check outlines against KICD's own designs:
  [Junior School](https://kicd.ac.ke/cbc-materials/curriculum-designs/junior-school-designs/) and
  [Senior School](https://kicd.ac.ke/cbc-materials/curriculum-designs/senior-school-designs/).
- Corrections can go straight into the workbook, since the import reads whatever is in the Curriculum sheet. Or tell
  the developers, who will change `curated/` and rebuild, so the provenance stays in one place.
- When applying it, enter your name and role as the approver and the date you approved it.
