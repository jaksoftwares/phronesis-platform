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
using Phronesis.Application.Identity;
using Phronesis.Domain.Classes;
using Phronesis.Domain.Commerce;
using Phronesis.Domain.Identity;
using Phronesis.Infrastructure.Notifications;
using Phronesis.Infrastructure.Persistence;

namespace Phronesis.Api.Tests.Notifications;

/// <summary>The notification centre (P9.1): inbox, unread count, read marks, email preferences and the daily digest.</summary>
[Collection(nameof(SharedDatabase))]
public sealed class NotificationTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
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

    private static DateTimeOffset At(int hour, int inDays = 2) =>
        new(NairobiTime.DateOf(DateTimeOffset.UtcNow).AddDays(inDays).ToDateTime(new TimeOnly(hour, 0)), TimeSpan.FromHours(3));

    private sealed record Requested(HttpClient Teacher, User TeacherUser, HttpClient Learner, User LearnerUser, Guid Booking);

    /// <summary>A learner asks for a one-to-one class; the teacher is told.</summary>
    private async Task<Requested> RequestAsync(Func<HttpClient, Task>? beforeRequest = null)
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
        if (beforeRequest is not null)
        {
            await beforeRequest(teacher);
        }

        var family = await ClassSetup.FamilyAsync(factory);
        await ClassSetup.GrantAsync(factory, family.LearnerUser.Id, EntitlementCatalogue.SessionCredits, 1);
        var booking = (await Ok(await family.Learner.PostAsJsonAsync($"/api/v1/classes/{offering}/bookings", new { startsAt = At(16) }, Ct))).GetProperty("id").GetGuid();
        await factory.DispatchOutboxAsync();
        return new Requested(teacher, teacherUser, family.Learner, family.LearnerUser, booking);
    }

    [Fact]
    public async Task An_event_lands_in_the_inbox_once_with_its_email_and_can_be_read()
    {
        var r = await RequestAsync();
        await factory.DispatchOutboxAsync();

        var page = await Ok(await r.Teacher.GetAsync("/api/v1/me/notifications", Ct));
        var items = page.GetProperty("data").EnumerateArray().ToList();
        var notice = items.ShouldHaveSingleItem();
        (notice.GetProperty("topic").GetString(), notice.GetProperty("event").GetString(), notice.GetProperty("title").GetString(), notice.GetProperty("path").GetString())
            .ShouldBe(("Classes", "classes.booking_requested", "Class request: Fractions", $"/teach/classes/bookings/{r.Booking}"));
        factory.Emails.To(r.TeacherUser.Email).Count(m => m.Subject == "Class request: Fractions").ShouldBe(1);
        (await Ok(await r.Teacher.GetAsync("/api/v1/me/notifications/unread-count", Ct))).GetProperty("count").GetInt32().ShouldBe(1);

        // Private: someone else can't touch it.
        var id = notice.GetProperty("id").GetGuid();
        (await r.Learner.PostAsync($"/api/v1/me/notifications/{id}/read", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        (await Ok(await r.Teacher.PostAsync($"/api/v1/me/notifications/{id}/read", null, Ct))).GetProperty("readAt").ValueKind.ShouldBe(JsonValueKind.String);
        (await Ok(await r.Teacher.GetAsync("/api/v1/me/notifications?unread=true", Ct))).GetProperty("data").GetArrayLength().ShouldBe(0);
        (await Ok(await r.Teacher.PostAsync("/api/v1/me/notifications/read-all", null, Ct))).GetProperty("count").GetInt32().ShouldBe(0);
    }

    [Fact]
    public async Task Turning_a_topic_off_keeps_it_in_the_inbox_without_email_and_a_digest_gathers_the_rest()
    {
        var off = await RequestAsync(async teacher => await Ok(await teacher.PutAsJsonAsync("/api/v1/me/notification-preferences",
            new { topics = new[] { new { topic = "Classes", email = "Off" } } }, Ct)));
        (await Ok(await off.Teacher.GetAsync("/api/v1/me/notifications", Ct))).GetProperty("data").GetArrayLength().ShouldBe(1);
        factory.Emails.To(off.TeacherUser.Email).ShouldNotContain(m => m.Subject == "Class request: Fractions");

        var daily = await RequestAsync(async teacher =>
        {
            var set = await Ok(await teacher.PutAsJsonAsync("/api/v1/me/notification-preferences",
                new { topics = new[] { new { topic = "Classes", email = "DailyDigest" } } }, Ct));
            set.GetProperty("topics").EnumerateArray().Single(t => t.GetProperty("topic").GetString() == "Classes")
                .GetProperty("email").GetString().ShouldBe("DailyDigest");
        });
        factory.Emails.To(daily.TeacherUser.Email).ShouldNotContain(m => m.Subject == "Class request: Fractions");

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PhronesisDbContext>();
        await db.Database.ExecuteSqlAsync($"UPDATE comms.notifications SET created_at = created_at - interval '2 days' WHERE user_id = {daily.TeacherUser.Id}", Ct);
        (await scope.ServiceProvider.GetRequiredService<DigestSender>().SendDueAsync(Ct)).ShouldBeGreaterThanOrEqualTo(1);

        var digest = factory.Emails.To(daily.TeacherUser.Email).ShouldHaveSingleItem();
        digest.Subject.ShouldBe("Your Phronesis update: 1 new notice");
        WebUtility.HtmlDecode(digest.HtmlBody).ShouldContain("Class request: Fractions");
        WebUtility.HtmlDecode(digest.HtmlBody).ShouldContain($"/teach/classes/bookings/{daily.Booking}");

        // Sent once: the next run finds nothing for them.
        await scope.ServiceProvider.GetRequiredService<DigestSender>().SendDueAsync(Ct);
        factory.Emails.To(daily.TeacherUser.Email).Count.ShouldBe(1);
    }

    [Fact]
    public async Task Account_payment_and_safeguarding_topics_are_always_emailed_at_once()
    {
        var (client, _) = await factory.SignInAsAsync(Roles.Learner);
        var settings = await Ok(await client.GetAsync("/api/v1/me/notification-preferences", Ct));
        settings.GetProperty("sms").GetBoolean().ShouldBeFalse();
        var locked = settings.GetProperty("topics").EnumerateArray().Where(t => t.GetProperty("locked").GetBoolean())
            .Select(t => t.GetProperty("topic").GetString()).ToList();
        locked.ShouldBe(["Account", "Payments", "Safeguarding"], ignoreOrder: true);

        var refused = await client.PutAsJsonAsync("/api/v1/me/notification-preferences",
            new { topics = new[] { new { topic = "Payments", email = "Off" } } }, Ct);
        refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }
}
