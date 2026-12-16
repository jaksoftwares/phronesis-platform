using Phronesis.Application.Reporting;
using Phronesis.Domain.Reporting;

namespace Phronesis.Infrastructure.Reporting;

/// <summary>A figure to read: the column at the same position of its query.</summary>
internal sealed record FigureSpec(string Key, string Name, ReportUnit Unit, bool Now = false, string? Note = null);

/// <summary>A statement with the figures it returns, in order.</summary>
internal sealed record FiguresQuery(string Sql, IReadOnlyList<FigureSpec> Figures);

/// <summary>A statement returning a key, a name, then one number per column.</summary>
internal sealed record TableQuery(string Key, string Name, string Sql, IReadOnlyList<ReportColumn> Columns);

/// <summary>A CSV column. Counties are stored as codes and written as names.</summary>
internal sealed record RowColumn(string Header, bool IsCounty = false);

internal sealed record RowsQuery(string Sql, IReadOnlyList<RowColumn> Columns);

internal sealed record ReportDefinition(FiguresQuery Figures, TableQuery Periods, IReadOnlyList<TableQuery> Breakdowns, RowsQuery Rows);

/// <summary>
/// The SQL behind the reports (P10.2). Everything here is a constant; values only ever arrive as parameters:
/// @from, @to (the end is not included), @now, @grade, @subject, @plan, @unit (day, week or month) and @limit.
/// </summary>
internal static class ReportQueries
{
    private const string Nairobi = "AT TIME ZONE 'Africa/Nairobi'";

    public static readonly IReadOnlyDictionary<ReportKind, ReportDefinition> All = new Dictionary<ReportKind, ReportDefinition>
    {
        [ReportKind.Learners] = Learners(),
        [ReportKind.Teachers] = Teachers(),
        [ReportKind.Content] = Content(),
        [ReportKind.Assessments] = Assessments(),
        [ReportKind.Classes] = Classes(),
        [ReportKind.Subscriptions] = Subscriptions(),
        [ReportKind.Payments] = Payments(),
    };

    // ---------------------------------------------------------------- pieces

    private static string In(string column) => $"({column} >= @from AND {column} < @to)";

    private static string Bucket(string column) => $"date_trunc(@unit, {column} {Nairobi})::date";

    private static string When(string column) => $"to_char({column} {Nairobi}, 'YYYY-MM-DD HH24:MI')";

    private static string Day(string column) => $"to_char({column} {Nairobi}, 'YYYY-MM-DD')";

    /// <summary>Subjects are kept by code; one code has the same name in every curriculum.</summary>
    private static string SubjectName(string code) => $"COALESCE((SELECT min(sn.name) FROM academic.subjects sn WHERE sn.code = {code}), {code})";

    private static string SubjectNames(string codes) => $"(SELECT string_agg({SubjectName("c.code")}, '; ' ORDER BY c.code) FROM unnest({codes}) AS c(code))";

    private static ReportColumn Count(string key, string name) => new(key, name, ReportUnit.Count);

    private static TableQuery Periods(string sql, params ReportColumn[] columns) => new("periods", "Over time", sql, columns);

    /// <summary>Whether someone is on a learner plan now that money was paid for; a free or gifted plan isn't.</summary>
    internal static string OnPaidPlan(string userId) => $"""
        EXISTS (SELECT 1 FROM commerce.subscriptions s
                JOIN commerce.plans p ON p.id = s.plan_id AND p.audience = 'Learner'
                JOIN commerce.orders o ON o.id = s.order_id AND o.amount_paid > 0
                WHERE s.user_id = {userId} AND s.status = 'Active' AND s.starts_at <= @now AND s.ends_at > @now)
        """;

    // ---------------------------------------------------------------- learners

