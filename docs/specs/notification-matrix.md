# Notification matrix

Every event that tells a person something (P9.1). Each row lands in the person's in-app inbox (`comms.notifications`)
and is emailed according to their choice for its topic: **at once**, in a **daily digest** (from 07:00 Nairobi time, unless staff change the hour) or
**off**. Topics marked **locked** are always emailed at once; people cannot turn them down because missing them costs
money or safety.

The `Event` column is the value stored on the notification. Each notice is made once per person and event (the key is
the event name plus the domain event's id, and the class page for class events), so a retried event never tells anyone
twice. A failed email is retried by the outbox without a second inbox entry.

## Wording

The built-in wording of every event below is in one place, `NoticeTemplates` in the application. An event that says
different things to different people has several templates (103 in all), coded as the event plus a variant, e.g.
`classes.booking_moved` for the learner's side and `classes.booking_moved.teacher`. Staff with `notifications.templates`
can change a template's title (also the email's subject), its message and the email's opening paragraph, preview it with
sample details, and go back to the built-in wording (P10.1). They can only fill in the placeholders the built-in wording
uses. The rest of each email (deadlines, quoted notes, the button) stays in code, because it depends on what happened.

The emails under "Email only" have no templates: their wording is part of keeping accounts safe. Announcements are
written whole by staff.

## Topics

| Topic          | Locked | What it covers                                                          |
| -------------- | ------ | ----------------------------------------------------------------------- |
| Account        | yes    | Sign-in, security and account changes                                   |
| Family         |        | Guardian–learner links                                                  |
| Classes        |        | Live classes: requests, confirmations, changes, links, reminders        |
| Payments       | yes    | Payments, receipts, refunds and subscriptions                           |
| Store          |        | Exam papers and marking schemes                                         |
| Teaching       |        | A teacher's application, standing, earnings and payouts                 |
| Content        |        | Reviews of resources a teacher or staff member wrote                    |
| Support        |        | Help desk tickets (P9.3)                                                |
| Announcements  |        | Announcements from Phronesis (P9.2)                                     |
| Safeguarding   | yes    | Concerns, class incidents, and restrictions on an account               |

## Events

### Classes (topic: Classes unless stated)

| Event                          | Recipients                                                         | Opens                         |
| ------------------------------ | ------------------------------------------------------------------ | ----------------------------- |
| `classes.booking_requested`    | Teacher (one-to-one requests)                                      | Teacher booking               |
| `classes.booking_confirmed`    | Learner; guardian who booked for them                              | Learner / family booking      |
| `classes.booking_cancelled`    | Learner and guardian; teacher when the other side or staff cancel  | Booking                       |
| `classes.booking_moved`        | Learner and guardian; teacher when staff move a one-to-one         | Booking                       |
| `classes.session_moved`        | Learners and guardians in the session; teacher when staff move it  | Booking / teacher session     |
| `classes.session_cancelled`    | Teacher of a group session cancelled by staff                      | Teacher session               |
| `classes.meet_link_set`        | Learners and guardians in the session; teacher when staff set it   | Booking / teacher session     |
| `classes.reminder_due`         | Learners, guardians and the teacher                                | Booking / teacher session     |
| `classes.attendance_marked`    | Learner and guardian                                               | Booking                       |
| `classes.incident_raised`      | Safeguarding handlers (topic **Safeguarding**)                     | Staff incident                |
| `classes.incident_resolved`    | Whoever raised it (learner, guardian or teacher)                   | Booking / teacher session     |
| `classes.payout_recorded`      | Teacher (topic Teaching)                                           | Teacher earnings              |
| `classes.question_asked`       | The class's teachers (P9.4); not for questions staff have hidden   | Teacher class questions       |
| `classes.question_answered`    | Whoever asked (learner or guardian), unless they answered it       | Learner / family class questions |

### Payments (topic: Payments, locked)

