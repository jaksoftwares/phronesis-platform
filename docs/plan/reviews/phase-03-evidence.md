# Phase 03 — Learners, guardians, teachers & verification: evidence for the exit review

<!-- Prepared for the Phase 3 exit review meeting. It does not mark the phase as exited: after the meeting
     (demo on staging, sign-off by Phronesis), copy it to phase-03.md from the template and complete it. -->

| Item | Value |
|---|---|
| Prepared | 2026-12-01 |
| Branch | `p3/people-and-verification` (both repositories), six slices. Created from `p2/identity-access`, so Phase 2 must be merged first. |
| Shown on | Local stack (API, web, Postgres, Mailpit). The staging demo is still to do. |
| Released? | No. `registration` and `teacher-applications` stay off until sign-off. |

## Exit criteria (Milestone M2)

| Criterion (from the plan) | Evidence | Met locally |
|---|---|---|
| E2E: teacher applies → reviewer requests changes → teacher resubmits → interview → approval → teacher sees "complete onboarding" | `phronesis-web/tests/live/phase3-exit.spec.ts`, first journey, passed against the local stack. Every step is done in the browser: Apply to teach, the four application steps with real PDF uploads, the reviewer in the Staff Console (signed in with two-step) turning down a document and requesting changes, the teacher replacing it and resubmitting, a Meet interview, document acceptance, checklist, approval, and "Complete your onboarding". The applicant's emails are checked at each step. The same journey is covered at API level by `TeacherReviewTests`. | Yes |
| E2E: guardian links a learner with consent | `phase3-exit.spec.ts`, second journey, passed: a guardian and an under-18 learner register, the guardian invites with consent, the learner accepts, and the "guardian needed" notice goes away. API level: `LinkTests`. | Yes |
| No document reachable without authorization | The live journey checks a document's address anonymously (401) and as the applicant (403). Documents of drafts are hidden from reviewers too (404), only `teachers.review` opens them, and the address must name the right application (`TeacherApplicationTests`, `TeacherReviewTests`). Files sit in private storage under server-made keys; responses are `no-store`. The authorization matrix covers every endpoint. | Yes |
| All decisions audited | Submissions, assignments, document verdicts, checklist changes, notes, interviews, decisions, document views, agreement acceptance and suspensions/revocations each write an audit entry with the actor. `TeacherReviewTests`, `TeacherApplicationTests` and `TeacherOnboardingTests` read the entries back. | Yes |

## Work items
- Done: 13 of 13 (P3.1–P3.9, P3.F1–P3.F4).
- P3.8: the onboarding fee is modelled as a pending requirement; payment arrives with Phase 7 (P7.7), which moves the teacher to Active.

## Quality (local run, 2026-12-01)
| Measure | Result |
|---|---|
| Backend tests | 1,542 pass (domain, application, architecture, infrastructure, API) |
| Web unit tests | 162 pass |
| Web end-to-end (mocked API) and design-system checks | 28 and 22 pass, with WCAG 2.2 AA scans |
| Live journeys | 4 of 4 pass (Phase 2 and Phase 3) |
| Open bugs carried forward | None known |

## Decisions to confirm at the review
- Consent statement wording (version 1), relationship options, and the 7-day link and invitation lifetimes.
- Required teacher documents: ID, a certificate, certificate of good conduct, and the TSC certificate when a TSC number is given.
- Approval rule: every required document accepted and the checklist complete; the interview is optional.
- Applicants can't download their own documents; reviewers view them in the console.
- Rejected applicants can't apply again yet.
- Who suspends and revokes teachers: Super Admin, Admin and Safeguarding Lead.
- Teachers who accepted an earlier teacher agreement are not yet asked to accept a new version.

## Before sign-off
- Merge Phase 2, then this branch; deploy to staging and run the live journeys there.
- Publish the real teacher agreement (Staff Console → Legal documents) alongside the terms and privacy notice.
- Open a PDF document in the reviewer's viewer in Chrome or Edge (the automated browser can't display PDFs).
