using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Phronesis.Api.Tests.Classes;
using Phronesis.Api.Tests.Identity;
using Phronesis.Api.Tests.Infrastructure;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Features;
using Phronesis.Application.Notifications;
using Phronesis.Domain.Classes;
using Phronesis.Domain.Commerce;
using Phronesis.Domain.Notifications;
using Phronesis.Infrastructure.Persistence;

namespace Phronesis.Api.Tests.Notifications;

/// <summary>Announcements (P9.2): targeted by group, grade and class; scheduled; read tracking.</summary>
[Collection(nameof(SharedDatabase))]
public sealed class AnnouncementTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
{
    private static readonly string[] Days = ["Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await ClassSetup.ReleaseAsync(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<PhronesisDbContext>().Database
            .ExecuteSqlAsync($"UPDATE admin.feature_flags SET enabled = true WHERE key = 'messaging'", Ct);
        factory.Services.GetRequiredService<IFeatureFlags>().Invalidate();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static async Task<JsonElement> Ok(HttpResponseMessage response)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement;
    }

    private static async Task<List<Guid>> MineAsync(HttpClient client) =>
        (await Ok(await client.GetAsync("/api/v1/me/announcements", Ct))).GetProperty("data").EnumerateArray().Select(a => a.GetProperty("id").GetGuid()).ToList();

