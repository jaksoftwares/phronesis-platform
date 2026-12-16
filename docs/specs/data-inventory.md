# Personal data inventory

> Generated from `PersonalData.cs`. Don't edit it by hand: change the code, then run the contract tests with `UPDATE_SNAPSHOTS=1`.

What the platform holds about people, why, who can see it, how long it is kept, and what happens to it when an account
is deleted (P10.4). A test checks that every database table is listed here, so a new table can't be forgotten.

People can download a copy of their own data from their account, and ask for their account to be deleted. A Super Admin
or Admin approves a deletion. It can't be undone.

"As set in the nightly clean-up" means the periods a Super Admin sets in the Staff Console; nothing is cleaned up until
they turn it on.

| What | Why | Who else can see it | How long it is kept | When the account is deleted | Tables |
| ---- | --- | ------------------- | ------------------- | --------------------------- | ------ |
| Name, email address, status and last sign-in. | To have an account. | Staff who manage users; teachers, learners and guardians see names. | While the account exists. | The name becomes Deleted user, the address is replaced by one that doesn't exist, and nobody can sign in again. | `identity.users` |
| Sign-ins, password changes and the like, with IP address and browser. | To spot and look into break-ins. | Super Admin, Admin. | As set in the nightly clean-up. | Deleted. | `identity.security_events` |
| Devices signed in, with IP address and browser. | To stay signed in and end sign-ins remotely. | Nobody. | As set in the nightly clean-up. | Deleted. | `identity.sessions`, `identity.session_retired_tokens` |
| Password and code hashes, the two-step verification secret (encrypted), and links sent by email. | To check it is really the person. | Nobody. | While the account exists. | Deleted. | `identity.password_credentials`, `identity.authenticators`, `identity.recovery_codes`, `identity.mfa_challenges`, `identity.verification_tokens` |
| The account's roles. | To decide what it may do. | Staff who manage users. | While the account exists. | Deleted. Staff roles must be removed first, by someone who manages staff. | `access.user_roles` |
| Which terms and policies were accepted, when, and from which IP address and browser. | Proof of agreement. | Nobody. | Not deleted by the platform. | IP address and browser removed; what was accepted and when stays. | `compliance.agreement_acceptances` |
| Requests for a copy of one's data or for deletion. | To answer them, and show they were answered. | Super Admin, Admin. | Not deleted by the platform; a copy's file for 7 days. | Copies deleted and reasons removed; that the requests were made and answered stays. | `compliance.data_requests` |
| Which teacher teaches which learner. | So teachers see only their own learners. | Staff who assign teachers; the teacher. | Not deleted by the platform. | Ended. | `learning.teacher_assignments` |
| Who is whose guardian, what they may see, consent, and the address an invitation went to. | Consent for learners under 18 (D-014), and family access. | The learner and the guardian; staff who support them. | Not deleted by the platform. | Ended, with the invitation address and the relationship removed; that consent was given, and when, stays. | `people.guardian_links` |
| Admission number, date of birth, county, grade and subjects. | To teach at the right level, and to know who is under 18. | Teachers assigned to the learner, linked guardians, staff who support learners. | While the account exists. | Date of birth and county removed. Admission number, grade and subjects stay, so class and payment records still add up. | `people.learners` |
| Phone number and county. | To reach the guardian. | Staff who support them. | While the account exists. | Deleted. | `people.guardians` |
| Phone number and county. | To sell to people who aren't learners. | Staff who handle payments. | While the account exists. | Deleted. | `store.buyers` |
| Date of birth, phone, county, TSC number, qualifications, experience, biography, and standing. | To check and present teachers. | Staff who manage teachers; members see the biography and qualifications. | While the account exists. | All of it removed, except that a teacher was suspended or revoked and why, which protects learners. Other teachers are marked as no longer teaching. | `people.teachers` |
| The application to teach: identity document, certificates, good-conduct certificate, interview, checks, and reviewers' notes. | To check that a teacher is who they say and safe with children. | Staff who review teachers. | While the account exists. | Documents, notes and the interview link deleted; the decision and its date stay. | `people.teacher_applications`, `people.teacher_application_history`, `people.teacher_application_notes`, `people.teacher_documents` |
| Staff members' department and job title; names and addresses of people invited to join. | To run the team. | Staff who manage staff. | While the account exists. | Deleted, or the name and address removed from the invitation. | `org.staff_profiles`, `org.staff_invitations` |
| What a learner saved, opened and finished. | To pick up where they left off, and report progress. | Assigned teachers, linked guardians, staff who see progress. | While the account exists. | Deleted. | `learning.bookmarks`, `learning.resource_progress` |
| Work teachers set, and for which learners. | To give learners work. | The teacher, the learners, linked guardians. | Not deleted by the platform. | The learner is taken off the list. Work a teacher set, or that was for this learner alone, is withdrawn and its note removed. | `learning.assigned_work` |
| A learner's answers, marks and feedback. | To mark work and report progress. | Assigned teachers, linked guardians, staff who see progress. | While the account exists. | Unfinished attempts deleted. Answers and feedback removed from finished ones; scores stay, for averages. | `assessment.attempts` |
| Classes booked, who booked them, attendance, notes and ratings. | To hold classes, and to pay teachers. | The teacher, linked guardians, staff who manage classes. | Not deleted by the platform. | Notes, reasons and comments removed; the class, attendance and rating stay, as teachers are paid by them. Classes still to come must be cancelled first. | `booking.bookings` |
| Classes held, who joined and when, and the teacher's class notes. | Evidence of classes held. | Learners in the class, linked guardians, staff who manage classes. | Not deleted by the platform. | The meeting link of a teacher's classes is removed; the rest stays. | `classes.class_sessions`, `classes.session_joins` |
| Classes a teacher offers. | To let learners book. | Everyone, once published. | Not deleted by the platform. | Archived. | `classes.offerings` |
| When a teacher is free. | To offer times. | Learners and guardians see the free times. | While the account exists. | Deleted. | `classes.teacher_availability` |
| Questions learners ask a class. | To get an answer from the teacher. | The class and its teacher. | Not deleted by the platform. | The question's words are removed. | `classes.questions` |
| Teachers' and staff's answers. | Teaching. | The class. | Not deleted by the platform. | Nothing: it stays, under the name Deleted user. | `classes.question_answers` |
| Concerns and missed classes reported, and what was decided. | To keep learners safe. | Safeguarding staff, staff who manage classes. | Not deleted by the platform. | Nothing: safeguarding records stay, words included, under the name Deleted user. Open ones must be settled first. | `classes.incidents` |
| Safeguarding concerns: who raised them and about whom, what they wrote, and what staff found and did. | To keep learners safe. | Safeguarding staff; never the person a concern is about. | Not deleted by the platform. | Nothing: safeguarding records stay, words included, under the name Deleted user. Open ones must be closed first. | `safeguarding.concerns`, `safeguarding.concern_records` |
| What someone was stopped from doing, why, and until when. | To keep learners safe. | Safeguarding staff. | Not deleted by the platform. | Nothing: it stays, reason included, under the name Deleted user. | `safeguarding.restrictions` |
| Teachers a learner or guardian blocked. | So they aren't booked together again. | The learner and linked guardians. | While the account exists. | Deleted. | `safeguarding.teacher_blocks` |
| What a teacher earned and was paid. | To pay teachers; accounting records. | Staff who handle payouts. | Not deleted by the platform. | Nothing: it stays, under the name Deleted user. Earnings must be paid first. | `classes.teacher_earnings`, `classes.teacher_payouts` |
| Invoices and refunds: who paid, for whom, what and how much. | Accounting and tax records. | Staff who handle payments. | Not deleted by the platform. | Invoices still waiting to be paid are cancelled; the rest stays, with staff's notes on it, under the name Deleted user. | `commerce.orders`, `commerce.refunds` |
| M-PESA codes, the phone paid from, amounts, and screenshots payers attach. | Accounting records, and to settle disputes. | Staff who handle payments. | Not deleted by the platform. | Nothing: the M-PESA code, phone number and screenshot stay as evidence of the payment. | `commerce.payment_submissions` |
| Plans and what they give access to. | To give what was paid for. | Staff who handle payments. | Not deleted by the platform. | Ended at once, without a refund. | `commerce.subscriptions`, `commerce.entitlements` |
| What is in the basket. | To shop. | Nobody. | While the account exists. | Deleted. | `store.carts` |
| Requests for marking schemes, with the reason given. | To check who gets answers to exam papers. | Staff who review them. | Not deleted by the platform. | The reasons given are removed, and requests still open are cancelled. | `store.marking_scheme_requests` |
| Files opened and downloaded, with IP address. | To protect paid papers from being shared. | Staff who look into sharing. | Not deleted by the platform. | The IP address is removed; what was opened, and when, stays. | `store.downloads`, `content.resource_file_accesses` |
| Paper previews opened, by account or, for visitors, IP address. | To show which papers are popular. | Nobody. | Not deleted by the platform. | Deleted. | `store.preview_opens` |
| Notices and announcements sent to the person, and how they want them. | To keep people informed. | Nobody. | As set in the nightly clean-up. | Deleted. Notices already sent to other people, such as a teacher, may still mention the name until the nightly clean-up removes them. | `comms.notifications`, `comms.notification_preferences`, `comms.announcement_recipients` |
| Requests for help: what was written on both sides, and files attached. | To help people. | Help desk staff. | Not deleted by the platform. | Closed; the subject, every message and every file are removed. That help was asked for, and how fast it came, stays. | `support.tickets`, `support.ticket_messages` |
| Work waiting to be done after something happens, such as an email to send. | So nothing is lost if a server stops. | Nobody. | As set in the nightly clean-up. | Finished work that mentions the account is deleted. | `outbox.messages` |
| Who did what and when, with what changed and the IP address. | To look into mistakes and abuse; proof for the regulator. | Super Admin, Admin; histories also by reviewers and finance staff. | Not deleted by the platform. | Nothing: the trail is never changed, so an earlier name or address can still be read in what changed. | `audit.entries` |
| Lessons, papers and questions, who wrote and reviewed them, and reviewers' comments. | Teaching material, and who holds the rights to it. | Authors and reviewers; learners see published work. | Not deleted by the platform. | Nothing: it stays, under the name Deleted user. | `content.resources`, `content.resource_versions`, `content.resource_co_authors`, `content.resource_contributions`, `content.resource_comments`, `assessment.assessments`, `assessment.assessment_versions`, `assessment.questions`, `assessment.question_versions` |
| Reports staff asked for. | To give staff their files. | The staff member. | The file for 7 days. | The files are deleted. | `admin.report_exports` |
| Settings, prices, announcements and policies, and which staff member last changed them. | To know who changed what. | Staff who manage them. | Not deleted by the platform. | Nothing: it stays, under the name Deleted user. | `academic.curriculum_versions`, `admin.feature_flags`, `admin.maintenance_mode`, `admin.organisation_profile`, `admin.system_settings`, `classes.earnings_rates`, `commerce.fees`, `comms.announcements`, `comms.notice_wordings`, `compliance.legal_documents` |

## Tables without personal data

- `academic.curricula`
- `academic.education_levels`
- `academic.grade_subjects`
- `academic.grades`
- `academic.learning_outcomes`
- `academic.strands`
- `academic.sub_strands`
- `academic.subjects`
- `access.permissions`
- `access.role_permissions`
- `access.roles`
- `commerce.plans`
- `org.departments`
- `store.products`
