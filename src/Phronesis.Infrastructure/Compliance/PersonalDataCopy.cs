using System.IO.Compression;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Phronesis.Application.Abstractions;
using Phronesis.Infrastructure.Persistence;

namespace Phronesis.Infrastructure.Compliance;

/// <summary>
/// Writes the copy of someone's data (P10.4): one JSON file per subject, and the files they sent us. Columns are named one
/// by one, so nothing is added to a copy by accident. Left out: anything that would let someone in (password and code
/// hashes), staff's internal notes, and what other people reported about the person.
/// </summary>
internal sealed class PersonalDataCopy(PhronesisDbContext db, IFileStorage files)
{
    /// <summary>File name (without .json) and the rows in it. {0} is the account.</summary>
    internal static readonly IReadOnlyList<(string Name, string Sql)> Sections =
    [
        ("account", "SELECT display_name, email, status, email_verified_at, last_sign_in_at, created_at FROM identity.users WHERE id = {0}"),
        ("roles", "SELECT r.name AS role, ur.assigned_at FROM access.user_roles ur JOIN access.roles r ON r.id = ur.role_id WHERE ur.user_id = {0} ORDER BY ur.assigned_at"),
        ("learner-profile", "SELECT admission_number, date_of_birth, county_code, curriculum, grade, subject_codes, status, created_at FROM people.learners WHERE user_id = {0}"),
        ("guardian-profile", "SELECT phone_number, county_code, created_at FROM people.guardians WHERE user_id = {0}"),
        ("buyer-profile", "SELECT phone_number, county_code, created_at FROM store.buyers WHERE user_id = {0}"),
        ("teacher-profile",
            """
            SELECT date_of_birth, phone_number, county_code, tsc_number, bio, qualifications, competences, years_of_experience, status, standing_reason, standing_changed_at, created_at
            FROM people.teachers WHERE user_id = {0}
            """),
        ("teacher-application",
            """
            SELECT a.status, a.started_at, a.submitted_at, a.submissions, a.interview_at, a.decided_at,
                (SELECT jsonb_agg(jsonb_build_object('type', d.type, 'name', d.original_name, 'uploaded_at', d.uploaded_at, 'status', d.status, 'review_note', d.review_note) ORDER BY d.uploaded_at)
                 FROM people.teacher_documents d WHERE d.application_id = a.id) AS documents
            FROM people.teacher_applications a WHERE a.teacher_user_id = {0} ORDER BY a.started_at
            """),
        ("staff-profile", "SELECT job_title, joined_at FROM org.staff_profiles WHERE user_id = {0}"),
        ("family",
            """
            SELECT CASE WHEN g.guardian_user_id = {0} THEN 'guardian' ELSE 'learner' END AS you_are, o.display_name AS other_person, g.relationship, g.status, g.can_see_progress,
                g.can_see_attendance, g.can_see_payments, g.consent_given_at, g.accepted_at, g.ended_at
            FROM people.guardian_links g LEFT JOIN people.learners l ON l.id = g.learner_id
            LEFT JOIN identity.users o ON o.id = CASE WHEN g.guardian_user_id = {0} THEN l.user_id ELSE g.guardian_user_id END
            WHERE g.guardian_user_id = {0} OR l.user_id = {0} ORDER BY g.invited_at
            """),
        ("agreements", "SELECT kind, version, accepted_at, ip_address, user_agent FROM compliance.agreement_acceptances WHERE user_id = {0} ORDER BY accepted_at"),
        ("data-requests", "SELECT kind, status, reason, requested_at, decided_at, refusal_reason, finished_at FROM compliance.data_requests WHERE user_id = {0} ORDER BY requested_at"),
        ("sign-ins", "SELECT started_at, last_used_at, ended_at, ip_address, user_agent FROM identity.sessions WHERE user_id = {0} ORDER BY started_at"),
        ("security-events", "SELECT occurred_at, type, ip_address, user_agent FROM identity.security_events WHERE user_id = {0} ORDER BY occurred_at"),
        ("things-you-did", "SELECT occurred_at, action, ip_address FROM audit.entries WHERE actor_user_id = {0} ORDER BY occurred_at"),
        ("learning-progress",
            """
            SELECT r.title, p.first_opened_at, p.last_opened_at, p.opens, p.seconds_spent, p.completed_at
            FROM learning.resource_progress p JOIN content.resources r ON r.id = p.resource_id WHERE p.learner_user_id = {0} ORDER BY p.first_opened_at
            """),
        ("bookmarks", "SELECT r.title, b.saved_at FROM learning.bookmarks b JOIN content.resources r ON r.id = b.resource_id WHERE b.learner_user_id = {0} ORDER BY b.saved_at"),
        ("assessments",
            """
            SELECT r.title, a.number AS attempt, a.status, a.started_at, a.submitted_at, a.completed_at, a.score, a.total_marks, a.answers,
                (SELECT jsonb_agg(jsonb_build_object('question_id', x -> 'questionId', 'score', x -> 'score', 'marks', x -> 'marks', 'feedback', x -> 'feedback'))
                 FROM jsonb_array_elements(a.results) x) AS results
            FROM assessment.attempts a JOIN content.resources r ON r.id = a.resource_id WHERE a.learner_user_id = {0} ORDER BY a.started_at
            """),
        ("teachers",
            """
            SELECT u.display_name AS teacher, a.subject_code, a.assigned_at, a.ended_at FROM learning.teacher_assignments a
            JOIN people.learners l ON l.id = a.learner_id JOIN identity.users u ON u.id = a.teacher_user_id WHERE l.user_id = {0} ORDER BY a.assigned_at
            """),
        ("class-bookings",
            """
            SELECT o.title, b.kind, b.status, b.starts_at, b.ends_at, b.requested_at, b.note, b.attendance, b.feedback_rating, b.feedback_comment, b.cancelled_at, b.cancel_reason
            FROM booking.bookings b JOIN classes.offerings o ON o.id = b.offering_id WHERE b.learner_user_id = {0} OR b.booked_by_user_id = {0} ORDER BY b.starts_at
            """),
        ("class-questions", "SELECT asked_at, body FROM classes.questions WHERE asked_by_user_id = {0} ORDER BY asked_at"),
        ("class-answers", "SELECT created_at, body FROM classes.question_answers WHERE author_user_id = {0} ORDER BY created_at"),
        ("concerns-you-raised", "SELECT raised_at, subject AS about, description, status = 'Closed' AS closed, closed_at FROM safeguarding.concerns WHERE raised_by_user_id = {0} ORDER BY raised_at"),
        ("missed-classes-you-reported",
            "SELECT raised_at, description, status, resolved_at FROM classes.incidents WHERE raised_by_user_id = {0} AND kind = 'TeacherNoShow' ORDER BY raised_at"),
        ("restrictions", "SELECT kind, reason, starts_at, ends_at, lifted_at FROM safeguarding.restrictions WHERE user_id = {0} ORDER BY starts_at"),
        ("blocked-teachers",
            "SELECT t.display_name AS teacher, b.blocked_at FROM safeguarding.teacher_blocks b JOIN identity.users t ON t.id = b.teacher_user_id WHERE b.learner_user_id = {0} OR b.blocked_by_user_id = {0} ORDER BY b.blocked_at"),
        ("classes-taught",
            """
            SELECT o.title, s.kind, s.status, s.starts_at, s.ends_at, s.seats_taken, s.notes
            FROM classes.class_sessions s JOIN classes.offerings o ON o.id = s.offering_id WHERE s.teacher_user_id = {0} ORDER BY s.starts_at
            """),
        ("availability", "SELECT weekly, overrides, blocks, min_notice_hours, horizon_days FROM classes.teacher_availability WHERE teacher_user_id = {0}"),
        ("earnings", "SELECT session_starts_at, kind, class_kind, minutes, learners, gross, fee, net, status, note FROM classes.teacher_earnings WHERE teacher_user_id = {0} ORDER BY session_starts_at"),
        ("payouts", "SELECT paid_on, amount, reference, through, lines FROM classes.teacher_payouts WHERE teacher_user_id = {0} ORDER BY paid_on"),
        ("lessons-and-papers-written", "SELECT title, type, status, created_at FROM content.resources WHERE author_user_id = {0} ORDER BY created_at"),
        ("invoices",
            """
            SELECT 'PHX-' || invoice_number AS invoice, status, issued_at, due_at, paid_at, currency, total, amount_paid, amount_refunded,
                (SELECT jsonb_agg(jsonb_build_object('description', i -> 'description', 'quantity', i -> 'quantity', 'unit_price', i -> 'unitPrice')) FROM jsonb_array_elements(items) i) AS items
            FROM commerce.orders WHERE payer_id = {0} OR for_user_id = {0} ORDER BY issued_at
            """),
        ("payments", "SELECT code AS mpesa_code, phone, amount, paid_at, submitted_at, status, confirmed_amount, rejection_reason FROM commerce.payment_submissions WHERE submitted_by = {0} ORDER BY submitted_at"),
        ("refunds", "SELECT r.code AS mpesa_code, r.amount, r.reason, r.refunded_at FROM commerce.refunds r JOIN commerce.orders o ON o.id = r.order_id WHERE o.payer_id = {0} ORDER BY r.refunded_at"),
        ("plans", "SELECT plan_name, status, starts_at, ends_at FROM commerce.subscriptions WHERE user_id = {0} ORDER BY starts_at"),
        ("marking-scheme-requests", "SELECT role, reason, status, requested_at, decided_at, decline_reason FROM store.marking_scheme_requests WHERE requester_id = {0} ORDER BY requested_at"),
        ("paper-downloads", "SELECT r.title, d.mode, d.at, d.ip_address FROM store.downloads d JOIN content.resources r ON r.id = d.paper_id WHERE d.user_id = {0} ORDER BY d.at"),
        ("help-requests",
            """
            SELECT t.number, t.subject, t.category, t.status, t.created_at, t.rating, t.rating_comment,
                (SELECT jsonb_agg(jsonb_build_object('at', m.created_at, 'from', CASE WHEN m.by_staff THEN 'help desk' ELSE 'you' END, 'message', m.body) ORDER BY m.created_at)
                 FROM support.ticket_messages m WHERE m.ticket_id = t.id AND NOT m.is_internal) AS messages
            FROM support.tickets t WHERE t.requester_user_id = {0} ORDER BY t.created_at
            """),
        ("notices", "SELECT created_at, title, message, read_at FROM comms.notifications WHERE user_id = {0} ORDER BY created_at"),
        ("notice-choices", "SELECT topic, mode FROM comms.notification_preferences WHERE user_id = {0} ORDER BY topic"),
    ];

