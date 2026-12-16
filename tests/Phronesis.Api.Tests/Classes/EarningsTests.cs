using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Phronesis.Api.Tests.Identity;
using Phronesis.Api.Tests.Infrastructure;
using Phronesis.Application.Authorization;
using Phronesis.Domain.Classes;
using Phronesis.Domain.Commerce;
using Phronesis.Domain.Identity;
using Phronesis.Infrastructure.Persistence;

namespace Phronesis.Api.Tests.Classes;

/// <summary>Teacher earnings and payouts (P8.7, O-03, D-035).</summary>
[Collection(nameof(SharedDatabase))]
public sealed class EarningsTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
{
    private const string Link = "https://meet.google.com/abc-defg-hij";
    private static readonly string[] Days = ["Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await ClassSetup.ReleaseAsync(factory);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static async Task<JsonElement> Body(HttpResponseMessage response) => JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement;

    private static async Task<JsonElement> Ok(HttpResponseMessage response)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return await Body(response);
    }

    private static async Task<string?> Code(HttpResponseMessage response) => (await Body(response)).TryGetProperty("code", out var c) ? c.GetString() : null;

    private static DateTimeOffset At(int hour, int inDays = 2) =>
        new(NairobiTime.DateOf(DateTimeOffset.UtcNow).AddDays(inDays).ToDateTime(new TimeOnly(hour, 0)), TimeSpan.FromHours(3));

    private static string Today => NairobiTime.DateOf(DateTimeOffset.UtcNow).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// Finance sets 600 an hour one-to-one, 400 an hour plus 50 per learner for groups, and a 20% fee, dated a day back
    /// so the past sessions below are priced with it.
    /// </summary>
    private async Task<HttpClient> RatesAsync()
    {
        var (finance, _) = await factory.SignInAsAsync(Roles.FinanceAdmin);
        var set = await Ok(await finance.PutAsJsonAsync("/api/v1/admin/earnings/rates", new { oneToOnePerHour = 600, groupPerHour = 400, groupPerLearnerHour = 50, platformFeePercent = 20 }, Ct));
        var id = set.GetProperty("current").GetProperty("id").GetGuid();
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<PhronesisDbContext>().Database
            .ExecuteSqlAsync($"UPDATE classes.earnings_rates SET effective_from = {factory.Time.GetUtcNow().AddDays(-1)} WHERE id = {id}", Ct);
        return finance;
    }

    private async Task<(HttpClient Client, User User)> OpenTeacherAsync()
    {
        var (teacher, user) = await ClassSetup.TeacherAsync(factory);
        await Ok(await teacher.PutAsJsonAsync("/api/v1/teacher/availability/weekly", new
        {
            weekly = Days.Select(d => new { day = d, window = new { start = "16:00:00", end = "18:00:00" } }).ToArray(),
            minNoticeHours = 12,
            horizonDays = 28,
        }, Ct));
        return (teacher, user);
    }

