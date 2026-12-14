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

/// <summary>Cancelling and moving classes (P8.4, O-05), and what happens to the credit.</summary>
[Collection(nameof(SharedDatabase))]
public sealed class RescheduleTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
{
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

    private async Task<(HttpClient Learner, User User)> LearnerAsync(int credits = 0, bool group = false)
    {
        var family = await ClassSetup.FamilyAsync(factory);
        if (credits > 0)
        {
            await ClassSetup.GrantAsync(factory, family.LearnerUser.Id, EntitlementCatalogue.SessionCredits, credits);
        }

        if (group)
        {
            await ClassSetup.GrantAsync(factory, family.LearnerUser.Id, EntitlementCatalogue.GroupClasses);
        }

        return (family.Learner, family.LearnerUser);
    }

    /// <summary>A confirmed one-to-one class at 16:00 two days ahead, using the learner's only credit.</summary>
    private async Task<(HttpClient Teacher, Guid Offering, HttpClient Learner, User LearnerUser, Guid Booking)> ConfirmedAsync()
    {
        var (teacher, _) = await OpenTeacherAsync();
        var offering = await OneToOneAsync(teacher);
        var (learner, user) = await LearnerAsync(credits: 1);
        var id = (await Ok(await learner.PostAsJsonAsync($"/api/v1/classes/{offering}/bookings", new { startsAt = At(16) }, Ct))).GetProperty("id").GetGuid();
        await Ok(await teacher.PostAsync($"/api/v1/teacher/bookings/{id}/confirm", null, Ct));
        (await ClassSetup.CreditsLeftAsync(factory, user.Id)).ShouldBe(0);
        return (teacher, offering, learner, user, id);
    }

    private static async Task<List<DateTimeOffset>> TimesAsync(HttpClient client, Guid offering, int inDays = 2) =>
        (await Ok(await client.GetAsync($"/api/v1/classes/{offering}/times?from={NairobiTime.DateOf(DateTimeOffset.UtcNow).AddDays(inDays):yyyy-MM-dd}&days=1", Ct)))
            .GetProperty("starts").EnumerateArray().Select(s => s.GetDateTimeOffset()).ToList();

