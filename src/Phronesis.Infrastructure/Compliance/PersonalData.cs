using System.Globalization;
using System.Text;

namespace Phronesis.Infrastructure.Compliance;

/// <summary>What is held about people in some tables, and what happens to it when an account is deleted.</summary>
/// <param name="Tables">As <c>schema.table</c>.</param>
/// <param name="SeenBy">Who can see it, besides the person.</param>
/// <param name="Kept">How long it is kept while the account exists.</param>
/// <param name="OnDeletion">In words; <paramref name="Erase"/> does it.</param>
/// <param name="Erase">SQL run in order: {0} is the account, {1} the time, {2} its former address in lower case.</param>
internal sealed record PersonalRecord(
    IReadOnlyList<string> Tables, string Holds, string Why, string SeenBy, string Kept, string OnDeletion, params string[] Erase);

/// <summary>
/// The map of personal data (P10.4): every table is here or in <see cref="NotPersonal"/>, which a test enforces, so a new
/// table can't be forgotten. Deleting an account follows it from top to bottom, and <c>docs/specs/data-inventory.md</c> is
/// generated from it. Users are never removed as rows: payments, classes and the audit trail still point at them, and
/// show "Deleted user".
/// </summary>
internal static class PersonalData
{
    private const string WhileOpen = "While the account exists";
    private const string Always = "Not deleted by the platform";
    private const string NoChange = "Nothing: it stays, under the name Deleted user.";

    /// <summary>The learner profiles of the account: some tables point at the profile, not the account.</summary>
    private const string TheirLearner = "(SELECT id FROM people.learners WHERE user_id = {0})";