| Event                          | Recipients                                         | Opens                          |
| ------------------------------ | -------------------------------------------------- | ------------------------------ |
| `payments.payment_submitted`   | Payment checkers, except the person who reported it | Staff order                    |
| `payments.check_overdue`       | Payment checkers, except the payer and learner     | Staff order                    |
| `payments.payment_confirmed`   | Payer                                              | Their order                    |
| `payments.payment_rejected`    | Payer                                              | Their order                    |
| `payments.refund_recorded`     | Payer                                              | Their order                    |
| `subscriptions.ending`         | Holder; payer when someone else paid               | Plans                          |
| `subscriptions.ended`          | Holder; payer                                      | Plans                          |
| `subscriptions.suspended`      | Holder; payer                                      | Subscriptions                  |
| `subscriptions.active`         | Holder; payer (reinstated)                         | Subscriptions                  |
| `subscriptions.cancelled`      | Holder; payer                                      | Subscriptions                  |

### Store (topic: Store)

| Event                                   | Recipients                              | Opens              |
| --------------------------------------- | --------------------------------------- | ------------------ |
| `store.papers_ready`                    | Buyer; learner the papers were bought for | Purchases          |
| `store.paper_revised`                   | Everyone who holds the paper            | Purchases          |
| `store.marking_scheme_underreview`      | Requester                               | Purchases          |
| `store.marking_scheme_awaitingpayment`  | Requester                               | The invoice        |
| `store.marking_scheme_fulfilled`        | Requester                               | Purchases          |
| `store.marking_scheme_declined`         | Requester                               | Purchases          |
| `store.marking_scheme_cancelled`        | Requester                               | Purchases          |

### Family (topic: Family)

| Event                  | Recipients             | Opens                                     |
| ---------------------- | ---------------------- | ----------------------------------------- |
| `family.link_started`  | Guardian and learner   | Family links (guardian) / account (learner) |
| `family.link_ended`    | Guardian and learner   | Family links (guardian) / account (learner) |

### Teaching (topic: Teaching)

| Event                                      | Recipients | Opens         |
| ------------------------------------------ | ---------- | ------------- |
| `teaching.application_submitted`           | Applicant  | Teacher Arena |
| `teaching.application_underreview`         | Applicant  | Teacher Arena |
| `teaching.application_changesrequested`    | Applicant  | Teacher Arena |
| `teaching.application_approved`            | Applicant  | Teacher Arena |
| `teaching.application_rejected`            | Applicant  | Teacher Arena |
| `teaching.interview_scheduled`             | Applicant  | Teacher Arena |
| `teaching.standing_suspended`              | Teacher    | Teacher Arena |
| `teaching.standing_revoked`                | Teacher    | Teacher Arena |
| `teaching.standing_active`                 | Teacher    | Teacher Arena |
| `teaching.standing_reinstated`             | Teacher (suspension lifted) | Teacher Arena |

The interview's Google Meet link is sent only by email, never in the inbox.

### Content (topic: Content)

| Event                              | Recipients                                   | Opens                          |
| ---------------------------------- | -------------------------------------------- | ------------------------------ |
| `content.review_changesrequested`  | Lead author and co-authors                   | Their resource (Arena or Staff) |
| `content.review_rejected`          | Lead author and co-authors                   | Their resource                 |
| `content.review_approved`          | Lead author and co-authors                   | Their resource                 |
| `content.published`                | Lead author and co-authors, except whoever published it | Their resource      |
| `content.co_author_added`          | The teacher added as co-author (P9.4)        | The resource                   |

### Announcements (topic: Announcements)

| Event                     | Recipients                                                                 | Opens              |
| ------------------------- | -------------------------------------------------------------------------- | ------------------ |
| `announcements.published` | Its audience when it is published (scheduled ones when their time comes)   | The announcement   |

