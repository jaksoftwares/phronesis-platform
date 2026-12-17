# Permission matrix

> Generated from `Permissions` and `Roles` in `src/Phronesis.Application/Authorization`. Do not edit by hand:
> change the code, then run the tests with `UPDATE_SNAPSHOTS=1` and commit this file.

Every endpoint requires one permission, or is limited to the signed-in person's own data, or is public.
Which applies to each endpoint is enforced by the authorization matrix test (`tests/Phronesis.Api.Tests/Authorization`).

## Roles

| Role | Key | Kind | MFA | Holder limit | Purpose |
|---|---|---|---|---|---|
| Super Admin | `super_admin` | Staff | Required | 2 | Platform owner. Manages administrators, security settings and module releases. At most two people. |
| Admin | `admin` | Staff | Required | None | Day-to-day operations: users, classes and configuration. |
| Finance Admin | `finance_admin` | Staff | Required | None | Payments queue, invoices, refunds, reconciliation and teacher earnings. |
| Academic Reviewer | `academic_reviewer` | Staff | Required | None | Reviews teacher applications and learning content. |
| Content Manager | `content_manager` | Staff | Required | None | Curriculum taxonomy, content authoring and the publishing schedule. |
| Support Agent | `support_agent` | Staff | Required | None | Help-desk tickets and account assistance. No financial or academic decisions. |
| Safeguarding Lead | `safeguarding_lead` | Staff | Required | None | Safeguarding concerns, restrictions and incident handling. |
| Teacher | `teacher` | Member | Optional | None | Teacher Arena. Teaching and publishing open only after verification and onboarding. |
| Learner | `learner` | Member | Optional | None | Learner portal. |
| Guardian | `guardian` | Member | Optional | None | Guardian portal for linked learners only. |
| Buyer | `buyer` | Member | Optional | None | Exam papers buyer: a member of the public who buys from the store. |

## Permissions by role