    private static ReportDefinition Learners()
    {
        // Each moment a learner did something. Opening a resource keeps only its first and last time, so the file log fills in between.
        var l = $"""
            WITH l AS (
                SELECT l.*, (l.status = 'Active' AND u.status = 'Active') AS active,
                       (l.status = 'Active' AND u.status = 'Active' AND {OnPaidPlan("l.user_id")}) AS paying
                FROM people.learners l JOIN identity.users u ON u.id = l.user_id
                WHERE (@grade IS NULL OR l.grade = @grade) AND (@subject IS NULL OR @subject = ANY(l.subject_codes))
            ),
            activity AS (
                SELECT x.user_id, x.at FROM (
                    SELECT a.user_id, a.at FROM content.resource_file_accesses a WHERE {In("a.at")}
                    UNION ALL SELECT p.learner_user_id, p.first_opened_at FROM learning.resource_progress p WHERE {In("p.first_opened_at")}
                    UNION ALL SELECT p.learner_user_id, p.last_opened_at FROM learning.resource_progress p WHERE {In("p.last_opened_at")}
                    UNION ALL SELECT p.learner_user_id, p.completed_at FROM learning.resource_progress p WHERE {In("p.completed_at")}
                    UNION ALL SELECT t.learner_user_id, t.started_at FROM assessment.attempts t WHERE {In("t.started_at")}
                    UNION ALL SELECT b.learner_user_id, b.starts_at FROM booking.bookings b
                        WHERE {In("b.starts_at")} AND b.attendance IN ('Present', 'Late') AND NOT b.teacher_no_show
                ) x JOIN l ON l.user_id = x.user_id
            )
            """;
        const string Learning = "Opened a resource, started an assessment or attended a class";
        const string Paying = "Active learners on a plan that was paid for";
        return new(
            new($"""
                {l}
                SELECT count(*) FILTER (WHERE active), count(*) FILTER (WHERE paying), count(*) FILTER (WHERE {In("created_at")}),
                       (SELECT count(DISTINCT user_id) FROM activity), count(*) FILTER (WHERE status = 'Withdrawn')
                FROM l
                """,
                [
                    new("active", "Active learners", ReportUnit.Count, Now: true),
                    new("paying", "Active paying learners", ReportUnit.Count, Now: true, Note: Paying),
                    new("joined", "Joined", ReportUnit.Count),
                    new("learning", "Learning", ReportUnit.Count, Note: Learning),
                    new("withdrawn", "Withdrawn", ReportUnit.Count, Now: true),
                ]),
            Periods($"""
                {l}
                SELECT to_char(d, 'YYYY-MM-DD'), NULL, sum(joined), sum(learning) FROM (
                    SELECT {Bucket("created_at")} AS d, count(*) AS joined, 0 AS learning FROM l WHERE {In("created_at")} GROUP BY 1
                    UNION ALL SELECT {Bucket("at")}, 0, count(DISTINCT user_id) FROM activity GROUP BY 1
                ) x GROUP BY d ORDER BY d
                """, Count("joined", "Joined"), Count("learning", "Learning")),
            [
                new("grades", "By grade", $"""
                    {l}
                    SELECT grade::text, 'Grade ' || grade, count(*) FILTER (WHERE active), count(*) FILTER (WHERE paying), count(*) FILTER (WHERE {In("created_at")})
                    FROM l GROUP BY l.grade ORDER BY l.grade
                    """, [Count("active", "Active"), Count("paying", "Paying"), Count("joined", "Joined")]),
                new("subjects", "By subject", $"""
                    {l}
                    SELECT c.code, {SubjectName("c.code")}, count(*) FILTER (WHERE active), count(*) FILTER (WHERE paying)
                    FROM l, unnest(l.subject_codes) AS c(code) WHERE @subject IS NULL OR c.code = @subject
                    GROUP BY c.code ORDER BY 3 DESC, 2
                    """, [Count("active", "Active"), Count("paying", "Paying")]),
            ],
            // No names or contact details: learners are children, and the admission number finds the account when it is needed.
            new($"""
                {l},
                days AS (SELECT user_id, count(DISTINCT (at {Nairobi})::date) AS n FROM activity GROUP BY user_id)
                SELECT l.admission_number, l.grade::text, l.county_code::text, CASE WHEN l.status = 'Active' AND NOT l.active THEN 'Account closed' ELSE l.status END,
                       {Day("l.created_at")}, CASE WHEN l.paying THEN 'Yes' ELSE 'No' END, {SubjectNames("l.subject_codes")},
                       COALESCE(days.n, 0)::text,
                       (SELECT count(*) FROM learning.resource_progress p WHERE p.learner_user_id = l.user_id AND {In("p.completed_at")})::text,
                       (SELECT count(*) FROM assessment.attempts t WHERE t.learner_user_id = l.user_id AND {In("t.submitted_at")})::text,
                       (SELECT count(*) FROM booking.bookings b WHERE b.learner_user_id = l.user_id AND {In("b.starts_at")}
                           AND b.attendance IN ('Present', 'Late') AND NOT b.teacher_no_show)::text
                FROM l LEFT JOIN days ON days.user_id = l.user_id WHERE l.created_at < @to ORDER BY l.admission_number LIMIT @limit
                """,
                [
                    new("Admission number"), new("Grade"), new("County", IsCounty: true), new("Status"), new("Joined"), new("On a paid plan now"), new("Subjects"),
                    new("Days active in the period"), new("Resources finished"), new("Assessments submitted"), new("Classes attended"),
                ]));
    }

    // ---------------------------------------------------------------- teachers

