using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Phronesis.Api.Tests.Content;
using Phronesis.Api.Tests.Identity;
using Phronesis.Api.Tests.Infrastructure;
using Phronesis.Application.Authorization;
using Phronesis.Application.Features;
using Phronesis.Domain.Identity;
using Phronesis.Domain.People;
using Phronesis.Infrastructure.Persistence;
using Phronesis.Infrastructure.Persistence.Seeding;

namespace Phronesis.Api.Tests.Learning;

/// <summary>The learner workspace (P6.1) and activity tracking (P6.2).</summary>
[Collection(nameof(SharedDatabase))]
public sealed class WorkspaceTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
{
    private const string Curriculum = "/api/v1/admin/curriculum";
    private const string Resources = "/api/v1/admin/resources";
    private const string Questions = "/api/v1/admin/questions";
    private const string Assessments = "/api/v1/admin/assessments";
    private const string Review = "/api/v1/admin/content-review";
    private const string Workspace = "/api/v1/me/learning";

    private static readonly string[] AllChecks = ["CurriculumFit", "Accuracy", "Language", "Rights", "Safeguarding"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SeedRunner>().RunAsync(Ct);
        await scope.ServiceProvider.GetRequiredService<PhronesisDbContext>().Database
            .ExecuteSqlAsync($"UPDATE admin.feature_flags SET enabled = true WHERE key IN ('learning', 'library', 'assessments')", Ct);
        factory.Services.GetRequiredService<IFeatureFlags>().Invalidate();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static async Task<JsonElement> Body(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    private static async Task<string> Code(HttpResponseMessage response) => (await Body(response)).GetProperty("code").GetString()!;

    private sealed record World(string Subject, Guid Topic1, Guid Topic2, Guid Notes1, Guid Notes2, Guid Exercise, Guid Question, HttpClient Manager);

    /// <summary>
    /// A fresh Grade 7 subject with two sub-strands: premium notes in each, and a free one-question exercise in the
    /// first, all published.
    /// </summary>
    private async Task<World> WorldAsync()
    {
        var (manager, _) = await factory.SignInAsAsync(Roles.ContentManager);
        var (reviewer, _) = await factory.SignInAsAsync(Roles.AcademicReviewer);
        var code = $"ws_{Guid.NewGuid():N}"[..20];
        await manager.PostAsJsonAsync($"{Curriculum}/subjects", new { code, name = "Workspace Science" }, Ct);
        await manager.PutAsJsonAsync($"{Curriculum}/grades/7/subjects/{code}", new { offered = true }, Ct);
        var outline = await Body(await manager.PostAsJsonAsync($"{Curriculum}/grades/7/subjects/{code}/strands", new { number = "1.0", name = "Plants" }, Ct));
        var strand = outline.GetProperty("strands")[0].GetProperty("id").GetGuid();
        await manager.PostAsJsonAsync($"{Curriculum}/strands/{strand}/sub-strands", new { number = "1.1", name = "Roots" }, Ct);
        outline = await Body(await manager.PostAsJsonAsync($"{Curriculum}/strands/{strand}/sub-strands", new { number = "1.2", name = "Leaves" }, Ct));
        var subs = outline.GetProperty("strands")[0].GetProperty("subStrands");
        var (topic1, topic2) = (subs[0].GetProperty("id").GetGuid(), subs[1].GetProperty("id").GetGuid());

        async Task PublishAsync(Guid resource, Guid topic)
        {
            await manager.PutAsJsonAsync($"{Resources}/{resource}/classification", new { grades = new[] { 7 }, subjects = new[] { code }, topics = new[] { topic } }, Ct);
            (await manager.PostAsJsonAsync($"{Resources}/{resource}/submit", new { }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
            await reviewer.PostAsync($"{Review}/{resource}/start", null, Ct);
            await reviewer.PutAsJsonAsync($"{Review}/{resource}/checks", new { checks = AllChecks }, Ct);
            await reviewer.PostAsJsonAsync($"{Review}/{resource}/approve", new { }, Ct);
            (await manager.PostAsJsonAsync($"{Resources}/{resource}/publish", new { }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        async Task<Guid> NotesAsync(Guid topic, string title)
        {
            var id = (await Body(await manager.PostAsJsonAsync(Resources, new { type = "Notes", title }, Ct))).GetProperty("id").GetGuid();
            await Pdfs.UploadAsync(manager, Resources, id, ct: Ct);
            await PublishAsync(id, topic);
            return id;
        }

        var notes1 = await NotesAsync(topic1, "Roots and what they do");
        var notes2 = await NotesAsync(topic2, "How leaves make food");

        var question = (await Body(await manager.PostAsJsonAsync(Questions, new { type = "TrueFalse", stem = "Roots take in water.", marks = 4, difficulty = "Easy", trueAnswer = true }, Ct)))
            .GetProperty("id").GetGuid();
        var assessment = await Body(await manager.PostAsJsonAsync(Assessments, new { kind = "TopicalExercise", title = "Roots check" }, Ct));
        await manager.PutAsJsonAsync($"{Assessments}/{assessment.GetProperty("id").GetGuid()}/questions", new { questions = new[] { question } }, Ct);
        var exercise = assessment.GetProperty("resourceId").GetGuid();
        await PublishAsync(exercise, topic1);
        (await manager.PutAsJsonAsync($"{Resources}/{exercise}/access", new { access = "Free" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        return new World(code, topic1, topic2, notes1, notes2, exercise, question, manager);
    }

    /// <summary>A learner in Grade 7 taking mathematics and the world's subject.</summary>
    private async Task<(HttpClient Client, User User)> LearnerAsync(string subject)
    {
        var (client, user) = await factory.SignInAsAsync(Roles.Learner);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PhronesisDbContext>();
        var profile = LearnerProfile.Create(user.Id, $"PH26-{RandomNumberGenerator.GetInt32(100000, 999999)}", new DateOnly(2013, 5, 4), 7, 47,
            ["mathematics", subject], DateTimeOffset.UtcNow, DateOnly.FromDateTime(DateTime.UtcNow)).Value;
        db.Add(profile);
        profile.ClearDomainEvents();
        await db.SaveChangesAsync(Ct);
        return (client, user);
    }

    private static Task<HttpResponseMessage> Report(HttpClient learner, Guid resource, string kind, int? seconds = null) =>
        learner.PostAsJsonAsync($"{Workspace}/resources/{resource}/activity", new { kind, seconds }, Ct);

    [Fact]
    public async Task Opening_time_and_finishing_feed_the_dashboard_history_and_bookmarks()
    {
        var w = await WorldAsync();
        var (learner, _) = await LearnerAsync(w.Subject);

        (await Report(learner, w.Notes1, "Opened")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await Code(await Report(learner, w.Notes1, "TimeSpent", 900))).ShouldBe("common.validation_failed", "at most 5 minutes per report");
        await Report(learner, w.Notes1, "TimeSpent", 240);
        var spent = await Body(await Report(learner, w.Notes1, "TimeSpent", 60));
        spent.GetProperty("secondsSpent").GetInt32().ShouldBe(300);
        await Report(learner, w.Notes2, "Opened");
        await Report(learner, w.Notes2, "Completed");
        (await learner.PutAsync($"{Workspace}/bookmarks/{w.Notes1}", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        var dashboard = await Body(await learner.GetAsync(Workspace, Ct));
        dashboard.GetProperty("continueLearning").EnumerateArray().Select(r => r.GetProperty("resourceId").GetGuid()).ShouldBe([w.Notes1], "notes 2 is finished");
        dashboard.GetProperty("recentlyViewed").EnumerateArray().Select(r => r.GetProperty("resourceId").GetGuid()).ShouldBe([w.Notes2, w.Notes1], ignoreOrder: true, "the test clock stands still, so both share the same time");
        dashboard.GetProperty("bookmarks").GetInt32().ShouldBe(1);
        var subject = dashboard.GetProperty("subjects").EnumerateArray().Single(s => s.GetProperty("code").GetString() == w.Subject);
        (subject.GetProperty("resourcesAvailable").GetInt32(), subject.GetProperty("resourcesCompleted").GetInt32()).ShouldBe((3, 1));

        var history = await Body(await learner.GetAsync($"{Workspace}/history", Ct));
        history.GetProperty("data").GetArrayLength().ShouldBe(2);
        var saved = await Body(await learner.GetAsync($"{Workspace}/bookmarks", Ct));
        saved.GetProperty("data")[0].GetProperty("title").GetString().ShouldBe("Roots and what they do");
        (await learner.DeleteAsync($"{Workspace}/bookmarks/{w.Notes1}", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await Body(await learner.GetAsync($"{Workspace}/bookmarks", Ct))).GetProperty("data").GetArrayLength().ShouldBe(0);
    }

    [Fact]
    public async Task Progress_by_sub_strand_counts_finished_resources_and_the_best_assessment_score()
    {
        var w = await WorldAsync();
        var (learner, _) = await LearnerAsync(w.Subject);

        // Finishing the exercise (auto-marked, 4 of 4) completes it, through its completion event.
        var attempt = await Body(await learner.PostAsync($"/api/v1/library/resources/{w.Exercise}/attempts", null, Ct));
        var id = attempt.GetProperty("id").GetGuid();
        await learner.PutAsJsonAsync($"/api/v1/me/attempts/{id}/answers/{w.Question}", new { trueFalse = true }, Ct);
        (await Body(await learner.PostAsync($"/api/v1/me/attempts/{id}/submit", null, Ct))).GetProperty("status").GetString().ShouldBe("Completed");
        await factory.DispatchOutboxAsync();
        await Report(learner, w.Notes2, "Completed");

        var progress = await Body(await learner.GetAsync($"{Workspace}/subjects/{w.Subject}/progress", Ct));
        var topics = progress.GetProperty("topics").EnumerateArray().ToList();
        topics.Select(t => t.GetProperty("number").GetString()).ShouldBe(["1.1", "1.2"]);
        (topics[0].GetProperty("resourcesAvailable").GetInt32(), topics[0].GetProperty("resourcesCompleted").GetInt32(), topics[0].GetProperty("bestScorePercent").GetDecimal())
            .ShouldBe((2, 1, 100m));
        (topics[1].GetProperty("resourcesCompleted").GetInt32(), topics[1].GetProperty("bestScorePercent").ValueKind).ShouldBe((1, JsonValueKind.Null));

        var recent = (await Body(await learner.GetAsync(Workspace, Ct))).GetProperty("recentAttempts")[0];
        (recent.GetProperty("status").GetString(), recent.GetProperty("score").GetDecimal()).ShouldBe(("Completed", 4m));
    }

    [Fact]
    public async Task Only_resources_learners_can_see_are_tracked_and_withdrawn_ones_drop_out()
    {
        var w = await WorldAsync();
        var (learner, _) = await LearnerAsync(w.Subject);
        await Report(learner, w.Notes1, "Opened");

        var draft = (await Body(await w.Manager.PostAsJsonAsync(Resources, new { type = "Notes", title = "Unpublished" }, Ct))).GetProperty("id").GetGuid();
        (await Code(await Report(learner, draft, "Opened"))).ShouldBe("learning.not_available");
        (await Code(await learner.PutAsync($"{Workspace}/bookmarks/{draft}", null, Ct))).ShouldBe("learning.not_available");

        await w.Manager.PostAsync($"{Resources}/{w.Notes1}/archive", null, Ct);
        (await Body(await learner.GetAsync(Workspace, Ct))).GetProperty("recentlyViewed").GetArrayLength().ShouldBe(0, "a withdrawn resource leaves the workspace");
        (await Code(await learner.GetAsync($"{Workspace}/subjects/chemistry/progress", Ct))).ShouldBe("learning.not_available", "chemistry isn't taught in Grade 7");
    }
}