    public static readonly IReadOnlyList<PersonalRecord> Records =
    [
        // ---------------------------------------------------------------- account
        new(["identity.users"], "Name, email address, status and last sign-in.", "To have an account.", "Staff who manage users; teachers, learners and guardians see names",
            WhileOpen, "The name becomes Deleted user, the address is replaced by one that doesn't exist, and nobody can sign in again."),
        new(["identity.security_events"], "Sign-ins, password changes and the like, with IP address and browser.", "To spot and look into break-ins.",
            "Super Admin, Admin", "As set in the nightly clean-up", "Deleted.",
            "DELETE FROM identity.security_events WHERE user_id = {0}"),
        new(["identity.sessions", "identity.session_retired_tokens"], "Devices signed in, with IP address and browser.", "To stay signed in and end sign-ins remotely.",
            "Nobody", "As set in the nightly clean-up", "Deleted.",
            "DELETE FROM identity.session_retired_tokens WHERE session_id IN (SELECT id FROM identity.sessions WHERE user_id = {0})",
            "DELETE FROM identity.sessions WHERE user_id = {0}"),
        new(["identity.password_credentials", "identity.authenticators", "identity.recovery_codes", "identity.mfa_challenges", "identity.verification_tokens"],
            "Password and code hashes, the two-step verification secret (encrypted), and links sent by email.", "To check it is really the person.", "Nobody", WhileOpen, "Deleted.",
            "DELETE FROM identity.password_credentials WHERE user_id = {0}",
            "DELETE FROM identity.recovery_codes WHERE authenticator_id IN (SELECT id FROM identity.authenticators WHERE user_id = {0})",
            "DELETE FROM identity.authenticators WHERE user_id = {0}",
            "DELETE FROM identity.mfa_challenges WHERE user_id = {0}",
            "DELETE FROM identity.verification_tokens WHERE user_id = {0}"),
        new(["access.user_roles"], "The account's roles.", "To decide what it may do.", "Staff who manage users", WhileOpen,
            "Deleted. Staff roles must be removed first, by someone who manages staff.",
            "DELETE FROM access.user_roles WHERE user_id = {0}"),
        new(["compliance.agreement_acceptances"], "Which terms and policies were accepted, when, and from which IP address and browser.", "Proof of agreement.", "Nobody", Always,
            "IP address and browser removed; what was accepted and when stays.",
            "UPDATE compliance.agreement_acceptances SET ip_address = NULL, user_agent = NULL WHERE user_id = {0}"),
        new(["compliance.data_requests"], "Requests for a copy of one's data or for deletion.", "To answer them, and show they were answered.", "Super Admin, Admin",
            Always + "; a copy's file for 7 days",
            "Copies deleted and reasons removed; that the requests were made and answered stays.",
            """
            UPDATE compliance.data_requests SET status = 'Expired', file_key = NULL, finished_at = coalesce(finished_at, {1})
            WHERE user_id = {0} AND kind = 'Copy' AND status IN ('Queued', 'Running', 'Completed')
            """,
            """
            UPDATE compliance.data_requests SET reason = NULL, refusal_reason = NULL, guardian_agreement = NULL, problem = NULL, farewell_email = NULL, files_to_delete = jsonb_build_array()
            WHERE user_id = {0} AND status NOT IN ('Requested', 'Queued', 'Running')
            """),

        // ---------------------------------------------------------------- people
        new(["learning.teacher_assignments"], "Which teacher teaches which learner.", "So teachers see only their own learners.", "Staff who assign teachers; the teacher", Always,
            "Ended.",
            $"UPDATE learning.teacher_assignments SET ended_at = {{1}} WHERE ended_at IS NULL AND (teacher_user_id = {{0}} OR learner_id IN {TheirLearner})"),
        new(["people.guardian_links"], "Who is whose guardian, what they may see, consent, and the address an invitation went to.", "Consent for learners under 18 (D-014), and family access.",
            "The learner and the guardian; staff who support them", Always,
            "Ended, with the invitation address and the relationship removed; that consent was given, and when, stays.",
            $$"""
            UPDATE people.guardian_links SET status = 'Ended', ended_at = coalesce(ended_at, {1}), invited_email = NULL, relationship = NULL, token_hash = NULL
            WHERE guardian_user_id = {0} OR learner_id IN {{TheirLearner}}
            """,
            """
            UPDATE people.guardian_links SET status = 'Ended', ended_at = coalesce(ended_at, {1}), invited_email = NULL, token_hash = NULL
            WHERE lower(invited_email) = {2}
            """),
        new(["people.learners"], "Admission number, date of birth, county, grade and subjects.", "To teach at the right level, and to know who is under 18.",
            "Teachers assigned to the learner, linked guardians, staff who support learners", WhileOpen,
            "Date of birth and county removed. Admission number, grade and subjects stay, so class and payment records still add up.",
            "UPDATE people.learners SET date_of_birth = DATE '1900-01-01', county_code = 0, status = 'Withdrawn' WHERE user_id = {0}"),
        new(["people.guardians"], "Phone number and county.", "To reach the guardian.", "Staff who support them", WhileOpen, "Deleted.",
            "DELETE FROM people.guardians WHERE user_id = {0}"),
        new(["store.buyers"], "Phone number and county.", "To sell to people who aren't learners.", "Staff who handle payments", WhileOpen, "Deleted.",
            "DELETE FROM store.buyers WHERE user_id = {0}"),
        new(["people.teachers"], "Date of birth, phone, county, TSC number, qualifications, experience, biography, and standing.", "To check and present teachers.",
            "Staff who manage teachers; members see the biography and qualifications", WhileOpen,
            "All of it removed, except that a teacher was suspended or revoked and why, which protects learners. Other teachers are marked as no longer teaching.",
            """
            UPDATE people.teachers SET bio = '', county_code = 0, date_of_birth = DATE '1900-01-01', phone_number = '', tsc_number = NULL,
                years_of_experience = 0, qualifications = jsonb_build_array(), competences = jsonb_build_array(),
                standing_reason = CASE WHEN status IN ('Suspended', 'Revoked') THEN standing_reason ELSE 'The account was deleted at its holder''s request.' END,
                standing_changed_at = CASE WHEN status IN ('Suspended', 'Revoked') THEN standing_changed_at ELSE {1} END,
                standing_changed_by = CASE WHEN status IN ('Suspended', 'Revoked') THEN standing_changed_by ELSE NULL END,
                status = CASE WHEN status IN ('Suspended', 'Revoked') THEN status ELSE 'Revoked' END
            WHERE user_id = {0}
            """),
        new(["people.teacher_applications", "people.teacher_application_history", "people.teacher_application_notes", "people.teacher_documents"],
            "The application to teach: identity document, certificates, good-conduct certificate, interview, checks, and reviewers' notes.", "To check that a teacher is who they say and safe with children.",
            "Staff who review teachers", WhileOpen,
            "Documents, notes and the interview link deleted; the decision and its date stay.",
            "DELETE FROM people.teacher_documents WHERE teacher_user_id = {0}",
            "DELETE FROM people.teacher_application_notes WHERE application_id IN (SELECT id FROM people.teacher_applications WHERE teacher_user_id = {0})",
            "UPDATE people.teacher_application_history SET note = NULL WHERE application_id IN (SELECT id FROM people.teacher_applications WHERE teacher_user_id = {0})",
            """
            UPDATE people.teacher_applications SET meet_link = NULL, status = CASE WHEN status IN ('Approved', 'Rejected') THEN status ELSE 'Draft' END
            WHERE teacher_user_id = {0}
            """),
        new(["org.staff_profiles", "org.staff_invitations"], "Staff members' department and job title; names and addresses of people invited to join.", "To run the team.",
            "Staff who manage staff", WhileOpen, "Deleted, or the name and address removed from the invitation.",
            "DELETE FROM org.staff_profiles WHERE user_id = {0}",
            """
            UPDATE org.staff_invitations SET email = 'deleted-' || id || '@deleted.invalid', normalized_email = 'deleted-' || id || '@deleted.invalid',
                display_name = 'Deleted user', job_title = NULL, token_hash = NULL, revoked_at = CASE WHEN accepted_at IS NULL THEN coalesce(revoked_at, {1}) ELSE revoked_at END
            WHERE user_id = {0} OR normalized_email = {2}
            """),

        // ---------------------------------------------------------------- learning
        new(["learning.bookmarks", "learning.resource_progress"], "What a learner saved, opened and finished.", "To pick up where they left off, and report progress.",
            "Assigned teachers, linked guardians, staff who see progress", WhileOpen, "Deleted.",
            "DELETE FROM learning.bookmarks WHERE learner_user_id = {0}",
            "DELETE FROM learning.resource_progress WHERE learner_user_id = {0}"),
        new(["learning.assigned_work"], "Work teachers set, and for which learners.", "To give learners work.", "The teacher, the learners, linked guardians", Always,
            "The learner is taken off the list. Work a teacher set, or that was for this learner alone, is withdrawn and its note removed.",
            $"UPDATE learning.assigned_work SET learner_ids = array_remove(array_remove(learner_ids, {TheirLearner}), {{0}}) WHERE {{0}} = ANY(learner_ids) OR {TheirLearner} = ANY(learner_ids)",
            "UPDATE learning.assigned_work SET note = NULL, withdrawn_at = coalesce(withdrawn_at, {1}) WHERE teacher_user_id = {0} OR cardinality(learner_ids) = 0"),
        new(["assessment.attempts"], "A learner's answers, marks and feedback.", "To mark work and report progress.", "Assigned teachers, linked guardians, staff who see progress", WhileOpen,
            "Unfinished attempts deleted. Answers and feedback removed from finished ones; scores stay, for averages.",
            "DELETE FROM assessment.attempts WHERE learner_user_id = {0} AND status <> 'Completed'",
            """
            UPDATE assessment.attempts a SET answers = jsonb_build_array(),
                results = coalesce((SELECT jsonb_agg(r || jsonb_build_object('feedback', NULL)) FROM jsonb_array_elements(a.results) r), jsonb_build_array())
            WHERE a.learner_user_id = {0}
            """),

        // ---------------------------------------------------------------- live classes
        new(["booking.bookings"], "Classes booked, who booked them, attendance, notes and ratings.", "To hold classes, and to pay teachers.", "The teacher, linked guardians, staff who manage classes", Always,
            "Notes, reasons and comments removed; the class, attendance and rating stay, as teachers are paid by them. Classes still to come must be cancelled first.",
            "UPDATE booking.bookings SET note = NULL, cancel_reason = NULL, feedback_comment = NULL WHERE learner_user_id = {0} OR booked_by_user_id = {0}"),
        new(["classes.class_sessions", "classes.session_joins"], "Classes held, who joined and when, and the teacher's class notes.", "Evidence of classes held.",
            "Learners in the class, linked guardians, staff who manage classes", Always, "The meeting link of a teacher's classes is removed; the rest stays.",
            "UPDATE classes.class_sessions SET meet_link = NULL WHERE teacher_user_id = {0}"),
        new(["classes.offerings"], "Classes a teacher offers.", "To let learners book.", "Everyone, once published", Always, "Archived.",
            "UPDATE classes.offerings SET status = 'Archived', archived_at = {1} WHERE teacher_user_id = {0} AND status <> 'Archived'"),
        new(["classes.teacher_availability"], "When a teacher is free.", "To offer times.", "Learners and guardians see the free times", WhileOpen, "Deleted.",
            "DELETE FROM classes.teacher_availability WHERE teacher_user_id = {0}"),
        new(["classes.questions"], "Questions learners ask a class.", "To get an answer from the teacher.", "The class and its teacher", Always, "The question's words are removed.",
            "UPDATE classes.questions SET body = 'This question was removed because its author''s account was deleted.', hidden_reason = NULL WHERE asked_by_user_id = {0}"),
        new(["classes.question_answers"], "Teachers' and staff's answers.", "Teaching.", "The class", Always, NoChange),
        new(["classes.incidents"], "Concerns and missed classes reported, and what was decided.", "To keep learners safe.", "Safeguarding staff, staff who manage classes", Always,
            "Nothing: safeguarding records stay, words included, under the name Deleted user. Open ones must be settled first."),
        new(["safeguarding.concerns", "safeguarding.concern_records"], "Safeguarding concerns: who raised them and about whom, what they wrote, and what staff found and did.", "To keep learners safe.",
            "Safeguarding staff; never the person a concern is about", Always,
            "Nothing: safeguarding records stay, words included, under the name Deleted user. Open ones must be closed first."),
        new(["safeguarding.restrictions"], "What someone was stopped from doing, why, and until when.", "To keep learners safe.", "Safeguarding staff", Always,
            "Nothing: it stays, reason included, under the name Deleted user."),
        new(["safeguarding.teacher_blocks"], "Teachers a learner or guardian blocked.", "So they aren't booked together again.", "The learner and linked guardians", WhileOpen, "Deleted.",
            "DELETE FROM safeguarding.teacher_blocks WHERE learner_user_id = {0} OR teacher_user_id = {0}",
            "UPDATE safeguarding.teacher_blocks SET blocked_by_user_id = learner_user_id WHERE blocked_by_user_id = {0}"),
        new(["classes.teacher_earnings", "classes.teacher_payouts"], "What a teacher earned and was paid.", "To pay teachers; accounting records.", "Staff who handle payouts", Always,
            NoChange + " Earnings must be paid first."),

        // ---------------------------------------------------------------- money
        new(["commerce.orders", "commerce.refunds"], "Invoices and refunds: who paid, for whom, what and how much.", "Accounting and tax records.", "Staff who handle payments", Always,
            "Invoices still waiting to be paid are cancelled; the rest stays, with staff's notes on it, under the name Deleted user.",
            "UPDATE commerce.orders SET status = 'Cancelled', closed_at = {1} WHERE status = 'AwaitingPayment' AND (payer_id = {0} OR for_user_id = {0})"),
        new(["commerce.payment_submissions"], "M-PESA codes, the phone paid from, amounts, and screenshots payers attach.", "Accounting records, and to settle disputes.", "Staff who handle payments", Always,
            "Nothing: the M-PESA code, phone number and screenshot stay as evidence of the payment."),
        new(["commerce.subscriptions", "commerce.entitlements"], "Plans and what they give access to.", "To give what was paid for.", "Staff who handle payments", Always, "Ended at once, without a refund.",
            "UPDATE commerce.subscriptions SET status = 'Cancelled', changed_at = {1}, changed_by = NULL, reason = 'The account was deleted.' WHERE user_id = {0} AND status IN ('Active', 'Suspended')",
            "UPDATE commerce.entitlements SET revoked_at = {1}, revoked_by = NULL, revoked_reason = 'The account was deleted.' WHERE user_id = {0} AND revoked_at IS NULL"),
        new(["store.carts"], "What is in the basket.", "To shop.", "Nobody", WhileOpen, "Deleted.",
            "DELETE FROM store.carts WHERE user_id = {0}"),
        new(["store.marking_scheme_requests"], "Requests for marking schemes, with the reason given.", "To check who gets answers to exam papers.", "Staff who review them", Always,
            "The reasons given are removed, and requests still open are cancelled.",
            """
            UPDATE store.marking_scheme_requests SET reason = NULL, decline_reason = NULL,
                cancelled_at = CASE WHEN status IN ('UnderReview', 'AwaitingPayment') THEN {1} ELSE cancelled_at END,
                status = CASE WHEN status IN ('UnderReview', 'AwaitingPayment') THEN 'Cancelled' ELSE status END
            WHERE requester_id = {0} OR for_learner_user_id = {0}
            """),
        new(["store.downloads", "content.resource_file_accesses"], "Files opened and downloaded, with IP address.", "To protect paid papers from being shared.", "Staff who look into sharing", Always,
            "The IP address is removed; what was opened, and when, stays.",
            "UPDATE store.downloads SET ip_address = NULL WHERE user_id = {0}",
            "UPDATE content.resource_file_accesses SET ip_address = NULL WHERE user_id = {0}"),
        new(["store.preview_opens"], "Paper previews opened, by account or, for visitors, IP address.", "To show which papers are popular.", "Nobody", Always, "Deleted.",
            "DELETE FROM store.preview_opens WHERE viewer = 'user:' || {0}::text"),

        // ---------------------------------------------------------------- messages and help
        new(["comms.notifications", "comms.notification_preferences", "comms.announcement_recipients"], "Notices and announcements sent to the person, and how they want them.", "To keep people informed.", "Nobody",
            "As set in the nightly clean-up",
            "Deleted. Notices already sent to other people, such as a teacher, may still mention the name until the nightly clean-up removes them.",
            "DELETE FROM comms.notifications WHERE user_id = {0}",
            "DELETE FROM comms.notification_preferences WHERE user_id = {0}",
            "DELETE FROM comms.announcement_recipients WHERE user_id = {0}"),
        new(["support.tickets", "support.ticket_messages"], "Requests for help: what was written on both sides, and files attached.", "To help people.", "Help desk staff", Always,
            "Closed; the subject, every message and every file are removed. That help was asked for, and how fast it came, stays.",
            """
            UPDATE support.ticket_messages SET body = 'Removed because the account was deleted.', attachments = jsonb_build_array()
            WHERE ticket_id IN (SELECT id FROM support.tickets WHERE requester_user_id = {0})
            """,
            """
            UPDATE support.tickets SET subject = 'Removed because the account was deleted', page_path = NULL, rating_comment = NULL, escalation_reason = NULL,
                status = 'Closed', closed_at = coalesce(closed_at, {1})
            WHERE requester_user_id = {0}
            """),
        new(["outbox.messages"], "Work waiting to be done after something happens, such as an email to send.", "So nothing is lost if a server stops.", "Nobody", "As set in the nightly clean-up",
            "Finished work that mentions the account is deleted.",
            "DELETE FROM outbox.messages WHERE processed_at IS NOT NULL AND (position({0}::text in payload::text) > 0 OR position({2} in lower(payload::text)) > 0)"),

        // ---------------------------------------------------------------- work for the platform, and records of it
        new(["audit.entries"], "Who did what and when, with what changed and the IP address.", "To look into mistakes and abuse; proof for the regulator.",
            "Super Admin, Admin; histories also by reviewers and finance staff", Always,
            "Nothing: the trail is never changed, so an earlier name or address can still be read in what changed."),
        new(["content.resources", "content.resource_versions", "content.resource_co_authors", "content.resource_contributions", "content.resource_comments",
                "assessment.assessments", "assessment.assessment_versions", "assessment.questions", "assessment.question_versions"],
            "Lessons, papers and questions, who wrote and reviewed them, and reviewers' comments.", "Teaching material, and who holds the rights to it.", "Authors and reviewers; learners see published work", Always, NoChange),
        new(["admin.report_exports"], "Reports staff asked for.", "To give staff their files.", "The staff member", "The file for 7 days", "The files are deleted.",
            "UPDATE admin.report_exports SET status = 'Expired', file_key = NULL WHERE requested_by = {0} AND file_key IS NOT NULL"),
        new(["academic.curriculum_versions", "admin.feature_flags", "admin.maintenance_mode", "admin.organisation_profile", "admin.system_settings", "classes.earnings_rates", "commerce.fees",
                "comms.announcements", "comms.notice_wordings", "compliance.legal_documents"],
            "Settings, prices, announcements and policies, and which staff member last changed them.", "To know who changed what.", "Staff who manage them", Always, NoChange),
    ];

