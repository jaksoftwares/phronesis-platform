using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Phronesis.Api.Tests.Identity;
using Phronesis.Api.Tests.Infrastructure;
using Phronesis.Application.Authorization;
using Phronesis.Application.Features;
using Phronesis.Domain.Classes;
using Phronesis.Domain.Identity;
using Phronesis.Domain.People;
using Phronesis.Infrastructure.Persistence;
using Phronesis.Infrastructure.Persistence.Seeding;

namespace Phronesis.Api.Tests.Classes;

/// <summary>Teacher availability (P8.2): weekly times in Nairobi time, changed dates, blocked time, and the start times learners see.</summary>
[Collection(nameof(SharedDatabase))]
public sealed class AvailabilityTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
{
    private const string Mine = "/api/v1/teacher/availability";

    private static readonly string[] Days = ["Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SeedRunner>().RunAsync(Ct);
        await scope.ServiceProvider.GetRequiredService<PhronesisDbContext>().Database
            .ExecuteSqlAsync($"UPDATE admin.feature_flags SET enabled = true WHERE key = 'classes'", Ct);
        factory.Services.GetRequiredService<IFeatureFlags>().Invalidate();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static async Task<JsonElement> Body(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync(Ct);
        return JsonDocument.Parse(text).RootElement;
    }

    private static async Task<JsonElement> Ok(HttpResponseMessage response)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return await Body(response);
    }

    private async Task<(HttpClient Client, User User)> TeacherAsync(bool active = true)
    {
        var (client, user) = await factory.SignInAsAsync(Roles.Teacher);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PhronesisDbContext>();
        var now = DateTimeOffset.UtcNow;
        var profile = TeacherProfile.Start(user.Id);
        profile.SetCompetences([new TeacherCompetence(7, "mathematics")]);
        if (active)
        {
            profile.MarkVerified();
            profile.AcceptAgreement(1, now).IsSuccess.ShouldBeTrue();
            profile.RecordOnboardingFee(now);
        }

        db.Add(profile);
        profile.ClearDomainEvents();
        await db.SaveChangesAsync(Ct);
        return (client, user);
    }

    private static object EveryDay(string start, string end) =>
        new { weekly = Days.Select(d => new { day = d, window = new { start, end } }).ToArray(), minNoticeHours = 12, horizonDays = 28 };

    private static async Task<Guid> PublishedOneToOneAsync(HttpClient teacher, int minutes = 60)
    {
        var id = (await Ok(await teacher.PostAsJsonAsync("/api/v1/teacher/classes", new { title = "Fractions", grade = 7, subjectCode = "mathematics", durationMinutes = minutes }, Ct)))
            .GetProperty("id").GetGuid();
        await Ok(await teacher.PostAsync($"/api/v1/teacher/classes/{id}/publish", null, Ct));
        return id;
    }

    private static async Task<List<DateTimeOffset>> StartsAsync(HttpClient learner, Guid id, DateOnly from, int days) =>
        (await Ok(await learner.GetAsync($"/api/v1/classes/{id}/times?from={from:yyyy-MM-dd}&days={days}", Ct)))
            .GetProperty("starts").EnumerateArray().Select(s => s.GetDateTimeOffset()).ToList();

    [Fact]
    public async Task Learners_see_quarter_hour_starts_within_the_teachers_weekly_times_in_nairobi_time()
    {
        var (teacher, _) = await TeacherAsync();
        var set = await Ok(await teacher.PutAsJsonAsync($"{Mine}/weekly", EveryDay("16:00:00", "18:00:00"), Ct));
        (set.GetProperty("timeZone").GetString(), set.GetProperty("weekly").GetArrayLength()).ShouldBe(("Africa/Nairobi", 7));
        var id = await PublishedOneToOneAsync(teacher);

        var (learner, _) = await factory.SignInAsAsync(Roles.Learner);
        var day = NairobiTime.DateOf(DateTimeOffset.UtcNow).AddDays(2);
        var starts = await StartsAsync(learner, id, day, 2);

        starts.Select(s => (s.Offset, s.Date, s.Hour, s.Minute)).ShouldBe(
            new[] { day, day.AddDays(1) }.SelectMany(d => new[] { (16, 0), (16, 15), (16, 30), (16, 45), (17, 0) }
                .Select(t => (TimeSpan.FromHours(3), d.ToDateTime(TimeOnly.MinValue), t.Item1, t.Item2))));

        var soonest = await StartsAsync(learner, id, NairobiTime.DateOf(DateTimeOffset.UtcNow), 1);
        soonest.ShouldAllBe(s => s >= DateTimeOffset.UtcNow.AddHours(12).AddMinutes(-1), "learners give the notice the teacher asks for");
    }

