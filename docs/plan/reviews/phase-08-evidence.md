# Phase 08 — Virtual classes, booking and attendance: evidence for the exit review

<!-- Prepared for the Phase 8 exit review meeting. It does not mark the phase as exited: after the meeting
     (demo on staging, sign-off by Phronesis), copy it to phase-08.md from the template and complete it. -->

| Item | Value |
|---|---|
| Prepared | 2026-12-16 |
| Shown on | A throwaway local stack (API, production web build, PostgreSQL, Mailpit). **Not yet shown on staging.** |
| Released? | No. The `classes` switch stays off until sign-off. |

## Exit criteria (Milestone M5)

| Criterion (from the plan) | Evidence | Met locally |
|---|---|---|
| E2E: learner with credits books a 1:1 → teacher adds Meet link → reminders sent → learner joins via platform → teacher marks attendance → learner leaves feedback → credit consumed and earnings recorded | `phronesis-web/tests/live/phase8-exit.spec.ts`, passed on 2026-12-16. In the browser: a learner with one credit requests a time; the teacher confirms it, which uses the credit, and adds the Meet link. The reminder is sent by the real background job to both. Both join through the platform, the teacher marks the learner present and writes notes, and the learner rates the class 5 of 5. The credit stays used, and the teacher is owed KES 800 (KES 1,000 an hour less a 20% fee, rates set by the run). | Yes |
| Concurrent last-seat booking test passes | `BookingTests.The_last_seat_goes_to_exactly_one_of_many_learners_booking_at_once` and `One_teacher_time_goes_to_exactly_one_of_many_learners_asking_at_once`, against a real PostgreSQL. | Yes |

## How the journey differs from real use
- **Time is moved, not waited for.** The run changes its own class's start in the test database, to ten minutes ahead for the reminder and joining, then to twenty minutes ago for attendance. Only the 15-minute reminder is seen in the browser run; the 24-hour and 2-hour ones are covered by `SessionTests`.
- **The teacher starts as already onboarded**, written to the test database. Applying and approval have their own journey (Phase 3).
- **Google Meet is not contacted.** The run checks that both people are sent to the saved link.
- Not covered in the browser: group sessions, cancelling, moving a class, missed-class reports and payouts. These have API tests.

## Before sign-off
- Show the journey on staging. The automated check can't run there, because it writes to the database.
