using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Phronesis.Api.Tests.Identity;
using Phronesis.Api.Tests.Infrastructure;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Classes;
using Phronesis.Domain.Classes;
using Phronesis.Domain.Commerce;
using Phronesis.Domain.Identity;
using Phronesis.Infrastructure.Persistence;

namespace Phronesis.Api.Tests.Classes;

/// <summary>Meet links, who sees them, reminders and class emails (P8.5).</summary>
[Collection(nameof(SharedDatabase))]
public sealed class SessionTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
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

    private async Task<(HttpClient Client, User User)> OpenTeacherAsync()
    {
        var (client, user) = await ClassSetup.TeacherAsync(factory);
        await Ok(await client.PutAsJsonAsync("/api/v1/teacher/availability/weekly", new
        {
            weekly = Days.Select(d => new { day = d, window = new { start = "16:00:00", end = "18:00:00" } }).ToArray(),
            minNoticeHours = 12,
            horizonDays = 28,
        }, Ct));
        return (client, user);
    }

    private static async Task<Guid> OneToOneAsync(HttpClient teacher)
    {
        var id = (await Ok(await teacher.PostAsJsonAsync("/api/v1/teacher/classes", new { title = "Fractions", grade = 7, subjectCode = "mathematics", durationMinutes = 60 }, Ct)))
            .GetProperty("id").GetGuid();
        await Ok(await teacher.PostAsync($"/api/v1/teacher/classes/{id}/publish", null, Ct));
        return id;
    }

    /// <summary>A one-to-one class at 16:00 two days ahead that a guardian asked for and the teacher confirmed.</summary>
    private async Task<Booked> ConfirmedAsync()
    {
        var (teacher, teacherUser) = await OpenTeacherAsync();
        var offering = await OneToOneAsync(teacher);
        var family = await ClassSetup.FamilyAsync(factory);
        await ClassSetup.GrantAsync(factory, family.LearnerUser.Id, EntitlementCatalogue.SessionCredits, 2);
        var booking = (await Ok(await family.Guardian.PostAsJsonAsync($"/api/v1/classes/{offering}/bookings",
            new { startsAt = At(16), forLearnerId = family.LearnerId, note = "Adding unlike fractions" }, Ct))).GetProperty("id").GetGuid();

        // The outbox runs every couple of seconds, so the teacher hears of the request before they act on it.
        await factory.DispatchOutboxAsync();
        var confirmed = await Ok(await teacher.PostAsync($"/api/v1/teacher/bookings/{booking}/confirm", null, Ct));
        return new Booked(teacher, teacherUser, family.Learner, family.LearnerUser, family.Guardian, family.GuardianUser, offering, booking,
            confirmed.GetProperty("sessionId").GetGuid());
    }

    private sealed record Booked(
        HttpClient Teacher, User TeacherUser, HttpClient Learner, User LearnerUser, HttpClient Guardian, User GuardianUser, Guid Offering, Guid Booking, Guid Session);

    private static async Task<JsonElement> MyBookingAsync(HttpClient client, Guid booking) =>
        (await Ok(await client.GetAsync("/api/v1/me/class-bookings", Ct))).EnumerateArray().Single(b => b.GetProperty("id").GetGuid() == booking);

    private async Task StartsInAsync(Guid session, TimeSpan from)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PhronesisDbContext>().Database;
        var start = DateTimeOffset.UtcNow + from;
        await db.ExecuteSqlAsync($"UPDATE classes.class_sessions SET starts_at = {start}, ends_at = {start.AddHours(1)} WHERE id = {session}", Ct);
        await db.ExecuteSqlAsync($"UPDATE booking.bookings SET starts_at = {start}, ends_at = {start.AddHours(1)} WHERE session_id = {session}", Ct);
    }

    private async Task RemindAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        (await scope.ServiceProvider.GetRequiredService<ICommandHandler<SendClassReminders, int>>().Handle(new SendClassReminders(), Ct)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task Adding_the_link_schedules_the_class_and_only_the_people_booked_in_see_it()
    {
        var booked = await ConfirmedAsync();
        (await MyBookingAsync(booked.Learner, booked.Booking)).GetProperty("meetLink").ValueKind.ShouldBe(JsonValueKind.Null);

        (await Code(await booked.Teacher.PutAsJsonAsync($"/api/v1/teacher/sessions/{booked.Session}/meet-link", new { meetLink = "https://zoom.us/j/123" }, Ct)))
            .ShouldBe("common.validation_failed");
        var (stranger, _) = await OpenTeacherAsync();
        (await stranger.PutAsJsonAsync($"/api/v1/teacher/sessions/{booked.Session}/meet-link", new { meetLink = Link }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        var session = await Ok(await booked.Teacher.PutAsJsonAsync($"/api/v1/teacher/sessions/{booked.Session}/meet-link", new { meetLink = "meet.google.com/ABC-DEFG-HIJ" }, Ct));
        session.GetProperty("meetLink").GetString().ShouldBe(Link);

        foreach (var client in new[] { booked.Learner, booked.Guardian })
        {
            var mine = await MyBookingAsync(client, booked.Booking);
            (mine.GetProperty("status").GetString(), mine.GetProperty("meetLink").GetString()).ShouldBe(("Scheduled", Link));
        }

        var taught = (await Ok(await booked.Teacher.GetAsync("/api/v1/teacher/sessions", Ct))).EnumerateArray().Single(s => s.GetProperty("id").GetGuid() == booked.Session);
        (taught.GetProperty("title").GetString(), taught.GetProperty("meetLink").GetString(), taught.GetProperty("seatsTaken").GetInt32()).ShouldBe(("Fractions", Link, 1));
        (await Ok(await booked.Teacher.GetAsync("/api/v1/teacher/bookings", Ct))).EnumerateArray()
            .Single(b => b.GetProperty("id").GetGuid() == booked.Booking).GetProperty("meetLink").GetString().ShouldBe(Link);

        var ready = (await MailTo(booked.LearnerUser)).Last(m => m.Subject == "Joining link ready: Fractions");
        Text(ready).ShouldContain($"/learn/classes/bookings/{booked.Booking}");
        Text(ready).ShouldNotContain(Link, Case.Insensitive, "people join through the platform, not from email");
        (await MailTo(booked.GuardianUser)).Last(m => m.Subject == "Joining link ready: Fractions").HtmlBody.ShouldContain($"/family/classes/bookings/{booked.Booking}");
    }

    [Fact]
    public async Task Requests_and_ended_bookings_never_show_the_link()
    {
        var booked = await ConfirmedAsync();
        await Ok(await booked.Teacher.PutAsJsonAsync($"/api/v1/teacher/sessions/{booked.Session}/meet-link", new { meetLink = Link }, Ct));

        await Ok(await booked.Teacher.PostAsJsonAsync($"/api/v1/teacher/bookings/{booked.Booking}/cancel", new { reason = "I'm unwell that day." }, Ct));
        var ended = await MyBookingAsync(booked.Learner, booked.Booking);
        (ended.GetProperty("status").GetString(), ended.GetProperty("meetLink").ValueKind).ShouldBe(("Cancelled", JsonValueKind.Null));
        (await Code(await booked.Teacher.PutAsJsonAsync($"/api/v1/teacher/sessions/{booked.Session}/meet-link", new { meetLink = Link }, Ct)))
            .ShouldBe("classes.session_cancelled");

        // A fresh request at another time: no link, even from the teacher's own list.
        var request = (await Ok(await booked.Learner.PostAsJsonAsync($"/api/v1/classes/{booked.Offering}/bookings", new { startsAt = At(17) }, Ct))).GetProperty("id").GetGuid();
        (await MyBookingAsync(booked.Learner, request)).GetProperty("meetLink").ValueKind.ShouldBe(JsonValueKind.Null);
    }

    [Fact]
    public async Task Staff_add_a_group_link_and_later_places_are_scheduled_at_once()
    {
        var (_, teacher) = await OpenTeacherAsync();
        var (admin, _) = await factory.SignInAsAsync(Roles.Admin);
        var offering = (await Ok(await admin.PostAsJsonAsync("/api/v1/admin/classes", new
        {
            kind = "Group", title = "Fractions club", grade = 7, subjectCode = "mathematics", capacity = 5, durationMinutes = 60, teacherUserId = teacher.Id,
        }, Ct))).GetProperty("id").GetGuid();
        await Ok(await admin.PostAsync($"/api/v1/admin/classes/{offering}/publish", null, Ct));
        var session = (await Ok(await admin.PostAsJsonAsync($"/api/v1/admin/classes/{offering}/sessions", new { startsAt = At(16) }, Ct))).GetProperty("id").GetGuid();

        var family = await ClassSetup.FamilyAsync(factory);
        await ClassSetup.GrantAsync(factory, family.LearnerUser.Id, EntitlementCatalogue.GroupClasses);
        var early = await Ok(await family.Learner.PostAsJsonAsync($"/api/v1/classes/{offering}/bookings", new { sessionId = session }, Ct));
        early.GetProperty("status").GetString().ShouldBe("Confirmed");

        await Ok(await admin.PutAsJsonAsync($"/api/v1/admin/classes/{offering}/sessions/{session}/meet-link", new { meetLink = Link }, Ct));
        (await admin.PutAsJsonAsync($"/api/v1/admin/classes/{Guid.NewGuid()}/sessions/{session}/meet-link", new { meetLink = Link }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await MyBookingAsync(family.Learner, early.GetProperty("id").GetGuid())).GetProperty("status").GetString().ShouldBe("Scheduled");

        var other = await ClassSetup.FamilyAsync(factory);
        await ClassSetup.GrantAsync(factory, other.LearnerUser.Id, EntitlementCatalogue.GroupClasses);
        var late = await Ok(await other.Learner.PostAsJsonAsync($"/api/v1/classes/{offering}/bookings", new { sessionId = session }, Ct));
        (late.GetProperty("status").GetString(), late.GetProperty("meetLink").GetString()).ShouldBe(("Scheduled", Link));

        // Browsing learners see the session, but not its link.
        var listed = (await Ok(await other.Learner.GetAsync($"/api/v1/classes/{offering}/sessions", Ct))).EnumerateArray().Single();
        listed.GetProperty("meetLink").ValueKind.ShouldBe(JsonValueKind.Null);
        (await Ok(await admin.GetAsync($"/api/v1/admin/classes/{offering}/sessions", Ct))).EnumerateArray().Single().GetProperty("meetLink").GetString().ShouldBe(Link);

        (await MailTo(teacher)).ShouldContain(m => m.Subject == "Meet link added: Fractions club");
    }

    [Fact]
    public async Task Reminders_go_out_once_per_stage_and_tell_the_teacher_the_link_is_missing()
    {
        var booked = await ConfirmedAsync();
        await StartsInAsync(booked.Session, TimeSpan.FromMinutes(90));

        await RemindAsync();
        await RemindAsync();

        var teacherMail = (await MailTo(booked.TeacherUser)).Where(m => m.Subject.StartsWith("Add the Meet link: Fractions", StringComparison.Ordinal)).ToList();
        teacherMail.ShouldHaveSingleItem().HtmlBody.ShouldContain($"/teach/classes/sessions/{booked.Session}");
        var learnerMail = (await MailTo(booked.LearnerUser)).Where(m => m.Subject.StartsWith("Reminder: Fractions", StringComparison.Ordinal)).ToList();
        Text(learnerMail.ShouldHaveSingleItem()).ShouldContain("hasn't added the joining link yet");
        Text((await MailTo(booked.GuardianUser)).Single(m => m.Subject.StartsWith("Reminder: Fractions", StringComparison.Ordinal)))
            .ShouldContain($"{booked.LearnerUser.DisplayName}'s class");

        // With the link in, the last reminder is an ordinary one.
        await Ok(await booked.Teacher.PutAsJsonAsync($"/api/v1/teacher/sessions/{booked.Session}/meet-link", new { meetLink = Link }, Ct));
        await StartsInAsync(booked.Session, TimeSpan.FromMinutes(10));
        await RemindAsync();

        (await MailTo(booked.TeacherUser)).Count(m => m.Subject.StartsWith("Reminder: Fractions", StringComparison.Ordinal)).ShouldBe(1);
        (await MailTo(booked.LearnerUser)).Count(m => m.Subject.StartsWith("Reminder: Fractions", StringComparison.Ordinal)).ShouldBe(2);
    }

    [Fact]
    public async Task Requests_confirmations_cancellations_and_moves_are_emailed()
    {
        var booked = await ConfirmedAsync();

        var request = (await MailTo(booked.TeacherUser)).Single(m => m.Subject == "Class request: Fractions");
        Text(request).ShouldContain("Adding unlike fractions");
        Text(request).ShouldContain($"/teach/classes/bookings/{booked.Booking}");
        Text((await MailTo(booked.LearnerUser)).Single(m => m.Subject == "Class confirmed: Fractions")).ShouldContain("one session credit was used");
        Text((await MailTo(booked.GuardianUser)).Single(m => m.Subject == "Class confirmed: Fractions")).ShouldContain($"{booked.LearnerUser.DisplayName}'s place");

        await Ok(await booked.Teacher.PostAsJsonAsync($"/api/v1/teacher/bookings/{booked.Booking}/reschedule", new { startsAt = At(17) }, Ct));
        Text((await MailTo(booked.LearnerUser)).Single(m => m.Subject == "Class moved: Fractions")).ShouldContain("to ");
        (await MailTo(booked.TeacherUser)).ShouldNotContain(m => m.Subject == "Class moved: Fractions", "they moved it themselves");

        await Ok(await booked.Learner.PostAsJsonAsync($"/api/v1/me/class-bookings/{booked.Booking}/cancel", new { reason = "Exam that week." }, Ct));
        var cancelled = Text((await MailTo(booked.TeacherUser)).Single(m => m.Subject == "Class cancelled: Fractions"));
        cancelled.ShouldContain("Exam that week.");
        (await MailTo(booked.LearnerUser)).ShouldNotContain(m => m.Subject == "Class cancelled: Fractions", "the learner cancelled it themselves");
    }

    [Fact]
    public async Task A_teacher_cancellation_tells_the_learner_why_and_that_the_credit_is_back()
    {
        var booked = await ConfirmedAsync();

        await Ok(await booked.Teacher.PostAsJsonAsync($"/api/v1/teacher/bookings/{booked.Booking}/cancel", new { reason = "I'm unwell that day." }, Ct));

        var email = Text((await MailTo(booked.LearnerUser)).Single(m => m.Subject == "Class cancelled: Fractions"));
        email.ShouldContain("I'm unwell that day.");
        email.ShouldContain("The session credit has been returned.");
    }
}
