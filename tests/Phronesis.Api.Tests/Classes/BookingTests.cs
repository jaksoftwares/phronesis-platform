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

/// <summary>Booking (P8.3, O-05): one-to-one requests confirmed with a credit, group places, conflicts and the last seat.</summary>
[Collection(nameof(SharedDatabase))]
public sealed class BookingTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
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

    /// <summary>A day far enough ahead for any notice, at <paramref name="hour"/> Nairobi time.</summary>
    private static DateTimeOffset At(int hour, int minute = 0, int inDays = 2) =>
        new(NairobiTime.DateOf(DateTimeOffset.UtcNow).AddDays(inDays).ToDateTime(new TimeOnly(hour, minute)), TimeSpan.FromHours(3));

    /// <summary>A licensed teacher open 16:00–18:00 every day.</summary>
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

    private async Task<(HttpClient Admin, Guid OfferingId, Guid SessionId)> GroupSessionAsync(Guid teacherUserId, int capacity)
    {
        var (admin, _) = await factory.SignInAsAsync(Roles.Admin);
        var id = (await Ok(await admin.PostAsJsonAsync("/api/v1/admin/classes", new { kind = "Group", title = "Fractions club", grade = 7, subjectCode = "mathematics", capacity, durationMinutes = 60, teacherUserId }, Ct)))
            .GetProperty("id").GetGuid();
        await Ok(await admin.PostAsync($"/api/v1/admin/classes/{id}/publish", null, Ct));
        var session = await Ok(await admin.PostAsJsonAsync($"/api/v1/admin/classes/{id}/sessions", new { startsAt = At(16) }, Ct));
        return (admin, id, session.GetProperty("id").GetGuid());
    }

    private async Task<(HttpClient Learner, User User)> LearnerAsync(int credits = 0, bool group = false, int grade = 7)
    {
        var family = await ClassSetup.FamilyAsync(factory, grade);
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

    private static async Task<List<DateTimeOffset>> TimesAsync(HttpClient client, Guid offering, int inDays = 2) =>
        (await Ok(await client.GetAsync($"/api/v1/classes/{offering}/times?from={NairobiTime.DateOf(DateTimeOffset.UtcNow).AddDays(inDays):yyyy-MM-dd}&days=1", Ct)))
            .GetProperty("starts").EnumerateArray().Select(s => s.GetDateTimeOffset()).ToList();

    [Fact]
    public async Task A_one_to_one_request_holds_the_time_and_the_teacher_confirms_it_using_a_credit()
    {
        var (teacher, _) = await OpenTeacherAsync();
        var offering = await OneToOneAsync(teacher);
        var (learner, me) = await LearnerAsync(credits: 2);

        var booking = await Ok(await learner.PostAsJsonAsync($"/api/v1/classes/{offering}/bookings", new { startsAt = At(16), note = "Dividing fractions" }, Ct));
        var id = booking.GetProperty("id").GetGuid();
        (booking.GetProperty("status").GetString(), booking.GetProperty("learner").GetProperty("userId").GetGuid(), booking.GetProperty("startsAt").GetDateTimeOffset())
            .ShouldBe(("Requested", me.Id, At(16)));
        booking.GetProperty("expiresAt").ValueKind.ShouldBe(JsonValueKind.String);

        (await TimesAsync(learner, offering)).ShouldBe([At(17)], "the requested hour is held while the teacher decides");
        var (other, _) = await LearnerAsync(credits: 1);
        using (var clash = await other.PostAsJsonAsync($"/api/v1/classes/{offering}/bookings", new { startsAt = At(16, 30) }, Ct))
        {
            clash.StatusCode.ShouldBe(HttpStatusCode.Conflict);
            (await Code(clash)).ShouldBe("classes.teacher_busy");
        }

        (await Ok(await teacher.GetAsync("/api/v1/teacher/bookings?status=Requested", Ct))).EnumerateArray().Single().GetProperty("note").GetString().ShouldBe("Dividing fractions");
        var confirmed = await Ok(await teacher.PostAsync($"/api/v1/teacher/bookings/{id}/confirm", null, Ct));
        (confirmed.GetProperty("status").GetString(), confirmed.GetProperty("usedCredit").GetBoolean()).ShouldBe(("Confirmed", true));
        (await ClassSetup.CreditsLeftAsync(factory, me.Id)).ShouldBe(1);

        using var again = await teacher.PostAsync($"/api/v1/teacher/bookings/{id}/confirm", null, Ct);
        (await Code(again)).ShouldBe("classes.booking_not_requested");
        (await Ok(await learner.GetAsync("/api/v1/me/class-bookings", Ct))).EnumerateArray().Single().GetProperty("status").GetString().ShouldBe("Confirmed");
    }

    [Fact]
    public async Task Requests_fit_the_learner_the_teachers_times_and_the_credits()
    {
        var (teacher, _) = await OpenTeacherAsync();
        var offering = await OneToOneAsync(teacher);
        var (learner, _) = await LearnerAsync(credits: 1);
        var book = $"/api/v1/classes/{offering}/bookings";

        (await Code(await learner.PostAsJsonAsync(book, new { startsAt = At(10) }, Ct))).ShouldBe("common.validation_failed", "outside the teacher's times");
        (await Code(await learner.PostAsJsonAsync(book, new { startsAt = At(17, 30) }, Ct))).ShouldBe("common.validation_failed", "the class would run past 18:00");
        (await Code(await learner.PostAsJsonAsync(book, new { startsAt = At(16, inDays: 40) }, Ct))).ShouldBe("common.validation_failed", "beyond the horizon");

        var (broke, _) = await LearnerAsync();
        (await Code(await broke.PostAsJsonAsync(book, new { startsAt = At(16) }, Ct))).ShouldBe("classes.no_credits");
        var (older, _) = await LearnerAsync(credits: 1, grade: 8);
        (await Code(await older.PostAsJsonAsync(book, new { startsAt = At(16) }, Ct))).ShouldBe("classes.wrong_grade");
        var (guardianOnly, _) = await factory.SignInAsAsync(Roles.Guardian);
        (await Code(await guardianOnly.PostAsJsonAsync(book, new { startsAt = At(16) }, Ct))).ShouldBe("classes.not_a_learner");

        await Ok(await learner.PostAsJsonAsync(book, new { startsAt = At(16) }, Ct));
        var (second, _) = await OpenTeacherAsync();
        var elsewhere = await OneToOneAsync(second);
        (await Code(await learner.PostAsJsonAsync($"/api/v1/classes/{elsewhere}/bookings", new { startsAt = At(16, 30) }, Ct))).ShouldBe("classes.learner_busy");
    }

    [Fact]
    public async Task A_guardian_books_for_a_linked_learner_only()
    {
        var (teacher, _) = await OpenTeacherAsync();
        var offering = await OneToOneAsync(teacher);
        var family = await ClassSetup.FamilyAsync(factory);
        await ClassSetup.GrantAsync(factory, family.LearnerUser.Id, EntitlementCatalogue.SessionCredits, 1);

        var booking = await Ok(await family.Guardian.PostAsJsonAsync($"/api/v1/classes/{offering}/bookings", new { startsAt = At(16), forLearnerId = family.LearnerId }, Ct));
        (booking.GetProperty("learner").GetProperty("userId").GetGuid(), booking.GetProperty("bookedBy").GetProperty("userId").GetGuid())
            .ShouldBe((family.LearnerUser.Id, family.GuardianUser.Id));
        (await Ok(await family.Learner.GetAsync("/api/v1/me/class-bookings", Ct))).GetArrayLength().ShouldBe(1);
        (await Ok(await family.Guardian.GetAsync("/api/v1/me/class-bookings", Ct))).GetArrayLength().ShouldBe(1);

        var (stranger, _) = await factory.SignInAsAsync(Roles.Guardian);
        using var refused = await stranger.PostAsJsonAsync($"/api/v1/classes/{offering}/bookings", new { startsAt = At(17), forLearnerId = family.LearnerId }, Ct);
        refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await Code(refused)).ShouldBe("classes.not_your_learner");
    }

    [Fact]
    public async Task A_declined_or_lapsed_request_frees_the_time()
    {
        var (teacher, _) = await OpenTeacherAsync();
        var offering = await OneToOneAsync(teacher);
        var (learner, _) = await LearnerAsync(credits: 2);
        var book = $"/api/v1/classes/{offering}/bookings";

        var first = (await Ok(await learner.PostAsJsonAsync(book, new { startsAt = At(16) }, Ct))).GetProperty("id").GetGuid();
        (await Code(await teacher.PostAsJsonAsync($"/api/v1/teacher/bookings/{first}/decline", new { reason = " " }, Ct))).ShouldBe("common.validation_failed");
        var declined = await Ok(await teacher.PostAsJsonAsync($"/api/v1/teacher/bookings/{first}/decline", new { reason = "I'm marking exams that afternoon." }, Ct));
        (declined.GetProperty("status").GetString(), declined.GetProperty("cancelledBy").GetString()).ShouldBe(("Cancelled", "Teacher"));
        (await TimesAsync(learner, offering)).ShouldContain(At(16));

        var second = (await Ok(await learner.PostAsJsonAsync(book, new { startsAt = At(16) }, Ct))).GetProperty("id").GetGuid();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PhronesisDbContext>();
            await db.Database.ExecuteSqlAsync($"UPDATE booking.bookings SET expires_at = {factory.Time.GetUtcNow().AddMinutes(-1)} WHERE id = {second}", Ct);
            (await scope.ServiceProvider.GetRequiredService<ICommandHandler<LapseClassRequests, int>>().Handle(new LapseClassRequests(), Ct)).Value.ShouldBeGreaterThanOrEqualTo(1);
        }

        var lapsed = (await Ok(await learner.GetAsync("/api/v1/me/class-bookings", Ct))).EnumerateArray().Single(b => b.GetProperty("id").GetGuid() == second);
        (lapsed.GetProperty("status").GetString(), lapsed.GetProperty("cancelledBy").GetString()).ShouldBe(("Cancelled", "System"));
        (await TimesAsync(learner, offering)).ShouldContain(At(16));
        (await Code(await teacher.PostAsync($"/api/v1/teacher/bookings/{second}/confirm", null, Ct))).ShouldBe("classes.booking_not_requested");
    }

    [Fact]
    public async Task Staff_schedule_group_sessions_in_the_teachers_time_and_learners_with_group_access_take_places()
    {
        var (_, teacher) = await OpenTeacherAsync();
        var (admin, offering, session) = await GroupSessionAsync(teacher.Id, capacity: 2);
        var sessions = $"/api/v1/admin/classes/{offering}/sessions";

        (await Code(await admin.PostAsJsonAsync(sessions, new { startsAt = At(10) }, Ct))).ShouldBe("common.validation_failed", "outside the teacher's times");
        (await Code(await admin.PostAsJsonAsync(sessions, new { startsAt = At(16, 30) }, Ct))).ShouldBe("classes.teacher_busy");

        var book = $"/api/v1/classes/{offering}/bookings";
        var (a, _) = await LearnerAsync(group: true);
        var (b, _) = await LearnerAsync(group: true);
        var (c, _) = await LearnerAsync(group: true);
        var (noPlan, _) = await LearnerAsync();

        (await Code(await noPlan.PostAsJsonAsync(book, new { sessionId = session }, Ct))).ShouldBe("classes.no_group_access");
        var placed = await Ok(await a.PostAsJsonAsync(book, new { sessionId = session }, Ct));
        (placed.GetProperty("status").GetString(), placed.GetProperty("usedCredit").GetBoolean()).ShouldBe(("Confirmed", false));
        (await Code(await a.PostAsJsonAsync(book, new { sessionId = session }, Ct))).ShouldBe("classes.already_booked");
        await Ok(await b.PostAsJsonAsync(book, new { sessionId = session }, Ct));
        (await Code(await c.PostAsJsonAsync(book, new { sessionId = session }, Ct))).ShouldBe("classes.session_full");

        (await Ok(await c.GetAsync($"/api/v1/classes/{offering}/sessions", Ct))).EnumerateArray().Single().GetProperty("seatsLeft").GetInt32().ShouldBe(0);
    }

    [Fact]
    public async Task The_last_seat_goes_to_exactly_one_of_many_learners_booking_at_once()
    {
        var (_, teacher) = await OpenTeacherAsync();
        var (_, offering, session) = await GroupSessionAsync(teacher.Id, capacity: 2);
        var (first, _) = await LearnerAsync(group: true);
        await Ok(await first.PostAsJsonAsync($"/api/v1/classes/{offering}/bookings", new { sessionId = session }, Ct));

        var learners = new List<HttpClient>();
        for (var i = 0; i < 8; i++)
        {
            learners.Add((await LearnerAsync(group: true)).Learner);
        }

        var responses = await Task.WhenAll(learners.Select(l => l.PostAsJsonAsync($"/api/v1/classes/{offering}/bookings", new { sessionId = session }, Ct)));

        responses.Count(r => r.StatusCode == HttpStatusCode.OK).ShouldBe(1);
        foreach (var refused in responses.Where(r => r.StatusCode != HttpStatusCode.OK))
        {
            (await Code(refused)).ShouldBe("classes.session_full");
        }

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PhronesisDbContext>();
        (await db.Set<ClassSession>().AsNoTracking().SingleAsync(s => s.Id == session, Ct)).SeatsTaken.ShouldBe(2);
        (await db.Set<ClassBooking>().CountAsync(x => x.SessionId == session && x.Status == BookingStatus.Confirmed, Ct)).ShouldBe(2);
    }

    [Fact]
    public async Task One_teacher_time_goes_to_exactly_one_of_many_learners_asking_at_once()
    {
        var (teacher, _) = await OpenTeacherAsync();
        var offering = await OneToOneAsync(teacher);
        var learners = new List<HttpClient>();
        for (var i = 0; i < 6; i++)
        {
            learners.Add((await LearnerAsync(credits: 1)).Learner);
        }

        var responses = await Task.WhenAll(learners.Select(l => l.PostAsJsonAsync($"/api/v1/classes/{offering}/bookings", new { startsAt = At(16) }, Ct)));

        responses.Count(r => r.StatusCode == HttpStatusCode.OK).ShouldBe(1);
        foreach (var refused in responses.Where(r => r.StatusCode != HttpStatusCode.OK))
        {
            (await Code(refused)).ShouldBe("classes.teacher_busy");
        }
    }

    [Fact]
    public async Task Only_licensed_teachers_publish_and_appear_and_a_teacher_cannot_double_confirm_credits()
    {
        var (unlicensed, _) = await ClassSetup.TeacherAsync(factory, licensed: false);
        var draft = (await Ok(await unlicensed.PostAsJsonAsync("/api/v1/teacher/classes", new { title = "Ratios", grade = 7, subjectCode = "mathematics", durationMinutes = 60 }, Ct)))
            .GetProperty("id").GetGuid();
        (await Code(await unlicensed.PostAsync($"/api/v1/teacher/classes/{draft}/publish", null, Ct))).ShouldBe("classes.teacher_cannot_teach");

        var (teacher, me) = await OpenTeacherAsync();
        var offering = await OneToOneAsync(teacher);
        var (learner, learnerUser) = await LearnerAsync(credits: 1);
        var one = (await Ok(await learner.PostAsJsonAsync($"/api/v1/classes/{offering}/bookings", new { startsAt = At(16) }, Ct))).GetProperty("id").GetGuid();
        var two = (await Ok(await learner.PostAsJsonAsync($"/api/v1/classes/{offering}/bookings", new { startsAt = At(16, inDays: 3) }, Ct))).GetProperty("id").GetGuid();

        await Ok(await teacher.PostAsync($"/api/v1/teacher/bookings/{one}/confirm", null, Ct));
        (await Code(await teacher.PostAsync($"/api/v1/teacher/bookings/{two}/confirm", null, Ct))).ShouldBe("classes.no_credits", "one credit pays for one class");
        (await ClassSetup.CreditsLeftAsync(factory, learnerUser.Id)).ShouldBe(0);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<PhronesisDbContext>().Database
                .ExecuteSqlAsync($"UPDATE commerce.entitlements SET revoked_at = {factory.Time.GetUtcNow()}, revoked_reason = 'Licence lapsed' WHERE user_id = {me.Id} AND key = 'teacher.arena_access'", Ct);
        }

        (await learner.GetAsync($"/api/v1/classes/{offering}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound, "an unlicensed teacher's classes drop out of discovery");
    }
}