| Permission | Description | Super Admin | Admin | Finance Admin | Academic Reviewer | Content Manager | Support Agent | Safeguarding Lead | Teacher | Learner | Guardian | Buyer |
|---|---|:-:|:-:|:-:|:-:|:-:|:-:|:-:|:-:|:-:|:-:|:-:|
| `admin.feature_flags` | Release or withdraw platform modules. | ✓ | | | | | | | | | | |
| `admin.jobs` | Open the background jobs dashboard. | ✓ | | | | | | | | | | |
| `admin.maintenance` | Close the platform for maintenance and open it again, and keep using it while it is closed to everyone else. | ✓ | | | | | | | | | | |
| `admin.retention` | See how long old working records are kept, and turn the nightly clean-up that removes them on or off. | ✓ | | | | | | | | | | |
| `admin.settings` | Change system settings, within their limits, and the organisation profile printed on emails, invoices and receipts. | ✓ | ✓ | | | | | | | | | |
| `announcements.manage` | Write announcements for learners, guardians, teachers or staff, narrowed by grade or class; publish them now or schedule them, withdraw them, and see how many have read each one. | ✓ | ✓ | | | | | | | | | |
| `assessments.grade` | Grade written answers (D-032): see each answer with its question and grading guide, without the learner's name, and give marks and feedback. | ✓ | | | ✓ | | | | | | | |
| `audit.content` | See the history of a resource: edits, reviews, rights and publishing. | ✓ | ✓ | | ✓ | | | | | | | |
| `audit.payments` | See the history of a payment and its order, with refunds. | ✓ | ✓ | ✓ | | | | | | | | |
| `audit.teachers` | See the history of a teacher: their application, documents, agreement and standing. | ✓ | ✓ | | ✓ | | | | | | | |
| `audit.view` | Search the audit trail: everything staff and members did that is recorded, with what changed and the address it was done from. | ✓ | ✓ | | | | | | | | | |
| `classes.manage` | Set up classes: create one-to-one and group classes, assign approved teachers, publish, unpublish and archive any class. | ✓ | ✓ | | | | | | | | | |
| `classes.questions` | See every class's questions and answers (O-08), answer them, and hide posts that shouldn't be there or show them again. | ✓ | ✓ | | | | | ✓ | | | | |
| `content.contribute` | Write learning resources and questions as a teacher: create drafts, describe and classify them. Open once your onboarding is complete (teacher agreement accepted, onboarding fee paid); Phronesis reviews everything before it is published. | | | | | | | | ✓ | | | |
| `content.manage` | Manage learning resources and the question bank: create them for Phronesis, see and edit every draft, set licences, publish or schedule approved resources and withdraw resources. Every change is audited. | ✓ | | | | ✓ | | | | | | |
| `content.review` | Review learning resources sent for review: take one, work through the checklist, discuss it with the author, request changes, approve or reject. Nobody reviews their own resource. | ✓ | | | ✓ | | | | | | | |
| `content.takedown` | Take a published resource down at once, for buyers too, then restore it or withdraw it for good. The authors are told why. | ✓ | ✓ | | | | | ✓ | | | | |
| `curriculum.manage` | Edit the curriculum: levels, grades, subjects, strands, sub-strands and learning outcomes; import and export it. Every change is audited. | ✓ | | | | ✓ | | | | | | |
| `earnings.manage` | Set what teachers earn for classes and the platform fee; see every teacher's earnings; record payouts made outside the platform. Never your own. | ✓ | | ✓ | | | | | | | | |
| `entitlements.manage` | See what a person holds (plans, credits, purchases), and grant or revoke access by hand with a reason. Never for yourself. | ✓ | | ✓ | | | | | | | | |
| `finance.reports` | Reconcile the M-PESA Paybill statement with Phronesis, and export orders, payments and refunds as CSV (names and emails included). | ✓ | | ✓ | | | | | | | | |
| `guardian.links` | Link learners to your account, with consent, and manage those links. | | | | | | | | | | ✓ | |
| `guardian.profile` | Keep your own parent or guardian details up to date: county and phone number. | | | | | | | | | | ✓ | |
| `guardian.progress` | See the progress of learners you are linked to, when the link allows it. | | | | | | | | | | ✓ | |
| `learner.guardians` | Invite your parents or guardians, and choose what they see once you're 18. | | | | | | | | | ✓ | | |
| `learner.profile` | Keep your own learner details up to date: date of birth, grade, subjects and county. | | | | | | | | | ✓ | | |
| `learners.assign_teachers` | Link a teacher to a learner for a subject, so the teacher can follow the learner's progress there (D-033); end such links. | ✓ | ✓ | | | | | | | | | |
| `learners.view_progress` | See any learner's progress: mastery by subject and topic, assessment results and their learning timeline. | ✓ | ✓ | | ✓ | | | | | | | |
| `learning.attempt` | Take assessments you may open: start or resume an attempt, save answers, submit, and see your results. | | | | | | | | | ✓ | | |
| `learning.workspace` | Use your learning workspace: dashboard, bookmarks, history and progress in your subjects. Only totals are kept: what you opened, finished and roughly how long you spent. | | | | | | | | | ✓ | | |
| `legal.publish` | Publish a new version of a legal document, such as the terms of use, the privacy notice or the refund policy. | ✓ | | | | | | | | | | |
| `notifications.templates` | Change the wording of the notices and emails the platform sends, and go back to the built-in wording. | ✓ | ✓ | | | | | | | | | |
| `orders.view` | See orders and their invoices: who bought what, for whom, and whether it is paid. Download invoices. | ✓ | | ✓ | | | | | | | | |
| `payments.confirm` | Check reported M-PESA payments against the Paybill statement and confirm or reject them. Told by email of every payment reported. Never for your own orders. | ✓ | | ✓ | | | | | | | | |
| `plans.manage` | Set up the plans people buy: price, length and what each grants; put them on sale and withdraw them. | ✓ | | ✓ | | | | | | | | |
| `privacy.requests` | See requests to delete an account or get a copy of one's data, and approve or refuse deletions. Never one's own. | ✓ | ✓ | | | | | | | | | |
| `refunds.record` | Record a refund made on M-PESA against an order, optionally ending what it bought. Never for your own orders. | ✓ | | ✓ | | | | | | | | |
| `reports.view` | See the management dashboard and the reports on learners, teachers, content, assessments, classes and subscriptions, activity by county, teacher coverage and how quickly work is done, and download their rows (teachers by name, learners by admission number only). Amounts of money need finance reports as well. | ✓ | ✓ | ✓ | | | | | | | | |
| `roles.assign` | Give staff roles to staff members and take them away. Only Super Admins can give or remove the Super Admin and Admin roles. | ✓ | ✓ | | | | | | | | | |
| `roles.view` | See roles, the permissions each one grants and how many people hold it. | ✓ | ✓ | | | | | | | | | |
| `safeguarding.concerns` | See every safeguarding concern except those about yourself, take them on or give them to someone, judge how serious they are, keep their record, escalate, close and reopen them. | ✓ | ✓ | | | | | ✓ | | | | |
| `safeguarding.incidents` | See concerns and incidents raised from classes, including reported teacher no-shows, with who joined; uphold or dismiss them (upholding a no-show returns the learners' credits). | ✓ | ✓ | | | | | ✓ | | | | |
| `safeguarding.restrict` | Stop someone from booking live classes, teaching, asking in classes or publishing, for a time or until lifted, and lift it again. The person is told why. Never yourself; only a Super Admin restricts an Admin. | ✓ | ✓ | | | | | ✓ | | | | |
| `security.reset_mfa` | Reset someone's two-step verification so they set it up again (lost phone, no recovery codes). | ✓ | | | | | | | | | | |
| `security.view_events` | See sign-in activity and account security events, with the address and browser used. | ✓ | ✓ | | | | | | | | | |
| `staff.manage` | Invite staff, keep departments and staff profiles up to date. | ✓ | ✓ | | | | | | | | | |
| `store.manage` | Set up the exam papers store: products and bundles over papers that may be sold, prices and sales, listing, unlisting, retiring and featuring; the store's orders and the downloads log with its abuse flags. | ✓ | | | | ✓ | | | | | | |
| `store.marking_schemes` | Review marking-scheme requests from buyers: approve, or decline with a reason (decisions §7). | ✓ | | | ✓ | ✓ | | | | | | |
| `subscriptions.manage` | See people's subscriptions; suspend, resume or cancel one with a reason (access follows at once). Never your own. | ✓ | | ✓ | | | | | | | | |
| `support.tickets` | Work the help desk: see every support request, reply to requesters, write internal notes, assign, triage, escalate and resolve requests, and open their attachments (each opening is audited). | ✓ | ✓ | | | | ✓ | | | | | |
| `teacher.application` | Fill in your application to teach, and follow it through review. | | | | | | | | ✓ | | | |
| `teachers.manage` | Suspend a teacher, reinstate them, or revoke their approval for good, always with a reason the teacher is told. | ✓ | ✓ | | | | | ✓ | | | | |
| `teachers.review` | Review applications to teach: open applicants' documents (every view is logged), request changes, interview and decide. | ✓ | | | ✓ | | | | | | | |
| `teaching.classes` | Offer one-to-one classes in the grades and subjects you are approved to teach, keep them up to date, publish and archive them. Open once you are an active teacher. | | | | | | | | ✓ | | | |
| `teaching.learners` | See the learners you are assigned to, and their progress in the subjects you are assigned for. | | | | | | | | ✓ | | | |
| `users.suspend` | Suspend an account, with a reason, and reactivate it. | ✓ | ✓ | | | | | | | | | |
| `users.view` | Find people and see their account status, roles and sign-in details. | ✓ | ✓ | | | | ✓ | ✓ | | | | |

Roles without permissions yet (Buyer) gain them as their modules are built.
