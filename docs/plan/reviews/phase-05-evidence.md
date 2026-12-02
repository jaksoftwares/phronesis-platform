# Phase 05 — Content, review, secure media and discovery: evidence for the exit review

<!-- Prepared for the Phase 5 exit review meeting. It does not mark the phase as exited: after the meeting
     (demo on staging, sign-off by Phronesis), copy it to phase-05.md from the template and complete it. -->

| Item | Value |
|---|---|
| Prepared | 2026-12-02 |
| Branch | `p5/content` in both repositories: eleven backend slices and three web slices. It was created from `p4/curriculum`, so Phases 2, 3 and 4 must be merged first. |
| Shown on | Local stack (API, web, Postgres, Mailpit). The staging demo is still to do. |
| Released? | No. The `library` (learners) and `contributions` (teachers) switches stay off until sign-off. The Content and Content review pages are staff-only. |

## Exit criteria (Milestone M3)

| Criterion (from the plan) | Evidence | Met locally |
|---|---|---|
| E2E: teacher drafts → reviewer requests changes → teacher revises → reviewer approves → scheduled publish → learner finds it via search and views it | `phronesis-web/tests/live/phase5-exit.spec.ts`, passed against the local stack on 2026-12-02 (2.7 minutes). In the browser, on the real stack: the author drafts a resource in Staff Console › Content, uploads a 5-page PDF, classifies it and sends it for review. A newly invited Academic Reviewer (two-step set up during the run) requests changes, and the author is emailed. The author revises and resends. The reviewer confirms all five checks, approves and schedules it two minutes ahead. The scheduler publishes it, and the author is emailed. A new learner registers, searches the library for the run's word, and opens the resource. **The author is content staff, not a teacher:** under D-030 teachers contribute only once their onboarding fee is paid (Phase 7). The teacher path uses the same screens and API (`/me/resources`) and is covered by `ResourceReviewTests` and `ResourceNotificationTests` with an active teacher. | Yes |
| Premium file unreachable without entitlement (tested at API level with direct URLs) | Same live run: anonymous requests get a preview link only; that file contains 2 of the 5 pages; a link altered to ask for the whole document is refused (404); staff routes answer 401. At API level, `ResourceFileTests` and `ResourceAccessTests` cover expired and altered links, preview cut to pages, locked resources (no link issued), staff-only resources hidden, and worksheets downloading. `ResourceVideoTests` covers video, where people without premium only ever get the preview clip. Every copy sent carries a watermark (the viewer's name, or "Preview"). | Yes |
| Every lifecycle action audited | Every content command is `[Audited]`: create, update, classify, licence, access, featured, file and video upload, submit, version start, comment, review start, checks, request changes, approve, reject, publish, schedule, unschedule, archive, exam details, marking scheme, rights evidence (including each opening). Scheduled publishing is recorded with no actor, as the system. `ResourceTests`, `ResourceReviewTests`, `ResourceFileTests` and `ExamPaperTests` read the entries back. File openings are also logged with viewer, version, mode and address (`resource_file_accesses`). | Yes |

## Found and fixed during the exit run
- **No route from the learner's home to the library:** learners land on their account page after onboarding, and its menu listed Subjects but not Library. Added there, behind the same switch and permission.
- **Unclean shutdown of the background loops:** on shutdown, the scheduled publisher, and the outbox dispatcher from Phase 1, let the shutdown signal escape as an error, which the host can log as a crash. Both now end normally when the host stops, with a test (`ScheduledPublisherTests`). Reported by a parallel Claude session.

## Work items
- Done: 10 of 10 (P5.1–P5.7, P5.F1–P5.F3).
- P5.4 was built in two slices: documents (5.4a) and video on Bunny Stream (5.4b).
- **Bunny Stream, live:** the video work is built and tested against a stand-in for Bunny. A real upload and playback need the library ID, API key and token key (`docs/runbooks/local-setup.md`). They still need to be done once the account is ready.

## Quality (local runs, 2026-12-02)
| Measure | Result |
|---|---|
| Backend tests | 2,483 pass (domain, application, architecture, infrastructure, API), run at the end of P5.7. The shutdown fix made during the exit run added one test, which passes; the full suite was not re-run after that change. |
| Authorization matrix | Every content, review, library and file endpoint has a row: Teacher for `/me/resources`; Content Manager and Super Admin for `/admin/resources`; Academic Reviewer and Super Admin for `/admin/content-review`; library and file links public, each gated by its own checks. |
| Web unit tests | 187 pass |
| Web end-to-end (mocked API) | 32 pass, including WCAG 2.2 AA scans of Content, the studio, Content review and the review page, and the security-policy check (Bunny's player and upload endpoint only). On a loaded machine the phone-sized run timed out on unrelated pages until run with two workers. |
| Live journeys | Phase 5: 1 of 1 passes (`phase5-exit.spec.ts`). Earlier phases' journeys were not re-run, as nothing they cover changed. |
| Release hygiene | Passes in both repositories |
| Open bugs carried forward | None known |

## Decisions taken in this phase
- D-026: samples free, everything else premium; premium documents view-only with a per-user watermark, worksheets downloadable; teachers keep ownership and license their work to Phronesis.
- D-027 and D-028: lesson videos on an external service with signed playback, which is Bunny Stream.
- D-029: live classes accept any meeting provider's link (Google Meet, Zoom, Teams…), for Phase 8.
- D-030: only active teachers (onboarding fee paid) contribute content.
- D-031: the reviewer who approves may also publish or schedule.

## Decisions to confirm at the review
- **Releasing the library before plans exist (Phase 7):** learners would see free samples and previews, but no way to unlock premium. Either keep it off until Phase 7, or release it with free samples featured.
- **Video previews are separate clips, up to 3 minutes:** a player told to stop after N seconds still holds the whole video, so learners without premium only ever receive the clip.
- **The review checklist:** fits the curriculum, accurate, clear language, rights in order, safe for children.
- **Link lifetimes:** document links last 5 minutes, video player links 15 minutes, and video upload permissions 2 hours.
- **Marking schemes are always staff-only** until marking-scheme requests (O-16, Phase 7). O-18 (which papers may be sold) is still open; it decides listing in Phase 7.
- **"View-only" means what a browser allows:** the PDF reaches the viewer's device. The watermark with their name is what discourages sharing.

## Before sign-off
- Merge Phases 2, 3 and 4, then this branch; deploy to staging and run the live journeys there. The migration enables PostgreSQL's `pg_trgm` extension; confirm it succeeds on the staging database.
- Add the Bunny Stream keys, then upload and play one test video.
- Phase 4 still has the academic team's approval and load of the KICD Grades 7–10 curriculum outstanding (P4.6).