    private async Task StartsSoonAsync(Guid booking)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var start = DateTimeOffset.UtcNow.AddHours(5);
        await scope.ServiceProvider.GetRequiredService<PhronesisDbContext>().Database
            .ExecuteSqlAsync($"UPDATE booking.bookings SET starts_at = {start}, ends_at = {start.AddHours(1)} WHERE id = {booking}", Ct);
    }

    [Fact]
    public async Task Cancelling_a_day_or_more_ahead_returns_the_credit_and_frees_the_time()
    {
        var (_, offering, learner, user, booking) = await ConfirmedAsync();
        (await TimesAsync(learner, offering)).ShouldNotContain(At(16));

        var cancelled = await Ok(await learner.PostAsJsonAsync($"/api/v1/me/class-bookings/{booking}/cancel", new { }, Ct));

        (cancelled.GetProperty("status").GetString(), cancelled.GetProperty("creditReturned").GetBoolean(), cancelled.GetProperty("lateCancellation").GetBoolean())
            .ShouldBe(("Cancelled", true, false));
        cancelled.GetProperty("freeCancellationUntil").GetDateTimeOffset().ShouldBe(At(16).AddHours(-24));
        (await ClassSetup.CreditsLeftAsync(factory, user.Id)).ShouldBe(1);
        (await TimesAsync(learner, offering)).ShouldContain(At(16));
        (await Code(await learner.PostAsJsonAsync($"/api/v1/me/class-bookings/{booking}/cancel", new { }, Ct))).ShouldBe("classes.booking_ended");
    }

    [Fact]
    public async Task Cancelling_inside_a_day_uses_the_credit()
    {
        var (_, _, learner, user, booking) = await ConfirmedAsync();
        await StartsSoonAsync(booking);

        var cancelled = await Ok(await learner.PostAsJsonAsync($"/api/v1/me/class-bookings/{booking}/cancel", new { reason = "Unwell" }, Ct));

        (cancelled.GetProperty("creditReturned").GetBoolean(), cancelled.GetProperty("lateCancellation").GetBoolean()).ShouldBe((false, true));
        (await ClassSetup.CreditsLeftAsync(factory, user.Id)).ShouldBe(0);
        (await Code(await learner.PostAsJsonAsync($"/api/v1/me/class-bookings/{booking}/reschedule", new { startsAt = At(17) }, Ct))).ShouldBe("classes.booking_not_confirmed");
    }

    [Fact]
    public async Task A_teacher_or_staff_cancellation_always_returns_the_credit()
    {
        var (teacher, _, _, user, booking) = await ConfirmedAsync();
        await StartsSoonAsync(booking);

        (await Code(await teacher.PostAsJsonAsync($"/api/v1/teacher/bookings/{booking}/cancel", new { }, Ct))).ShouldBe("common.validation_failed");
        var (otherTeacher, _) = await ClassSetup.TeacherAsync(factory);
        (await otherTeacher.PostAsJsonAsync($"/api/v1/teacher/bookings/{booking}/cancel", new { reason = "x" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        var cancelled = await Ok(await teacher.PostAsJsonAsync($"/api/v1/teacher/bookings/{booking}/cancel", new { reason = "Called to a staff meeting." }, Ct));
        (cancelled.GetProperty("cancelledBy").GetString(), cancelled.GetProperty("creditReturned").GetBoolean()).ShouldBe(("Teacher", true));
        (await ClassSetup.CreditsLeftAsync(factory, user.Id)).ShouldBe(1);

        var second = await ConfirmedAsync();
        var (admin, _) = await factory.SignInAsAsync(Roles.Admin);
        (await Ok(await admin.PostAsJsonAsync($"/api/v1/admin/class-bookings/{second.Booking}/cancel", new { reason = "The teacher is unwell." }, Ct)))
            .GetProperty("cancelledBy").GetString().ShouldBe("Staff");
        (await ClassSetup.CreditsLeftAsync(factory, second.LearnerUser.Id)).ShouldBe(1);
    }

    [Fact]
    public async Task A_request_is_withdrawn_without_touching_credits()
    {
        var (teacher, _) = await OpenTeacherAsync();
        var offering = await OneToOneAsync(teacher);
        var (learner, user) = await LearnerAsync(credits: 1);
        var id = (await Ok(await learner.PostAsJsonAsync($"/api/v1/classes/{offering}/bookings", new { startsAt = At(16) }, Ct))).GetProperty("id").GetGuid();

        var withdrawn = await Ok(await learner.PostAsJsonAsync($"/api/v1/me/class-bookings/{id}/cancel", new { }, Ct));

        (withdrawn.GetProperty("status").GetString(), withdrawn.GetProperty("cancelReason").GetString()).ShouldBe(("Cancelled", "Request withdrawn."));
        (await ClassSetup.CreditsLeftAsync(factory, user.Id)).ShouldBe(1);
        (await TimesAsync(learner, offering)).ShouldContain(At(16));
        var (stranger, _) = await LearnerAsync();
        (await stranger.PostAsJsonAsync($"/api/v1/me/class-bookings/{id}/cancel", new { }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_learner_moves_a_one_to_one_class_to_another_open_time_twice_at_most_keeping_the_credit()
    {
        var (teacher, offering, learner, user, booking) = await ConfirmedAsync();
        var reschedule = $"/api/v1/me/class-bookings/{booking}/reschedule";

        (await Code(await learner.PostAsJsonAsync(reschedule, new { startsAt = At(10, inDays: 3) }, Ct))).ShouldBe("common.validation_failed");
        var (other, _) = await LearnerAsync(credits: 1);
        await Ok(await other.PostAsJsonAsync($"/api/v1/classes/{offering}/bookings", new { startsAt = At(16, inDays: 3) }, Ct));
        (await Code(await learner.PostAsJsonAsync(reschedule, new { startsAt = At(16, inDays: 3) }, Ct))).ShouldBe("classes.teacher_busy");

        var moved = await Ok(await learner.PostAsJsonAsync(reschedule, new { startsAt = At(17, inDays: 3) }, Ct));
        (moved.GetProperty("startsAt").GetDateTimeOffset(), moved.GetProperty("reschedules").GetInt32(), moved.GetProperty("status").GetString(), moved.GetProperty("usedCredit").GetBoolean())
            .ShouldBe((At(17, inDays: 3), 1, "Confirmed", true));
        (await ClassSetup.CreditsLeftAsync(factory, user.Id)).ShouldBe(0);
        (await TimesAsync(learner, offering)).ShouldContain(At(16), "the old time is free again");
        (await TimesAsync(learner, offering, inDays: 3)).ShouldBeEmpty("16:00 is requested by another learner and 17:00 is now ours");

        await Ok(await learner.PostAsJsonAsync(reschedule, new { startsAt = At(16, inDays: 4) }, Ct));
        (await Code(await learner.PostAsJsonAsync(reschedule, new { startsAt = At(17, inDays: 4) }, Ct))).ShouldBe("classes.moved_too_often");
        (await Ok(await teacher.PostAsJsonAsync($"/api/v1/teacher/bookings/{booking}/reschedule", new { startsAt = At(17, inDays: 4) }, Ct)))
            .GetProperty("startsAt").GetDateTimeOffset().ShouldBe(At(17, inDays: 4), "the teacher isn't limited");
    }

    [Fact]
    public async Task A_learner_cannot_move_a_class_inside_a_day()
    {
        var (_, _, learner, _, booking) = await ConfirmedAsync();
        await StartsSoonAsync(booking);

        (await Code(await learner.PostAsJsonAsync($"/api/v1/me/class-bookings/{booking}/reschedule", new { startsAt = At(17, inDays: 3) }, Ct))).ShouldBe("classes.too_late_to_move");
    }

    [Fact]
    public async Task Group_places_move_between_sessions_and_staff_move_or_cancel_whole_sessions()
    {
        var (_, teacher) = await OpenTeacherAsync();
        var (admin, _) = await factory.SignInAsAsync(Roles.Admin);
        var offering = (await Ok(await admin.PostAsJsonAsync("/api/v1/admin/classes", new { kind = "Group", title = "Club", grade = 7, subjectCode = "mathematics", capacity = 2, durationMinutes = 60, teacherUserId = teacher.Id }, Ct)))
            .GetProperty("id").GetGuid();
        await Ok(await admin.PostAsync($"/api/v1/admin/classes/{offering}/publish", null, Ct));
        var sessions = $"/api/v1/admin/classes/{offering}/sessions";
        var monday = (await Ok(await admin.PostAsJsonAsync(sessions, new { startsAt = At(16) }, Ct))).GetProperty("id").GetGuid();
        var tuesday = (await Ok(await admin.PostAsJsonAsync(sessions, new { startsAt = At(16, inDays: 3) }, Ct))).GetProperty("id").GetGuid();

        var (a, _) = await LearnerAsync(group: true);
        var (b, _) = await LearnerAsync(group: true);
        var (c, _) = await LearnerAsync(group: true);
        var book = $"/api/v1/classes/{offering}/bookings";
        var aBooking = (await Ok(await a.PostAsJsonAsync(book, new { sessionId = monday }, Ct))).GetProperty("id").GetGuid();
        await Ok(await b.PostAsJsonAsync(book, new { sessionId = tuesday }, Ct));
        await Ok(await c.PostAsJsonAsync(book, new { sessionId = tuesday }, Ct));

        (await Code(await a.PostAsJsonAsync($"/api/v1/me/class-bookings/{aBooking}/reschedule", new { sessionId = tuesday }, Ct))).ShouldBe("classes.session_full");
        await Ok(await c.PostAsJsonAsync($"/api/v1/me/class-bookings/{(await Ok(await c.GetAsync("/api/v1/me/class-bookings", Ct)))[0].GetProperty("id").GetGuid()}/reschedule", new { sessionId = monday }, Ct));
        var seats = (await Ok(await a.GetAsync($"/api/v1/classes/{offering}/sessions", Ct))).EnumerateArray().ToDictionary(s => s.GetProperty("id").GetGuid(), s => s.GetProperty("seatsLeft").GetInt32());
        (seats[monday], seats[tuesday]).ShouldBe((0, 1));

        var moved = await Ok(await admin.PostAsJsonAsync($"{sessions}/{monday}/move", new { startsAt = At(17) }, Ct));
        moved.GetProperty("startsAt").GetDateTimeOffset().ShouldBe(At(17));
        (await Ok(await a.GetAsync("/api/v1/me/class-bookings", Ct)))[0].GetProperty("startsAt").GetDateTimeOffset().ShouldBe(At(17), "places move with the session");

        (await Code(await admin.PostAsJsonAsync($"{sessions}/{monday}/cancel", new { reason = "" }, Ct))).ShouldBe("common.validation_failed");
        (await Ok(await admin.PostAsJsonAsync($"{sessions}/{monday}/cancel", new { reason = "The teacher is unwell." }, Ct))).GetProperty("status").GetString().ShouldBe("Cancelled");
        var ended = await Ok(await admin.GetAsync($"{sessions}/{monday}/bookings", Ct));
        ended.EnumerateArray().Select(x => $"{x.GetProperty("status").GetString()} by {x.GetProperty("cancelledBy").GetString()}").Distinct().ShouldBe(["Cancelled by Staff"]);
        ended.GetArrayLength().ShouldBe(2);
        (await Ok(await a.GetAsync($"/api/v1/classes/{offering}/sessions", Ct))).EnumerateArray().Select(s => s.GetProperty("id").GetGuid()).ShouldBe([tuesday]);
    }
}