    /// <summary>Tables that hold nothing about a person.</summary>
    public static readonly IReadOnlyList<string> NotPersonal =
    [
        "academic.curricula", "academic.education_levels", "academic.grade_subjects", "academic.grades", "academic.learning_outcomes", "academic.strands", "academic.sub_strands",
        "academic.subjects", "access.permissions", "access.role_permissions", "access.roles", "commerce.plans", "org.departments", "store.products",
    ];

    /// <summary>The stored files that go with the account. Run before <see cref="Records"/>, which forget their keys.</summary>
    public const string Files = """
        SELECT storage_key AS "Value" FROM people.teacher_documents WHERE teacher_user_id = {0}
        UNION
        SELECT a ->> 'key' FROM support.tickets t JOIN support.ticket_messages m ON m.ticket_id = t.id CROSS JOIN LATERAL jsonb_array_elements(m.attachments) a
        WHERE t.requester_user_id = {0}
        UNION
        SELECT file_key FROM compliance.data_requests WHERE user_id = {0} AND file_key IS NOT NULL
        UNION
        SELECT file_key FROM admin.report_exports WHERE requested_by = {0} AND file_key IS NOT NULL
        """;

    /// <summary>What stands in the way of a deletion, and what staff should know. Each code is explained in <see cref="Explain"/>.</summary>
    public const string Check = """
        SELECT 'staff' AS "Value" WHERE EXISTS (
            SELECT 1 FROM access.user_roles ur JOIN access.roles r ON r.id = ur.role_id WHERE ur.user_id = {0} AND r.kind = 'Staff')
        UNION ALL SELECT 'classes' WHERE EXISTS (
            SELECT 1 FROM booking.bookings WHERE learner_user_id = {0} AND status IN ('Requested', 'Confirmed', 'Scheduled') AND ends_at > {1})
        UNION ALL SELECT 'teaching' WHERE EXISTS (
            SELECT 1 FROM classes.class_sessions WHERE teacher_user_id = {0} AND status = 'Open' AND ends_at > {1})
        UNION ALL SELECT 'payment' WHERE EXISTS (
            SELECT 1 FROM commerce.orders WHERE (payer_id = {0} OR for_user_id = {0}) AND status = 'AwaitingConfirmation')
        UNION ALL SELECT 'earnings' WHERE EXISTS (
            SELECT 1 FROM classes.teacher_earnings WHERE teacher_user_id = {0} AND status IN ('Pending', 'Earned'))
        UNION ALL SELECT 'incident' WHERE EXISTS (
            SELECT 1 FROM classes.incidents i LEFT JOIN booking.bookings b ON b.id = i.booking_id
            WHERE i.status = 'Open' AND (i.teacher_user_id = {0} OR i.raised_by_user_id = {0} OR b.learner_user_id = {0}))
        UNION ALL SELECT 'concern' WHERE EXISTS (
            SELECT 1 FROM safeguarding.concerns WHERE status <> 'Closed' AND subject <> 'Class' AND (raised_by_user_id = {0} OR subject_user_id = {0}))
        UNION ALL SELECT 'guardian' WHERE EXISTS (
            SELECT 1 FROM people.guardian_links g JOIN people.learners l ON l.id = g.learner_id
            WHERE g.guardian_user_id = {0} AND g.status = 'Active' AND l.status = 'Active'
              AND l.date_of_birth > (({1}::timestamptz AT TIME ZONE 'Africa/Nairobi')::date - INTERVAL '18 years')
              AND NOT EXISTS (SELECT 1 FROM people.guardian_links o WHERE o.learner_id = g.learner_id AND o.status = 'Active' AND o.guardian_user_id <> {0}))
        UNION ALL SELECT 'plan' WHERE EXISTS (
            SELECT 1 FROM commerce.subscriptions WHERE user_id = {0} AND status IN ('Active', 'Suspended') AND ends_at > {1})
        UNION ALL SELECT 'standing' WHERE EXISTS (
            SELECT 1 FROM people.teachers WHERE user_id = {0} AND status IN ('Suspended', 'Revoked'))
        """;

