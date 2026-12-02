# Phase 04 — Curriculum and academic configuration: evidence for the exit review

<!-- Prepared for the Phase 4 exit review meeting. It does not mark the phase as exited: after the meeting
     (demo on staging, sign-off by Phronesis), copy it to phase-04.md from the template and complete it. -->

| Item | Value |
|---|---|
| Prepared | 2026-12-02 |
| Branch | `p4/curriculum` in both repositories, six slices. It was created from `p3/people-and-verification`, so Phases 2 and 3 must be merged first. |
| Shown on | Local stack (API, web, Postgres, Mailpit). The staging demo is still to do. |
| Released? | No. The `subjects` switch keeps the learner subject browser off until sign-off. The Curriculum manager is staff-only. |
| Launch taxonomy | Built from KICD's designs for Grades 7–10 and **waiting for approval by Phronesis' academic team** (P4.6). It has not been loaded. See `docs/curriculum/kicd-2024/`. |

## Exit criteria

| Criterion (from the plan) | Evidence | Met locally |
|---|---|---|
| Content manager imports and edits the taxonomy without developer help | `phronesis-web/tests/live/phase4-exit.spec.ts` passed against the local stack. In the browser, a staff member signed in with two-step: uploads a spreadsheet in Staff › Curriculum › Import and export, checks it (the preview saves nothing), enters the approver, applies it as a new curriculum version, then renames a sub-strand in the outline editor. At API level, `CurriculumImportTests` cover preview, apply, re-import (rename, archive, restore, reorder), export round trip and stale-file refusal, and `CurriculumEditingTests` cover the tree editor. The full KICD Grades 7–10 file (1,563 rows) previews with no problems and applies cleanly on a freshly seeded curriculum. | Yes |
| Learners browse grade → subject → topic | The same live journey continues: a new learner registers, picks Grade 7, opens Subjects, chooses the subject and sees its strands, the edited sub-strand, suggested lessons, prerequisites and learning outcomes. `CurriculumEditingTests` check that learners see changes at once and see only offered, unarchived items. The public outline is cached (`Cache-Control: public, max-age=300`) and invalidated on every change. | Yes |
| Taxonomy changes audited | Every curriculum command is `[Audited]` (`curriculum.level_create` … `curriculum.reorder`, and `curriculum.import`), recording the actor. `CurriculumEditingTests` read the entries back. Each import is also kept as a curriculum version with the approver, approval date, file name and fingerprint, who imported it and when, and the counts added, changed and archived. Items are archived, never deleted. | Yes |

## Work items
- Done: 5 of 6 (P4.1–P4.5).
- P4.6 *Import the approved CBC taxonomy for the launch grades*: the dataset is ready, but loading it waits for the academic team's approval (D-023). Then:
  - Grades 7–10: 84 KICD designs, 42 subjects, 1,563 rows; structure only (D-024).
  - Grades 11–12: no outlines, because KICD publishes those designs for viewing only. The seeded subjects stay offered in those grades.
  - Grade 10 designs not obtained: Essential Mathematics, Marine and Fisheries Technology, and Media Technology.

## Accuracy of the launch taxonomy
- An independent check compares the workbook with the design text:
  - Names: 1,893 of 1,894 strand and sub-strand names appear word for word. The exception is a documented spelling fix.
  - Lessons: where a design states lessons twice, KICD's own figures differ for 83 of 719 sub-strands. Each one is listed for the reviewers with both figures.
- 69 review notes record every place a design contradicts itself and the choice made. The design's summary table is authoritative.
- The check proves the file says what KICD's designs say. Where KICD contradicts itself, deciding is the academic team's job.

## Quality (local run)
| Measure | Result |
|---|---|
| Backend tests | 1,811 pass (domain, application, architecture, infrastructure, API), 2026-12-02 |
| Authorization matrix | Every curriculum endpoint is covered: `curriculum.manage` for Super Admin and Content Manager, refused for every other role. The public outline needs no sign-in. |
| Web unit tests | 170 pass (2026-12-01; the web app has not changed since) |
| Web end-to-end (mocked API) and design-system checks | 28 and 22 pass, with WCAG 2.2 AA scans |
| Live journeys | 5 of 5 pass (Phases 2, 3 and 4) |
| Release hygiene | Passes in both repositories |
| Open bugs carried forward | None known |

## Decisions taken in this phase
- D-022: Grades 7–12 launch together.
- D-023: Phronesis' developers research the taxonomy from KICD's designs, and Phronesis' academic team approves it before release.
- D-024: KICD's structure only. Learning outcomes are written by Phronesis.
- D-025: the subject list follows KICD, keeping existing codes.

## Decisions to confirm at the review
- Subject names that change for current users:
  - Junior School "Agriculture and Nutrition" becomes **Agriculture**.
  - "Computer Studies" becomes **Computer Science**.
  - New subject "Mandarin Chinese" (KICD's Grade 10 title; Grades 7–9 call it "Mandarin").
- New subjects (17) are offered only in the grades whose design is loaded. Should staff offer them in Grades 11–12 before those designs are available?
- Thematic language designs (English and Kiswahili Grades 7–9, Kiswahili and Fasihi Grade 10) are renumbered strand by theme, so each sub-strand sits under its strand.
- Showcasing lessons in the Grade 7–9 language designs aren't a sub-strand and are left out.

## Before sign-off
- **Academic review of `docs/curriculum/kicd-2024/phronesis-curriculum-kicd-g7-10.xlsx`**: read the Review notes sheet and spot-check against KICD's own copies. Then load it in Staff › Curriculum › Import and export with the approver's name and date. That completes P4.6.
- Merge Phase 2, then 3, then this branch. Deploy to staging and run the live journeys there.
- Clean data in the local database: two curriculum versions and the archived subject `live_check` come from live test runs. Staging and production start clean.
- Turn on the `subjects` switch after sign-off, once the taxonomy is loaded.
