# Phase 06 — Learning workspace, assessments and progress: evidence for the exit review

<!-- Prepared for the Phase 6 exit review meeting. It does not mark the phase as exited: after the meeting
     (demo on staging, sign-off by Phronesis), copy it to phase-06.md from the template and complete it. -->

| Item | Value |
|---|---|
| Prepared | 2026-12-05 |
| Branch | `p6/learning` in both repositories. It was created from `p5/content`, so Phases 2 to 5 must be merged first. |
| Shown on | **Not yet shown.** The live exit journey is written but has not been run: it needs the local stack running (API, web, Postgres, Mailpit) and the owner's credentials. The staging demo is also still to do. |
| Released? | No. The `learning` and `assessments` switches stay off until sign-off. Marking, Learners and the Question bank are staff-only pages. |

## Exit criteria (Milestones M15–M17)

| Criterion (from the plan) | Evidence | Met locally |
|---|---|---|
| E2E: learner takes a timed assessment on a phone-sized viewport → objective items auto-marked → teacher grades the essay → learner and guardian see results | `phronesis-web/tests/live/phase6-exit.spec.ts` (written 2026-12-05, **not run yet**). On the real stack, it goes as follows. The owner builds a timed test (10 minutes, one attempt, answers shown after hand-in) with one multiple-choice question (2 marks) and one written answer (3 marks), and sends it for review. An Academic Reviewer invited for the run checks the frozen questions and publishes it. A guardian and a learner register and link. On a 360 × 740 screen the learner finds the test, starts it, and sees the clock. They answer both questions and hand in, then see "being marked" with no sideways scrolling. The reviewer marks the written answer 2 of 3 with feedback in Staff Console › Marking. The learner then sees 4 / 5 with the feedback and the explanation, and the guardian sees 80% in the learner's progress. **The marker is an Academic Reviewer, not a teacher:** under D-032, reviewers mark until active teachers can (Phase 7). At API level, `AttemptTests` cover the steps automatically: server-side deadlines, autosave, automatic marking, the marking queue (blind to learner names), and release of answers under each setting. `ProgressTests` cover who sees progress. | **Not yet run** |
| No mock data anywhere in learning views | Every learning screen reads the API: the learner home, the library, the assessment player, results, progress, the question bank, the assessment builder, Marking, Learners, My learners, Assigned work and the family progress view. Unit tests use a fake API in tests only. There are no placeholder or "coming soon" sections: a card without data is hidden, or says what will fill it. | Yes |

## Work items
- Done: 6 of 7. P6.2 to P6.7 are ticked.
- **P6.7 ticked with one change:** grading is done in the Staff Console Marking queue by Academic Reviewers (D-032), not in a Teacher Arena grading inbox. Teachers join the same queue once they can be active (Phase 7).
- **P6.1 left open:** the learner's home has continue learning, assigned work, recent activity, subjects, bookmarks, recently viewed and learning history. Upcoming classes need live classes, which arrive in Phase 8. To decide at the review: tick P6.1 with classes moved to Phase 8, or keep it open until then.
- **Assigned work (part of P6.1):** a teacher sets a published resource for learners assigned to them in a subject (D-033), with an optional due date and note. A learner counts as done when they finish the resource or have an attempt at its assessment marked, and their best score is shown. This rule was chosen during the build; confirm it at the review.

## Quality (local runs, 2026-12-05)
| Measure | Result |
|---|---|
| Backend tests | 3,177 pass (domain, application, architecture, infrastructure, API), run after the assigned-work slice. |
| Authorization matrix | Every Phase 6 endpoint has a row: question bank, assessments, attempts, grading, workspace, progress, learners, teacher assignments, assigned work. |
| Web unit tests | 217 pass, with accessibility scans of the new screens. |
| Web end-to-end (mocked API) | Not run in this phase. Nothing in the existing specs changed. |
| Live journeys | Phase 6: written, not run. Earlier phases' journeys were not re-run. |
| Open bugs carried forward | None known |

## Database changes in this phase
Migrations `QuestionBank`, `Assessments`, `Attempts`, `LearnerWorkspace`, `TeacherAssignments` and `AssignedWork`. All are additive, with new tables only.

## Decisions taken in this phase
- D-032: Academic Reviewers and Super Admins mark written answers until active teachers can; nobody marks their own work or a relative's.
- D-033: staff assign a teacher to a learner for a subject; from Phase 8 teaching their class counts too. An assigned teacher sees that learner's progress in that subject only.
- D-034: each assessment sets when answers are shown: after hand-in, after it closes, or never.

## Decisions to confirm at the review
- **Random selection of questions:** a set is drawn when the author builds the assessment, so every learner gets the same questions (option A). A fresh draw for each learner (option B) was not built.
- **Partial marks:** for multiple select, right choices minus wrong ones. For matching and ordering, a share for each right pair or position. Multiple choice, true/false and short answers with accepted answers are all or nothing.
- **Assigned work counts as done** when the resource is finished or an attempt at its assessment is marked (see above).
- **Releasing learning before plans exist (Phase 7):** learners could take free assessments only. Either keep the switches off until Phase 7, or release with free samples featured, as for the library.

## Before sign-off
- Run the Phase 6 live journey on the local stack (prerequisites in `phronesis-web/tests/live/README.md`), then on staging after merging Phases 2 to 5 and this branch.
- Phase 5 still has the Bunny Stream keys and a test video outstanding, and Phase 4 the KICD curriculum approval and load (P4.6).
