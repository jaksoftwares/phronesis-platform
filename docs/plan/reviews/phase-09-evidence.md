# Phase 09 — Communication, support and collaboration: evidence for the exit review

<!-- Prepared for the Phase 9 exit review meeting. It does not mark the phase as exited: after the meeting
     (demo on staging, sign-off by Phronesis), copy it to phase-09.md from the template and complete it. -->

| Item | Value |
|---|---|
| Prepared | 2026-12-16 |
| Branch | `p9/communication` in both repositories |
| Shown on | A throwaway local stack (API, production web build, PostgreSQL, Mailpit). **Not yet shown on staging.** |
| Released? | No. The `messaging` and `support` switches stay off until sign-off. Co-authors come with `contributions`, and class questions with `classes`. |

## Exit criteria

| Criterion (from the plan) | Evidence | Met locally |
|---|---|---|
| Every event listed in the notification matrix is delivered in-app and by email in staging | **Partly.** In the browser run (`phronesis-web/tests/live/phase9-exit.spec.ts`), three kinds of notice were checked both in the notification centre and by email: a help-desk reply, a new class question and an announcement. Others were checked by email only: class requests, confirmations, joining links and reminders, requests received and resolved, answered questions and co-author invitations. Every event goes through the same `INotifier`, which `NotificationTests` cover. The remaining events in `docs/specs/notification-matrix.md` were not triggered one by one, and nothing has been checked on staging. | **Partly** |
| Support ticket lifecycle E2E | `phase9-exit.spec.ts`, first journey, passed on 2026-12-16. A guardian chooses "Get help" on a page and sends a request with a screenshot; the page is remembered. A support agent invited for the run takes it, downloads the file, writes an internal note and replies. The guardian is told, sees the reply but not the note, and answers. The agent resolves it and the guardian rates it. Another account gets "not found". Escalation and automatic closing are covered by `SupportTests`. | Yes |
| Preferences respected | Third journey, passed: a learner turns announcement emails off and still gets the announcement in the app, with no email. A guardian with the default settings gets the email. Payment emails can't be turned off. The daily digest is covered by `NotificationTests`. | Yes |

## Also shown in the browser
- **Class questions:** a learner asks from their booking, the teacher opens the notice and answers, and the learner is emailed. A guardian who didn't book is refused. A Safeguarding Lead hides the question with a reason and shows it again.
- **Co-authors:** the lead author invites a teacher by email, and an address that isn't a teacher's is refused. The co-author edits the draft but can't send it for review or invite. They leave, and their changes stay in the history.

## Work items
- Done: 5 of 5 (P9.1 to P9.5).
- SMS is built as a switched-off interface until a provider is chosen (P9.1).

## Found and fixed during the checks
- Staff posting in a class that doesn't exist were told "not allowed" instead of "not found".
- A co-author who was also a reviewer could have reviewed their own resource. They are now refused, and the current reviewer can't be added as a co-author.

## Known limits
- Large announcements go out in one background job. That is fine for today's numbers; split it before audiences reach many thousands.
- A teacher who leaves as co-author could later review that resource, because the rule looks at current co-authors only.

## Before sign-off
- On staging, trigger each event in the notification matrix and tick it off in the app and by email.
