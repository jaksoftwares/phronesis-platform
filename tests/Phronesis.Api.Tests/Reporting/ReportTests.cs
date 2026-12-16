using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Phronesis.Api.Tests.Classes;
using Phronesis.Api.Tests.Identity;
using Phronesis.Api.Tests.Infrastructure;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Reporting;
using Phronesis.Domain.Reporting;
using Phronesis.Infrastructure.Persistence;
using Phronesis.Infrastructure.Reporting;

namespace Phronesis.Api.Tests.Reporting;

/// <summary>
/// Reporting (P10.2). The database is shared with other tests, so each test's figures are kept apart by a subject or
/// plan of its own, or by a year nothing else uses.
/// </summary>
[Collection(nameof(SharedDatabase))]
public sealed class ReportTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
{
    private const string Reports = "/api/v1/reports";
    private const string Exports = "/api/v1/reports/exports";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await ClassSetup.ReleaseAsync(factory);
        await SqlAsync($"DELETE FROM admin.report_exports");
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task SqlAsync(FormattableString sql)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<PhronesisDbContext>().Database.ExecuteSqlAsync(sql, Ct);
    }

    private static async Task<JsonElement> Ok(HttpResponseMessage response, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var body = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.ShouldBe(expected, body);
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private static async Task<string?> Code(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("code").GetString();

    /// <summary>A CSV's rows, without the header.</summary>
    private static async Task<List<IReadOnlyList<string>>> Rows(HttpResponseMessage response)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        response.Content.Headers.ContentType!.MediaType.ShouldBe("text/csv");
        response.Headers.CacheControl!.NoStore.ShouldBeTrue();
        var bytes = await response.Content.ReadAsByteArrayAsync(Ct);
        bytes.Take(3).ShouldBe(Encoding.UTF8.GetPreamble());
        return Csv.Read(Encoding.UTF8.GetString(bytes)).Skip(1).ToList();
    }

    private static decimal? Number(JsonElement value) => value.ValueKind == JsonValueKind.Null ? null : value.GetDecimal();

    private static decimal? Figure(JsonElement report, string key) =>
        Number(report.GetProperty("figures").EnumerateArray().Single(f => f.GetProperty("key").GetString() == key).GetProperty("value"));

    private static List<(string Key, string Name, decimal?[] Values)> Table(JsonElement table) => table.GetProperty("rows").EnumerateArray()
        .Select(r => (r.GetProperty("key").GetString()!, r.GetProperty("name").GetString()!, r.GetProperty("values").EnumerateArray().Select(Number).ToArray())).ToList();

    private static List<(string Key, string Name, decimal?[] Values)> Breakdown(JsonElement report, string key) =>
        Table(report.GetProperty("breakdowns").EnumerateArray().Single(b => b.GetProperty("key").GetString() == key));

    private async Task<Guid> OrderAsync(Guid payer, DateTimeOffset at, decimal total, int type, string code, string name)
    {
        var id = Guid.CreateVersion7();
        var items = JsonSerializer.Serialize(new[]
        {
            new { type, referenceId = Guid.NewGuid(), code, description = name, quantity = 1, unitPrice = total, paperIds = type == 2 ? new[] { Guid.NewGuid(), Guid.NewGuid() } : null },
        });
        await SqlAsync($"""
            INSERT INTO commerce.orders (id, invoice_number, payer_id, for_user_id, status, total, currency, issued_at, due_at, paid_at, amount_paid, amount_refunded, items, created_at, updated_at)
            VALUES ({id}, nextval('commerce.invoice_numbers'), {payer}, {payer}, 'Paid', {total}, 'KES', {at}, {at.AddDays(3)}, {at}, {total}, 0, {items}::jsonb, {at}, {at})
            """);
        return id;
    }

    private Task PaymentAsync(Guid order, Guid payer, string code, DateTimeOffset at, decimal amount, string status = "Confirmed") => SqlAsync($"""
        INSERT INTO commerce.payment_submissions (id, order_id, submitted_by, code, amount, phone, paid_at, status, submitted_at, confirmed_amount, decided_at, created_at, updated_at)
        VALUES ({Guid.CreateVersion7()}, {order}, {payer}, {code}, {amount}, '+254712345678', {at}, {status}, {at}, {amount}, {at}, {at}, {at})
        """);

    // ---------------------------------------------------------------- every report

    [Theory]
    [InlineData("learners")]
    [InlineData("teachers")]
    [InlineData("content")]
    [InlineData("assessments")]
    [InlineData("classes")]
    [InlineData("subscriptions")]
    [InlineData("payments")]
    public async Task Every_report_answers_at_every_grouping_and_downloads(string kind)
    {
        var (owner, _) = await factory.SignInAsAsync(Roles.SuperAdmin);
        foreach (var (groupBy, periods) in new[] { ("Day", 31), ("Week", 5), ("Month", 1) })
        {
            // December 2025 starts on a Monday, so it touches five weeks.
            var report = await Ok(await owner.GetAsync($"{Reports}/{kind}?from=2025-12-01&to=2025-12-31&groupBy={groupBy}", Ct));
            report.GetProperty("figures").GetArrayLength().ShouldBeGreaterThan(4);
            report.GetProperty("periods").GetProperty("rows").GetArrayLength().ShouldBe(periods, "quiet periods have a row too");
            foreach (var table in report.GetProperty("breakdowns").EnumerateArray().Append(report.GetProperty("periods")))
            {
                var columns = table.GetProperty("columns").GetArrayLength();
                table.GetProperty("rows").EnumerateArray().ShouldAllBe(r => r.GetProperty("values").GetArrayLength() == columns);
            }
        }

        var rows = await Rows(await owner.GetAsync($"{Reports}/{kind}/csv?from=2026-12-01&to=2026-12-31", Ct));
        var headers = factory.Services.CreateScope().ServiceProvider.GetRequiredService<IReportData>().Headers(Enum.Parse<ReportKind>(kind, ignoreCase: true));
        rows.ShouldAllBe(r => r.Count == headers.Count);
    }

    [Fact]
    public async Task Filters_a_report_does_not_have_and_impossible_periods_are_refused()
    {
        var (owner, _) = await factory.SignInAsAsync(Roles.SuperAdmin);
        const string Period = "from=2026-01-01&to=2026-01-31";
        foreach (var url in new[]
                 {
                     $"payments?{Period}&grade=7", $"subscriptions?{Period}&subject=mathematics", $"learners?{Period}&plan=termly", $"classes?{Period}&grade=13",
                     "learners?from=2026-02-01&to=2026-01-01", "learners?from=2024-01-01&to=2026-01-01", "dashboard?from=2026-02-01&to=2026-01-01",
                 })
        {
            (await owner.GetAsync($"{Reports}/{url}", Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest, url);
        }

        (await owner.PostAsJsonAsync(Exports, new { kind = "Payments", from = "2026-01-01", to = "2026-01-31", grade = 7 }, Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    // ---------------------------------------------------------------- the figures

    [Fact]
    public async Task Active_paying_learners_are_those_on_a_plan_that_was_paid_for()
    {
        var subject = $"rl_{Guid.NewGuid():N}"[..20];
        var plan = $"rp_{Guid.NewGuid():N}"[..20];
        var planId = Guid.CreateVersion7();
        var now = DateTimeOffset.UtcNow;
        await SqlAsync($"""
            INSERT INTO commerce.plans (id, code, audience, name, price, duration, entitlements, sort_order, status, created_at, updated_at)
            VALUES ({planId}, {plan}, 'Learner', 'Report plan', 1000, 'P1M', '[]', 1, 'OnSale', {now}, {now})
            """);

        async Task<Domain.Identity.User> LearnerAsync(decimal? paid, string status = "Active", int endsInDays = 20)
        {
            var family = await ClassSetup.FamilyAsync(factory);
            await SqlAsync($"UPDATE people.learners SET subject_codes = ARRAY[{subject}] WHERE user_id = {family.LearnerUser.Id}");
            if (paid is { } amount)
            {
                var order = await OrderAsync(family.GuardianUser.Id, now, amount, 0, plan, "Report plan");
                await SqlAsync($"""
                    INSERT INTO commerce.subscriptions (id, user_id, plan_id, plan_code, plan_name, order_id, starts_at, ends_at, status, changed_at, created_at, updated_at)
                    VALUES ({Guid.CreateVersion7()}, {family.LearnerUser.Id}, {planId}, {plan}, 'Report plan', {order}, {now.AddDays(-30)}, {now.AddDays(endsInDays)}, {status}, {now}, {now}, {now})
                    """);
            }

            return family.LearnerUser;
        }

        var people = new List<Domain.Identity.User>
        {
            await LearnerAsync(1000), await LearnerAsync(0), await LearnerAsync(1000, endsInDays: -1), await LearnerAsync(1000, "Cancelled"), await LearnerAsync(null),
        };

        await SqlAsync($"UPDATE people.learners SET grade = 10 WHERE user_id = {people[4].Id}");

        var (admin, _) = await factory.SignInAsAsync(Roles.Admin);
        var today = DateOnly.FromDateTime(now.AddHours(3).DateTime);
        var period = $"from={today.AddDays(-1):yyyy-MM-dd}&to={today.AddDays(1):yyyy-MM-dd}";
        var report = await Ok(await admin.GetAsync($"{Reports}/learners?{period}&subject={subject}", Ct));
        (Figure(report, "active"), Figure(report, "paying"), Figure(report, "joined")).ShouldBe((5, 1, 5));
        Breakdown(report, "grades").Select(g => (g.Key, string.Join(",", g.Values))).ShouldBe([("7", "4,1,4"), ("10", "1,0,1")], "in the order of the grades, not of the text");
        Breakdown(report, "subjects").Single().Values.ShouldBe([5, 1]);

        var csv = await admin.GetAsync($"{Reports}/learners/csv?{period}&subject={subject}", Ct);
        var rows = await Rows(csv);
        (rows.Count, rows.Count(r => r[5] == "Yes"), rows[0][2]).ShouldBe((5, 1, "Nairobi City"));
        var text = await csv.Content.ReadAsStringAsync(Ct);
        people.ShouldAllBe(p => !text.Contains(p.DisplayName) && !text.Contains(p.Email), "learners are children: the file has no names");

        var plans = await Ok(await admin.GetAsync($"{Reports}/subscriptions?{period}&plan={plan}", Ct));
        (Figure(plans, "active"), Figure(plans, "learners"), Figure(plans, "ended"), Figure(plans, "cancelled")).ShouldBe((2, 2, 1, 1));
        (await Rows(await admin.GetAsync($"{Reports}/subscriptions/csv?{period}&plan={plan}", Ct))).Select(r => r[6]).ShouldBe(["Active", "Active", "Ended", "Cancelled"], ignoreOrder: true);
    }

    [Fact]
    public async Task Classes_count_as_held_once_attendance_is_marked_and_never_when_the_teacher_missed_them()
    {
        var subject = $"rc_{Guid.NewGuid():N}"[..20];
        var (_, teacher) = await ClassSetup.TeacherAsync(factory);
        var learners = new[] { await ClassSetup.FamilyAsync(factory), await ClassSetup.FamilyAsync(factory) }.Select(f => f.LearnerUser.Id).ToArray();
        var now = DateTimeOffset.UtcNow;
        var offering = Guid.CreateVersion7();
        await SqlAsync($"""
            INSERT INTO classes.offerings (id, kind, title, grade, subject_code, topic_ids, capacity, duration_minutes, teacher_user_id, material_ids, status, created_by_user_id, created_at, updated_at)
            VALUES ({offering}, 'Group', 'Report class', 7, {subject}, '[]', 10, 60, {teacher.Id}, '[]', 'Published', {teacher.Id}, {now}, {now})
            """);

        // The bookings of each class: attendance and rating, or null when nobody has marked them.
        async Task ClassAsync(int daysFromNow, string status, bool missed, params (string? Attendance, int? Rating)[] bookings)
        {
            var session = Guid.CreateVersion7();
            var start = now.AddDays(daysFromNow);
            await SqlAsync($"""
                INSERT INTO classes.class_sessions (id, offering_id, kind, teacher_user_id, starts_at, ends_at, capacity, seats_taken, status, created_by_user_id, last_reminder, created_at, updated_at)
                VALUES ({session}, {offering}, 'Group', {teacher.Id}, {start}, {start.AddHours(1)}, 10, {bookings.Length}, {status}, {teacher.Id}, 0, {now}, {now})
                """);
            foreach (var (b, i) in bookings.Select((b, i) => (b, i)))
            {
                var state = missed ? "Cancelled" : b.Attendance switch { null => "Scheduled", "Absent" => "NoShow", "Excused" => "Excused", _ => "Completed" };
                await SqlAsync($"""
                    INSERT INTO booking.bookings (id, session_id, offering_id, kind, teacher_user_id, learner_user_id, booked_by_user_id, starts_at, ends_at, status, requested_at, credit_returned,
                        late_cancellation, reschedules, attendance, feedback_rating, teacher_no_show, created_at, updated_at)
                    VALUES ({Guid.CreateVersion7()}, {session}, {offering}, 'Group', {teacher.Id}, {learners[i]}, {learners[i]}, {start}, {start.AddHours(1)}, {state}, {now}, FALSE,
                        FALSE, 0, {b.Attendance}, {b.Rating}, {missed}, {now}, {now})
                    """);
            }
        }

        await ClassAsync(-5, "Open", false, ("Present", 5), ("Absent", null));
        await ClassAsync(-4, "Open", false, ("Late", 4), ("Excused", null));
        await ClassAsync(-3, "Open", true, ("Present", 1));
        await ClassAsync(-2, "Open", false, (null, null));
        await ClassAsync(-2, "Cancelled", false);
        await ClassAsync(-1, "Open", false);
        await ClassAsync(2, "Open", false, (null, null));

        var (admin, _) = await factory.SignInAsAsync(Roles.Admin);
        var today = DateOnly.FromDateTime(now.AddHours(3).DateTime);
        var query = $"from={today.AddDays(-10):yyyy-MM-dd}&to={today:yyyy-MM-dd}&subject={subject}";
        var report = await Ok(await admin.GetAsync($"{Reports}/classes?{query}&groupBy=Day", Ct));
        (Figure(report, "held"), Figure(report, "cancelled"), Figure(report, "missed"), Figure(report, "unmarked"), Figure(report, "upcoming")).ShouldBe((2, 1, 1, 1, 1));
        Figure(report, "attended").ShouldBe(2, "the class the teacher missed doesn't count, whatever was marked");
        Figure(report, "attendance").ShouldBe(66.7m, "two of three; the excused learner isn't counted");
        Figure(report, "rating").ShouldBe(4.5m);

        var days = Table(report.GetProperty("periods"));
        days.Count.ShouldBe(11);
        days.Sum(d => d.Values[0]).ShouldBe(2);
        (days[0].Values[0], days[0].Values[3]).ShouldBe((0m, null), "no classes: none held, and no attendance to speak of");
        Breakdown(report, "outcomes").ToDictionary(o => o.Key, o => o.Values[0]).ShouldBe(
            new Dictionary<string, decimal?> { ["Held"] = 2, ["Cancelled"] = 1, ["Missed by teacher"] = 1, ["Not marked"] = 1, ["Nobody booked"] = 1 }, ignoreOrder: true);

        var rows = await Rows(await admin.GetAsync($"{Reports}/classes/csv?{query}", Ct));
        (rows.Count, rows[0][5], rows[0][7], rows[0][9], rows[0][11]).ShouldBe((6, teacher.DisplayName, "Held", "1", "1"));
        (await Rows(await admin.GetAsync($"{Reports}/classes/csv?{query}&grade=8", Ct))).ShouldBeEmpty();
    }

    [Fact]
    public async Task Teachers_content_and_assessments_add_up()
    {
        var subject = $"rt_{Guid.NewGuid():N}"[..20];
        var now = DateTimeOffset.UtcNow;
        var (_, teacher) = await ClassSetup.TeacherAsync(factory);
        var (_, applicant) = await ClassSetup.TeacherAsync(factory, active: false);
        var competences = JsonSerializer.Serialize(new[] { new { Grade = 10, SubjectCode = subject }, new { Grade = 9, SubjectCode = subject } });
        await SqlAsync($"UPDATE people.teachers SET competences = {competences}::jsonb WHERE user_id IN ({teacher.Id}, {applicant.Id})");
        Task ApplicationAsync(Guid user, string status, DateTimeOffset submitted, DateTimeOffset? decided) => SqlAsync($"""
            INSERT INTO people.teacher_applications (id, teacher_user_id, status, started_at, submitted_at, submissions, decided_at, checks, created_at, updated_at)
            VALUES ({Guid.CreateVersion7()}, {user}, {status}, {submitted}, {submitted}, 1, {decided}, ARRAY[]::text[], {submitted}, {submitted})
            """);
        await ApplicationAsync(teacher.Id, "Approved", now.AddDays(-5), now.AddDays(-2));
        await ApplicationAsync(applicant.Id, "Submitted", now.AddDays(-1), null);

        // One resource live for a year and updated this week, one new this week and opened twice by one learner, one waiting for review.
        var (_, learner) = await factory.SignInAsAsync(Roles.Learner);
        async Task<Guid> ResourceAsync(string type, string status, int? live, params DateTimeOffset[] versions)
        {
            var id = Guid.CreateVersion7();
            await SqlAsync($"""
                INSERT INTO content.resources (id, type, title, author_user_id, status, published_version, access, licence_type, rights_holder, grades, subject_codes, topic_ids, objective_ids, tags, created_at, updated_at)
                VALUES ({id}, {type}, 'Report resource', {teacher.Id}, {status}, {live}, 'Premium', 'PhronesisOriginal', 'Phronesis', ARRAY[9, 10], ARRAY[{subject}], ARRAY[]::uuid[], ARRAY[]::uuid[], ARRAY[]::text[], {now}, {now})
                """);
            foreach (var (at, i) in versions.Select((v, i) => (v, i + 1)))
            {
                await SqlAsync($"""
                    INSERT INTO content.resource_versions (id, resource_id, number, status, created_by, created_at, published_at, type, title, grades, subject_codes, topic_ids, objective_ids, tags, checks)
                    VALUES ({Guid.CreateVersion7()}, {id}, {i}, {(i == live ? "Published" : "Superseded")}, {teacher.Id}, {at}, {at}, {type}, 'Report resource', ARRAY[9, 10], ARRAY[{subject}], ARRAY[]::uuid[], ARRAY[]::uuid[], ARRAY[]::text[], ARRAY[]::text[])
                    """);
            }

            return id;
        }

        await ResourceAsync("Notes", "Published", 2, now.AddDays(-365), now.AddDays(-1));
        var exercise = await ResourceAsync("Exercise", "Published", 1, now.AddDays(-1));
        await ResourceAsync("Notes", "Submitted", null);
        foreach (var mode in new[] { "View", "View", "Download" })
        {
            await SqlAsync($"""
                INSERT INTO content.resource_file_accesses (id, resource_id, version_number, user_id, mode, at) VALUES ({Guid.CreateVersion7()}, {exercise}, 1, {learner.Id}, {mode}, {now.AddHours(-1)})
                """);
        }

        var assessment = Guid.CreateVersion7();
        await SqlAsync($"""
            INSERT INTO assessment.assessments (id, resource_id, author_user_id, kind, settings, question_ids, created_at, updated_at)
            VALUES ({assessment}, {exercise}, {teacher.Id}, 'TopicalExercise', jsonb_build_object(), ARRAY[]::uuid[], {now}, {now})
            """);
        foreach (var (number, status, score) in new[] { (1, "Completed", 10m), (2, "Completed", 15m), (3, "AwaitingGrading", (decimal?)null), (4, "InProgress", null) })
        {
            var submitted = status == "InProgress" ? (DateTimeOffset?)null : now.AddHours(-1);
            var completed = status == "Completed" ? now.AddHours(-1) : (DateTimeOffset?)null;
            await SqlAsync($"""
                INSERT INTO assessment.attempts (id, assessment_id, assessment_version, resource_id, learner_user_id, number, status, started_at, submitted_at, submitted_automatically, completed_at,
                    score, total_marks, answers, layout, results, created_at, updated_at)
                VALUES ({Guid.CreateVersion7()}, {assessment}, 1, {exercise}, {learner.Id}, {number}, {status}, {now.AddHours(-2)}, {submitted}, FALSE, {completed}, {score}, 20, '[]', '[]', '[]', {now}, {now})
                """);
        }

        var (admin, _) = await factory.SignInAsAsync(Roles.Admin);
        var today = DateOnly.FromDateTime(now.AddHours(3).DateTime);
        var query = $"from={today.AddDays(-10):yyyy-MM-dd}&to={today:yyyy-MM-dd}&subject={subject}";

        var teachers = await Ok(await admin.GetAsync($"{Reports}/teachers?{query}", Ct));
        (Figure(teachers, "active"), Figure(teachers, "waiting"), Figure(teachers, "applied"), Figure(teachers, "approved"), Figure(teachers, "decisionDays")).ShouldBe((1, 1, 2, 1, 3));
        Breakdown(teachers, "grades").Select(g => (g.Key, g.Values[0])).ShouldBe([("9", 1m), ("10", 1m)]);
        Breakdown(teachers, "subjects").Single().Values.ShouldBe([1]);
        (await Rows(await admin.GetAsync($"{Reports}/teachers/csv?{query}", Ct))).Select(r => (r[1], r[8])).ShouldBe([("Active", "2"), ("Applicant", "0")], ignoreOrder: true);

        var content = await Ok(await admin.GetAsync($"{Reports}/content?{query}", Ct));
        (Figure(content, "live"), Figure(content, "published"), Figure(content, "updated"), Figure(content, "waiting"), Figure(content, "opens")).ShouldBe((2, 1, 1, 1, 2));
        Breakdown(content, "types").ToDictionary(t => t.Key, t => string.Join(",", t.Values)).ShouldBe(
            new Dictionary<string, string> { ["Notes"] = "1,0,0", ["Exercise"] = "1,1,2" }, ignoreOrder: true);
        Breakdown(content, "grades").Select(g => g.Key).ShouldBe(["9", "10"]);
        (await Rows(await admin.GetAsync($"{Reports}/content/csv?{query}", Ct))).Select(r => (r[2], r[11], r[12])).ShouldBe([("Notes", "0", "0"), ("Exercise", "2", "1")]);

        var assessments = await Ok(await admin.GetAsync($"{Reports}/assessments?{query}", Ct));
        (Figure(assessments, "started"), Figure(assessments, "submitted"), Figure(assessments, "marked"), Figure(assessments, "average"), Figure(assessments, "waiting"), Figure(assessments, "learners"))
            .ShouldBe((4, 3, 2, 62.5m, 1, 1));
        Table(assessments.GetProperty("periods")).Sum(p => p.Values[2]).ShouldBe(2);
        Breakdown(assessments, "assessments").Single().Values.ShouldBe([4, 3, 2, 62.5m]);
        (await Rows(await admin.GetAsync($"{Reports}/assessments/csv?{query}", Ct))).Single()[9].ShouldBe("62.5");

        var learners = await Ok(await admin.GetAsync($"{Reports}/dashboard", Ct));
        learners.GetProperty("sections").EnumerateArray().Count().ShouldBe(8);
    }

    [Fact]
    public async Task Revenue_counts_on_the_kenyan_day_money_moved_and_only_finance_sees_it()
    {
        var (finance, payer) = await factory.SignInAsAsync(Roles.FinanceAdmin);
        // Half past nine at night in UTC is already 1 March in Kenya.
        var firstOfMarch = new DateTimeOffset(2019, 2, 28, 21, 30, 0, TimeSpan.Zero);
        var plan = await OrderAsync(payer.Id, firstOfMarch, 1500, 0, "termly", "Termly");
        var papers = await OrderAsync(payer.Id, firstOfMarch.AddDays(9), 200, 2, "papers", "Two papers");
        await PaymentAsync(plan, payer.Id, "RPA0000001", firstOfMarch, 1500);
        await PaymentAsync(papers, payer.Id, "RPA0000002", firstOfMarch.AddDays(9), 200);
        await PaymentAsync(papers, payer.Id, "RPA0000003", firstOfMarch.AddDays(9), 999, "Rejected");
        await PaymentAsync(papers, payer.Id, "RPA0000004", firstOfMarch.AddHours(-1), 40);
        var refunded = firstOfMarch.AddDays(12);
        await SqlAsync($"""
            INSERT INTO commerce.refunds (id, order_id, amount, reason, code, refunded_at, ended_access, recorded_by, recorded_at, created_at, updated_at)
            VALUES ({Guid.CreateVersion7()}, {plan}, 500, 'Paid twice', 'RPA0000005', {refunded}, FALSE, {payer.Id}, {refunded}, {refunded}, {refunded})
            """);

        const string March = "from=2019-03-01&to=2019-03-31";
        var report = await Ok(await finance.GetAsync($"{Reports}/payments?{March}&groupBy=Day", Ct));
        (Figure(report, "received"), Figure(report, "refunded"), Figure(report, "net"), Figure(report, "payments"), Figure(report, "invoices")).ShouldBe((1700, 500, 1200, 2, 2));
        var days = Table(report.GetProperty("periods"));
        (days[0].Key, days[0].Values[0], days[12].Values[1], days[12].Values[2]).ShouldBe(("2019-03-01", 1500, 500, -500));
        Breakdown(report, "sold").Select(b => (b.Key, b.Values[2])).ShouldBe([("Plans", 1000m), ("Exam papers", 200m)]);
        Breakdown(report, "plans").Single().Name.ShouldBe("Termly");

        var rows = await Rows(await finance.GetAsync($"{Reports}/payments/csv?{March}", Ct));
        rows.Select(r => (r[0], r[1], r[2], r[6], r[7])).ShouldBe(
        [
            ("2019-03-01 00:30", "Payment", "RPA0000001", "1500", ""), ("2019-03-10 00:30", "Payment", "RPA0000002", "200", ""),
            ("2019-03-13 00:30", "Refund", "RPA0000005", "", "500"),
        ]);

        var dashboard = await Ok(await finance.GetAsync($"{Reports}/dashboard?{March}", Ct));
        (dashboard.GetProperty("previousFrom").GetString(), dashboard.GetProperty("previousTo").GetString()).ShouldBe(("2019-01-29", "2019-02-28"));
        dashboard.GetProperty("includesMoney").GetBoolean().ShouldBeTrue();
        var sections = dashboard.GetProperty("sections").EnumerateArray().ToDictionary(s => s.GetProperty("key").GetString()!);
        sections.Keys.ShouldBe(["learners", "teachers", "content", "subscriptions", "payments", "papers", "classes", "assessments", "concerns"]);
        var net = sections["payments"].GetProperty("figures").EnumerateArray().Single(f => f.GetProperty("key").GetString() == "net");
        (net.GetProperty("value").GetDecimal(), net.GetProperty("previous").GetDecimal()).ShouldBe((1200, 40));
        (Figure(sections["papers"], "copies"), Figure(sections["papers"], "sales")).ShouldBe((2, 200));
        sections["concerns"].GetProperty("figures").EnumerateArray().Single(f => f.GetProperty("key").GetString() == "openConcerns")
            .GetProperty("previous").ValueKind.ShouldBe(JsonValueKind.Null, "how things stand now has no before");

        var (admin, _) = await factory.SignInAsAsync(Roles.Admin);
        var seen = await Ok(await admin.GetAsync($"{Reports}/dashboard?{March}", Ct));
        seen.GetProperty("includesMoney").GetBoolean().ShouldBeFalse();
        seen.GetProperty("sections").EnumerateArray().ShouldAllBe(s => s.GetProperty("key").GetString() != "payments"
            && s.GetProperty("figures").EnumerateArray().All(f => f.GetProperty("unit").GetString() != "Money"));
        (await admin.GetAsync($"{Reports}/payments?{March}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        var asked = await admin.PostAsJsonAsync(Exports, new { kind = "Payments", from = "2019-03-01", to = "2019-03-31" }, Ct);
        asked.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await Code(asked)).ShouldBe("reports.finance_only");
    }

    [Fact]
    public async Task The_dashboard_covers_this_month_so_far_by_default()
    {
        var (admin, _) = await factory.SignInAsAsync(Roles.Admin);
        var dashboard = await Ok(await admin.GetAsync($"{Reports}/dashboard", Ct));
        var today = DateOnly.FromDateTime(factory.Time.GetUtcNow().ToOffset(TimeSpan.FromHours(3)).DateTime);
        dashboard.GetProperty("to").GetString().ShouldBe(today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        dashboard.GetProperty("from").GetString().ShouldBe(today.ToString("yyyy-MM-01", CultureInfo.InvariantCulture));
    }

    // ---------------------------------------------------------------- files made in the background

    [Fact]
    public async Task A_report_too_large_to_wait_for_is_made_in_the_background_for_the_person_who_asked()
    {
        var (finance, user) = await factory.SignInAsAsync(Roles.FinanceAdmin);
        var at = new DateTimeOffset(2018, 5, 10, 9, 0, 0, TimeSpan.Zero);
        var order = await OrderAsync(user.Id, at, 1, 1, "fee", "Fee");
        await SqlAsync($"""
            INSERT INTO commerce.payment_submissions (id, order_id, submitted_by, code, amount, phone, paid_at, status, submitted_at, confirmed_amount, created_at, updated_at)
            SELECT gen_random_uuid(), {order}, {user.Id}, 'RPB' || lpad(n::text, 7, '0'), 1, '+254712345678', {at}, 'Confirmed', {at}, 1, {at}, {at} FROM generate_series(1, 5001) n
            """);

        var direct = await finance.GetAsync($"{Reports}/payments/csv?from=2018-05-01&to=2018-05-31", Ct);
        (direct.StatusCode, await Code(direct)).ShouldBe((HttpStatusCode.Conflict, "reports.too_large"));

        var asked = await Ok(await finance.PostAsJsonAsync(Exports, new { kind = "Payments", from = "2018-05-01", to = "2018-05-31" }, Ct), HttpStatusCode.Accepted);
        var id = asked.GetProperty("id").GetGuid();
        asked.GetProperty("status").GetString().ShouldBe("Queued");
        (await Code(await finance.GetAsync($"{Exports}/{id}/file", Ct))).ShouldBe("reports.export_not_ready");

        var writer = factory.Services.GetRequiredService<ReportExportWriter>();
        (await writer.WriteNextAsync(Ct)).ShouldBeTrue();
        (await writer.WriteNextAsync(Ct)).ShouldBeFalse("nothing else is waiting");
        var made = (await Ok(await finance.GetAsync(Exports, Ct))).EnumerateArray().Single();
        (made.GetProperty("status").GetString(), made.GetProperty("rows").GetInt32()).ShouldBe(("Ready", 5001));
        (await Rows(await finance.GetAsync($"{Exports}/{id}/file", Ct))).Count.ShouldBe(5001);

        await factory.DispatchOutboxAsync();
        factory.Emails.To(user.Email).Single(m => m.Subject == "Your report file is ready").HtmlBody.ShouldContain("Payments report, 1 May 2018 to 31 May 2018");

        var (other, _) = await factory.SignInAsAsync(Roles.FinanceAdmin);
        (await other.GetAsync($"{Exports}/{id}/file", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await Ok(await other.GetAsync(Exports, Ct))).GetArrayLength().ShouldBe(0);

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PhronesisDbContext>();
        var key = (await db.Set<ReportExport>().AsNoTracking().SingleAsync(e => e.Id == id, Ct)).FileKey!;
        await SqlAsync($"UPDATE admin.report_exports SET expires_at = {factory.Time.GetUtcNow().AddDays(-1)} WHERE id = {id}");
        (await Code(await finance.GetAsync($"{Exports}/{id}/file", Ct))).ShouldBe("reports.export_not_ready");
        (await writer.ClearOldAsync(Ct)).ShouldBe(1);
        (await scope.ServiceProvider.GetRequiredService<IFileStorage>().OpenReadAsync(key, Ct)).ShouldBeNull("the file itself is deleted");
        (await Ok(await finance.GetAsync(Exports, Ct))).EnumerateArray().Single().GetProperty("status").GetString().ShouldBe("Expired");

        (await db.AuditEntries.Where(e => e.TargetId == id.ToString()).Select(e => e.Action).ToListAsync(Ct))
            .ShouldBe(["reports.export_requested", "reports.export_downloaded"], ignoreOrder: true);
    }

    [Fact]
    public async Task One_person_has_at_most_three_files_waiting()
    {
        var (admin, _) = await factory.SignInAsAsync(Roles.Admin);
        Task<HttpResponseMessage> Ask() => admin.PostAsJsonAsync(Exports, new { kind = "Classes", from = "2026-01-01", to = "2026-01-31" }, Ct);
        for (var i = 0; i < ReportRules.MaxWaiting; i++)
        {
            (await Ask()).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        }

        (await Code(await Ask())).ShouldBe("reports.too_many_exports");
        (await factory.Services.GetRequiredService<ReportExportWriter>().WriteNextAsync(Ct)).ShouldBeTrue();
        (await Ask()).StatusCode.ShouldBe(HttpStatusCode.Accepted);
    }
}
