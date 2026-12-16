using System.Data.Common;
using System.Globalization;
using Phronesis.Application.People;
using Phronesis.Application.Reporting;
using Phronesis.Domain.Commerce;

namespace Phronesis.Infrastructure.Reporting;

/// <summary>The SQL behind the national view (P10.7). Constants only, with the same parameters as <see cref="ReportQueries"/>.</summary>
internal static class NationalQueries
{
    private static readonly string Paying = ReportQueries.OnPaidPlan("l.user_id");

    /// <summary>Each part gives a county and its own columns; the rest are zero.</summary>
    public static readonly string Counties = $"""
        SELECT county, sum(learners), sum(paying), sum(joined), sum(guardians), sum(teachers), sum(buyers), sum(came), sum(places), sum(orders), sum(copies), sum(sales) FROM (
            SELECT l.county_code AS county, count(*) FILTER (WHERE l.status = 'Active' AND u.status = 'Active') AS learners,
                   count(*) FILTER (WHERE l.status = 'Active' AND u.status = 'Active' AND {Paying}) AS paying,
                   count(*) FILTER (WHERE l.created_at >= @from AND l.created_at < @to) AS joined,
                   0 AS guardians, 0 AS teachers, 0 AS buyers, 0 AS came, 0 AS places, 0 AS orders, 0 AS copies, 0::numeric AS sales
            FROM people.learners l JOIN identity.users u ON u.id = l.user_id GROUP BY l.county_code
            UNION ALL
            SELECT g.county_code, 0, 0, 0, count(*), 0, 0, 0, 0, 0, 0, 0
            FROM people.guardians g JOIN identity.users u ON u.id = g.user_id WHERE u.status = 'Active' GROUP BY g.county_code
            UNION ALL
            SELECT t.county_code, 0, 0, 0, 0, count(*), 0, 0, 0, 0, 0, 0
            FROM people.teachers t JOIN identity.users u ON u.id = t.user_id WHERE t.status = 'Active' AND u.status = 'Active' GROUP BY t.county_code
            UNION ALL
            SELECT b.county_code, 0, 0, 0, 0, 0, count(*), 0, 0, 0, 0, 0
            FROM store.buyers b JOIN identity.users u ON u.id = b.user_id WHERE u.status = 'Active' GROUP BY b.county_code
            UNION ALL
            SELECT l.county_code, 0, 0, 0, 0, 0, 0, count(DISTINCT b.learner_user_id), count(*), 0, 0, 0
            FROM booking.bookings b JOIN people.learners l ON l.user_id = b.learner_user_id
            WHERE b.starts_at >= @from AND b.starts_at < @to AND b.attendance IN ('Present', 'Late') AND NOT b.teacher_no_show GROUP BY l.county_code
            UNION ALL
            SELECT COALESCE(b.county_code, 0), 0, 0, 0, 0, 0, 0, 0, 0, count(*),
                   sum((SELECT COALESCE(sum(jsonb_array_length(i->'paperIds')), 0) FROM jsonb_array_elements(o.items) i
                         WHERE (i->>'type')::int = 2 AND jsonb_typeof(i->'paperIds') = 'array')),
                   sum(o.total)
            FROM commerce.orders o LEFT JOIN store.buyers b ON b.user_id = o.payer_id
            WHERE o.paid_at >= @from AND o.paid_at < @to AND (o.items->0->>'type')::int IN (2, 3) GROUP BY COALESCE(b.county_code, 0)
        ) x GROUP BY county
        """;

    public static readonly ReportColumn[] CountyColumns =
    [
        new("learners", "Active learners", ReportUnit.Count), new("paying", "Active paying learners", ReportUnit.Count), new("joined", "Learners who joined", ReportUnit.Count),
        new("guardians", "Guardians", ReportUnit.Count), new("teachers", "Active teachers", ReportUnit.Count), new("buyers", "Exam paper buyers", ReportUnit.Count),
        new("attended", "Learners who came to a class", ReportUnit.Count), new("places", "Class places attended", ReportUnit.Count),
        new("orders", "Exam paper orders", ReportUnit.Count), new("copies", "Papers sold", ReportUnit.Count), new("sales", "Exam paper sales", ReportUnit.Money),
    ];

    /// <summary>Current subjects (offered in the grade, when one is given), with any a learner or teacher still has.</summary>
    public const string Subjects = """
        SELECT s.code, min(s.name) FROM academic.subjects s
        WHERE NOT s.is_archived AND (@grade IS NULL OR EXISTS (
            SELECT 1 FROM academic.grade_subjects gs JOIN academic.grades g ON g.id = gs.grade_id
            WHERE gs.subject_id = s.id AND NOT gs.is_archived AND g.number = @grade))
        GROUP BY s.code ORDER BY 2
        """;

    public const string Coverage = """
        SELECT county, code, sum(learners)::int, sum(teachers)::int, COALESCE((SELECT min(s.name) FROM academic.subjects s WHERE s.code = x.code), x.code) FROM (
            SELECT l.county_code AS county, c.code, count(*) AS learners, 0 AS teachers
            FROM people.learners l JOIN identity.users u ON u.id = l.user_id CROSS JOIN unnest(l.subject_codes) AS c(code)
            WHERE l.status = 'Active' AND u.status = 'Active' AND (@grade IS NULL OR l.grade = @grade) GROUP BY 1, 2
            UNION ALL
            SELECT t.county_code, c->>'SubjectCode', 0, count(DISTINCT t.user_id)
            FROM people.teachers t JOIN identity.users u ON u.id = t.user_id CROSS JOIN jsonb_array_elements(COALESCE(t.competences, '[]'::jsonb)) c
            WHERE t.status = 'Active' AND u.status = 'Active' AND (@grade IS NULL OR (c->>'Grade')::int = @grade) GROUP BY 1, 2
        ) x WHERE @county IS NULL OR county = @county GROUP BY county, code ORDER BY county, code
        """;

