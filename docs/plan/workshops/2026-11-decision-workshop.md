# Decision Workshop — Phase 0 (work item P0.5.1)

**Purpose:** settle the open decisions in the [decision log](../decisions-and-business-rules.md#2-open-decisions) so each phase can start on time.
**Participants:** Phronesis management, academic lead, finance, and engineering.
**Duration:** about 2 hours. Part A must be settled in this session; Parts B–D can follow by email before their gates.

How to use this sheet:
- For each question, tick an option or write the answer.
- Any question left blank by its gate falls back to the **default**, and that is recorded as a decision.
- After the session, engineering moves each answer into the decision log as a new `D-xxx` entry and removes it from the open list.

---

## Part A — Needed now (Phases 0–1)

### O-14 Launch date and must-have list
- Target public launch date: ________________
- Do you want the early **exam papers store** release (R1) right after Phase 7? (see O-19) ☐ Yes ☐ No
- Must-haves beyond the plan's MVP (Phases 0–11): ________________
- **Default:** MVP = Phases 0–11.

### O-10 Domains
- Production web domain: ________________ (default `phronesishomeschool.com`)
- API: `api.` subdomain ☐ agreed · Staging: `staging.` subdomain ☐ agreed
- Who controls the domain's DNS today? ________________
- Email sending address: ________________ (default `noreply@<domain>`)

### O-11 Transactional email provider
☐ Brevo ☐ Resend ☐ Amazon SES ☐ Other: ________ · **Default:** a provider with a free/low tier and good deliverability, chosen by engineering.

### O-12 Vector logo files
- Who designed the seal, and can they supply vector files (SVG/PDF/AI)? ________________
- If not: approve commissioning a vector redraw ☐ Yes · Budget/owner: ________
- Brief to send: `phronesis-web/docs/design-system/vector-logo-brief.md`.

---

## Part B — Needed for Phases 3–4 (people and curriculum)

### O-02 Minors and guardians
- Must under-18 learners be linked to a guardian before buying or joining live classes? ☐ Yes ☐ No
- Who creates a minor's account? ☐ Guardian ☐ Learner, then guardian consents ☐ Either
- What can guardians see? ☐ Progress ☐ Attendance ☐ Assessment results ☐ Payments ☐ Messages
- **Default:** guardian link and consent required for purchases and live classes; guardians see progress, attendance and payments; either may pay.

### O-01 Curriculum taxonomy and launch grades
- Launch grades: ☐ 7 ☐ 8 ☐ 9 ☐ 10 ☐ 11 ☐ 12 (default: 7–9 first)
- Subjects per grade: attach list ☐
- Who provides the official strand and sub-strand list, and in what format (spreadsheet preferred)? ________________ · Date: ________

---

## Part C — Needed for Phases 5–7 (content, commerce, store)

### O-06 Content rules
- Free content: ☐ Notes previews ☐ One sample per topic ☐ Other: ________
- Premium documents: ☐ View-only with watermark ☐ Downloadable ☐ Depends on type: ________
- Who owns teacher-uploaded material? ☐ Phronesis (licence on submission) ☐ Teacher, licensed to Phronesis ☐ Other: ________

### O-07 Video hosting
- Will launch include recorded video lessons? ☐ Yes ☐ No (documents and assessments only)
- If yes, approve an external streaming service budget (e.g. Bunny Stream / Cloudflare Stream) ☐ · Monthly ceiling: KES ________

### O-04 Plans and entitlements (see options in [decision log §3](../decisions-and-business-rules.md#3-plans-and-entitlements--options-for-the-joint-decision))
- ☐ A. Time passes ☐ B. Separate products ☐ **C. Hybrid (recommended)**
- Final plan list with prices and what each grants: attach ☐
- Note the inconsistencies in the provisional prices (a year costs more than 12 months; one hour costs almost as much as a day).

### O-03 Teacher money flow
- Onboarding fee: KES ________ · Refundable? ☐ Yes ☐ No ☐ Partly: ________
- Licence: weekly KES ____ / monthly KES ____ / yearly KES ____
- Teacher pay per session: KES ________ · Platform fee: ____ % or KES ____
- Are teacher payouts made through the platform at launch? ☐ Yes ☐ No (recorded in a ledger, paid manually; default)

### O-09 Manual payments
- Paybill number: ________ · Account reference format: ☐ Invoice number (default) ☐ Other: ________
- Finance admins who confirm payments (names): ________________
- Target confirmation time: ☐ 4 working hours (default) ☐ Other: ________

### O-15 Exam paper pricing
- Single paper price by type (KES): past paper ____ · mock ____ · end-of-term ____ · Phronesis original ____
- Bundles and discounts: ________________
- Institutional (school) pricing at launch? ☐ Yes ☐ No (default: later)

### O-16 Marking-scheme policy
- ☐ Included with the paper ☐ Sold separately: KES ____ ☐ Released on request
- Who is approved automatically? ☐ Guardians ☐ Verified teachers ☐ Institutions ☐ Learners
- Delay before learners can receive a scheme: ☐ None ☐ 24 hours (default) ☐ Other: ____

### O-17 Buyer accounts
- ☐ Account required (lightweight; default) ☐ Guest checkout allowed

### O-18 Rights to sell papers
- Which papers does Phronesis author itself? ________________
- Which papers are licensed from others, and is the licence written? ________________
- KNEC past papers: has Phronesis confirmed the right to sell them? ☐ Yes (evidence: ____) ☐ No, so do not list them

### O-19 Early exam store release (R1)
☐ Yes, release the store after Phase 7 if hardening passes ☐ No, launch everything together at Phase 11

---

## Part D — Needed for Phases 8–11 (classes, communication, launch)

### O-05 Live classes
- Class types: ☐ 1:1 ☐ Group (max size ____) ☐ Both
- Who assigns teachers? ☐ Learner picks ☐ Phronesis assigns ☐ Both
- Recording: ☐ No (default) ☐ Yes: who can watch, and for how long? ________
- Cancellation window for a full refund or credit: ____ hours · Learner no-show: ☐ Credit used ☐ Other: ____ · Teacher no-show: ________

### O-08 Communication and safeguarding
- Can learners message teachers outside live classes? ☐ No (default) ☐ Only in class Q&A visible to staff ☐ Yes
- Designated safeguarding lead (name): ________________
- Reporting and escalation process: attach ☐

### O-13 Legal texts
- Owner for drafting the terms, privacy notice (Kenya Data Protection Act 2019), teacher agreement, refund policy, safeguarding policy and exam-paper licence: ________________ · Legal adviser: ________________ · Target date: ________

---

## Outcomes (filled in after the session)

| Decision | Outcome | New D-ID | Recorded by | Date |
|---|---|---|---|---|
| | | | | |