    private static ReportDefinition Teachers()
    {
        const string T = """
            WITH t AS (
                SELECT t.*, u.display_name, CASE WHEN u.status = 'Active' THEN t.status ELSE 'Account closed' END AS standing
                FROM people.teachers t JOIN identity.users u ON u.id = t.user_id
                WHERE (@grade IS NULL AND @subject IS NULL) OR EXISTS (
                    SELECT 1 FROM jsonb_array_elements(COALESCE(t.competences, '[]'::jsonb)) c
                    WHERE (@grade IS NULL OR (c->>'Grade')::int = @grade) AND (@subject IS NULL OR c->>'SubjectCode' = @subject))
            ),
            a AS (SELECT a.* FROM people.teacher_applications a JOIN t ON t.user_id = a.teacher_user_id)
            """;
        const string Competences = "SELECT c->>'SubjectCode' AS code, (c->>'Grade')::int AS grade FROM jsonb_array_elements(COALESCE(t.competences, '[]'::jsonb)) c";
        const string Taught = """
            SELECT b.teacher_user_id FROM booking.bookings b
            WHERE b.starts_at >= @from AND b.starts_at < @to AND b.attendance IN ('Present', 'Late', 'Absent') AND NOT b.teacher_no_show
            """;
        return new(
            new($"""
                {T}
                SELECT (SELECT count(*) FROM t WHERE standing = 'Active'), (SELECT count(*) FROM t WHERE standing IN ('Verified', 'Onboarding')),
                       (SELECT count(*) FROM a WHERE status IN ('Submitted', 'UnderReview', 'InterviewScheduled')),
                       (SELECT count(*) FROM a WHERE {In("submitted_at")}),
                       (SELECT count(*) FROM a WHERE status = 'Approved' AND {In("decided_at")}),
                       (SELECT count(*) FROM a WHERE status = 'Rejected' AND {In("decided_at")}),
                       (SELECT percentile_cont(0.5) WITHIN GROUP (ORDER BY extract(epoch FROM decided_at - submitted_at) / 86400.0)
                          FROM a WHERE status IN ('Approved', 'Rejected') AND {In("decided_at")}),
                       (SELECT count(DISTINCT x.teacher_user_id) FROM ({Taught}) x JOIN t ON t.user_id = x.teacher_user_id)
                """,
                [
                    new("active", "Active teachers", ReportUnit.Count, Now: true),
                    new("onboarding", "Approved, not yet active", ReportUnit.Count, Now: true),
                    new("waiting", "Applications to review", ReportUnit.Count, Now: true),
                    new("applied", "Applications sent", ReportUnit.Count, Note: "Counted on the day they were last sent in"),
                    new("approved", "Approved", ReportUnit.Count),
                    new("rejected", "Turned down", ReportUnit.Count),
                    new("decisionDays", "Days to a decision", ReportUnit.Days, Note: "The middle value, from when the application was last sent in"),
                    new("taught", "Taught a class", ReportUnit.Count),
                ]),
            Periods($"""
                {T}
                SELECT to_char(d, 'YYYY-MM-DD'), NULL, sum(applied), sum(approved) FROM (
                    SELECT {Bucket("submitted_at")} AS d, count(*) AS applied, 0 AS approved FROM a WHERE {In("submitted_at")} GROUP BY 1
                    UNION ALL SELECT {Bucket("decided_at")}, 0, count(*) FROM a WHERE status = 'Approved' AND {In("decided_at")} GROUP BY 1
                ) x GROUP BY d ORDER BY d
                """, Count("applied", "Applications sent"), Count("approved", "Approved")),
            [
                new("statuses", "By standing", $"{T} SELECT standing, standing, count(*) FROM t GROUP BY standing ORDER BY 3 DESC, 1", [Count("teachers", "Teachers")]),
                new("subjects", "Active teachers by subject", $"""
                    {T}
                    SELECT k.code, {SubjectName("k.code")}, count(DISTINCT t.user_id)
                    FROM t CROSS JOIN LATERAL ({Competences}) k
                    WHERE standing = 'Active' AND (@subject IS NULL OR k.code = @subject) AND (@grade IS NULL OR k.grade = @grade)
                    GROUP BY k.code ORDER BY 3 DESC, 2
                    """, [Count("teachers", "Active teachers")]),
                new("grades", "Active teachers by grade", $"""
                    {T}
                    SELECT k.grade::text, 'Grade ' || k.grade, count(DISTINCT t.user_id)
                    FROM t CROSS JOIN LATERAL ({Competences}) k
                    WHERE standing = 'Active' AND (@subject IS NULL OR k.code = @subject) AND (@grade IS NULL OR k.grade = @grade)
                    GROUP BY k.grade ORDER BY k.grade
                    """, [Count("teachers", "Active teachers")]),
            ],
            new($"""
                {T},
                approved AS (SELECT teacher_user_id, max(decided_at) AS at FROM a WHERE status = 'Approved' GROUP BY teacher_user_id)
                SELECT t.display_name, t.standing, t.county_code::text, {Day("t.created_at")},
                       {Day("approved.at")},
                       (SELECT count(DISTINCT b.session_id) FROM booking.bookings b WHERE b.teacher_user_id = t.user_id AND {In("b.starts_at")}
                           AND b.attendance IN ('Present', 'Late', 'Absent') AND NOT b.teacher_no_show)::text,
                       (SELECT count(DISTINCT b.session_id) FROM booking.bookings b WHERE b.teacher_user_id = t.user_id AND {In("b.starts_at")} AND b.teacher_no_show)::text,
                       (SELECT round(avg(b.feedback_rating), 1) FROM booking.bookings b WHERE b.teacher_user_id = t.user_id AND {In("b.starts_at")}
                           AND NOT b.teacher_no_show)::text,
                       (SELECT count(*) FROM content.resources r WHERE r.author_user_id = t.user_id AND r.published_version IS NOT NULL AND r.status <> 'Archived')::text
                FROM t LEFT JOIN approved ON approved.teacher_user_id = t.user_id WHERE t.created_at < @to ORDER BY t.display_name, t.id LIMIT @limit
                """,
                [
                    new("Teacher"), new("Standing"), new("County", IsCounty: true), new("Joined"), new("Approved"), new("Classes held"), new("Classes missed"),
                    new("Average rating"), new("Resources published now"),
                ]));
    }

    // ---------------------------------------------------------------- content

