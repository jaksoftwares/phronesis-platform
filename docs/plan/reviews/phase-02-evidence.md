# Phase 02 — Identity, access & staff: evidence for the exit review

<!-- Prepared for the Phase 2 exit review meeting. It does not mark the phase as exited: after the meeting
     (demo on staging, sign-off by Phronesis), copy it to phase-02.md from the template and complete it. -->

| Item | Value |
|---|---|
| Prepared | 2026-12-01 |
| Branch | `p2/identity-access` (both repositories), eight slices |
| Shown on | Local stack (API, web, Postgres, Mailpit). The staging demo is still to do. |

## Exit criteria

| Criterion (from the plan) | Evidence | Met locally |
|---|---|---|
| Authorization matrix covers 100 % of Phase 2 endpoints | `AuthorizationMatrixTests` fails if any mapped endpoint has no row, and calls every row as anonymous, signed-in and each role, using real accounts and sessions. Every Phase 2 endpoint is listed in `tests/Phronesis.Api.Tests/Authorization/AuthorizationMatrix.cs`. | Yes |
| Refresh token never readable by JavaScript (verified) | The cookie is HttpOnly, Secure and SameSite=Lax, with a path limited to `/api/v1/auth` (`SignInTests`). The web end-to-end test "the refresh token never reaches page storage" and the live journeys check page storage after real sign-ins. | Yes |
| Staff cannot reach the console without MFA | Staff sign-in returns an enrolment challenge and no session until two-step is set up (`MfaTests`, `StaffTests`). Sessions without two-step never carry staff roles. The live journey opens `/staff` mid-enrolment and is sent to sign in. | Yes |
| Every role change appears in the audit log | Assigning, removing and granting roles on invitation all write audit entries (`roles.assign`, `roles.remove`, `staff.invitation_accepted`), checked in `StaffTests`. The seeder audits changes to role definitions (`AccessTests`). | Yes |
| E2E: register → verify → login → MFA (staff) → logout | `phronesis-web/tests/live/phase2-exit.spec.ts` ran against the local stack (2 passed): a learner registers, confirms by email, signs in and signs out; an invited staff member sets their password, must set up two-step, reaches the Staff Console and signs out. | Yes |

## Work items
- Done: 14 of 14 backend and frontend items (P2.1–P2.10, P2.F1–P2.F4).

## Quality (local run, 2026-12-01)
| Measure | Result |
|---|---|
| Backend tests | All pass (domain, application, architecture, infrastructure, API) |
| Web unit, end-to-end (mocked API) and design-system checks | All pass, including WCAG 2.2 AA scans of every Phase 2 page |
| Live journeys | 2 of 2 pass |
| Open bugs carried forward | None known |

## Decisions to confirm at the review
- Session and lockout lengths: 10-minute access token; 7-day idle and 30-day absolute session limits; 5 wrong attempts pause sign-in for 15 minutes.
- Link lifetimes: email confirmation 24 hours, password reset 1 hour, email change 24 hours, undo 7 days, staff invitation 7 days.
- The privacy notice should mention the breached-password check (Have I Been Pwned, k-anonymity: only 5 characters of a hash leave the server).
- Separation of duties as built, and whether any pairs of roles must never be held together.
- Roles and permissions are view-only in the console; bundles change in code with review.
- Staff need an address that has no other Phronesis account.

## Before sign-off
- Deploy to staging, run the live journeys there, and demo each criterion.
- Publish the real terms of use and privacy notice (Staff Console → Legal documents).