    [Fact]
    public async Task Changed_dates_and_blocked_time_come_out_of_the_starts()
    {
        var (teacher, me) = await TeacherAsync();
        await Ok(await teacher.PutAsJsonAsync($"{Mine}/weekly", EveryDay("16:00:00", "18:00:00"), Ct));
        var id = await PublishedOneToOneAsync(teacher);
        var (learner, _) = await factory.SignInAsAsync(Roles.Learner);
        var closed = NairobiTime.DateOf(DateTimeOffset.UtcNow).AddDays(3);
        var morning = closed.AddDays(1);
        var blocked = closed.AddDays(2);

        await Ok(await teacher.PutAsJsonAsync($"{Mine}/dates/{closed:yyyy-MM-dd}", new { windows = Array.Empty<object>() }, Ct));
        await Ok(await teacher.PutAsJsonAsync($"{Mine}/dates/{morning:yyyy-MM-dd}", new { windows = new[] { new { start = "09:00:00", end = "10:00:00" } } }, Ct));
        var view = await Ok(await teacher.PostAsJsonAsync($"{Mine}/blocks", new
        {
            startsAt = new DateTimeOffset(blocked.ToDateTime(new TimeOnly(15, 0)), TimeSpan.FromHours(3)),
            endsAt = new DateTimeOffset(blocked.ToDateTime(new TimeOnly(17, 0)), TimeSpan.FromHours(3)),
            reason = "Clinic",
        }, Ct));

        var starts = await StartsAsync(learner, id, closed, 3);
        starts.Select(s => (DateOnly.FromDateTime(s.DateTime), s.Hour, s.Minute)).ShouldBe([(morning, 9, 0), (blocked, 17, 0)]);

        var (admin, _) = await factory.SignInAsAsync(Roles.Admin);
        var seen = await Ok(await admin.GetAsync($"/api/v1/admin/classes/teachers/{me.Id}/availability", Ct));
        (seen.GetProperty("overrides").GetArrayLength(), seen.GetProperty("blocks")[0].GetProperty("reason").GetString()).ShouldBe((2, "Clinic"));

        await Ok(await teacher.DeleteAsync($"{Mine}/dates/{closed:yyyy-MM-dd}", Ct));
        await Ok(await teacher.DeleteAsync($"{Mine}/blocks/{view.GetProperty("blocks")[0].GetProperty("id").GetGuid()}", Ct));
        (await StartsAsync(learner, id, closed, 3)).Count.ShouldBe(5 + 1 + 5);
    }

    [Fact]
    public async Task Overlaps_are_refused_and_only_active_teachers_set_times()
    {
        var (pending, _) = await TeacherAsync(active: false);
        using (var notYet = await pending.PutAsJsonAsync($"{Mine}/weekly", EveryDay("16:00:00", "18:00:00"), Ct))
        {
            notYet.StatusCode.ShouldBe(HttpStatusCode.Conflict);
            (await Body(notYet)).GetProperty("code").GetString().ShouldBe("classes.teacher_not_active");
        }

        var (teacher, _) = await TeacherAsync();
        using var overlap = await teacher.PutAsJsonAsync($"{Mine}/weekly", new
        {
            weekly = new[] { new { day = "Monday", window = new { start = "16:00:00", end = "18:00:00" } }, new { day = "Monday", window = new { start = "17:00:00", end = "19:00:00" } } },
            minNoticeHours = 12,
            horizonDays = 28,
        }, Ct);
        overlap.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await Body(overlap)).GetProperty("errors").GetProperty("weekly")[0].GetString()!.ShouldContain("overlap");

        var start = DateTimeOffset.UtcNow.AddDays(5);
        await Ok(await teacher.PostAsJsonAsync($"{Mine}/blocks", new { startsAt = start, endsAt = start.AddHours(3) }, Ct));
        (await teacher.PostAsJsonAsync($"{Mine}/blocks", new { startsAt = start.AddHours(1), endsAt = start.AddHours(4) }, Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Group_classes_have_scheduled_times_not_open_starts()
    {
        var (_, teacher) = await TeacherAsync();
        var (admin, _) = await factory.SignInAsAsync(Roles.Admin);
        var id = (await Ok(await admin.PostAsJsonAsync("/api/v1/admin/classes", new { kind = "Group", title = "Club", grade = 7, subjectCode = "mathematics", capacity = 10, durationMinutes = 60, teacherUserId = teacher.Id }, Ct)))
            .GetProperty("id").GetGuid();
        await Ok(await admin.PostAsync($"/api/v1/admin/classes/{id}/publish", null, Ct));

        var (learner, _) = await factory.SignInAsAsync(Roles.Learner);
        using var times = await learner.GetAsync($"/api/v1/classes/{id}/times", Ct);
        times.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await Body(times)).GetProperty("code").GetString().ShouldBe("classes.group_times");
    }
}