    private static ReportDefinition Content()
    {
        // "first" is when a resource first went live; later versions of it are updates.
        const string R = """
            WITH r AS (
                SELECT r.id, r.number, r.status, r.access, r.author_user_id, COALESCE(v.type, r.type) AS type, COALESCE(v.title, r.title) AS title,
                       COALESCE(v.grades, r.grades) AS grades, COALESCE(v.subject_codes, r.subject_codes) AS subject_codes,
                       v.number AS version, v.published_at, (v.number IS NOT NULL AND r.status <> 'Archived') AS live,
                       (SELECT min(f.published_at) FROM content.resource_versions f WHERE f.resource_id = r.id) AS first_published
                FROM content.resources r
                LEFT JOIN content.resource_versions v ON v.resource_id = r.id AND v.number = r.published_version
                WHERE (@grade IS NULL OR @grade = ANY(COALESCE(v.grades, r.grades))) AND (@subject IS NULL OR @subject = ANY(COALESCE(v.subject_codes, r.subject_codes)))
            )
            """;
        var updates = $"""
            SELECT v.published_at FROM content.resource_versions v JOIN r ON r.id = v.resource_id
            WHERE {In("v.published_at")} AND v.published_at > r.first_published
            """;
        var views = $"SELECT a.resource_id, a.user_id, a.at FROM content.resource_file_accesses a JOIN r ON r.id = a.resource_id WHERE {In("a.at")} AND a.mode = 'View'";
        // Added up once per resource and joined, so a year of openings is read once.
        var opened = $"SELECT resource_id, count(*) AS n, count(DISTINCT user_id) AS people FROM ({views}) w GROUP BY resource_id";
        ReportColumn[] columns = [Count("live", "Live"), Count("published", "Published"), Count("opens", "Files opened")];
        var tallies = $"""
            count(*) FILTER (WHERE live), count(*) FILTER (WHERE {In("first_published")}),
            COALESCE(sum(opened.n), 0)
            """;
        return new(
            new($"""
                {R}
                SELECT count(*) FILTER (WHERE live), count(*) FILTER (WHERE {In("first_published")}), (SELECT count(*) FROM ({updates}) x),
                       count(*) FILTER (WHERE status IN ('Submitted', 'InReview')), (SELECT count(*) FROM ({views}) x)
                FROM r
                """,
                [
                    new("live", "Live resources", ReportUnit.Count, Now: true),
                    new("published", "Published", ReportUnit.Count, Note: "Resources that went live for the first time"),
                    new("updated", "Updated", ReportUnit.Count, Note: "New versions of resources already live"),
                    new("waiting", "Waiting for review", ReportUnit.Count, Now: true),
                    new("opens", "Files opened", ReportUnit.Count, Note: "Files opened to read; videos aren't counted"),
                ]),
            Periods($"""
                {R}
                SELECT to_char(d, 'YYYY-MM-DD'), NULL, sum(published), sum(updated), sum(opens) FROM (
                    SELECT {Bucket("first_published")} AS d, count(*) AS published, 0 AS updated, 0 AS opens FROM r WHERE {In("first_published")} GROUP BY 1
                    UNION ALL SELECT {Bucket("published_at")}, 0, count(*), 0 FROM ({updates}) x GROUP BY 1
                    UNION ALL SELECT {Bucket("at")}, 0, 0, count(*) FROM ({views}) x GROUP BY 1
                ) x GROUP BY d ORDER BY d
                """, Count("published", "Published"), Count("updated", "Updated"), Count("opens", "Files opened")),
            [
                new("types", "By type", $"{R}, opened AS ({opened}) SELECT type, type, {tallies} FROM r LEFT JOIN opened ON opened.resource_id = r.id GROUP BY type ORDER BY 3 DESC, 1", columns),
                new("subjects", "By subject", $"""
                    {R}, opened AS ({opened})
                    SELECT c.code, {SubjectName("c.code")}, {tallies} FROM r LEFT JOIN opened ON opened.resource_id = r.id CROSS JOIN unnest(r.subject_codes) AS c(code)
                    WHERE @subject IS NULL OR c.code = @subject GROUP BY c.code ORDER BY 3 DESC, 2
                    """, columns),
                new("grades", "By grade", $"""
                    {R}, opened AS ({opened})
                    SELECT g.n::text, 'Grade ' || g.n, {tallies} FROM r LEFT JOIN opened ON opened.resource_id = r.id CROSS JOIN unnest(r.grades) AS g(n)
                    WHERE @grade IS NULL OR g.n = @grade GROUP BY g.n ORDER BY g.n
                    """, columns),
            ],
            new($"""
                {R}, opened AS ({opened}),
                finished AS (SELECT p.resource_id, count(*) AS n FROM learning.resource_progress p WHERE {In("p.completed_at")} GROUP BY p.resource_id)
                SELECT 'R' || lpad(r.number::text, 6, '0'), r.title, r.type, array_to_string(r.grades, '; '), {SubjectNames("r.subject_codes")}, u.display_name,
                       r.status, r.access, r.version::text, {Day("r.first_published")}, {Day("r.published_at")},
                       COALESCE(opened.n, 0)::text, COALESCE(opened.people, 0)::text, COALESCE(finished.n, 0)::text
                FROM r JOIN identity.users u ON u.id = r.author_user_id
                LEFT JOIN opened ON opened.resource_id = r.id LEFT JOIN finished ON finished.resource_id = r.id
                WHERE r.first_published < @to ORDER BY r.number LIMIT @limit
                """,
                [
                    new("Reference"), new("Title"), new("Type"), new("Grades"), new("Subjects"), new("Lead author"), new("Status"), new("Access"), new("Live version"),
                    new("First published"), new("Live version published"), new("Files opened"), new("People who opened it"), new("Learners who finished it"),
                ]));
    }

    // ---------------------------------------------------------------- assessments

