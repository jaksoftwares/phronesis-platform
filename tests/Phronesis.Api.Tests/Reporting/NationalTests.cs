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
using Phronesis.Infrastructure.Persistence;

namespace Phronesis.Api.Tests.Reporting;

/// <summary>The national view (P10.7). The database is shared, so people are compared before and after, and sales and service times use years nothing else does.</summary>
[Collection(nameof(SharedDatabase))]
public sealed class NationalTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
{
    private const string Reports = "/api/v1/reports";
    private const int Turkana = 23;
    private const int Lamu = 5;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await ClassSetup.ReleaseAsync(factory);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task SqlAsync(FormattableString sql)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<PhronesisDbContext>().Database.ExecuteSqlAsync(sql, Ct);
    }

    private static async Task<JsonElement> GetAsync(HttpClient client, string path)
    {
        var response = await client.GetAsync($"{Reports}/{path}", Ct);
        var body = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, body);
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private static async Task<List<IReadOnlyList<string>>> CsvAsync(HttpClient client, string path) =>
        Csv.Read(Encoding.UTF8.GetString(await client.GetByteArrayAsync($"{Reports}/{path}", Ct))).ToList();

    /// <summary>One county's figures by column.</summary>
    private static Dictionary<string, decimal> County(JsonElement view, int code)
    {
        var table = view.GetProperty("counties");
        var row = table.GetProperty("rows").EnumerateArray().Single(r => r.GetProperty("key").GetString() == $"{code}").GetProperty("values");
        return table.GetProperty("columns").EnumerateArray().Select((c, i) => (c.GetProperty("key").GetString()!, row[i].GetDecimal())).ToDictionary(x => x.Item1, x => x.Item2);
    }

    [Fact]
    public async Task Every_county_shows_its_people_sales_and_class_activity()
    {
        var (finance, _) = await factory.SignInAsAsync(Roles.FinanceAdmin);
        // Midnight in Nairobi on 1 August 2017 is still July in UTC.
        var at = new DateTimeOffset(2017, 7, 31, 21, 0, 0, TimeSpan.Zero);
        const string August = "from=2017-08-01&to=2017-08-31";
        var before = County(await GetAsync(finance, $"counties?{August}"), Turkana);

        var family = await ClassSetup.FamilyAsync(factory);
        var (_, teacher) = await ClassSetup.TeacherAsync(factory);
        var (_, buyer) = await factory.SignInAsAsync(Roles.Buyer);
        await SqlAsync($"UPDATE people.learners SET county_code = {Turkana}, created_at = {at} WHERE user_id = {family.LearnerUser.Id}");
        await SqlAsync($"UPDATE people.teachers SET county_code = {Turkana} WHERE user_id = {teacher.Id}");
        await SqlAsync($"INSERT INTO people.guardians (id, user_id, county_code, phone_number, created_at, updated_at) VALUES ({Guid.CreateVersion7()}, {family.GuardianUser.Id}, {Turkana}, '+254712345678', {at}, {at})");
        await SqlAsync($"INSERT INTO store.buyers (id, user_id, county_code, phone_number, created_at, updated_at) VALUES ({Guid.CreateVersion7()}, {buyer.Id}, {Turkana}, '+254712345678', {at}, {at})");

        async Task SaleAsync(Guid payer, decimal total)
        {
            var items = JsonSerializer.Serialize(new[] { new { type = 2, referenceId = Guid.NewGuid(), code = "x", description = "Papers", quantity = 1, unitPrice = total, paperIds = new[] { Guid.NewGuid(), Guid.NewGuid() } } });
            await SqlAsync($"""
                INSERT INTO commerce.orders (id, invoice_number, payer_id, for_user_id, status, total, currency, issued_at, due_at, paid_at, amount_paid, amount_refunded, items, created_at, updated_at)
                VALUES ({Guid.CreateVersion7()}, nextval('commerce.invoice_numbers'), {payer}, {payer}, 'Paid', {total}, 'KES', {at}, {at}, {at}, {total}, 0, {items}::jsonb, {at}, {at})
                """);
        }

        await SaleAsync(buyer.Id, 250);
        await SaleAsync(family.GuardianUser.Id, 90);

        var (offering, session) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        await SqlAsync($"""
            INSERT INTO classes.offerings (id, kind, title, grade, subject_code, topic_ids, capacity, duration_minutes, teacher_user_id, material_ids, status, created_by_user_id, created_at, updated_at)
            VALUES ({offering}, 'Group', 'National class', 7, 'mathematics', '[]', 10, 60, {teacher.Id}, '[]', 'Published', {teacher.Id}, {at}, {at})
            """);
        await SqlAsync($"""
            INSERT INTO classes.class_sessions (id, offering_id, kind, teacher_user_id, starts_at, ends_at, capacity, seats_taken, status, created_by_user_id, last_reminder, created_at, updated_at)
            VALUES ({session}, {offering}, 'Group', {teacher.Id}, {at}, {at.AddHours(1)}, 10, 1, 'Open', {teacher.Id}, 0, {at}, {at})
            """);
        foreach (var attendance in new[] { "Present", "Late", "Absent" })
        {
            await SqlAsync($"""
                INSERT INTO booking.bookings (id, session_id, offering_id, kind, teacher_user_id, learner_user_id, booked_by_user_id, starts_at, ends_at, status, requested_at, credit_returned,
                    late_cancellation, reschedules, attendance, teacher_no_show, created_at, updated_at)
                VALUES ({Guid.CreateVersion7()}, {session}, {offering}, 'Group', {teacher.Id}, {family.LearnerUser.Id}, {family.LearnerUser.Id}, {at}, {at.AddHours(1)}, 'Completed', {at}, FALSE,
                    FALSE, 0, {attendance}, FALSE, {at}, {at})
                """);
        }

        var view = await GetAsync(finance, $"counties?{August}");
        var after = County(view, Turkana);
        after.ToDictionary(x => x.Key, x => x.Value - before[x.Key]).ShouldBe(new Dictionary<string, decimal>
        {
            ["learners"] = 1, ["paying"] = 0, ["joined"] = 1, ["guardians"] = 1, ["teachers"] = 1, ["buyers"] = 1, ["attended"] = 1, ["places"] = 2, ["orders"] = 1,
            ["copies"] = 2, ["sales"] = 250,
        }, ignoreOrder: true);
        view.GetProperty("counties").GetProperty("rows").GetArrayLength().ShouldBe(48, "all 47 counties, and a row for the sale whose buyer gave none");
        County(view, 0)["sales"].ShouldBe(90);
        view.GetProperty("totals").EnumerateArray().Last().GetDecimal().ShouldBe(340);

        var csv = await CsvAsync(finance, $"counties/csv?{August}");
        (csv.Count, csv[0][11], csv[^1][0], csv[^1][11]).ShouldBe((50, "Exam paper sales (KES)", "Kenya", "340"));

        var (admin, _) = await factory.SignInAsAsync(Roles.Admin);
        var seen = await GetAsync(admin, $"counties?{August}");
        seen.GetProperty("includesMoney").GetBoolean().ShouldBeFalse();
        County(seen, Turkana).Keys.ShouldNotContain("sales");
        (await CsvAsync(admin, $"counties/csv?{August}"))[0].ShouldNotContain("Exam paper sales (KES)");
    }

    [Fact]
    public async Task Coverage_puts_subjects_with_learners_and_no_teacher_first()
    {
        var (taught, untaught) = ($"ct_{Guid.NewGuid():N}"[..20], $"cu_{Guid.NewGuid():N}"[..20]);
        var (_, teacher) = await ClassSetup.TeacherAsync(factory);
        var (_, waiting) = await ClassSetup.TeacherAsync(factory, active: false);
        var competences = JsonSerializer.Serialize(new[] { new { Grade = 7, SubjectCode = taught }, new { Grade = 8, SubjectCode = taught } });
        var unproven = JsonSerializer.Serialize(new[] { new { Grade = 7, SubjectCode = untaught } });
        await SqlAsync($"UPDATE people.teachers SET competences = {competences}::jsonb, county_code = {Lamu} WHERE user_id = {teacher.Id}");
        await SqlAsync($"UPDATE people.teachers SET competences = {unproven}::jsonb, county_code = {Lamu} WHERE user_id = {waiting.Id}");
        foreach (var county in new[] { Lamu, Turkana, Turkana })
        {
            var family = await ClassSetup.FamilyAsync(factory);
            await SqlAsync($"UPDATE people.learners SET county_code = {county}, subject_codes = ARRAY[{taught}, {untaught}] WHERE user_id = {family.LearnerUser.Id}");
        }

        var (admin, _) = await factory.SignInAsAsync(Roles.Admin);
        var view = await GetAsync(admin, "coverage?grade=7");
        var subjects = view.GetProperty("subjects").EnumerateArray().ToList();
        JsonElement Subject(string code) => subjects.Single(s => s.GetProperty("code").GetString() == code);
        static (int, int, int) Numbers(JsonElement s) => (s.GetProperty("learners").GetInt32(), s.GetProperty("teachers").GetInt32(), s.GetProperty("countiesWithoutTeacher").GetInt32());
        Numbers(Subject(taught)).ShouldBe((3, 1, 1), "a teacher of two grades counts once");
        Subject(taught).GetProperty("learnersPerTeacher").GetDecimal().ShouldBe(3);
        Numbers(Subject(untaught)).ShouldBe((3, 0, 2), "an applicant isn't a teacher yet");
        Subject(untaught).GetProperty("learnersPerTeacher").ValueKind.ShouldBe(JsonValueKind.Null);
        subjects.FindIndex(s => s.GetProperty("code").GetString() == untaught).ShouldBeLessThan(subjects.FindIndex(s => s.GetProperty("code").GetString() == taught));

        var lamu = (await GetAsync(admin, $"coverage?grade=7&county={Lamu}")).GetProperty("cells").EnumerateArray().ToList();
        lamu.ShouldAllBe(c => c.GetProperty("countyCode").GetInt32() == Lamu);
        (await CsvAsync(admin, $"coverage/csv?county={Turkana}")).ShouldContain(r => r[0] == "Turkana" && r[1] == untaught && r[2] == "2" && r[3] == "0");
        (await admin.GetAsync($"{Reports}/coverage?county=48", Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await admin.GetAsync($"{Reports}/coverage?grade=0", Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Service_levels_measure_working_hours_against_the_target()
    {
        var (admin, user) = await factory.SignInAsAsync(Roles.Admin);
        // Wednesday 14 September 2016, 10:00 in Nairobi.
        var ten = new DateTimeOffset(2016, 9, 14, 7, 0, 0, TimeSpan.Zero);
        var order = Guid.CreateVersion7();
        await SqlAsync($"""
            INSERT INTO commerce.orders (id, invoice_number, payer_id, for_user_id, status, total, currency, issued_at, due_at, amount_paid, amount_refunded, items, created_at, updated_at)
            VALUES ({order}, nextval('commerce.invoice_numbers'), {user.Id}, {user.Id}, 'Cancelled', 100, 'KES', {ten}, {ten}, 0, 0, '[]', {ten}, {ten})
            """);
        // Checked after 1 hour, after exactly 4, and the next morning after 8 working hours.
        foreach (var (code, decided, status) in new[] { ("RPC0000001", ten.AddHours(1), "Confirmed"), ("RPC0000002", ten.AddHours(4), "Rejected"), ("RPC0000003", ten.AddHours(23), "Confirmed") })
        {
            await SqlAsync($"""
                INSERT INTO commerce.payment_submissions (id, order_id, submitted_by, code, amount, phone, paid_at, status, submitted_at, decided_at, created_at, updated_at)
                VALUES ({Guid.CreateVersion7()}, {order}, {user.Id}, {code}, 100, '+254712345678', {ten}, {status}, {ten}, {decided}, {ten}, {ten})
                """);
        }

        // A help request answered in time, resolved late; another still waiting since 2016.
        foreach (var (number, replied, resolved, status) in new[] { (-1L, (DateTimeOffset?)ten.AddHours(2), (DateTimeOffset?)ten.AddDays(7), "Closed"), (-2L, (DateTimeOffset?)null, null, "New") })
        {
            await SqlAsync($"""
                INSERT INTO support.tickets (id, number, requester_user_id, category, priority, status, subject, escalated, first_response_due, first_responded_at, resolve_due, resolved_at, last_activity_at, created_at, updated_at)
                VALUES ({Guid.CreateVersion7()}, {number}, {user.Id}, 'Other', 'Normal', {status}, 'Old request', TRUE, {ten.AddHours(4)}, {replied}, {ten.AddDays(5)}, {resolved}, {ten}, {ten}, {ten})
                """);
        }

        var view = await GetAsync(admin, "service-levels?from=2016-09-01&to=2016-09-30");
        var levels = view.GetProperty("levels").EnumerateArray().ToDictionary(l => l.GetProperty("key").GetString()!);
        levels.Keys.ShouldBe(["payments", "supportReply", "supportResolved", "contentReview", "teacherReview", "schemeReview"]);
        var payments = levels["payments"];
        (payments.GetProperty("finished").GetInt32(), payments.GetProperty("onTimePercent").GetDecimal(), payments.GetProperty("medianHours").GetDecimal(), payments.GetProperty("slowestTenthHours").GetDecimal())
            .ShouldBe((3, 66.7m, 4, 8));
        (levels["supportReply"].GetProperty("finished").GetInt32(), levels["supportReply"].GetProperty("onTimePercent").GetDecimal()).ShouldBe((1, 100));
        levels["supportReply"].GetProperty("overdue").GetInt32().ShouldBeGreaterThanOrEqualTo(1);
        levels["supportReply"].GetProperty("longestWaitHours").GetDecimal().ShouldBeGreaterThan(20000, "over ten years of nine-hour days");
        (levels["supportResolved"].GetProperty("onTimePercent").GetDecimal(), levels["supportResolved"].GetProperty("medianHours").GetDecimal()).ShouldBe((0, 45));
        var content = levels["contentReview"];
        (content.GetProperty("target").ValueKind, content.GetProperty("onTimePercent").ValueKind, content.GetProperty("overdue").ValueKind)
            .ShouldBe((JsonValueKind.Null, JsonValueKind.Null, JsonValueKind.Null), "no target is set, so none is claimed");

        await SqlAsync($"DELETE FROM support.tickets WHERE number < 0");
    }
}