    /// <summary>The files the person sent: folder, name and storage key.</summary>
    private const string Uploads = """
        SELECT 'teacher-documents' AS folder, original_name AS name, storage_key AS key FROM people.teacher_documents WHERE teacher_user_id = {0}
        UNION ALL
        SELECT 'help-requests', a ->> 'fileName', a ->> 'key' FROM support.ticket_messages m CROSS JOIN LATERAL jsonb_array_elements(m.attachments) a WHERE m.author_user_id = {0}
        UNION ALL
        SELECT 'payments', proof_file_name, proof_key FROM commerce.payment_submissions WHERE submitted_by = {0} AND proof_key IS NOT NULL
        """;

    private static readonly JsonSerializerOptions Readable = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public async Task WriteAsync(Guid userId, DateTimeOffset now, Stream output, CancellationToken cancellationToken)
    {
        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true, Encoding.UTF8);
        await AddTextAsync(zip, "README.txt", Readme(now), cancellationToken);
        foreach (var (name, sql) in Sections)
        {
            var rows = await RowsAsync(sql, userId, cancellationToken);
            if (rows.Count > 0)
            {
                await AddTextAsync(zip, $"{name}.json", new JsonArray([.. rows]).ToJsonString(Readable), cancellationToken);
            }
        }

        var number = 0;
        foreach (var upload in await RowsAsync(Uploads, userId, cancellationToken))
        {
            await using var content = await files.OpenReadAsync(upload["key"]!.GetValue<string>(), cancellationToken);
            if (content is not null)
            {
                // Numbered, as two files may share a name.
                var name = $"files/{upload["folder"]!.GetValue<string>()}/{++number:00}-{SafeName(upload["name"]?.GetValue<string>())}";
                // PDFs and pictures are compressed already.
                await using var entry = zip.CreateEntry(name, CompressionLevel.NoCompression).Open();
                await content.CopyToAsync(entry, cancellationToken);
            }
        }
    }

    private async Task<List<JsonNode>> RowsAsync(string sql, Guid userId, CancellationToken cancellationToken)
    {
        var wrapped = $"SELECT to_jsonb(x)::text AS \"Value\" FROM ({sql}) x";
        var rows = await db.Database.SqlQueryRaw<string>(wrapped, userId).ToListAsync(cancellationToken);
        return rows.Select(r => JsonNode.Parse(r)!).ToList();
    }

    private static async Task AddTextAsync(ZipArchive zip, string name, string text, CancellationToken cancellationToken)
    {
        await using var entry = zip.CreateEntry(name).Open();
        await entry.WriteAsync(Encoding.UTF8.GetBytes(text), cancellationToken);
    }

    private static string SafeName(string? name)
    {
        var safe = new string((name ?? "file").Select(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_' or ' ' ? c : '_').ToArray()).Trim(' ', '.');
        return safe.Length == 0 ? "file" : safe;
    }

    private static string Readme(DateTimeOffset now) => $"""
        Your Phronesis data
        ===================

        This is a copy of the information we hold about you, made on {Application.People.KenyaTime.Today(now):d MMMM yyyy}.

        Each .json file covers one subject, such as invoices or class bookings. You can open them with any text
        editor or web browser. Times are in UTC: add three hours for Nairobi time. A subject with nothing in it has
        no file. The files folder holds what you uploaded.

        Left out, to protect you and others:
        - your password and sign-in codes, which we only store in a form that can't be read back;
        - our staff's internal notes;
        - concerns that other people reported.

        Something wrong or missing? Write to our help desk from your account.

        Keep this file safe: it holds personal details.
        """.ReplaceLineEndings("\r\n");
}