    private static ReportDefinition Assessments()
    {
        var a = $"""
            WITH a AS (
                SELECT t.id, t.learner_user_id, t.assessment_id, t.status, t.started_at, t.submitted_at, t.completed_at,
                       CASE WHEN t.total_marks > 0 THEN 100.0 * t.score / t.total_marks END AS percent,
                       x.kind, r.number, COALESCE(v.title, r.title) AS title, COALESCE(v.grades, r.grades) AS grades,
                       COALESCE(v.subject_codes, r.subject_codes) AS subject_codes
                FROM assessment.attempts t
                JOIN assessment.assessments x ON x.id = t.assessment_id
                JOIN content.resources r ON r.id = t.resource_id
                LEFT JOIN content.resource_versions v ON v.resource_id = r.id AND v.number = r.published_version
                WHERE (@grade IS NULL OR @grade = ANY(COALESCE(v.grades, r.grades))) AND (@subject IS NULL OR @subject = ANY(COALESCE(v.subject_codes, r.subject_codes)))
                  AND ({In("t.started_at")} OR {In("t.submitted_at")} OR {In("t.completed_at")} OR t.status = 'AwaitingGrading')
            )
            """;
        var tallies = $"""
            count(*) FILTER (WHERE {In("started_at")}), count(*) FILTER (WHERE {In("submitted_at")}),
            count(*) FILTER (WHERE status = 'Completed' AND {In("completed_at")}), round(avg(percent) FILTER (WHERE status = 'Completed' AND {In("completed_at")}), 1)
            """;
        ReportColumn[] columns =
            [Count("started", "Started"), Count("submitted", "Submitted"), Count("marked", "Marked"), new("average", "Average result", ReportUnit.Percent)];
        return new(
            new($"""
                {a}
                SELECT {tallies}, count(DISTINCT learner_user_id) FILTER (WHERE {In("submitted_at")}), count(*) FILTER (WHERE status = 'AwaitingGrading') FROM a
                """,
                [
                    new("started", "Started", ReportUnit.Count),
                    new("submitted", "Submitted", ReportUnit.Count),
                    new("marked", "Marked", ReportUnit.Count),
                    new("average", "Average result", ReportUnit.Percent, Note: "Of attempts fully marked in the period"),
                    new("learners", "Learners who submitted", ReportUnit.Count),
                    new("waiting", "Waiting to be marked", ReportUnit.Count, Now: true),
                ]),
            Periods($"""
                {a}
                SELECT to_char(d, 'YYYY-MM-DD'), NULL, sum(started), sum(submitted), sum(marked), round(sum(percents) / NULLIF(sum(results), 0), 1) FROM (
                    SELECT {Bucket("started_at")} AS d, count(*) AS started, 0 AS submitted, 0 AS marked, 0::numeric AS percents, 0 AS results FROM a WHERE {In("started_at")} GROUP BY 1
                    UNION ALL SELECT {Bucket("submitted_at")}, 0, count(*), 0, 0, 0 FROM a WHERE {In("submitted_at")} GROUP BY 1
                    UNION ALL SELECT {Bucket("completed_at")}, 0, 0, count(*), COALESCE(sum(percent), 0), count(percent)
                        FROM a WHERE status = 'Completed' AND {In("completed_at")} GROUP BY 1
                ) x GROUP BY d ORDER BY d
                """, columns),
            [
                new("kinds", "By kind", $"{a} SELECT kind, kind, {tallies} FROM a GROUP BY kind ORDER BY 4 DESC, 1", columns),
                new("subjects", "By subject", $"""
                    {a}
                    SELECT c.code, {SubjectName("c.code")}, {tallies} FROM a, unnest(a.subject_codes) AS c(code)
                    WHERE @subject IS NULL OR c.code = @subject GROUP BY c.code ORDER BY 4 DESC, 2
                    """, columns),
                new("grades", "By grade", $"""
                    {a}
                    SELECT g.n::text, 'Grade ' || g.n, {tallies} FROM a, unnest(a.grades) AS g(n)
                    WHERE @grade IS NULL OR g.n = @grade GROUP BY g.n ORDER BY g.n
                    """, columns),
                new("assessments", "Most submitted", $"""
                    {a}
                    SELECT 'R' || lpad(number::text, 6, '0'), title, {tallies} FROM a GROUP BY number, title
                    HAVING count(*) FILTER (WHERE {In("submitted_at")}) > 0 ORDER BY 4 DESC, 1 LIMIT 20
                    """, columns),
            ],
            // One row per assessment: no learner's result is in the file.
            new($"""
                {a}
                SELECT 'R' || lpad(number::text, 6, '0'), title, kind, array_to_string(grades, '; '), {SubjectNames("subject_codes")},
                       count(*) FILTER (WHERE {In("started_at")})::text, count(*) FILTER (WHERE {In("submitted_at")})::text,
                       count(DISTINCT learner_user_id) FILTER (WHERE {In("submitted_at")})::text,
                       count(*) FILTER (WHERE status = 'Completed' AND {In("completed_at")})::text,
                       round(avg(percent) FILTER (WHERE status = 'Completed' AND {In("completed_at")}), 1)::text,
                       count(*) FILTER (WHERE status = 'AwaitingGrading')::text
                FROM a GROUP BY number, title, kind, grades, subject_codes ORDER BY number LIMIT @limit
                """,
                [
                    new("Reference"), new("Title"), new("Kind"), new("Grades"), new("Subjects"), new("Started"), new("Submitted"), new("Learners who submitted"),
                    new("Marked"), new("Average result (%)"), new("Waiting to be marked now"),
                ]));
    }

    // ---------------------------------------------------------------- classes