    /// <summary>Finished in the period, or waiting now: the kind of work, when it began, when it finished, and when it is due.</summary>
    public const string ServiceItems = """
        SELECT k, started, CASE WHEN NOT waiting THEN finished END, due FROM (
            SELECT 'payments' AS k, submitted_at AS started, decided_at AS finished, NULL::timestamptz AS due, status = 'Submitted' AS waiting FROM commerce.payment_submissions
            UNION ALL
            SELECT 'supportReply', created_at, first_responded_at, first_response_due, first_responded_at IS NULL AND status NOT IN ('Resolved', 'Closed') FROM support.tickets
            UNION ALL
            SELECT 'supportResolved', created_at, resolved_at, resolve_due, resolved_at IS NULL AND status NOT IN ('Resolved', 'Closed') FROM support.tickets
            UNION ALL
            SELECT 'contentReview', submitted_at, decided_at, NULL, status IN ('Submitted', 'InReview') FROM content.resource_versions WHERE submitted_at IS NOT NULL
            UNION ALL
            SELECT 'teacherReview', submitted_at, CASE WHEN status IN ('Approved', 'Rejected') THEN decided_at END, NULL,
                   status IN ('Submitted', 'UnderReview', 'InterviewScheduled') FROM people.teacher_applications WHERE submitted_at IS NOT NULL
            UNION ALL
            SELECT 'schemeReview', COALESCE(reviewable_from, requested_at), decided_at, NULL, status = 'UnderReview' AND COALESCE(reviewable_from, requested_at) <= @now
            FROM store.marking_scheme_requests WHERE approval IS NULL OR approval = 'Reviewed'
        ) x
        WHERE waiting OR (finished >= @from AND finished < @to)
        """;
}

internal sealed class SqlNationalData(SqlReportData sql) : INationalData
{
    public async Task<ReportTable> CountiesAsync(ReportScope scope, CancellationToken cancellationToken)
    {
        var columns = NationalQueries.CountyColumns;
        var found = new Dictionary<int, IReadOnlyList<decimal?>>();
        await foreach (var reader in sql.ReadAsync(NationalQueries.Counties, scope, ReportGrouping.Month, null, cancellationToken))
        {
            found[reader.GetInt32(0)] = columns.Select((c, i) => SqlReportData.Number(reader, i + 1, c.Unit)).ToList();
        }

        var nothing = columns.Select(_ => (decimal?)0).ToList();
        var rows = Counties.All.OrderBy(c => c.Name, StringComparer.Ordinal)
            .Select(c => new ReportRow(c.Code.ToString(CultureInfo.InvariantCulture), c.Name, found.GetValueOrDefault(c.Code, nothing))).ToList();
        if (found.TryGetValue(0, out var unknown))
        {
            rows.Add(new ReportRow("0", "Not given", unknown));
        }

        return new ReportTable("counties", "By county", columns, rows);
    }

    public async Task<CoverageData> CoverageAsync(int? grade, int? countyCode, CancellationToken cancellationToken)
    {
        var scope = new ReportScope(default, default, default, grade, CountyCode: countyCode);
        var subjects = new Dictionary<string, string>(StringComparer.Ordinal);
        await foreach (var reader in sql.ReadAsync(NationalQueries.Subjects, scope, ReportGrouping.Month, null, cancellationToken))
        {
            subjects[reader.GetString(0)] = reader.GetString(1);
        }

        var cells = new List<CoverageCell>();
        await foreach (var reader in sql.ReadAsync(NationalQueries.Coverage, scope, ReportGrouping.Month, null, cancellationToken))
        {
            var (county, code) = (reader.GetInt32(0), reader.GetString(1));
            subjects.TryAdd(code, reader.GetString(4));
            cells.Add(new CoverageCell(
                county, Counties.Find(county)?.Name ?? county.ToString(CultureInfo.InvariantCulture), code, reader.GetInt32(2), reader.GetInt32(3)));
        }

        return new CoverageData(subjects.Select(s => (s.Key, s.Value)).ToList(), cells);
    }

    public async Task<IReadOnlyList<ServiceItem>> ServiceItemsAsync(ReportScope scope, CancellationToken cancellationToken)
    {
        var items = new List<ServiceItem>();
        await foreach (var reader in sql.ReadAsync(NationalQueries.ServiceItems, scope, ReportGrouping.Month, null, cancellationToken))
        {
            var key = reader.GetString(0);
            var started = When(reader, 1)!.Value;
            items.Add(new ServiceItem(key, started, When(reader, 2), key == NationalRules.PaymentChecks ? PaymentSla.CheckBy(started) : When(reader, 3)));
        }

        return items;
    }

    private static DateTimeOffset? When(DbDataReader reader, int column) => reader.IsDBNull(column) ? null : reader.GetFieldValue<DateTimeOffset>(column);
}