    [Fact]
    public async Task A_grade_announcement_reaches_learners_and_guardians_in_that_grade_and_tracks_reading()
    {
        var (admin, _) = await factory.SignInAsAsync(Roles.Admin);
        var family = await ClassSetup.FamilyAsync(factory, grade: 11);
        var other = await ClassSetup.FamilyAsync(factory, grade: 4);
        var audience = new { groups = new[] { "Learners", "Guardians" }, grades = new[] { 11 } };

        (await Ok(await admin.PostAsJsonAsync("/api/v1/admin/announcements/audience", audience, Ct))).GetProperty("count").GetInt32().ShouldBeGreaterThanOrEqualTo(2);

        var title = $"Grade 11 exams timetable {Guid.NewGuid():N}";
        var created = await Ok(await admin.PostAsJsonAsync("/api/v1/admin/announcements", new
        {
            title,
            body = "The mock exams start on Monday.\n\nBring a calculator.",
            audience.groups,
            audience.grades,
        }, Ct));
        var id = created.GetProperty("id").GetGuid();
        created.GetProperty("status").GetString().ShouldBe("Draft");

        // Nobody sees a draft.
        (await MineAsync(family.Learner)).ShouldNotContain(id);

        (await Ok(await admin.PostAsJsonAsync($"/api/v1/admin/announcements/{id}/publish", new { }, Ct))).GetProperty("status").GetString().ShouldBe("Published");
        await factory.DispatchOutboxAsync();
        await factory.DispatchOutboxAsync();

        (await MineAsync(family.Learner)).ShouldContain(id);
        (await MineAsync(family.Guardian)).ShouldContain(id);
        (await MineAsync(other.Learner)).ShouldNotContain(id);
        (await MineAsync(other.Guardian)).ShouldNotContain(id);
        factory.Emails.To(family.LearnerUser.Email).Count(m => m.Subject == title).ShouldBe(1, "told once, however often the event is retried");
        factory.Emails.To(other.LearnerUser.Email).ShouldNotContain(m => m.Subject == title);

        var notices = (await Ok(await family.Learner.GetAsync("/api/v1/me/notifications?unread=true", Ct))).GetProperty("data").EnumerateArray()
            .Where(n => n.GetProperty("path").GetString() == $"/announcements/{id}").ToList();
        notices.ShouldHaveSingleItem().GetProperty("topic").GetString().ShouldBe("Announcements");

        var reach = await Ok(await admin.GetAsync($"/api/v1/admin/announcements/{id}", Ct));
        (reach.GetProperty("recipients").GetInt32(), reach.GetProperty("read").GetInt32()).ShouldBe((2, 0));

        // Reading it marks it, and its notification, read; someone it wasn't sent to can't open it.
        (await other.Learner.PostAsync($"/api/v1/me/announcements/{id}/read", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await Ok(await family.Learner.PostAsync($"/api/v1/me/announcements/{id}/read", null, Ct))).GetProperty("readAt").ValueKind.ShouldBe(JsonValueKind.String);
        (await Ok(await family.Learner.GetAsync("/api/v1/me/notifications?unread=true", Ct))).GetProperty("data").EnumerateArray()
            .ShouldNotContain(n => n.GetProperty("path").GetString() == $"/announcements/{id}");
        (await Ok(await admin.GetAsync($"/api/v1/admin/announcements/{id}", Ct))).GetProperty("read").GetInt32().ShouldBe(1);

        // Published announcements can't be edited, only taken down.
        (await admin.PutAsJsonAsync($"/api/v1/admin/announcements/{id}", new { title, body = "Changed", audience.groups }, Ct)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await Ok(await admin.PostAsync($"/api/v1/admin/announcements/{id}/withdraw", null, Ct))).GetProperty("status").GetString().ShouldBe("Withdrawn");
        (await MineAsync(family.Learner)).ShouldNotContain(id);
        (await family.Learner.PostAsync($"/api/v1/me/announcements/{id}/read", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_class_announcement_can_be_scheduled_and_reaches_only_that_class()
    {
        var (admin, _) = await factory.SignInAsAsync(Roles.Admin);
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
        var outsider = await ClassSetup.FamilyAsync(factory);
        await ClassSetup.GrantAsync(factory, family.LearnerUser.Id, EntitlementCatalogue.SessionCredits, 1);
        var startsAt = new DateTimeOffset(NairobiTime.DateOf(DateTimeOffset.UtcNow).AddDays(2).ToDateTime(new TimeOnly(16, 0)), TimeSpan.FromHours(3));
        var booking = (await Ok(await family.Learner.PostAsJsonAsync($"/api/v1/classes/{offering}/bookings", new { startsAt }, Ct))).GetProperty("id").GetGuid();
        await Ok(await teacher.PostAsync($"/api/v1/teacher/bookings/{booking}/confirm", null, Ct));

        // A class already has a grade, and staff aren't in a class.
        (await admin.PostAsJsonAsync("/api/v1/admin/announcements", new { title = "x", body = "y", groups = new[] { "Learners" }, grades = new[] { 7 }, classId = offering }, Ct))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await admin.PostAsJsonAsync("/api/v1/admin/announcements", new { title = "x", body = "y", groups = new[] { "Staff" }, classId = offering }, Ct))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await admin.PostAsJsonAsync("/api/v1/admin/announcements", new { title = "x", body = "y", groups = new[] { "Learners" }, classId = Guid.NewGuid() }, Ct))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        var created = await Ok(await admin.PostAsJsonAsync("/api/v1/admin/announcements", new
        {
            title = "Fractions: bring squared paper",
            body = "Please have squared paper ready for Thursday's class.",
            groups = new[] { "Learners", "Teachers" },
            classId = offering,
        }, Ct));
        var id = created.GetProperty("id").GetGuid();
        created.GetProperty("classTitle").GetString().ShouldBe("Fractions");
        (await Ok(await admin.PostAsJsonAsync("/api/v1/admin/announcements/audience", new { groups = new[] { "Learners", "Teachers" }, classId = offering }, Ct)))
            .GetProperty("count").GetInt32().ShouldBe(2);

        var scheduled = await Ok(await admin.PostAsJsonAsync($"/api/v1/admin/announcements/{id}/publish", new { publishAt = DateTimeOffset.UtcNow.AddHours(1) }, Ct));
        scheduled.GetProperty("status").GetString().ShouldBe("Scheduled");
        (await admin.PostAsJsonAsync($"/api/v1/admin/announcements/{id}/publish", new { publishAt = DateTimeOffset.UtcNow.AddDays(120) }, Ct))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        // Not yet due: nothing happens. Once due, the schedule publishes it.
        await PublishDueAsync();
        (await MineAsync(family.Learner)).ShouldNotContain(id);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<PhronesisDbContext>().Database
                .ExecuteSqlAsync($"UPDATE comms.announcements SET publish_at = {factory.Time.GetUtcNow().AddMinutes(-1)} WHERE id = {id}", Ct);
        }

        await PublishDueAsync();
        await factory.DispatchOutboxAsync();
        (await MineAsync(family.Learner)).ShouldContain(id);
        (await MineAsync(teacher)).ShouldContain(id);
        (await MineAsync(family.Guardian)).ShouldNotContain(id, "guardians weren't chosen");
        (await MineAsync(outsider.Learner)).ShouldNotContain(id);
        factory.Emails.To(teacherUser.Email).ShouldContain(m => m.Subject == "Fractions: bring squared paper");
    }

    [Fact]
    public async Task A_scheduled_announcement_can_go_back_to_draft_and_be_changed()
    {
        var (admin, _) = await factory.SignInAsAsync(Roles.Admin);
        var id = (await Ok(await admin.PostAsJsonAsync("/api/v1/admin/announcements", new { title = "Staff meeting", body = "Friday at 10.", groups = new[] { "Staff" } }, Ct)))
            .GetProperty("id").GetGuid();
        await Ok(await admin.PostAsJsonAsync($"/api/v1/admin/announcements/{id}/publish", new { publishAt = DateTimeOffset.UtcNow.AddDays(1) }, Ct));

        var changed = await Ok(await admin.PutAsJsonAsync($"/api/v1/admin/announcements/{id}", new { title = "Staff meeting moved", body = "Friday at 11.", groups = new[] { "Staff" } }, Ct));
        (changed.GetProperty("status").GetString(), changed.GetProperty("title").GetString()).ShouldBe(("Scheduled", "Staff meeting moved"));

        var draft = await Ok(await admin.PostAsync($"/api/v1/admin/announcements/{id}/withdraw", null, Ct));
        draft.GetProperty("status").GetString().ShouldBe("Draft");
        draft.GetProperty("publishAt").ValueKind.ShouldBe(JsonValueKind.Null);
        (await admin.PostAsync($"/api/v1/admin/announcements/{id}/withdraw", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Conflict);

        var list = await Ok(await admin.GetAsync("/api/v1/admin/announcements?status=Draft", Ct));
        list.GetProperty("data").EnumerateArray().ShouldContain(a => a.GetProperty("id").GetGuid() == id);
    }

    private async Task PublishDueAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        (await scope.ServiceProvider.GetRequiredService<ICommandHandler<PublishDueAnnouncements, int>>().Handle(new PublishDueAnnouncements(), Ct)).IsSuccess.ShouldBeTrue();
    }
}