    private static ReportDefinition Classes()
    {
        // A class was held when the teacher marked someone, and staff didn't find that the teacher never held it.
        var s = $"""
            WITH s AS (
                SELECT c.id, c.starts_at, c.ends_at, c.kind, c.teacher_user_id, o.title, o.grade, o.subject_code, b.*,
                       CASE WHEN b.missed THEN 'Missed by teacher'
                            WHEN c.status = 'Cancelled' THEN 'Cancelled'
                            WHEN b.present + b.late + b.absent > 0 THEN 'Held'
                            WHEN c.ends_at > @now THEN 'Upcoming'
                            WHEN b.excused > 0 THEN 'All excused'
                            WHEN b.places > 0 THEN 'Not marked'
                            ELSE 'Nobody booked' END AS outcome
                FROM classes.class_sessions c
                JOIN classes.offerings o ON o.id = c.offering_id
                CROSS JOIN LATERAL (
                    SELECT count(*) FILTER (WHERE b.status NOT IN ('Requested', 'Cancelled')) AS places,
                           count(*) FILTER (WHERE b.attendance = 'Present' AND NOT b.teacher_no_show) AS present,
                           count(*) FILTER (WHERE b.attendance = 'Late' AND NOT b.teacher_no_show) AS late,
                           count(*) FILTER (WHERE b.attendance = 'Absent' AND NOT b.teacher_no_show) AS absent,
                           count(*) FILTER (WHERE b.attendance = 'Excused' AND NOT b.teacher_no_show) AS excused,
                           COALESCE(bool_or(b.teacher_no_show), FALSE) AS missed,
                           COALESCE(sum(b.feedback_rating) FILTER (WHERE NOT b.teacher_no_show), 0) AS rating_sum,
                           count(b.feedback_rating) FILTER (WHERE NOT b.teacher_no_show) AS ratings
                    FROM booking.bookings b WHERE b.session_id = c.id
                ) b
                WHERE {In("c.starts_at")} AND (@grade IS NULL OR o.grade = @grade) AND (@subject IS NULL OR o.subject_code = @subject)
            )
            """;
        const string Attendance = "round(100.0 * sum(present + late) / NULLIF(sum(present + late + absent), 0), 1)";
        const string Tallies = $"""
            count(*) FILTER (WHERE outcome = 'Held'), count(*) FILTER (WHERE outcome = 'Cancelled'), COALESCE(sum(present + late), 0), {Attendance},
            round(sum(rating_sum) / NULLIF(sum(ratings), 0), 1)
            """;
        ReportColumn[] columns =
        [
            Count("held", "Held"), Count("cancelled", "Cancelled"), Count("attended", "Learners who came"), new("attendance", "Attendance", ReportUnit.Percent),
            new("rating", "Rating", ReportUnit.Rating),
        ];
        return new(
            new($"""
                {s}
                SELECT {Tallies}, count(*) FILTER (WHERE outcome = 'Missed by teacher'), count(*) FILTER (WHERE outcome = 'Not marked'),
                       (SELECT count(*) FROM classes.class_sessions c JOIN classes.offerings o ON o.id = c.offering_id
                         WHERE c.status = 'Open' AND c.starts_at > @now AND c.seats_taken > 0
                           AND (@grade IS NULL OR o.grade = @grade) AND (@subject IS NULL OR o.subject_code = @subject))
                FROM s
                """,
                [
                    new("held", "Classes held", ReportUnit.Count, Note: "Classes whose attendance the teacher has marked"),
                    new("cancelled", "Cancelled", ReportUnit.Count),
                    new("attended", "Learners who came", ReportUnit.Count, Note: "Places attended: a learner in two classes counts twice"),
                    new("attendance", "Attendance", ReportUnit.Percent, Note: "Present or late, out of all marked; excused learners aren't counted"),
                    new("rating", "Average rating", ReportUnit.Rating),
                    new("missed", "Missed by the teacher", ReportUnit.Count, Note: "Reported and upheld by staff"),
                    new("unmarked", "Attendance not marked", ReportUnit.Count, Note: "Over, with learners booked, but nobody marked yet"),
                    new("upcoming", "Coming up", ReportUnit.Count, Now: true, Note: "With at least one learner booked"),
                ]),
            Periods($"{s} SELECT to_char({Bucket("starts_at")}, 'YYYY-MM-DD'), NULL, {Tallies} FROM s GROUP BY {Bucket("starts_at")} ORDER BY 1", columns),
            [
                new("kinds", "By kind", $"{s} SELECT kind, CASE s.kind WHEN 'OneToOne' THEN 'One-to-one' ELSE s.kind END, {Tallies} FROM s GROUP BY s.kind ORDER BY s.kind", columns),
                new("subjects", "By subject", $"{s} SELECT subject_code, {SubjectName("subject_code")}, {Tallies} FROM s GROUP BY subject_code ORDER BY 3 DESC, 2", columns),
                new("grades", "By grade", $"{s} SELECT grade::text, 'Grade ' || grade, {Tallies} FROM s GROUP BY s.grade ORDER BY s.grade", columns),
                new("outcomes", "By outcome", $"{s} SELECT outcome, outcome, count(*) FROM s GROUP BY outcome ORDER BY 3 DESC, 1", [Count("classes", "Classes")]),
            ],
            new($"""
                {s}
                SELECT {When("s.starts_at")}, s.title, CASE s.kind WHEN 'OneToOne' THEN 'One-to-one' ELSE s.kind END, s.grade::text, {SubjectName("s.subject_code")},
                       u.display_name, (extract(epoch FROM s.ends_at - s.starts_at) / 60)::int::text, s.outcome, s.places::text, s.present::text, s.late::text,
                       s.absent::text, s.excused::text, round(s.rating_sum::numeric / NULLIF(s.ratings, 0), 1)::text
                FROM s JOIN identity.users u ON u.id = s.teacher_user_id ORDER BY s.starts_at, s.id LIMIT @limit
                """,
                [
                    new("Starts (EAT)"), new("Class"), new("Kind"), new("Grade"), new("Subject"), new("Teacher"), new("Minutes"), new("Outcome"), new("Places booked"),
                    new("Present"), new("Late"), new("Absent"), new("Excused"), new("Average rating"),
                ]));
    }

