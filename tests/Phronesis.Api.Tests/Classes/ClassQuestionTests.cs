using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Phronesis.Api.Tests.Identity;
using Phronesis.Api.Tests.Infrastructure;
using Phronesis.Application.Authorization;
using Phronesis.Domain.Commerce;
using Phronesis.Domain.Classes;
using Phronesis.Domain.Identity;

namespace Phronesis.Api.Tests.Classes;

/// <summary>Class Q&amp;A (P9.4, O-08): members ask, the teacher answers for the whole class, staff moderate.</summary>
[Collection(nameof(SharedDatabase))]
public sealed class ClassQuestionTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await ClassSetup.ReleaseAsync(factory);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static async Task<JsonElement> Ok(HttpResponseMessage response)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private static async Task<string?> Code(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).TryGetProperty("code", out var code) ? code.GetString() : null;

    private static string Board(Guid offering) => $"/api/v1/classes/{offering}/questions";

    private sealed record Scene(Guid Offering, HttpClient Teacher, User TeacherUser, HttpClient Learner, HttpClient Guardian, User GuardianUser, HttpClient Peer, User PeerUser);

    /// <summary>A group class with two places: one a guardian booked for their learner, one a learner booked themselves.</summary>
    private async Task<Scene> ClassAsync(string title)
    {
        var (teacher, teacherUser) = await ClassSetup.TeacherAsync(factory);
        string[] days = ["Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday"];
        await Ok(await teacher.PutAsJsonAsync("/api/v1/teacher/availability/weekly", new
        {
            weekly = days.Select(d => new { day = d, window = new { start = "16:00:00", end = "18:00:00" } }).ToArray(),
            minNoticeHours = 12,
            horizonDays = 28,
        }, Ct));
        var (admin, _) = await factory.SignInAsAsync(Roles.Admin);
        var offering = (await Ok(await admin.PostAsJsonAsync("/api/v1/admin/classes", new
        {
            kind = "Group", title, grade = 7, subjectCode = "mathematics", capacity = 5, durationMinutes = 60, teacherUserId = teacherUser.Id,
        }, Ct))).GetProperty("id").GetGuid();
        await Ok(await admin.PostAsync($"/api/v1/admin/classes/{offering}/publish", null, Ct));
        var startsAt = new DateTimeOffset(NairobiTime.DateOf(DateTimeOffset.UtcNow).AddDays(3).ToDateTime(new TimeOnly(16, 0)), TimeSpan.FromHours(3));
        var session = (await Ok(await admin.PostAsJsonAsync($"/api/v1/admin/classes/{offering}/sessions", new { startsAt }, Ct))).GetProperty("id").GetGuid();

        var family = await ClassSetup.FamilyAsync(factory);
        await ClassSetup.GrantAsync(factory, family.LearnerUser.Id, EntitlementCatalogue.GroupClasses);
        await Ok(await family.Guardian.PostAsJsonAsync($"/api/v1/classes/{offering}/bookings", new { sessionId = session, forLearnerId = family.LearnerId }, Ct));

        var peer = await ClassSetup.FamilyAsync(factory);
        await ClassSetup.GrantAsync(factory, peer.LearnerUser.Id, EntitlementCatalogue.GroupClasses);
        await Ok(await peer.Learner.PostAsJsonAsync($"/api/v1/classes/{offering}/bookings", new { sessionId = session }, Ct));

        return new Scene(offering, teacher, teacherUser, family.Learner, family.Guardian, family.GuardianUser, peer.Learner, peer.LearnerUser);
    }

    [Fact]
    public async Task Members_ask_the_teacher_answers_for_the_whole_class_and_outsiders_see_nothing()
    {
        var c = await ClassAsync("Fractions club Q&A");
        var outsider = await ClassSetup.FamilyAsync(factory);

        var asked = await Ok(await c.Guardian.PostAsJsonAsync(Board(c.Offering), new { body = "  Should she bring a calculator?  " }, Ct));
        asked.GetProperty("askedAs").GetString().ShouldBe("Guardian");
        asked.GetProperty("body").GetString().ShouldBe("Should she bring a calculator?");
        asked.GetProperty("mine").GetBoolean().ShouldBeTrue();
        var question = asked.GetProperty("id").GetGuid();
        await Ok(await c.Peer.PostAsJsonAsync(Board(c.Offering), new { body = "Will we cover mixed numbers?" }, Ct));

        // Outsiders can't read or post; members can't answer.
        (await outsider.Learner.GetAsync(Board(c.Offering), Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await outsider.Learner.PostAsJsonAsync(Board(c.Offering), new { body = "Hi" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await Code(await c.Peer.PostAsJsonAsync($"{Board(c.Offering)}/{question}/answers", new { body = "Yes" }, Ct))).ShouldBe("classes.not_class_teacher");
        (await Code(await c.Teacher.PostAsJsonAsync(Board(c.Offering), new { body = "Teachers answer" }, Ct))).ShouldBe("classes.not_in_class");

        var teacherBoard = await Ok(await c.Teacher.GetAsync(Board(c.Offering), Ct));
        teacherBoard.GetProperty("myRole").GetString().ShouldBe("Teacher");
        teacherBoard.GetProperty("questions").GetArrayLength().ShouldBe(2);
        var answered = await Ok(await c.Teacher.PostAsJsonAsync($"{Board(c.Offering)}/{question}/answers", new { body = "A simple one, yes." }, Ct));
        answered.GetProperty("answeredAt").ValueKind.ShouldNotBe(JsonValueKind.Null);

        // The learner the guardian booked for sees the class's questions and the answer.
        var learnerBoard = await Ok(await c.Learner.GetAsync(Board(c.Offering), Ct));
        learnerBoard.GetProperty("myRole").GetString().ShouldBe("Learner");
        var seen = learnerBoard.GetProperty("questions").EnumerateArray().Single(q => q.GetProperty("id").GetGuid() == question);
        seen.GetProperty("answers")[0].GetProperty("body").GetString().ShouldBe("A simple one, yes.");
        seen.GetProperty("mine").GetBoolean().ShouldBeFalse();
        seen.GetProperty("hidden").ValueKind.ShouldBe(JsonValueKind.Null);

        await factory.DispatchOutboxAsync();
        factory.Emails.To(c.TeacherUser.Email).Count(m => m.Subject == "New question in Fractions club Q&A").ShouldBe(2);
        factory.Emails.To(c.GuardianUser.Email).Select(m => m.Subject).ShouldContain("Your question in Fractions club Q&A was answered");
    }

    [Fact]
    public async Task Staff_hide_posts_from_the_class_and_keep_them_on_record()
    {
        var c = await ClassAsync("Decimals Q&A");
        var (staff, _) = await factory.SignInAsAsync(Roles.SafeguardingLead);
        var bad = (await Ok(await c.Peer.PostAsJsonAsync(Board(c.Offering), new { body = "Add me on my phone 0700 000000" }, Ct))).GetProperty("id").GetGuid();
        var good = (await Ok(await c.Guardian.PostAsJsonAsync(Board(c.Offering), new { body = "Is there homework?" }, Ct))).GetProperty("id").GetGuid();

        (await staff.PostAsJsonAsync($"/api/v1/admin/class-questions/{bad}/moderation", new { action = "Hide" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var hidden = await Ok(await staff.PostAsJsonAsync($"/api/v1/admin/class-questions/{bad}/moderation", new { action = "Hide", reason = "Shares contact details." }, Ct));
        hidden.GetProperty("hidden").GetProperty("reason").GetString().ShouldBe("Shares contact details.");
        (await Code(await staff.PostAsJsonAsync($"/api/v1/admin/class-questions/{bad}/moderation", new { action = "Hide", reason = "Again" }, Ct))).ShouldBe("classes.already_hidden");

        // Gone for the class and its teacher; still there for staff.
        (await Ok(await c.Peer.GetAsync(Board(c.Offering), Ct))).GetProperty("questions").EnumerateArray().Select(q => q.GetProperty("id").GetGuid()).ShouldBe([good]);
        (await c.Teacher.PostAsJsonAsync($"{Board(c.Offering)}/{bad}/answers", new { body = "Please don't" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        var staffBoard = await Ok(await staff.GetAsync(Board(c.Offering), Ct));
        staffBoard.GetProperty("myRole").GetString().ShouldBe("Staff");
        staffBoard.GetProperty("questions").GetArrayLength().ShouldBe(2);

        // An answer can be hidden and shown again on its own.
        var answer = (await Ok(await c.Teacher.PostAsJsonAsync($"{Board(c.Offering)}/{good}/answers", new { body = "Page 12." }, Ct)))
            .GetProperty("answers")[0].GetProperty("id").GetGuid();
        await Ok(await staff.PostAsJsonAsync($"/api/v1/admin/class-questions/{good}/answers/{answer}/moderation", new { action = "Hide", reason = "Wrong page." }, Ct));
        (await Ok(await c.Guardian.GetAsync(Board(c.Offering), Ct))).GetProperty("questions")[0].GetProperty("answers").GetArrayLength().ShouldBe(0);
        await Ok(await staff.PostAsJsonAsync($"/api/v1/admin/class-questions/{good}/answers/{answer}/moderation", new { action = "Show" }, Ct));
        (await Ok(await c.Guardian.GetAsync(Board(c.Offering), Ct))).GetProperty("questions")[0].GetProperty("answers").GetArrayLength().ShouldBe(1);

        (await c.Teacher.PostAsJsonAsync($"/api/v1/admin/class-questions/{good}/moderation", new { action = "Hide", reason = "x" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_member_waits_for_answers_before_asking_more()
    {
        var c = await ClassAsync("Ratios Q&A");
        (await c.Peer.PostAsJsonAsync(Board(c.Offering), new { body = " " }, Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        for (var i = 1; i <= 5; i++)
        {
            await Ok(await c.Peer.PostAsJsonAsync(Board(c.Offering), new { body = $"Question {i}" }, Ct));
        }

        (await Code(await c.Peer.PostAsJsonAsync(Board(c.Offering), new { body = "Question 6" }, Ct))).ShouldBe("classes.too_many_questions");
    }
}
