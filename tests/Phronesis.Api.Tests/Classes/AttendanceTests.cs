using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Phronesis.Api.Tests.Identity;
using Phronesis.Api.Tests.Infrastructure;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Domain.Classes;
using Phronesis.Domain.Commerce;
using Phronesis.Domain.Identity;
using Phronesis.Infrastructure.Persistence;

namespace Phronesis.Api.Tests.Classes;

/// <summary>Joining through the platform, attendance, notes, feedback, missed-class reports and concerns (P8.6, O-05).</summary>
[Collection(nameof(SharedDatabase))]
public sealed class AttendanceTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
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

    private async Task<IReadOnlyList<EmailMessage>> MailTo(User user)
    {
        await factory.DispatchOutboxAsync();
        return factory.Emails.To(user.Email);
    }

    private static string Text(EmailMessage message) => WebUtility.HtmlDecode(message.HtmlBody);

    private sealed record Booked(HttpClient Teacher, User TeacherUser, HttpClient Learner, User LearnerUser, Guid Booking, Guid Session);

    /// <summary>A scheduled one-to-one class (credit used, Meet link in), starting <paramref name="startsIn"/> from now.</summary>
    private async Task<Booked> ScheduledAsync(TimeSpan startsIn, bool link = true)
    {
        var (teacher, teacherUser) = await ClassSetup.TeacherAsync(factory);
        await Ok(await teacher.PutAsJsonAsync("/api/v1/teacher/availability/weekly", new
        {
            weekly = Days.Select(d => new { day = d, window = new { start = "16:00:00", end = "18:00:00" } }).ToArray(),
            minNoticeHours = 12,
            horizonDays = 28,
        }, Ct));
        var offering = (await Ok(await teacher.PostAsJsonAsync("/api/v1/teacher/classes", new { title = "Fractions", grade = 7, subjectCode = "mathematics", durationMinutes = 60 }, Ct)))
            .GetProperty("id").GetGuid();
        await Ok(await teacher.PostAsync($"/api/v1/teacher/classes/{offering}/publish", null, Ct));

        var family = await ClassSetup.FamilyAsync(factory);
        await ClassSetup.GrantAsync(factory, family.LearnerUser.Id, EntitlementCatalogue.SessionCredits, 1);
        var booking = (await Ok(await family.Learner.PostAsJsonAsync($"/api/v1/classes/{offering}/bookings", new { startsAt = At(16) }, Ct))).GetProperty("id").GetGuid();
        var session = (await Ok(await teacher.PostAsync($"/api/v1/teacher/bookings/{booking}/confirm", null, Ct))).GetProperty("sessionId").GetGuid();
        if (link)
        {
            await Ok(await teacher.PutAsJsonAsync($"/api/v1/teacher/sessions/{session}/meet-link", new { meetLink = Link }, Ct));
        }

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PhronesisDbContext>().Database;
        var start = DateTimeOffset.UtcNow + startsIn;
        await db.ExecuteSqlAsync($"UPDATE classes.class_sessions SET starts_at = {start}, ends_at = {start.AddHours(1)} WHERE id = {session}", Ct);
        await db.ExecuteSqlAsync($"UPDATE booking.bookings SET starts_at = {start}, ends_at = {start.AddHours(1)} WHERE id = {booking}", Ct);
        return new Booked(teacher, teacherUser, family.Learner, family.LearnerUser, booking, session);
    }

    private static async Task<JsonElement> MineAsync(HttpClient client, Guid booking) =>
        (await Ok(await client.GetAsync("/api/v1/me/class-bookings", Ct))).EnumerateArray().Single(b => b.GetProperty("id").GetGuid() == booking);

    private static Task<HttpResponseMessage> MarkAsync(Booked b, string attendance) =>
        b.Teacher.PostAsJsonAsync($"/api/v1/teacher/sessions/{b.Session}/attendance", new { marks = new[] { new { bookingId = b.Booking, attendance } } }, Ct);

    [Fact]
    public async Task A_teacher_still_sees_last_weeks_sessions_to_mark_but_not_older_ones()
    {
        var recent = await ScheduledAsync(TimeSpan.FromDays(-3));
        var old = await ScheduledAsync(TimeSpan.FromDays(-9));

        var recentList = (await Ok(await recent.Teacher.GetAsync("/api/v1/teacher/sessions", Ct))).EnumerateArray().Select(s => s.GetProperty("id").GetGuid()).ToList();
        recentList.ShouldContain(recent.Session);
        var oldList = (await Ok(await old.Teacher.GetAsync("/api/v1/teacher/sessions", Ct))).EnumerateArray().Select(s => s.GetProperty("id").GetGuid()).ToList();
        oldList.ShouldNotContain(old.Session);

        (await MarkAsync(recent, "Present")).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Learners_and_teachers_join_through_the_platform_in_the_window_and_each_join_is_recorded()
    {
        var early = await ScheduledAsync(TimeSpan.FromHours(2));
        (await Code(await early.Learner.PostAsync($"/api/v1/me/class-bookings/{early.Booking}/join", null, Ct))).ShouldBe("classes.not_joinable_yet");
        (await Code(await early.Teacher.PostAsync($"/api/v1/teacher/sessions/{early.Session}/join", null, Ct))).ShouldBe("classes.not_joinable_yet");

        var noLink = await ScheduledAsync(TimeSpan.FromMinutes(5), link: false);
        (await Code(await noLink.Learner.PostAsync($"/api/v1/me/class-bookings/{noLink.Booking}/join", null, Ct))).ShouldBe("classes.link_missing");

        var soon = await ScheduledAsync(TimeSpan.FromMinutes(10));
        var (stranger, _) = await factory.SignInAsAsync(Roles.Learner);
        (await stranger.PostAsync($"/api/v1/me/class-bookings/{soon.Booking}/join", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        (await Ok(await soon.Learner.PostAsync($"/api/v1/me/class-bookings/{soon.Booking}/join", null, Ct))).GetProperty("meetLink").GetString().ShouldBe(Link);
        await Ok(await soon.Learner.PostAsync($"/api/v1/me/class-bookings/{soon.Booking}/join", null, Ct));
        (await Ok(await soon.Teacher.PostAsync($"/api/v1/teacher/sessions/{soon.Session}/join", null, Ct))).GetProperty("meetLink").GetString().ShouldBe(Link);

        var detail = await Ok(await soon.Teacher.GetAsync($"/api/v1/teacher/sessions/{soon.Session}", Ct));
        detail.GetProperty("joins").EnumerateArray().Select(j => j.GetProperty("party").GetString()).ShouldBe(["Learner", "Learner", "Teacher"]);
        detail.GetProperty("bookings").EnumerateArray().Single().GetProperty("id").GetGuid().ShouldBe(soon.Booking);

        var over = await ScheduledAsync(TimeSpan.FromHours(-2));
        (await Code(await over.Learner.PostAsync($"/api/v1/me/class-bookings/{over.Booking}/join", null, Ct))).ShouldBe("classes.class_over");
    }

    [Fact]
    public async Task The_teacher_marks_attendance_and_writes_notes_and_the_learner_rates_the_class()
    {
        var b = await ScheduledAsync(TimeSpan.FromHours(-2));
        (await Code(await b.Teacher.PostAsJsonAsync($"/api/v1/teacher/sessions/{b.Session}/attendance", new { marks = new[] { new { bookingId = Guid.NewGuid(), attendance = "Present" } } }, Ct)))
            .ShouldBe("common.validation_failed");
        (await Code(await b.Learner.PostAsJsonAsync($"/api/v1/me/class-bookings/{b.Booking}/feedback", new { rating = 5 }, Ct))).ShouldBe("classes.feedback_not_open");

        var marked = await Ok(await MarkAsync(b, "Present"));
        marked.GetProperty("bookings").EnumerateArray().Single().GetProperty("status").GetString().ShouldBe("Completed");
        (await Code(await MarkAsync(b, "Absent"))).ShouldBe("classes.attendance_not_open");
        await Ok(await b.Teacher.PutAsJsonAsync($"/api/v1/teacher/sessions/{b.Session}/notes", new { notes = "Adding unlike fractions. Practise page 12." }, Ct));

        var mine = await MineAsync(b.Learner, b.Booking);
        (mine.GetProperty("attendance").GetString(), mine.GetProperty("sessionNotes").GetString()).ShouldBe(("Present", "Adding unlike fractions. Practise page 12."));
        Text((await MailTo(b.LearnerUser)).Single(m => m.Subject == "How was it? Fractions")).ShouldContain("never published");

        var rated = await Ok(await b.Learner.PostAsJsonAsync($"/api/v1/me/class-bookings/{b.Booking}/feedback", new { rating = 4, comment = "Clear and patient." }, Ct));
        rated.GetProperty("feedbackRating").GetInt32().ShouldBe(4);
        (await Code(await b.Learner.PostAsJsonAsync($"/api/v1/me/class-bookings/{b.Booking}/feedback", new { rating = 5 }, Ct))).ShouldBe("classes.feedback_given");

        var seen = (await Ok(await b.Teacher.GetAsync($"/api/v1/teacher/sessions/{b.Session}", Ct))).GetProperty("bookings").EnumerateArray().Single();
        (seen.GetProperty("feedbackRating").GetInt32(), seen.GetProperty("feedbackComment").GetString()).ShouldBe((4, "Clear and patient."));
        (await ClassSetup.CreditsLeftAsync(factory, b.LearnerUser.Id)).ShouldBe(0, "attending uses the credit");
    }

    [Fact]
    public async Task An_absent_learner_uses_the_credit_and_an_excused_one_gets_it_back()
    {
        var absent = await ScheduledAsync(TimeSpan.FromHours(-2));
        (await Ok(await MarkAsync(absent, "Absent"))).GetProperty("bookings").EnumerateArray().Single().GetProperty("status").GetString().ShouldBe("NoShow");
        (await ClassSetup.CreditsLeftAsync(factory, absent.LearnerUser.Id)).ShouldBe(0);
        Text((await MailTo(absent.LearnerUser)).Single(m => m.Subject == "Marked absent: Fractions")).ShouldContain("report it from the class page");

        var excused = await ScheduledAsync(TimeSpan.FromHours(-2));
        (await Ok(await MarkAsync(excused, "Excused"))).GetProperty("bookings").EnumerateArray().Single().GetProperty("creditReturned").GetBoolean().ShouldBeTrue();
        (await ClassSetup.CreditsLeftAsync(factory, excused.LearnerUser.Id)).ShouldBe(1);

        var future = await ScheduledAsync(TimeSpan.FromHours(3));
        (await Code(await MarkAsync(future, "Present"))).ShouldBe("classes.class_not_started");
    }

    [Fact]
    public async Task A_missed_class_goes_to_safeguarding_and_upholding_it_returns_the_credit()
    {
        var (lead, leadUser) = await factory.SignInAsAsync(Roles.SafeguardingLead);
        var b = await ScheduledAsync(TimeSpan.FromHours(-2));
        await Ok(await MarkAsync(b, "Absent"));

        var incident = await Ok(await b.Learner.PostAsJsonAsync($"/api/v1/me/class-bookings/{b.Booking}/report-no-show", new { description = "We waited 30 minutes; nobody came." }, Ct));
        (incident.GetProperty("kind").GetString(), incident.GetProperty("status").GetString()).ShouldBe(("TeacherNoShow", "Open"));
        var id = incident.GetProperty("id").GetGuid();
        (await Code(await b.Learner.PostAsJsonAsync($"/api/v1/me/class-bookings/{b.Booking}/report-no-show", new { description = "Again" }, Ct))).ShouldBe("classes.already_reported");

        var alert = (await MailTo(leadUser)).Single(m => m.Subject == "Missed class reported: Fractions");
        Text(alert).ShouldContain("nobody came");
        Text(alert).ShouldContain($"/staff/classes/incidents/{id}");

        (await Ok(await lead.GetAsync("/api/v1/admin/class-incidents?status=Open", Ct))).EnumerateArray().ShouldContain(i => i.GetProperty("id").GetGuid() == id);
        var detail = await Ok(await lead.GetAsync($"/api/v1/admin/class-incidents/{id}", Ct));
        detail.GetProperty("joins").GetArrayLength().ShouldBe(0, "neither side joined through the platform");

        (await Code(await lead.PostAsJsonAsync($"/api/v1/admin/class-incidents/{id}/resolve", new { upheld = true, note = "" }, Ct))).ShouldBe("common.validation_failed");
        var resolved = await Ok(await lead.PostAsJsonAsync($"/api/v1/admin/class-incidents/{id}/resolve", new { upheld = true, note = "No teacher join recorded; teacher confirmed they missed it." }, Ct));
        resolved.GetProperty("incident").GetProperty("status").GetString().ShouldBe("Upheld");
        (await Code(await lead.PostAsJsonAsync($"/api/v1/admin/class-incidents/{id}/resolve", new { upheld = false, note = "x" }, Ct))).ShouldBe("classes.incident_resolved");

        var mine = await MineAsync(b.Learner, b.Booking);
        (mine.GetProperty("status").GetString(), mine.GetProperty("teacherNoShow").GetBoolean(), mine.GetProperty("creditReturned").GetBoolean()).ShouldBe(("Cancelled", true, true));
        (await ClassSetup.CreditsLeftAsync(factory, b.LearnerUser.Id)).ShouldBe(1);

        var learnerMail = await MailTo(b.LearnerUser);
        learnerMail.ShouldContain(m => m.Subject == "Your missed class report: Fractions");
        learnerMail.ShouldContain(m => m.Subject == "Class not held: Fractions");
        (await MailTo(b.TeacherUser)).ShouldContain(m => m.Subject == "Missed class recorded: Fractions");
    }

    [Fact]
    public async Task A_missed_class_cannot_be_reported_before_the_teacher_is_late()
    {
        var b = await ScheduledAsync(TimeSpan.FromMinutes(-5));
        (await Code(await b.Learner.PostAsJsonAsync($"/api/v1/me/class-bookings/{b.Booking}/report-no-show", new { description = "Not here yet" }, Ct)))
            .ShouldBe("classes.no_show_not_open");
    }

    [Fact]
    public async Task Teachers_raise_concerns_that_safeguarding_can_dismiss()
    {
        var (lead, _) = await factory.SignInAsAsync(Roles.SafeguardingLead);
        var b = await ScheduledAsync(TimeSpan.FromHours(-2));

        var concern = await Ok(await b.Teacher.PostAsJsonAsync($"/api/v1/teacher/sessions/{b.Session}/concerns", new { description = "The learner asked for my WhatsApp number." }, Ct));
        concern.GetProperty("raisedBy").GetString().ShouldBe("Teacher");
        var (other, _) = await ClassSetup.TeacherAsync(factory);
        (await other.PostAsJsonAsync($"/api/v1/teacher/sessions/{b.Session}/concerns", new { description = "x" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        var id = concern.GetProperty("id").GetGuid();
        await Ok(await lead.PostAsJsonAsync($"/api/v1/admin/class-incidents/{id}/resolve", new { upheld = false, note = "Reminded the family of the class rules." }, Ct));

        var reply = Text((await MailTo(b.TeacherUser)).Single(m => m.Subject == "Your concern report: Fractions"));
        reply.ShouldContain("Reminded the family of the class rules.");
        (await MineAsync(b.Learner, b.Booking)).GetProperty("status").GetString().ShouldBe("Scheduled", "a dismissed concern changes nothing");
    }
}