    // ---------------------------------------------------------------- subscriptions

    private static ReportDefinition Subscriptions()
    {
        const string S = """
            WITH s AS (
                SELECT s.*, p.audience, (s.status = 'Active' AND s.starts_at <= @now AND s.ends_at > @now) AS active,
                       (s.status <> 'Cancelled' AND s.ends_at <= @now) AS ran_out
                FROM commerce.subscriptions s JOIN commerce.plans p ON p.id = s.plan_id
                WHERE @plan IS NULL OR s.plan_code = @plan
            )
            """;
        var started = $"{In("starts_at")} AND starts_at <= @now";
        var ended = $"ran_out AND {In("ends_at")}";
        var cancelled = $"status = 'Cancelled' AND {In("changed_at")}";
        var tallies = $"count(*) FILTER (WHERE {started}), count(*) FILTER (WHERE {ended}), count(*) FILTER (WHERE {cancelled})";
        ReportColumn[] columns = [Count("started", "Started"), Count("ended", "Ran out"), Count("cancelled", "Cancelled")];
        return new(
            new($"""
                {S}
                SELECT count(*) FILTER (WHERE active), count(DISTINCT user_id) FILTER (WHERE active AND audience = 'Learner'),
                       count(DISTINCT user_id) FILTER (WHERE active AND audience = 'Teacher'), {tallies},
                       count(*) FILTER (WHERE active AND ends_at <= @now + interval '14 days'), count(*) FILTER (WHERE status = 'Suspended' AND ends_at > @now)
                FROM s
                """,
                [
                    new("active", "Active subscriptions", ReportUnit.Count, Now: true),
                    new("learners", "Learners on a plan", ReportUnit.Count, Now: true),
                    new("teachers", "Teachers on a plan", ReportUnit.Count, Now: true),
                    new("started", "Started", ReportUnit.Count, Note: "Renewals start a new subscription, so they count here"),
                    new("ended", "Ran out", ReportUnit.Count),
                    new("cancelled", "Cancelled", ReportUnit.Count),
                    new("endingSoon", "Ending in 14 days", ReportUnit.Count, Now: true),
                    new("suspended", "Suspended", ReportUnit.Count, Now: true),
                ]),
            Periods($"""
                {S}
                SELECT to_char(d, 'YYYY-MM-DD'), NULL, sum(started), sum(ended), sum(cancelled) FROM (
                    SELECT {Bucket("starts_at")} AS d, count(*) AS started, 0 AS ended, 0 AS cancelled FROM s WHERE {started} GROUP BY 1
                    UNION ALL SELECT {Bucket("ends_at")}, 0, count(*), 0 FROM s WHERE {ended} GROUP BY 1
                    UNION ALL SELECT {Bucket("changed_at")}, 0, 0, count(*) FROM s WHERE {cancelled} GROUP BY 1
                ) x GROUP BY d ORDER BY d
                """, columns),
            [
                new("plans", "By plan", $"""
                    {S}
                    SELECT plan_code, (array_agg(plan_name ORDER BY starts_at DESC))[1], count(*) FILTER (WHERE active), {tallies} FROM s GROUP BY plan_code ORDER BY 3 DESC, 2
                    """, [Count("active", "Active now"), .. columns]),
                new("audiences", "By who it is for", $"{S} SELECT audience, audience || 's', count(*) FILTER (WHERE active), {tallies} FROM s GROUP BY audience ORDER BY audience",
                    [Count("active", "Active now"), .. columns]),
            ],
            new($"""
                {S}
                SELECT s.plan_name, s.plan_code, s.audience, 'PHX-' || o.invoice_number, {Day("s.starts_at")}, {Day("s.ends_at")},
                       CASE WHEN s.ran_out THEN 'Ended' WHEN s.status = 'Active' AND s.starts_at > @now THEN 'Not started' ELSE s.status END, s.reason
                FROM s JOIN commerce.orders o ON o.id = s.order_id
                WHERE s.starts_at < @to AND s.ends_at >= @from ORDER BY s.starts_at, s.id LIMIT @limit
                """,
                [new("Plan"), new("Plan code"), new("For"), new("Invoice"), new("Starts"), new("Ends"), new("Status"), new("Reason")]));
    }

    // ---------------------------------------------------------------- payments