    public static (bool Blocks, string Text) Explain(string code) => code switch
    {
        "staff" => (true, "This person is a member of staff: remove their staff roles first."),
        "classes" => (true, "They have live classes still to come: cancel them first."),
        "teaching" => (true, "They are teaching classes still to come: hand them over or cancel them first."),
        "payment" => (true, "A payment of theirs is being checked: confirm or reject it first."),
        "earnings" => (true, "They have earnings that haven't been paid: pay them first."),
        "incident" => (true, "A class concern involving them is still open: settle it first."),
        "concern" => (true, "A safeguarding concern involving them is still open: safeguarding staff must close it first."),
        "guardian" => (true, "They are the only guardian of a learner under 18: link another guardian or delete the learner's account first."),
        "plan" => (false, "They have a plan that hasn't ended. It ends at once, without a refund."),
        "standing" => (false, "This teacher was suspended or revoked. That, and the reason, is kept to protect learners."),
        _ => throw new InvalidOperationException($"No explanation for {code}."),
    };

    /// <summary>The inventory, as committed in <c>docs/specs/data-inventory.md</c>.</summary>
    public static string Inventory()
    {
        var text = new StringBuilder("""
            # Personal data inventory

            > Generated from `PersonalData.cs`. Don't edit it by hand: change the code, then run the contract tests with `UPDATE_SNAPSHOTS=1`.

            What the platform holds about people, why, who can see it, how long it is kept, and what happens to it when an account
            is deleted (P10.4). A test checks that every database table is listed here, so a new table can't be forgotten.

            People can download a copy of their own data from their account, and ask for their account to be deleted. A Super Admin
            or Admin approves a deletion. It can't be undone.

            "As set in the nightly clean-up" means the periods a Super Admin sets in the Staff Console; nothing is cleaned up until
            they turn it on.


            """.ReplaceLineEndings("\n"));
        text.Append("| What | Why | Who else can see it | How long it is kept | When the account is deleted | Tables |\n");
        text.Append("| ---- | --- | ------------------- | ------------------- | --------------------------- | ------ |\n");
        foreach (var r in Records)
        {
            text.Append(CultureInfo.InvariantCulture, $"| {r.Holds} | {r.Why} | {r.SeenBy}. | {r.Kept}. | {r.OnDeletion} | {string.Join(", ", r.Tables.Select(t => $"`{t}`"))} |\n");
        }

        text.Append("\n## Tables without personal data\n\n");
        foreach (var table in NotPersonal)
        {
            text.Append(CultureInfo.InvariantCulture, $"- `{table}`\n");
        }

        return text.ToString();
    }
}