    private async Task PastAsync(Guid session)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PhronesisDbContext>().Database;
        var start = DateTimeOffset.UtcNow.AddHours(-2);
        await db.ExecuteSqlAsync($"UPDATE classes.class_sessions SET starts_at = {start}, ends_at = {start.AddHours(1)} WHERE id = {session}", Ct);
        await db.ExecuteSqlAsync($"UPDATE booking.bookings SET starts_at = {start}, ends_at = {start.AddHours(1)} WHERE session_id = {session}", Ct);
    }

    /// <summary>A one-hour one-to-one class that took place two hours ago.</summary>
    private async Task<(HttpClient Learner, Guid Booking, Guid Session)> DeliveredAsync(HttpClient teacher, int hour = 16)
    {
        var offering = (await Ok(await teacher.PostAsJsonAsync("/api/v1/teacher/classes", new { title = "Fractions", grade = 7, subjectCode = "mathematics", durationMinutes = 60 }, Ct)))
            .GetProperty("id").GetGuid();
        await Ok(await teacher.PostAsync($"/api/v1/teacher/classes/{offering}/publish", null, Ct));
        var family = await ClassSetup.FamilyAsync(factory);
        await ClassSetup.GrantAsync(factory, family.LearnerUser.Id, EntitlementCatalogue.SessionCredits, 1);
        var booking = (await Ok(await family.Learner.PostAsJsonAsync($"/api/v1/classes/{offering}/bookings", new { startsAt = At(hour) }, Ct))).GetProperty("id").GetGuid();
        var session = (await Ok(await teacher.PostAsync($"/api/v1/teacher/bookings/{booking}/confirm", null, Ct))).GetProperty("sessionId").GetGuid();
        await Ok(await teacher.PutAsJsonAsync($"/api/v1/teacher/sessions/{session}/meet-link", new { meetLink = Link }, Ct));
        await PastAsync(session);
        return (family.Learner, booking, session);
    }

    private static Task<HttpResponseMessage> MarkAsync(HttpClient teacher, Guid session, params (Guid Booking, string Attendance)[] marks) =>
        teacher.PostAsJsonAsync($"/api/v1/teacher/sessions/{session}/attendance", new { marks = marks.Select(m => new { bookingId = m.Booking, attendance = m.Attendance }).ToArray() }, Ct);

    private static async Task<JsonElement> EarningsAsync(HttpClient teacher) => await Ok(await teacher.GetAsync("/api/v1/teacher/earnings", Ct));

    [Fact]
    public async Task One_to_one_classes_earn_whenever_the_credit_is_used()
    {
        await RatesAsync();
        var (teacher, _) = await OpenTeacherAsync();
        var attended = await DeliveredAsync(teacher, 16);
        var absent = await DeliveredAsync(teacher, 17);
        var excused = await DeliveredAsync(teacher, 16);

        await Ok(await MarkAsync(teacher, attended.Session, (attended.Booking, "Present")));
        await Ok(await MarkAsync(teacher, absent.Session, (absent.Booking, "Absent")));
        await Ok(await MarkAsync(teacher, excused.Session, (excused.Booking, "Excused")));

        var earnings = await EarningsAsync(teacher);
        var lines = earnings.GetProperty("lines").EnumerateArray().ToList();
        lines.Select(l => l.GetProperty("sessionId").GetGuid()).ShouldBe([attended.Session, absent.Session], ignoreOrder: true);
        lines.ShouldAllBe(l => l.GetProperty("gross").GetDecimal() == 600m && l.GetProperty("fee").GetDecimal() == 120m && l.GetProperty("net").GetDecimal() == 480m);
        lines.ShouldAllBe(l => l.GetProperty("status").GetString() == "Earned");
        earnings.GetProperty("owed").GetDecimal().ShouldBe(960m);
    }

    [Fact]
    public async Task A_group_session_earns_a_base_plus_each_learner_who_attended()
    {
        await RatesAsync();
        var (teacherClient, teacher) = await OpenTeacherAsync();
        var (admin, _) = await factory.SignInAsAsync(Roles.Admin);
        var offering = (await Ok(await admin.PostAsJsonAsync("/api/v1/admin/classes", new
        {
            kind = "Group", title = "Fractions club", grade = 7, subjectCode = "mathematics", capacity = 5, durationMinutes = 60, teacherUserId = teacher.Id,
        }, Ct))).GetProperty("id").GetGuid();
        await Ok(await admin.PostAsync($"/api/v1/admin/classes/{offering}/publish", null, Ct));
        var session = (await Ok(await admin.PostAsJsonAsync($"/api/v1/admin/classes/{offering}/sessions", new { startsAt = At(16) }, Ct))).GetProperty("id").GetGuid();

        var places = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            var family = await ClassSetup.FamilyAsync(factory);
            await ClassSetup.GrantAsync(factory, family.LearnerUser.Id, EntitlementCatalogue.GroupClasses);
            places.Add((await Ok(await family.Learner.PostAsJsonAsync($"/api/v1/classes/{offering}/bookings", new { sessionId = session }, Ct))).GetProperty("id").GetGuid());
        }

        await PastAsync(session);
        await Ok(await MarkAsync(teacherClient, session, (places[0], "Present"), (places[1], "Late")));
        var first = (await EarningsAsync(teacherClient)).GetProperty("lines").EnumerateArray().Single();
        (first.GetProperty("learners").GetInt32(), first.GetProperty("gross").GetDecimal(), first.GetProperty("net").GetDecimal()).ShouldBe((2, 500m, 400m));

        // An absent group learner adds nothing; the line stays one per session.
        await Ok(await MarkAsync(teacherClient, session, (places[2], "Absent")));
        var line = (await EarningsAsync(teacherClient)).GetProperty("lines").EnumerateArray().Single();
        (line.GetProperty("learners").GetInt32(), line.GetProperty("net").GetDecimal()).ShouldBe((2, 400m));
    }

    [Fact]
    public async Task Finance_records_a_payout_that_settles_what_is_owed_and_the_teacher_is_told()
    {
        var finance = await RatesAsync();
        var (teacher, teacherUser) = await OpenTeacherAsync();
        var delivered = await DeliveredAsync(teacher);
        await Ok(await MarkAsync(teacher, delivered.Session, (delivered.Booking, "Present")));

        var balance = (await Ok(await finance.GetAsync("/api/v1/admin/earnings/teachers", Ct))).EnumerateArray()
            .Single(b => b.GetProperty("teacher").GetProperty("userId").GetGuid() == teacherUser.Id);
        (balance.GetProperty("owed").GetDecimal(), balance.GetProperty("owedLines").GetInt32()).ShouldBe((480m, 1));

        var payouts = $"/api/v1/admin/earnings/teachers/{teacherUser.Id}/payouts";
        (await Code(await finance.PostAsJsonAsync(payouts, new { through = Today, reference = "", paidOn = Today }, Ct))).ShouldBe("common.validation_failed");
        var paid = await Ok(await finance.PostAsJsonAsync(payouts, new { through = Today, reference = "skl4abc123", paidOn = Today, note = "December, week 3" }, Ct));

        (paid.GetProperty("owed").GetDecimal(), paid.GetProperty("paidTotal").GetDecimal()).ShouldBe((0m, 480m));
        paid.GetProperty("payouts").EnumerateArray().First().GetProperty("reference").GetString().ShouldBe("SKL4ABC123");
        (await EarningsAsync(teacher)).GetProperty("lines").EnumerateArray().Single().GetProperty("status").GetString().ShouldBe("Paid");
        (await Code(await finance.PostAsJsonAsync(payouts, new { through = Today, reference = "SKL4ABC124", paidOn = Today }, Ct))).ShouldBe("classes.nothing_owed");

        await factory.DispatchOutboxAsync();
        factory.Emails.To(teacherUser.Email).ShouldContain(m => m.Subject == "Payout recorded: KES 480.00");
        (await teacher.GetAsync("/api/v1/admin/earnings/teachers", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task An_upheld_teacher_no_show_voids_the_earning_or_reverses_it_once_paid()
    {
        var finance = await RatesAsync();
        var (lead, _) = await factory.SignInAsAsync(Roles.SafeguardingLead);
        var (teacher, teacherUser) = await OpenTeacherAsync();
        var unpaid = await DeliveredAsync(teacher, 16);
        var paid = await DeliveredAsync(teacher, 17);
        await Ok(await MarkAsync(teacher, paid.Session, (paid.Booking, "Present")));
        await Ok(await finance.PostAsJsonAsync($"/api/v1/admin/earnings/teachers/{teacherUser.Id}/payouts", new { through = Today, reference = "SKL4XYZ999", paidOn = Today }, Ct));
        await Ok(await MarkAsync(teacher, unpaid.Session, (unpaid.Booking, "Present")));

        // Both missed-class reports are upheld after review.
        foreach (var (learner, booking) in new[] { (unpaid.Learner, unpaid.Booking), (paid.Learner, paid.Booking) })
        {
            var id = (await Ok(await learner.PostAsJsonAsync($"/api/v1/me/class-bookings/{booking}/report-no-show", new { description = "Nobody came." }, Ct))).GetProperty("id").GetGuid();
            await Ok(await lead.PostAsJsonAsync($"/api/v1/admin/class-incidents/{id}/resolve", new { upheld = true, note = "No teacher join recorded." }, Ct));
        }

        var earnings = await EarningsAsync(teacher);
        var lines = earnings.GetProperty("lines").EnumerateArray().ToList();
        lines.Where(l => l.GetProperty("sessionId").GetGuid() == paid.Session).Select(l => (l.GetProperty("kind").GetString(), l.GetProperty("net").GetDecimal(), l.GetProperty("status").GetString()))
            .ShouldBe([("Session", 480m, "Paid"), ("Adjustment", -480m, "Earned")], ignoreOrder: true);
        lines.Where(l => l.GetProperty("sessionId").GetGuid() == unpaid.Session).Select(l => (l.GetProperty("net").GetDecimal(), l.GetProperty("status").GetString()))
            .ShouldBe([(0m, "Void")]);
        earnings.GetProperty("owed").GetDecimal().ShouldBe(-480m, "the overpayment is taken from the next payout");
    }
}
