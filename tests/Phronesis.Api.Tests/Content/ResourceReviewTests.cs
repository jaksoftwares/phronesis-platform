using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Phronesis.Api.Tests.Identity;
using Phronesis.Api.Tests.Infrastructure;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Content;
using Phronesis.Application.Features;
using Phronesis.Domain.Identity;
using Phronesis.Domain.People;
using Phronesis.Infrastructure.Persistence;
using Phronesis.Infrastructure.Persistence.Auditing;
using Phronesis.Infrastructure.Persistence.Outbox;
using Phronesis.Infrastructure.Persistence.Seeding;

namespace Phronesis.Api.Tests.Content;

/// <summary>Review and publishing (P5.2): submit, review with a checklist and conversation, publish or schedule, and new versions.</summary>
[Collection(nameof(SharedDatabase))]
public sealed class ResourceReviewTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
{
    private const string Mine = "/api/v1/me/resources";
    private const string Staff = "/api/v1/admin/resources";
    private const string Review = "/api/v1/admin/content-review";

    private static readonly string[] AllChecks = ["CurriculumFit", "Accuracy", "Language", "Rights", "Safeguarding"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SeedRunner>().RunAsync(Ct);
        await InDb(db => db.Database.ExecuteSqlAsync($"UPDATE admin.feature_flags SET enabled = true WHERE key = 'contributions'", Ct));
        factory.Services.GetRequiredService<IFeatureFlags>().Invalidate();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<T> InDb<T>(Func<PhronesisDbContext, Task<T>> work)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<PhronesisDbContext>());
    }

    private static async Task<JsonElement> Body(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    private static async Task<string> Code(HttpResponseMessage response) => (await Body(response)).GetProperty("code").GetString()!;

    private static string Status(JsonElement resource) => resource.GetProperty("status").GetString()!;

    private async Task<(HttpClient Client, User User)> TeacherAsync()
    {
        var (client, user) = await factory.SignInAsAsync(Roles.Teacher);
        await InDb(async db =>
        {
            var profile = TeacherProfile.Start(user.Id);
            profile.MarkVerified();
            profile.AcceptAgreement(1, DateTimeOffset.UtcNow).IsSuccess.ShouldBeTrue();
            profile.RecordOnboardingFee(DateTimeOffset.UtcNow);
            db.Add(profile);
            profile.ClearDomainEvents();
            return await db.SaveChangesAsync(Ct);
        });
        return (client, user);
    }

    /// <summary>A teacher's draft classified under Grade 7 Mathematics, ready to submit.</summary>
    private static async Task<Guid> DraftAsync(HttpClient author, string root = Mine)
    {
        var id = (await Body(await author.PostAsJsonAsync(root, new { type = "Notes", title = $"Fractions {Guid.NewGuid():N}" }, Ct))).GetProperty("id").GetGuid();
        (await author.PutAsJsonAsync($"{root}/{id}/classification", new { grades = new[] { 7 }, subjects = new[] { "mathematics" } }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await Pdfs.UploadAsync(author, root, id, ct: Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        return id;
    }

    /// <summary>Takes a submitted resource, confirms every check and approves it.</summary>
    private static async Task<JsonElement> ApproveAsync(HttpClient reviewer, Guid id)
    {
        (await reviewer.PostAsync($"{Review}/{id}/start", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await reviewer.PutAsJsonAsync($"{Review}/{id}/checks", new { checks = AllChecks }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        return await Body(await reviewer.PostAsJsonAsync($"{Review}/{id}/approve", new { note = "Clear and accurate." }, Ct));
    }

    [Fact]
    public async Task A_teacher_revises_after_changes_are_requested_and_the_approved_resource_is_published()
    {
        var (teacher, teacherUser) = await TeacherAsync();
        var (reviewer, reviewerUser) = await factory.SignInAsAsync(Roles.AcademicReviewer);
        var (manager, _) = await factory.SignInAsAsync(Roles.ContentManager);

        var unclassified = (await Body(await teacher.PostAsJsonAsync(Mine, new { type = "Notes", title = "Not placed yet" }, Ct))).GetProperty("id").GetGuid();
        (await Code(await teacher.PostAsJsonAsync($"{Mine}/{unclassified}/submit", new { }, Ct))).ShouldBe("common.validation_failed");
        (await reviewer.GetAsync($"{Review}/{unclassified}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound, "reviewers never see unsent drafts");

        var id = await DraftAsync(teacher);
        var submitted = await Body(await teacher.PostAsJsonAsync($"{Mine}/{id}/submit", new { changeNote = "First version" }, Ct));
        Status(submitted).ShouldBe("Submitted");
        (await Code(await teacher.PutAsJsonAsync($"{Mine}/{id}", new { type = "Notes", title = "Sneaky edit" }, Ct))).ShouldBe("content.not_editable");

        var queue = await Body(await reviewer.GetAsync(Review, Ct));
        queue.GetProperty("data").EnumerateArray().ShouldContain(i => i.GetProperty("id").GetGuid() == id && i.GetProperty("author").GetProperty("id").GetGuid() == teacherUser.Id);

        (await reviewer.PostAsync($"{Review}/{id}/start", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await Body(await reviewer.GetAsync($"{Review}?mine=true", Ct))).GetProperty("data").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()).ShouldContain(id);
        (await reviewer.PutAsJsonAsync($"{Review}/{id}/checks", new { checks = new[] { "Accuracy" } }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await Code(await reviewer.PostAsJsonAsync($"{Review}/{id}/approve", new { }, Ct))).ShouldBe("content.checklist_incomplete");
        (await Code(await reviewer.PostAsJsonAsync($"{Review}/{id}/request-changes", new { message = " " }, Ct))).ShouldBe("common.validation_failed");
        var sentBack = await Body(await reviewer.PostAsJsonAsync($"{Review}/{id}/request-changes", new { message = "Add a worked example for 3/4 + 1/8." }, Ct));
        Status(sentBack).ShouldBe("ChangesRequested");

        // The teacher reads the request, answers it in the thread, revises and sends it again.
        var mine = await Body(await teacher.GetAsync($"{Mine}/{id}", Ct));
        var request = mine.GetProperty("comments").EnumerateArray().Single();
        request.GetProperty("kind").GetString().ShouldBe("ChangesRequested");
        request.GetProperty("author").GetProperty("id").GetGuid().ShouldBe(reviewerUser.Id);
        var replied = await Body(await teacher.PostAsJsonAsync($"{Mine}/{id}/comments", new { body = "Added, with a diagram.", replyTo = request.GetProperty("id").GetGuid() }, Ct));
        replied.GetProperty("comments")[1].GetProperty("replyToId").GetGuid().ShouldBe(request.GetProperty("id").GetGuid());
        (await teacher.PutAsJsonAsync($"{Mine}/{id}", new { type = "Notes", title = "Adding fractions, with worked examples" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        Status(await Body(await teacher.PostAsJsonAsync($"{Mine}/{id}/submit", new { changeNote = "Worked examples added" }, Ct))).ShouldBe("Submitted");

        var approved = await ApproveAsync(reviewer, id);
        Status(approved).ShouldBe("Approved");
        var version = approved.GetProperty("versions")[0];
        version.GetProperty("checks").GetArrayLength().ShouldBe(AllChecks.Length);
        version.GetProperty("reviewer").GetProperty("id").GetGuid().ShouldBe(reviewerUser.Id);

        var published = await Body(await manager.PostAsJsonAsync($"{Staff}/{id}/publish", new { }, Ct));
        Status(published).ShouldBe("Published");
        published.GetProperty("publishedVersion").GetInt32().ShouldBe(1);
        published.GetProperty("versions")[0].GetProperty("status").GetString().ShouldBe("Published");

        (await Code(await teacher.PostAsync($"{Mine}/{id}/archive", null, Ct))).ShouldBe("content.wrong_state", "a live resource is withdrawn by content staff");

        var actions = await InDb(db => db.Set<AuditEntry>().Where(e => e.TargetId == id.ToString()).Select(e => e.Action).ToListAsync(Ct));
        actions.ShouldContain("content.resource_submit");
        actions.ShouldContain("content.review_request_changes");
        actions.ShouldContain("content.review_approve");
        actions.ShouldContain("content.resource_publish");
        (await InDb(db => db.Set<OutboxMessage>().Where(m => m.Type.Contains("ResourcePublished")).Select(m => m.Payload).ToListAsync(Ct)))
            .Count(p => p.Contains(id.ToString(), StringComparison.OrdinalIgnoreCase)).ShouldBe(1);
    }

    [Fact]
    public async Task The_reviewer_may_approve_and_publish_in_one_step()
    {
        var (teacher, _) = await TeacherAsync();
        var (reviewer, _) = await factory.SignInAsAsync(Roles.AcademicReviewer);
        var id = await DraftAsync(teacher);
        await teacher.PostAsJsonAsync($"{Mine}/{id}/submit", new { }, Ct);
        await reviewer.PostAsync($"{Review}/{id}/start", null, Ct);
        await reviewer.PutAsJsonAsync($"{Review}/{id}/checks", new { checks = AllChecks }, Ct);

        var published = await Body(await reviewer.PostAsJsonAsync($"{Review}/{id}/approve", new { note = "Good.", publish = true }, Ct));
        Status(published).ShouldBe("Published");
        published.GetProperty("publishedVersion").GetInt32().ShouldBe(1);

        var second = await DraftAsync(teacher);
        await teacher.PostAsJsonAsync($"{Mine}/{second}/submit", new { }, Ct);
        await reviewer.PostAsync($"{Review}/{second}/start", null, Ct);
        await reviewer.PutAsJsonAsync($"{Review}/{second}/checks", new { checks = AllChecks }, Ct);
        var scheduled = await Body(await reviewer.PostAsJsonAsync($"{Review}/{second}/approve", new { publishAt = DateTimeOffset.UtcNow.AddDays(1) }, Ct));
        Status(scheduled).ShouldBe("Scheduled");
    }

    [Fact]
    public async Task Nobody_reviews_their_own_resource_or_takes_over_someone_elses_review()
    {
        var (owner, _) = await factory.SignInAsAsync(Roles.SuperAdmin);
        var id = await DraftAsync(owner, Staff);
        await owner.PostAsJsonAsync($"{Staff}/{id}/submit", new { }, Ct);

        (await Code(await owner.PostAsync($"{Review}/{id}/start", null, Ct))).ShouldBe("content.own_resource");

        var (first, _) = await factory.SignInAsAsync(Roles.AcademicReviewer);
        var (second, _) = await factory.SignInAsAsync(Roles.AcademicReviewer);
        (await first.PostAsync($"{Review}/{id}/start", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await Code(await second.PostAsync($"{Review}/{id}/start", null, Ct))).ShouldBe("content.wrong_state");
        (await Code(await second.PostAsJsonAsync($"{Review}/{id}/approve", new { }, Ct))).ShouldBe("content.not_your_review");
        (await Code(await second.PostAsJsonAsync($"{Review}/{id}/reject", new { reason = "No." }, Ct))).ShouldBe("content.not_your_review");
    }

    [Fact]
    public async Task An_approved_resource_is_scheduled_and_published_when_its_time_comes()
    {
        var (teacher, _) = await TeacherAsync();
        var (reviewer, _) = await factory.SignInAsAsync(Roles.AcademicReviewer);
        var (manager, _) = await factory.SignInAsAsync(Roles.ContentManager);
        var id = await DraftAsync(teacher);
        await teacher.PostAsJsonAsync($"{Mine}/{id}/submit", new { }, Ct);
        await ApproveAsync(reviewer, id);

        (await Code(await manager.PostAsJsonAsync($"{Staff}/{id}/publish", new { publishAt = factory.Time.GetUtcNow().AddMinutes(-5) }, Ct))).ShouldBe("common.validation_failed");
        var scheduled = await Body(await manager.PostAsJsonAsync($"{Staff}/{id}/publish", new { publishAt = DateTimeOffset.UtcNow.AddDays(1) }, Ct));
        Status(scheduled).ShouldBe("Scheduled");
        Status(await Body(await manager.PostAsync($"{Staff}/{id}/unschedule", null, Ct))).ShouldBe("Approved");
        await manager.PostAsJsonAsync($"{Staff}/{id}/publish", new { publishAt = DateTimeOffset.UtcNow.AddHours(2) }, Ct);

        // Nothing is due yet; then the time comes.
        (await PublishDueAsync()).ShouldBe(0);
        await InDb(db => db.Database.ExecuteSqlAsync(
            $"UPDATE content.resource_versions SET scheduled_for = {factory.Time.GetUtcNow().AddMinutes(-1)} WHERE resource_id = {id}", Ct));
        (await PublishDueAsync()).ShouldBeGreaterThanOrEqualTo(1);

        var live = await Body(await manager.GetAsync($"{Staff}/{id}", Ct));
        Status(live).ShouldBe("Published");
        live.GetProperty("versions")[0].GetProperty("publishedAt").ValueKind.ShouldBe(JsonValueKind.String);
        (await InDb(db => db.Set<AuditEntry>().CountAsync(e => e.TargetId == id.ToString() && e.Action == "content.resource_publish" && e.ActorUserId == null, Ct)))
            .ShouldBe(1, "the scheduler publishes on its own; the person who scheduled it is on the version");
    }

    private async Task<int> PublishDueAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<ICommandHandler<PublishDueResources, int>>().Handle(new PublishDueResources(), Ct);
        result.IsSuccess.ShouldBeTrue();
        return result.Value;
    }

    [Fact]
    public async Task A_new_version_is_reviewed_while_the_published_one_stays_live()
    {
        var (teacher, _) = await TeacherAsync();
        var (reviewer, _) = await factory.SignInAsAsync(Roles.AcademicReviewer);
        var (manager, _) = await factory.SignInAsAsync(Roles.ContentManager);
        var id = await DraftAsync(teacher);
        await teacher.PostAsJsonAsync($"{Mine}/{id}/submit", new { }, Ct);
        await ApproveAsync(reviewer, id);
        await manager.PostAsJsonAsync($"{Staff}/{id}/publish", new { }, Ct);

        (await Code(await teacher.PutAsJsonAsync($"{Mine}/{id}", new { type = "Notes", title = "Edited live" }, Ct))).ShouldBe("content.not_editable");
        var second = await Body(await teacher.PostAsync($"{Mine}/{id}/versions", null, Ct));
        Status(second).ShouldBe("Draft");
        second.GetProperty("publishedVersion").GetInt32().ShouldBe(1);
        second.GetProperty("versions").EnumerateArray().Select(v => v.GetProperty("status").GetString()).ShouldBe(["Published", "Draft"]);

        // Rejected: version 1 stays live.
        await teacher.PutAsJsonAsync($"{Mine}/{id}", new { type = "Notes", title = "Fractions, second edition" }, Ct);
        await teacher.PostAsJsonAsync($"{Mine}/{id}/submit", new { changeNote = "Second edition" }, Ct);
        await reviewer.PostAsync($"{Review}/{id}/start", null, Ct);
        var rejected = await Body(await reviewer.PostAsJsonAsync($"{Review}/{id}/reject", new { reason = "The new examples contain errors." }, Ct));
        Status(rejected).ShouldBe("Published");
        rejected.GetProperty("versions").EnumerateArray().Select(v => v.GetProperty("status").GetString()).ShouldBe(["Published", "Rejected"]);

        // A third version is approved and replaces the first.
        await teacher.PostAsync($"{Mine}/{id}/versions", null, Ct);
        await teacher.PostAsJsonAsync($"{Mine}/{id}/submit", new { changeNote = "Corrected examples" }, Ct);
        await ApproveAsync(reviewer, id);
        var replaced = await Body(await manager.PostAsJsonAsync($"{Staff}/{id}/publish", new { }, Ct));
        replaced.GetProperty("publishedVersion").GetInt32().ShouldBe(3);
        replaced.GetProperty("versions").EnumerateArray().Select(v => v.GetProperty("status").GetString()).ShouldBe(["Superseded", "Rejected", "Published"]);

        // Content staff withdraw a live resource.
        Status(await Body(await manager.PostAsync($"{Staff}/{id}/archive", null, Ct))).ShouldBe("Archived");
    }
}
