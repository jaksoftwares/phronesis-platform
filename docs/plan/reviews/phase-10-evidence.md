# Phase 10 — Administration, reporting, audit and safeguarding: evidence for the exit review

<!-- Prepared for the Phase 10 exit review meeting. It does not mark the phase as exited: after the meeting
     (demo on staging, sign-off by Phronesis), copy it to phase-10.md from the template and complete it. -->

| Item | Value |
|---|---|
| Prepared | 2026-12-16 |
| Branch | `p10/administration` in both repositories |
| Shown on | A throwaway local stack (API, production web build, PostgreSQL, Mailpit). **Not yet shown on staging.** |
| Browser run | `phronesis-web/tests/live/phase10-exit.spec.ts`, four journeys |

## Exit criteria

| Criterion (from the plan) | Evidence | Met locally |
|---|---|---|
| Management can answer "how many active paying learners, revenue this month, classes delivered, content published, open concerns" from the console without developer help | Second journey, passed. The Dashboard opens for this month and shows every figure the API reports, by name. The count of open concerns went up by one when a concern was raised and down again when it was closed. The other figures were not compared with known amounts in the browser, because the throwaway database had no sales; their sums are covered by the API tests for reporting. | Yes |
| A concern can be raised, triaged and actioned with full audit | First journey, passed. A learner reports a teacher from the class page and says someone may be in danger. A Safeguarding Lead invited for the run takes it on, writes a note, stops the teacher teaching, and closes it with an outcome. The teacher is told why but not who reported them, and can't publish a class. The learner sees only that it is closed. The audit trail lists each step and who did it, and the restriction is in the teacher's history. | Yes |

## Also shown in the browser
- **Data requests:** a guardian downloads a copy of their data, then asks for their account to be deleted. The owner approves it, and the person can no longer sign in.
- **Settings and wording:** a setting changes and goes back; a wrong phone number is refused in words; new notice wording is used in the next email, then the supplied wording returns.
- **Features:** turning the help desk off removes it from the navigation at once.
- **Maintenance:** someone halfway through a form sees the message and still has their words when it opens again. A visitor sees it on a public page, staff can still sign in, and the owner can still work and open it again.
- **Every new staff page** (25 addresses) was opened with no errors in the browser, checked for accessibility with axe (WCAG 2.1 A and AA rules), and fits a 360-pixel phone.

## Work items
- Done: 7 of 7 (P10.1 to P10.7).

## Found and fixed during the checks
- The teacher coverage report was wider than a phone's screen, so the whole page slid sideways. The fault was in the shared table, so the fix covers every table.
- Tables too wide for the screen couldn't be scrolled from the keyboard. Now they can.

## Not covered by the browser run
- Reporting a resource or a class question, blocking a teacher, takedowns, escalation and reopening a concern; large report files made in the background; the nightly clean-up. These have API or component tests.

## Before sign-off
- Show both exit criteria on staging, with real figures.
- Confirm the emergency numbers shown to people reporting danger (999, and 116 for Childline Kenya).
- Legal advice on the record-keeping periods before the nightly clean-up is turned on, and on the 72-hour notice in the security incident runbook.