    private static ReportDefinition Payments()
    {
        // Money counts on the day it moved on M-PESA, so a month matches its Paybill statement. An order sells one kind of thing.
        var m = $"""
            WITH m AS (
                SELECT p.paid_at AS at, p.code, 'Payment' AS type, COALESCE(p.confirmed_amount, p.amount) AS received, 0::numeric AS refunded, p.order_id
                FROM commerce.payment_submissions p WHERE p.status = 'Confirmed' AND {In("p.paid_at")}
                UNION ALL
                SELECT r.refunded_at, r.code, 'Refund', 0, r.amount, r.order_id FROM commerce.refunds r WHERE {In("r.refunded_at")}
            ),
            x AS (
                SELECT m.*, o.invoice_number, o.items,
                       CASE (o.items->0->>'type')::int WHEN 0 THEN 'Plans' WHEN 1 THEN 'Fees' WHEN 2 THEN 'Exam papers' ELSE 'Marking schemes' END AS sold
                FROM m JOIN commerce.orders o ON o.id = m.order_id
            )
            """;
        const string Tallies = "COALESCE(sum(received), 0), COALESCE(sum(refunded), 0), COALESCE(sum(received - refunded), 0), count(*) FILTER (WHERE type = 'Payment')";
        ReportColumn[] columns =
        [
            new("received", "Received", ReportUnit.Money), new("refunded", "Refunded", ReportUnit.Money), new("net", "Revenue", ReportUnit.Money),
            Count("payments", "Payments"),
        ];
        return new(
            new($"""
                {m}
                SELECT {Tallies},
                       (SELECT count(*) FROM commerce.payment_submissions WHERE status = 'Submitted'),
                       (SELECT count(*) FROM commerce.orders WHERE {In("issued_at")}),
                       (SELECT COALESCE(sum(total - amount_paid), 0) FROM commerce.orders
                         WHERE status IN ('AwaitingPayment', 'AwaitingConfirmation') AND (status = 'AwaitingConfirmation' OR due_at > @now))
                FROM x
                """,
                [
                    new("received", "Received", ReportUnit.Money, Note: "Confirmed payments, on the day they were paid on M-PESA"),
                    new("refunded", "Refunded", ReportUnit.Money, Note: "On the day the money was sent back"),
                    new("net", "Revenue", ReportUnit.Money, Note: "Received less refunded"),
                    new("payments", "Payments", ReportUnit.Count),
                    new("waiting", "Payments to check", ReportUnit.Count, Now: true),
                    new("invoices", "Invoices issued", ReportUnit.Count),
                    new("unpaid", "Still to be paid", ReportUnit.Money, Now: true, Note: "On invoices that are still open"),
                ]),
            Periods($"{m} SELECT to_char({Bucket("at")}, 'YYYY-MM-DD'), NULL, {Tallies} FROM x GROUP BY {Bucket("at")} ORDER BY 1", columns),
            [
                new("sold", "By what was sold", $"{m} SELECT sold, sold, {Tallies} FROM x GROUP BY sold ORDER BY 5 DESC, 1", columns),
                new("plans", "By plan", $"""
                    {m}
                    SELECT items->0->>'code', max(items->0->>'description'), {Tallies} FROM x WHERE sold = 'Plans' GROUP BY items->0->>'code' ORDER BY 5 DESC, 2
                    """, columns),
            ],
            new($"""
                {m}
                SELECT {When("at")}, type, code, 'PHX-' || invoice_number, sold,
                       (SELECT string_agg(i->>'description', '; ') FROM jsonb_array_elements(items) i),
                       CASE WHEN type = 'Payment' THEN trim_scale(received)::text END, CASE WHEN type = 'Refund' THEN trim_scale(refunded)::text END
                FROM x ORDER BY at, code LIMIT @limit
                """,
                [
                    new("Date (EAT)"), new("Type"), new("M-PESA code"), new("Invoice"), new("Sold"), new("Items"), new("Received (KES)"), new("Refunded (KES)"),
                ]));
    }

    // ---------------------------------------------------------------- dashboard only

    /// <summary>The same orders, copies and revenue as the store's own report (P7.19): counted when the order was settled.</summary>
    public static readonly FiguresQuery PaperSales = new($"""
        SELECT count(*), count(DISTINCT payer_id), COALESCE(sum(copies), 0), COALESCE(sum(total), 0) FROM (
            SELECT o.payer_id, o.total,
                   (SELECT COALESCE(sum(jsonb_array_length(i->'paperIds')), 0) FROM jsonb_array_elements(o.items) i
                     WHERE (i->>'type')::int = 2 AND jsonb_typeof(i->'paperIds') = 'array') AS copies
            FROM commerce.orders o
            WHERE {In("o.paid_at")} AND (o.items->0->>'type')::int IN (2, 3)
        ) x
        """,
        [
            new("orders", "Orders paid", ReportUnit.Count),
            new("buyers", "Buyers", ReportUnit.Count),
            new("copies", "Papers sold", ReportUnit.Count, Note: "A bundle of three papers counts as three"),
            new("sales", "Sales", ReportUnit.Money, Note: "On the day the order was settled, before refunds"),
        ]);

    public static readonly FiguresQuery Concerns = new($"""
        SELECT (SELECT count(*) FROM safeguarding.concerns WHERE status <> 'Closed'),
               (SELECT count(*) FROM classes.incidents WHERE status = 'Open' AND kind = 'TeacherNoShow'),
               (SELECT count(*) FROM safeguarding.concerns WHERE {In("raised_at")})
                 + (SELECT count(*) FROM classes.incidents WHERE kind = 'TeacherNoShow' AND {In("raised_at")}),
               (SELECT count(*) FROM support.tickets WHERE status NOT IN ('Resolved', 'Closed')),
               (SELECT count(*) FROM support.tickets WHERE status NOT IN ('Resolved', 'Closed') AND escalated)
        """,
        [
            new("openConcerns", "Open concerns", ReportUnit.Count, Now: true, Note: "Safeguarding concerns not closed yet"),
            new("openMissed", "Missed classes to look into", ReportUnit.Count, Now: true),
            new("raised", "Raised", ReportUnit.Count, Note: "Concerns and missed classes reported"),
            new("openRequests", "Open help requests", ReportUnit.Count, Now: true),
            new("escalated", "Escalated help requests", ReportUnit.Count, Now: true),
        ]);
}
