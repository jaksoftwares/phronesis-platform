# Security incident

**Audience:** Super Admins, and whoever operates the server.
**Use it when** someone may have seen, changed, taken or lost data they shouldn't have, or got into an account or a server.
For a worry about how a person treats a learner, raise a safeguarding concern instead. If both are true, do both.

Not sure it is an incident? Treat it as one until you know.

## Who does what

| Part | Who |
|---|---|
| Lead: decides, keeps the log, calls the others | A Super Admin. If they may be involved, the other Super Admin |
| Server, database and secrets | Whoever operates the server |
| Telling people and the regulator | The lead, with the legal adviser |

Write down the names and phone numbers of these people, outside the platform, before they are needed.

## 1. Start the log

Open a document outside the platform and write every step with its time. First lines: **when we became aware**, who noticed,
and what they saw. The time you became aware starts the 72 hours in step 5.

## 2. Contain it

Take the smallest step that stops the harm. Don't delete anything, and don't wipe or rebuild a server yet: it is evidence.

| What happened | Do this |
|---|---|
| One account was taken over | Suspend it in the Staff Console (Users). It is signed out everywhere at once. If it is a member of staff, remove their roles and reset their two-step verification too |
| A secret leaked (key, password, token) | Rotate it now: [secrets rotation](secrets-rotation.md). Rotating the JWT key makes every access token useless |
| A feature leaks data | A Super Admin turns it off in feature flags. If it has no flag, close the platform: [maintenance mode](maintenance-mode.md) |
| A published resource shows personal details | Take it down: `POST /api/v1/admin/takedowns/{resourceId}`. Buyers lose access at once too |
| Someone is inside the server | Cut it off at the provider's firewall, leaving your own address. Take a snapshot of the disk before anything else |
| Data was lost or damaged | Stop the API, so no more is written, then see [backup and restore](backup-restore.md) |

## 3. Keep the evidence

- Copy the logs for the period off the server, with the API, Caddy and PostgreSQL logs. They are rotated, so do it on the first day.
- If the nightly clean-up is on, turn it off until you finish: it deletes old security events and sign-ins.
- Security events: `GET /api/v1/admin/security-events`. Sign-ins, failures, password changes, with IP address.
- Audit trail: `GET /api/v1/admin/audit-logs`. Who changed what. It can't be edited.

## 4. Find out what was reached

Answer in the log: whose data, how many people, how many are under 18, which kinds of data, from when until when, and whether
it was seen, copied, changed or lost. The [personal data inventory](../specs/data-inventory.md) lists what each table holds.

## 5. Tell the people who must know

| Who | When |
|---|---|
| Office of the Data Protection Commissioner (Kenya) | Within **72 hours** of becoming aware, when there is a real risk of harm to the people whose data it is. If you are late, say why. Send what you know, and the rest later |
| The people affected, and the guardians of learners under 18 | As soon as reasonably possible, in plain words: what happened, which data, what we did, what they should do, who to contact |
| The police (DCI) | When a crime was committed, or someone is in danger |
| Payment, email or video providers | When their keys or their data are involved |

The 72 hours come from section 43 of the Data Protection Act, 2019. **The legal adviser must confirm this table before
launch, and is called for every real incident.** When in doubt whether to report, ask them on the first day, not the third.

Tell people by email from the platform's own address. Never ask for a password or a code in that email.

## 6. Put it right

1. Fix the cause and test the fix on staging.
2. Rotate every secret the attacker could have read, even if you don't know that they did.
3. Open the platform again, and watch security events daily for two weeks.
4. Reactivate suspended accounts once their owner has a new password.

## 7. Learn from it

Within two weeks, write one page: what happened, how we noticed, what we did and when, what we change, who does it and by
when. No blame. Keep it with the log for as long as the legal adviser says.

## Practice log

Walk through this once before launch, and then yearly: "a teacher's laptop was stolen while signed in".

| Date | Who | What we changed |
|---|---|---|
