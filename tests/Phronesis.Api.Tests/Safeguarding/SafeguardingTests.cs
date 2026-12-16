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
using Phronesis.Application.Safeguarding;
using Phronesis.Domain.Classes;
using Phronesis.Domain.Commerce;
using Phronesis.Domain.Identity;
using Phronesis.Infrastructure.Persistence;

namespace Phronesis.Api.Tests.Safeguarding;

/// <summary>Concerns, restrictions and blocked teachers (P10.5). Takedowns are tested with the store, where people hold bought papers.</summary>
[Collection(nameof(SharedDatabase))]
public sealed class SafeguardingTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
{
    private const string Mine = "/api/v1/me/concerns";
    private const string Desk = "/api/v1/admin/concerns";
    private const string Blocks = "/api/v1/me/blocked-teachers";
    private const string Link = "https://meet.google.com/abc-defg-hij";
    private static readonly string[] Days = ["Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday"];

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

    private static Guid Id(JsonElement e) => e.GetProperty("id").GetGuid();

    private async Task<List<string>> SubjectsTo(User user)
    {
        await factory.DispatchOutboxAsync();
        return factory.Emails.To(user.Email).Select(m => m.Subject).ToList();
    }

    private static async Task<JsonElement> RaiseAsync(HttpClient client, string subject, Guid? about, string description = "It worries me.", bool inDanger = false) =>
        await Ok(await client.PostAsJsonAsync(Mine, new { subject, subjectId = about, description, inDanger }, Ct));

    private static async Task<List<Guid>> ListedAsync(HttpClient staff, string query = "") =>
        (await Ok(await staff.GetAsync($"{Desk}?size=100{query}", Ct))).GetProperty("data").EnumerateArray().Select(Id).ToList();

    private static Task<HttpResponseMessage> RestrictAsync(HttpClient staff, Guid user, string kind, Guid? concern = null) =>
        staff.PostAsJsonAsync($"/api/v1/admin/users/{user}/restrictions", new { kind, reason = "While we look into a report.", concernId = concern }, Ct);