The audience is worked out once, at publishing, and recorded so reading can be tracked: people who join later don't
receive it. Groups are learners, guardians, teachers and staff (anyone with a staff role); grades narrow learners (their
grade), guardians (an actively linked learner's grade) and teachers (grades they are approved to teach); a class narrows
to learners with a confirmed or scheduled place in it, the guardians who booked those places and its teacher. Only active
accounts receive it. Opening the announcement also marks its notice read.

### Support (topic: Support)

| Event                     | Recipients                                                              | Opens                    |
| ------------------------- | ----------------------------------------------------------------------- | ------------------------ |
| `support.ticket_received` | Requester                                                               | Their request            |
| `support.ticket_raised`   | Support agents (admins while there are none)                            | Staff Console request    |
| `support.reply`           | Requester, when the help desk answers (never for internal notes)        | Their request            |
| `support.requester_reply` | The assignee; support agents while it is unassigned                     | Staff Console request    |
| `support.assigned`        | The new assignee, unless they took it themselves                        | Staff Console request    |
| `support.escalated`       | Admins (Super Admins while there are none) and the assignee             | Staff Console request    |
| `support.resolved`        | Requester, with the reopen window and an invitation to rate             | Their request            |

Requests nobody answers within the first-response target for their priority are escalated automatically. Targets are
in working time (Monday to Friday, 08:00 to 17:00 Nairobi time): first reply within 1, 2, 4 or 9 working hours and
resolution within 1, 2, 3 or 5 working days for urgent, high, normal and low priority. Payment requests start high;
the rest normal.

### Report files (topic: Account)

| Event                    | Recipients                         | Opens                  |
| ------------------------ | ---------------------------------- | ---------------------- |
| `reports.export_ready`   | The staff member who asked for it  | Staff Console: files   |
| `reports.export_failed`  | The staff member who asked for it  | Staff Console: files   |

A failed run is tried three times before the person is told. Files are deleted after 7 days.

### Personal data (topic: Account)

| Event                        | Recipients                                                              | Opens                  |
| ---------------------------- | ----------------------------------------------------------------------- | ---------------------- |
| `privacy.copy_ready`         | The person who asked                                                    | Their privacy page     |
| `privacy.copy_failed`        | The person who asked                                                    | Their privacy page     |
| `privacy.deletion_requested` | The person, and the guardian who asked                                  | Their privacy page     |
| `privacy.deletion_waiting`   | Super Admins and Admins, except the person and whoever asked            | Staff Console request  |
| `privacy.deletion_refused`   | The person, and the guardian who asked, with the reason                 | Their privacy page     |
| `privacy.deletion_done`      | The person's former address (email only), and the guardian who asked    | The guardian's page    |

A deleted account gets no more notices or emails.

### Safeguarding (topic: Safeguarding, locked; takedowns: Content)

| Event                              | Recipients                                                              | Opens                  |
| ---------------------------------- | ----------------------------------------------------------------------- | ---------------------- |
| `safeguarding.concern_received`    | Whoever raised it                                                       | Their concerns         |
| `safeguarding.concern_raised`      | Safeguarding leads (admins while there are none); urgent: admins too    | Staff Console concern  |
| `safeguarding.concern_assigned`    | Whoever it was given to, unless they took it themselves                 | Staff Console concern  |
| `safeguarding.concern_escalated`   | Admins and Super Admins                                                 | Staff Console concern  |
| `safeguarding.concern_closed`      | Whoever raised it: only that it is closed, never what was found         | Their concerns         |
| `safeguarding.restriction_started` | The person, with the reason                                             | Their restrictions     |
| `safeguarding.restriction_lifted`  | The person                                                              | Their restrictions     |
| `content.taken_down`               | Lead author and co-authors, with the reason                             | The resource           |
| `content.takedown_restored`        | Lead author and co-authors                                              | The resource           |
| `content.takedown_withdrawn`       | Lead author and co-authors, with the reason                             | The resource           |

These emails give a concern's number, never its words, and a person is never told of a concern about them. A concern is to be
taken on within 1 working hour (urgent), 4 (high) or 1 working day (normal); after that it is escalated automatically.
Concerns raised from a class keep their own two notices (`classes.incident_raised` and `classes.incident_resolved`).

## Email only (not in the inbox)

These go to an email address rather than to a signed-in person, or carry a secret link, so they are never inbox
notices and ignore preferences:

- Email verification, password reset, email change confirmation, "email already in use" and sign-up attempt notices.
- Staff invitations and guardian–learner link invitations (sent to an address that may not have an account yet).
- The daily digest itself.

## SMS

`ISmsSender` exists but is disabled (`DisabledSmsSender`) until an SMS provider is chosen; no event sends a text yet.