    private async Task SetContributionsAsync(bool enabled)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<PhronesisDbContext>().Database
            .ExecuteSqlAsync($"UPDATE admin.feature_flags SET enabled = {enabled} WHERE key = 'contributions'", Ct);
        factory.Services.GetRequiredService<IFeatureFlags>().Invalidate();
    }

    private sealed record Arena(HttpClient Teacher, User TeacherUser, Guid Offering);

    private async Task<Arena> OneToOneAsync()
    {
        var (teacher, teacherUser) = await ClassSetup.TeacherAsync(factory);
        await Ok(await teacher.PutAsJsonAsync("/api/v1/teacher/availability/weekly", new
        {
            weekly = Days.Select(d => new { day = d, window = new { start = "16:00:00", end = "18:00:00" } }).ToArray(),
            minNoticeHours = 12,
            horizonDays = 28,
        }, Ct));
        var offering = Id(await Ok(await teacher.PostAsJsonAsync("/api/v1/teacher/classes", new { title = "Fractions", grade = 7, subjectCode = "mathematics", durationMinutes = 60 }, Ct)));
        await Ok(await teacher.PostAsync($"/api/v1/teacher/classes/{offering}/publish", null, Ct));
        return new Arena(teacher, teacherUser, offering);
    }

    private static Task<HttpResponseMessage> BookAsync(HttpClient client, Guid offering, int inDays = 2, Guid? forLearner = null) =>
        client.PostAsJsonAsync($"/api/v1/classes/{offering}/bookings", new
        {
            startsAt = new DateTimeOffset(NairobiTime.DateOf(DateTimeOffset.UtcNow).AddDays(inDays).ToDateTime(new TimeOnly(16, 0)), TimeSpan.FromHours(3)),
            forLearnerId = forLearner,
        }, Ct);

    [Fact]
    public async Task A_concern_is_raised_taken_on_and_closed_and_whoever_raised_it_learns_only_that_it_is_closed()
    {
        var (lead, leadUser) = await factory.SignInAsAsync(Roles.SafeguardingLead);
        var (learner, learnerUser) = await factory.SignInAsAsync(Roles.Learner);
        var (_, person) = await factory.SignInAsAsync(Roles.Guardian);

        (await learner.PostAsJsonAsync(Mine, new { subject = "Person", subjectId = Guid.NewGuid(), description = "x" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await learner.PostAsJsonAsync(Mine, new { subject = "Person", description = "x" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await learner.PostAsJsonAsync(Mine, new { subject = "Other", description = " " }, Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await Code(await learner.PostAsJsonAsync(Mine, new { subject = "Person", subjectId = learnerUser.Id, description = "x" }, Ct))).ShouldBe("safeguarding.about_yourself");

        var raised = await RaiseAsync(learner, "Person", person.Id, "They asked where I live.");
        var (id, reference) = (Id(raised), raised.GetProperty("reference").GetString()!);
        (await SubjectsTo(learnerUser)).ShouldContain($"We received your concern ({reference})");
        (await SubjectsTo(leadUser)).ShouldContain($"New safeguarding concern {reference}");
        factory.Emails.To(leadUser.Email).Single(m => m.Subject.Contains(reference, StringComparison.Ordinal)).HtmlBody
            .ShouldNotContain("where I live", customMessage: "emails never carry the words of a concern");

        (await ListedAsync(lead, "&assignee=none")).ShouldContain(id);
        var taken = await Ok(await lead.PostAsJsonAsync($"{Desk}/{id}/assign", new { assigneeUserId = leadUser.Id }, Ct));
        (taken.GetProperty("status").GetString(), taken.GetProperty("severity").GetString(), taken.GetProperty("person").GetProperty("name").GetString())
            .ShouldBe(("InProgress", "High", person.DisplayName));
        (await Code(await lead.PostAsJsonAsync($"{Desk}/{id}/assign", new { assigneeUserId = learnerUser.Id }, Ct))).ShouldBe("common.validation_failed");
        await Ok(await lead.PostAsJsonAsync($"{Desk}/{id}/notes", new { text = "Called the guardian: ZQSECRET." }, Ct));
        (await lead.PostAsJsonAsync($"{Desk}/{id}/close", new { outcome = "ActionTaken", finding = "" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var closed = await Ok(await lead.PostAsJsonAsync($"{Desk}/{id}/close", new { outcome = "ActionTaken", finding = "ZQSECRET spoken to." }, Ct));
        closed.GetProperty("records").EnumerateArray().Select(r => r.GetProperty("kind").GetString()).ShouldBe(["Assigned", "Note", "Closed"]);

        var mine = await Ok(await learner.GetAsync(Mine, Ct));
        mine.GetProperty("data").EnumerateArray().Single().GetProperty("closed").GetBoolean().ShouldBeTrue();
        mine.GetRawText().ShouldNotContain("ZQSECRET");
        (await SubjectsTo(learnerUser)).ShouldContain($"We finished looking into your concern ({reference})");
        factory.Emails.To(learnerUser.Email).ShouldAllBe(m => !m.HtmlBody.Contains("ZQSECRET", StringComparison.Ordinal));

        // Every step is in the audit trail, without the words: more staff read the trail than handle concerns.
        await using var scope = factory.Services.CreateAsyncScope();
        var trail = await scope.ServiceProvider.GetRequiredService<PhronesisDbContext>().Database
            .SqlQuery<string>($"SELECT action || ' ' || coalesce(after::text, '') AS \"Value\" FROM audit.entries WHERE target_id = {id.ToString()}").ToListAsync(Ct);
        trail.Select(t => t.Split(' ')[0]).ShouldBe(
            ["safeguarding.concern_raise", "safeguarding.concern_assign", "safeguarding.concern_note", "safeguarding.concern_close"], ignoreOrder: true);
        trail.ShouldAllBe(t => !t.Contains("ZQSECRET", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Staff_never_see_a_concern_about_themselves()
    {
        var (lead, leadUser) = await factory.SignInAsAsync(Roles.SafeguardingLead);
        var (admin, adminUser) = await factory.SignInAsAsync(Roles.Admin);
        var (learner, _) = await factory.SignInAsAsync(Roles.Learner);
        var raised = await RaiseAsync(learner, "Person", leadUser.Id);
        var (id, reference) = (Id(raised), raised.GetProperty("reference").GetString()!);
        var aboutAnother = (await RaiseAsync(learner, "Other", null)).GetProperty("reference").GetString()!;

        (await ListedAsync(lead)).ShouldNotContain(id);
        (await ListedAsync(lead, $"&about={leadUser.Id}")).ShouldBeEmpty();
        (await lead.GetAsync($"{Desk}/{id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await lead.PostAsJsonAsync($"{Desk}/{id}/close", new { outcome = "NoActionNeeded", finding = "x" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await ListedAsync(admin)).ShouldContain(id);
        (await Code(await admin.PostAsJsonAsync($"{Desk}/{id}/assign", new { assigneeUserId = leadUser.Id }, Ct))).ShouldBe("safeguarding.about_them");

        // They are told about other concerns, and never about this one.
        var mail = await SubjectsTo(leadUser);
        mail.ShouldContain($"New safeguarding concern {aboutAnother}");
        mail.ShouldNotContain(s => s.Contains(reference, StringComparison.Ordinal));
        (await Code(await RestrictAsync(lead, leadUser.Id, "Booking"))).ShouldNotBeNull();
        (await RestrictAsync(lead, adminUser.Id, "Booking")).StatusCode.ShouldBe(HttpStatusCode.Forbidden, "only a Super Admin restricts an Admin");
    }

    [Fact]
    public async Task Urgent_concerns_reach_the_admins_at_once_and_late_ones_are_escalated_once()
    {
        var (_, adminUser) = await factory.SignInAsAsync(Roles.Admin);
        var (_, _) = await factory.SignInAsAsync(Roles.SafeguardingLead);
        var (learner, _) = await factory.SignInAsAsync(Roles.Learner);

        var urgent = (await RaiseAsync(learner, "Other", null, "Someone is following me.", inDanger: true)).GetProperty("reference").GetString();
        var calm = await RaiseAsync(learner, "Other", null);
        var reference = calm.GetProperty("reference").GetString();
        var mail = await SubjectsTo(adminUser);
        mail.ShouldContain($"Urgent: concern {urgent}, someone may be in danger");
        mail.ShouldNotContain($"New safeguarding concern {reference}");

        await using var scope = factory.Services.CreateAsyncScope();
        var id = Id(calm);
        await scope.ServiceProvider.GetRequiredService<PhronesisDbContext>().Database
            .ExecuteSqlAsync($"UPDATE safeguarding.concerns SET pick_up_due = {factory.Time.GetUtcNow().AddMinutes(-1)} WHERE id = {id}", Ct);
        var timers = scope.ServiceProvider.GetRequiredService<ICommandHandler<RunConcernTimers, int>>();
        (await timers.Handle(new RunConcernTimers(), Ct)).Value.ShouldBeGreaterThanOrEqualTo(1);
        (await SubjectsTo(adminUser)).ShouldContain($"Concern {reference} was escalated");

        await using var again = factory.Services.CreateAsyncScope();
        (await again.ServiceProvider.GetRequiredService<ICommandHandler<RunConcernTimers, int>>().Handle(new RunConcernTimers(), Ct)).Value.ShouldBe(0);
    }

    [Fact]
    public async Task Class_concerns_share_the_workspace_and_close_on_both_sides()
    {
        var (lead, _) = await factory.SignInAsAsync(Roles.SafeguardingLead);
        var arena = await OneToOneAsync();
        var family = await ClassSetup.FamilyAsync(factory);
        await ClassSetup.GrantAsync(factory, family.LearnerUser.Id, EntitlementCatalogue.SessionCredits, 2);
        var booking = Id(await Ok(await BookAsync(family.Learner, arena.Offering)));

        var first = Id(await Ok(await family.Learner.PostAsJsonAsync($"/api/v1/me/class-bookings/{booking}/concerns", new { description = "He shouted." }, Ct)));
        var second = Id(await Ok(await family.Learner.PostAsJsonAsync($"/api/v1/me/class-bookings/{booking}/concerns", new { description = "Again." }, Ct)));
        var listed = (await Ok(await lead.GetAsync($"{Desk}?subject=Class&about={arena.TeacherUser.Id}", Ct))).GetProperty("data").EnumerateArray().Select(Id).ToList();
        listed.Count.ShouldBe(2);
        var views = new List<JsonElement>();
        foreach (var concern in listed)
        {
            views.Add(await Ok(await lead.GetAsync($"{Desk}/{concern}", Ct)));
        }

        JsonElement Of(Guid incident) => views.Single(v => v.GetProperty("subjectId").GetGuid() == incident);
        (Of(first).GetProperty("excerpt").GetString(), Of(first).GetProperty("others").GetArrayLength()).ShouldBe(("Fractions", 1));

        // Closed in the workspace: the class report is settled, and what staff found isn't passed on.
        await Ok(await lead.PostAsJsonAsync($"{Desk}/{Id(Of(first))}/close", new { outcome = "ActionTaken", finding = "ZQSECRET warned." }, Ct));
        (await Ok(await lead.GetAsync($"/api/v1/admin/class-incidents/{first}", Ct))).GetRawText().ShouldContain("Upheld");
        await factory.DispatchOutboxAsync();
        factory.Emails.To(family.LearnerUser.Email).ShouldAllBe(m => !m.HtmlBody.Contains("ZQSECRET", StringComparison.Ordinal));

        // Settled from the class: the concern closes too.
        await Ok(await lead.PostAsJsonAsync($"/api/v1/admin/class-incidents/{second}/resolve", new { upheld = false, note = "Same event." }, Ct));
        (await Ok(await lead.GetAsync($"{Desk}/{Id(Of(second))}", Ct))).GetProperty("outcome").GetString().ShouldBe("NoActionNeeded");
    }

    [Fact]
    public async Task Only_the_class_can_report_a_class_question()
    {
        var arena = await OneToOneAsync();
        var family = await ClassSetup.FamilyAsync(factory);
        await ClassSetup.GrantAsync(factory, family.LearnerUser.Id, EntitlementCatalogue.SessionCredits, 1);
        await Ok(await BookAsync(family.Learner, arena.Offering));
        await Ok(await arena.Teacher.PostAsync($"/api/v1/teacher/bookings/{Id((await Ok(await arena.Teacher.GetAsync("/api/v1/teacher/bookings", Ct))).EnumerateArray().Single())}/confirm", null, Ct));
        var board = $"/api/v1/classes/{arena.Offering}/questions";
        var question = Id(await Ok(await family.Learner.PostAsJsonAsync(board, new { body = "What is a half?" }, Ct)));
        var answer = Id((await Ok(await arena.Teacher.PostAsJsonAsync($"{board}/{question}/answers", new { body = "Call me on my phone." }, Ct))).GetProperty("answers")[0]);

        var (stranger, _) = await factory.SignInAsAsync(Roles.Learner);
        (await stranger.PostAsJsonAsync(Mine, new { subject = "ClassAnswer", subjectId = answer, description = "x" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        var id = Id(await RaiseAsync(family.Learner, "ClassAnswer", answer));
        await RaiseAsync(arena.Teacher, "ClassQuestion", question);

        var (lead, _) = await factory.SignInAsAsync(Roles.SafeguardingLead);
        var seen = await Ok(await lead.GetAsync($"{Desk}/{id}", Ct));
        (seen.GetProperty("excerpt").GetString(), seen.GetProperty("person").GetProperty("id").GetGuid()).ShouldBe(("Call me on my phone.", arena.TeacherUser.Id));

        // Stopped from posting in classes.
        await Ok(await RestrictAsync(lead, arena.TeacherUser.Id, "Questions", id));
        (await Code(await arena.Teacher.PostAsJsonAsync($"{board}/{question}/answers", new { body = "Sorry" }, Ct))).ShouldBe("safeguarding.restricted");
        (await Ok(await lead.GetAsync($"{Desk}/{id}", Ct))).GetProperty("records").EnumerateArray().Single().GetProperty("kind").GetString().ShouldBe("Action");
    }

    [Fact]
    public async Task A_teacher_stopped_from_teaching_disappears_from_booking_and_nobody_joins_their_class()
    {
        var (lead, _) = await factory.SignInAsAsync(Roles.SafeguardingLead);
        var arena = await OneToOneAsync();
        var family = await ClassSetup.FamilyAsync(factory);
        await ClassSetup.GrantAsync(factory, family.LearnerUser.Id, EntitlementCatalogue.SessionCredits, 3);
        var booking = Id(await Ok(await BookAsync(family.Learner, arena.Offering)));
        var waiting = Id(await Ok(await BookAsync(family.Learner, arena.Offering, inDays: 3)));
        var session = (await Ok(await arena.Teacher.PostAsync($"/api/v1/teacher/bookings/{booking}/confirm", null, Ct))).GetProperty("sessionId").GetGuid();
        await Ok(await arena.Teacher.PutAsJsonAsync($"/api/v1/teacher/sessions/{session}/meet-link", new { meetLink = Link }, Ct));
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PhronesisDbContext>().Database;
        var start = DateTimeOffset.UtcNow.AddMinutes(5);
        await db.ExecuteSqlAsync($"UPDATE classes.class_sessions SET starts_at = {start}, ends_at = {start.AddHours(1)} WHERE id = {session}", Ct);
        await db.ExecuteSqlAsync($"UPDATE booking.bookings SET starts_at = {start}, ends_at = {start.AddHours(1)} WHERE id = {booking}", Ct);

        var restriction = Id(await Ok(await RestrictAsync(lead, arena.TeacherUser.Id, "Teaching")));
        (await Code(await RestrictAsync(lead, arena.TeacherUser.Id, "Teaching"))).ShouldBe("safeguarding.already_restricted");
        (await SubjectsTo(arena.TeacherUser)).ShouldContain("You can't teach live classes for now");
        (await Ok(await arena.Teacher.GetAsync("/api/v1/me/restrictions", Ct))).EnumerateArray().Single().GetProperty("reason").GetString().ShouldBe("While we look into a report.");

        (await family.Learner.GetAsync($"/api/v1/classes/{arena.Offering}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await BookAsync(family.Learner, arena.Offering, inDays: 4)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await Code(await family.Learner.PostAsync($"/api/v1/me/class-bookings/{booking}/join", null, Ct))).ShouldBe("classes.on_hold");
        (await Ok(await family.Learner.GetAsync("/api/v1/me/class-bookings", Ct))).GetRawText().ShouldNotContain(Link, customMessage: "the booking page gives no way around it");
        (await Code(await arena.Teacher.PostAsync($"/api/v1/teacher/sessions/{session}/join", null, Ct))).ShouldBe("safeguarding.restricted");
        (await arena.Teacher.PostAsync($"/api/v1/teacher/bookings/{waiting}/confirm", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Conflict);

        (await Ok(await lead.PostAsync($"/api/v1/admin/restrictions/{restriction}/lift", null, Ct))).GetProperty("active").GetBoolean().ShouldBeFalse();
        (await SubjectsTo(arena.TeacherUser)).ShouldContain("You can teach live classes again");
        await Ok(await family.Learner.PostAsync($"/api/v1/me/class-bookings/{booking}/join", null, Ct));
        await Ok(await arena.Teacher.PostAsync($"/api/v1/teacher/bookings/{waiting}/confirm", null, Ct));
    }

    [Fact]
    public async Task Restricted_people_cannot_book_or_publish()
    {
        var (lead, _) = await factory.SignInAsAsync(Roles.SafeguardingLead);
        var arena = await OneToOneAsync();
        var family = await ClassSetup.FamilyAsync(factory);
        await Ok(await RestrictAsync(lead, family.LearnerUser.Id, "Booking"));
        (await Code(await BookAsync(family.Learner, arena.Offering))).ShouldBe("safeguarding.restricted");
        (await Code(await BookAsync(family.Guardian, arena.Offering, forLearner: family.LearnerId))).ShouldBe("safeguarding.learner_restricted");

        await Ok(await RestrictAsync(lead, arena.TeacherUser.Id, "Publishing"));
        await SetContributionsAsync(true);
        var refused = await Code(await arena.Teacher.PostAsJsonAsync("/api/v1/me/resources", new { type = "Notes", title = "Fractions" }, Ct));
        await SetContributionsAsync(false);
        refused.ShouldBe("safeguarding.restricted");
        var ended = DateTimeOffset.UtcNow.AddDays(-1);
        (await lead.PostAsJsonAsync($"/api/v1/admin/users/{family.GuardianUser.Id}/restrictions", new { kind = "Booking", reason = "x", endsAt = ended }, Ct))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_blocked_teacher_gets_no_new_classes_and_a_child_cannot_undo_a_guardians_block()
    {
        var arena = await OneToOneAsync();
        var family = await ClassSetup.FamilyAsync(factory);
        await ClassSetup.GrantAsync(factory, family.LearnerUser.Id, EntitlementCatalogue.SessionCredits, 2);
        var waiting = Id(await Ok(await BookAsync(family.Learner, arena.Offering)));
        (await family.Guardian.PostAsJsonAsync(Blocks, new { teacherUserId = arena.TeacherUser.Id }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound, "a guardian says for which learner");
        var (stranger, _) = await factory.SignInAsAsync(Roles.Guardian);
        (await stranger.PostAsJsonAsync(Blocks, new { teacherUserId = arena.TeacherUser.Id, learnerId = family.LearnerId }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        var body = new { teacherUserId = arena.TeacherUser.Id, learnerId = family.LearnerId };
        var block = Id(await Ok(await family.Guardian.PostAsJsonAsync(Blocks, body, Ct)));
        Id(await Ok(await family.Guardian.PostAsJsonAsync(Blocks, body, Ct))).ShouldBe(block, "asking again changes nothing");
        (await Code(await BookAsync(family.Learner, arena.Offering, inDays: 3))).ShouldBe("safeguarding.teacher_blocked");
        (await Code(await arena.Teacher.PostAsync($"/api/v1/teacher/bookings/{waiting}/confirm", null, Ct))).ShouldBe("classes.learner_unavailable", "the teacher isn't told why");

        (await Ok(await family.Learner.GetAsync(Blocks, Ct))).EnumerateArray().Single().GetProperty("canRemove").GetBoolean().ShouldBeFalse();
        (await Code(await family.Learner.DeleteAsync($"{Blocks}/{block}", Ct))).ShouldBe("safeguarding.guardians_block");
        (await stranger.DeleteAsync($"{Blocks}/{block}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await family.Guardian.DeleteAsync($"{Blocks}/{block}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await Ok(await BookAsync(family.Learner, arena.Offering, inDays: 3));
    }
}
