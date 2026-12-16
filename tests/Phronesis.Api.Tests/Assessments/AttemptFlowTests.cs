using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Phronesis.Api.Tests.Identity;
using Phronesis.Api.Tests.Infrastructure;
using Phronesis.Application.Authorization;
using Phronesis.Application.Features;
using Phronesis.Infrastructure.Persistence;
using Phronesis.Infrastructure.Persistence.Seeding;

namespace Phronesis.Api.Tests.Assessments;

/// <summary>Taking assessments (P6.5): attempts, the server's clock, automatic marking, blind grading and released answers.</summary>
[Collection(nameof(SharedDatabase))]
public sealed class AttemptFlowTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
{
    private const string Curriculum = "/api/v1/admin/curriculum";
    private const string Questions = "/api/v1/admin/questions";
    private const string Assessments = "/api/v1/admin/assessments";
    private const string Resources = "/api/v1/admin/resources";
    private const string Review = "/api/v1/admin/content-review";
    private const string Library = "/api/v1/library/resources";
    private const string Attempts = "/api/v1/me/attempts";
    private const string Grading = "/api/v1/admin/grading";

    private static readonly string[] AllChecks = ["CurriculumFit", "Accuracy", "Language", "Rights", "Safeguarding"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SeedRunner>().RunAsync(Ct);
        await scope.ServiceProvider.GetRequiredService<PhronesisDbContext>().Database
            .ExecuteSqlAsync($"UPDATE admin.feature_flags SET enabled = true WHERE key IN ('assessments', 'library')", Ct);
        factory.Services.GetRequiredService<IFeatureFlags>().Invalidate();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static async Task<JsonElement> Body(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    private static async Task<string> Code(HttpResponseMessage response) => (await Body(response)).GetProperty("code").GetString()!;

    private async Task<T> InDb<T>(Func<PhronesisDbContext, Task<T>> work)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<PhronesisDbContext>());
    }

    private sealed record Published(Guid Resource, Guid TrueFalse, Guid Choice, Guid Essay, HttpClient Manager);

    /// <summary>
    /// A published, free assessment (learners can only open free ones until plans arrive in Phase 7): a true/false
    /// question (2 marks), a multiple choice (3) and an essay (5), in a fresh sub-strand so it can be that sub-strand's free sample.
    /// </summary>
    private async Task<Published> PublishAsync(string kind = "TopicalExercise", object? settings = null)
    {
        var (manager, _) = await factory.SignInAsAsync(Roles.ContentManager);
        var (reviewer, _) = await factory.SignInAsAsync(Roles.AcademicReviewer);

        var code = $"att_{Guid.NewGuid():N}"[..20];
        await manager.PostAsJsonAsync($"{Curriculum}/subjects", new { code, name = "Attempt Science" }, Ct);
        await manager.PutAsJsonAsync($"{Curriculum}/grades/7/subjects/{code}", new { offered = true }, Ct);
        var outline = await Body(await manager.PostAsJsonAsync($"{Curriculum}/grades/7/subjects/{code}/strands", new { number = "1.0", name = "Space" }, Ct));
        outline = await Body(await manager.PostAsJsonAsync($"{Curriculum}/strands/{outline.GetProperty("strands")[0].GetProperty("id").GetGuid()}/sub-strands", new { number = "1.1", name = "The Sun" }, Ct));
        var topic = outline.GetProperty("strands")[0].GetProperty("subStrands")[0].GetProperty("id").GetGuid();

        async Task<Guid> Question(object body) => (await Body(await manager.PostAsJsonAsync(Questions, body, Ct))).GetProperty("id").GetGuid();
        var trueFalse = await Question(new { type = "TrueFalse", stem = "The sun is a star.", marks = 2, difficulty = "Easy", trueAnswer = true, explanation = "It is a G-type star." });
        var choice = await Question(new
        {
            type = "MultipleChoice", stem = "What powers the sun?", marks = 3, difficulty = "Medium",
            options = new[] { new { text = "Burning coal", correct = false }, new { text = "Nuclear fusion", correct = true }, new { text = "Lightning", correct = false } },
        });
        var essay = await Question(new { type = "LongAnswer", stem = "Explain why the sun shines.", marks = 5, difficulty = "Hard", gradingGuide = "Fusion of hydrogen; energy released as light." });

        var assessment = await Body(await manager.PostAsJsonAsync(Assessments, new { kind, title = $"The sun {Guid.NewGuid():N}" }, Ct));
        var (id, resource) = (assessment.GetProperty("id").GetGuid(), assessment.GetProperty("resourceId").GetGuid());
        if (settings is not null)
        {
            (await manager.PutAsJsonAsync($"{Assessments}/{id}/settings", settings, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        await manager.PutAsJsonAsync($"{Assessments}/{id}/questions", new { questions = new[] { trueFalse, choice, essay } }, Ct);
        await manager.PutAsJsonAsync($"{Resources}/{resource}/classification", new { grades = new[] { 7 }, subjects = new[] { code }, topics = new[] { topic } }, Ct);
        (await manager.PostAsJsonAsync($"{Resources}/{resource}/submit", new { }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await reviewer.PostAsync($"{Review}/{resource}/start", null, Ct);
        await reviewer.PutAsJsonAsync($"{Review}/{resource}/checks", new { checks = AllChecks }, Ct);
        await reviewer.PostAsJsonAsync($"{Review}/{resource}/approve", new { }, Ct);
        (await manager.PostAsJsonAsync($"{Resources}/{resource}/publish", new { }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await manager.PutAsJsonAsync($"{Resources}/{resource}/access", new { access = "Free" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        return new Published(resource, trueFalse, choice, essay, manager);
    }

    private static JsonElement QuestionIn(JsonElement attempt, Guid id) =>
        attempt.GetProperty("questions").EnumerateArray().Single(q => q.GetProperty("questionId").GetGuid() == id);

    [Fact]
    public async Task A_learner_takes_an_exercise_objective_answers_are_marked_and_a_grader_marks_the_essay_blind()
    {
        var p = await PublishAsync();
        var (learner, learnerUser) = await factory.SignInAsAsync(Roles.Learner);

        var attempt = await Body(await learner.PostAsync($"{Library}/{p.Resource}/attempts", null, Ct));
        var id = attempt.GetProperty("id").GetGuid();
        attempt.GetProperty("deadline").ValueKind.ShouldBe(JsonValueKind.Null, "untimed practice");
        var options = QuestionIn(attempt, p.Choice).GetProperty("options").EnumerateArray().ToList();
        options.Count.ShouldBe(3);
        options.Any(o => o.TryGetProperty("correct", out var _)).ShouldBeFalse("learners never receive the answer key");
        QuestionIn(attempt, p.Choice).GetProperty("outcome").ValueKind.ShouldBe(JsonValueKind.Null);
        var fusion = options.Single(o => o.GetProperty("text").GetString() == "Nuclear fusion").GetProperty("id").GetString();

        (await learner.PostAsync($"{Library}/{p.Resource}/attempts", null, Ct).ContinueWith(t => Body(t.Result), Ct).Unwrap())
            .GetProperty("id").GetGuid().ShouldBe(id, "an attempt in progress is resumed");

        (await learner.PutAsJsonAsync($"{Attempts}/{id}/answers/{p.TrueFalse}", new { trueFalse = true }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await learner.PutAsJsonAsync($"{Attempts}/{id}/answers/{p.Choice}", new { selectedOptions = new[] { fusion } }, Ct);
        await learner.PutAsJsonAsync($"{Attempts}/{id}/answers/{p.Essay}", new { text = "Hydrogen fuses into helium and releases energy." }, Ct);
        var reopened = await Body(await learner.GetAsync($"{Attempts}/{id}", Ct));
        QuestionIn(reopened, p.Essay).GetProperty("response").GetProperty("text").GetString()!.ShouldStartWith("Hydrogen");

        var submitted = await Body(await learner.PostAsync($"{Attempts}/{id}/submit", null, Ct));
        submitted.GetProperty("status").GetString().ShouldBe("AwaitingGrading");
        submitted.GetProperty("score").ValueKind.ShouldBe(JsonValueKind.Null);
        submitted.GetProperty("answersReleased").GetBoolean().ShouldBeTrue("exercises release answers after submitting (D-034)");
        var trueFalse = QuestionIn(submitted, p.TrueFalse).GetProperty("outcome");
        (trueFalse.GetProperty("score").GetDecimal(), trueFalse.GetProperty("explanation").GetString()).ShouldBe((2m, "It is a G-type star."));
        QuestionIn(submitted, p.Essay).GetProperty("outcome").GetProperty("awaitingGrading").GetBoolean().ShouldBeTrue();

        // A reviewer grades the essay without seeing who wrote it.
        var (grader, _) = await factory.SignInAsAsync(Roles.AcademicReviewer);
        var queue = await Body(await grader.GetAsync($"{Grading}?size=100", Ct));
        var item = queue.GetProperty("data").EnumerateArray().Single(i => i.GetProperty("attemptId").GetGuid() == id);
        item.GetRawText().ShouldNotContain(learnerUser.DisplayName);
        var detail = await Body(await grader.GetAsync($"{Grading}/{id}/{p.Essay}", Ct));
        detail.GetProperty("gradingGuide").GetString()!.ShouldContain("Fusion");
        detail.GetProperty("response").GetProperty("text").GetString()!.ShouldStartWith("Hydrogen");
        (await Code(await grader.PutAsJsonAsync($"{Grading}/{id}/{p.Essay}", new { score = 6 }, Ct))).ShouldBe("common.validation_failed");
        (await grader.PutAsJsonAsync($"{Grading}/{id}/{p.Essay}", new { score = 4.5, feedback = "Clear. Say where it happens." }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        var completed = await Body(await learner.GetAsync($"{Attempts}/{id}", Ct));
        (completed.GetProperty("status").GetString(), completed.GetProperty("score").GetDecimal(), completed.GetProperty("totalMarks").GetInt32())
            .ShouldBe(("Completed", 9.5m, 10));
        QuestionIn(completed, p.Essay).GetProperty("outcome").GetProperty("feedback").GetString().ShouldBe("Clear. Say where it happens.");
        (await Body(await grader.GetAsync($"{Grading}?size=100", Ct))).GetProperty("data").EnumerateArray().ShouldNotContain(i => i.GetProperty("attemptId").GetGuid() == id);
    }

    [Fact]
    public async Task The_server_keeps_the_time_and_a_late_save_submits_the_attempt_instead()
    {
        var p = await PublishAsync("TimedTest", new { timeLimitMinutes = 20, maxAttempts = 1, closesAt = DateTimeOffset.UtcNow.AddDays(3), answerRelease = "AfterClose" });
        var (learner, _) = await factory.SignInAsAsync(Roles.Learner);
        var attempt = await Body(await learner.PostAsync($"{Library}/{p.Resource}/attempts", null, Ct));
        var id = attempt.GetProperty("id").GetGuid();
        attempt.GetProperty("deadline").GetDateTimeOffset().ShouldBe(attempt.GetProperty("startedAt").GetDateTimeOffset().AddMinutes(20));
        await learner.PutAsJsonAsync($"{Attempts}/{id}/answers/{p.TrueFalse}", new { trueFalse = true }, Ct);

        // Time runs out.
        await InDb(db => db.Database.ExecuteSqlAsync($"UPDATE assessment.attempts SET deadline = {factory.Time.GetUtcNow().AddMinutes(-5)} WHERE id = {id}", Ct));
        (await Code(await learner.PutAsJsonAsync($"{Attempts}/{id}/answers/{p.Choice}", new { selectedOptions = new[] { "o2" } }, Ct))).ShouldBe("assessment.time_up");

        var closed = await Body(await learner.GetAsync($"{Attempts}/{id}", Ct));
        (closed.GetProperty("status").GetString(), closed.GetProperty("submittedAutomatically").GetBoolean()).ShouldBe(("Completed", true), "the unanswered essay scores 0 with no grader needed");
        closed.GetProperty("answersReleased").GetBoolean().ShouldBeFalse("a timed test releases answers when it closes");
        closed.GetProperty("questions").EnumerateArray().ShouldAllBe(q => q.GetProperty("outcome").ValueKind == JsonValueKind.Null);

        (await Code(await learner.PostAsync($"{Library}/{p.Resource}/attempts", null, Ct))).ShouldBe("assessment.no_attempts_left");
        (await Body(await learner.GetAsync($"{Library}/{p.Resource}/attempts", Ct))).GetArrayLength().ShouldBe(1);
    }

    [Fact]
    public async Task Premium_assessments_and_closed_windows_are_refused_and_attempts_are_private()
    {
        var p = await PublishAsync();
        var (learner, _) = await factory.SignInAsAsync(Roles.Learner);
        var (other, _) = await factory.SignInAsAsync(Roles.Learner);
        var id = (await Body(await learner.PostAsync($"{Library}/{p.Resource}/attempts", null, Ct))).GetProperty("id").GetGuid();
        (await other.GetAsync($"{Attempts}/{id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await other.PostAsync($"{Attempts}/{id}/submit", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        await p.Manager.PutAsJsonAsync($"{Resources}/{p.Resource}/access", new { access = "Premium" }, Ct);
        var locked = await other.PostAsync($"{Library}/{p.Resource}/attempts", null, Ct);
        (locked.StatusCode, await Code(locked)).ShouldBe((HttpStatusCode.Forbidden, "assessment.locked"));

        var closedWindow = await PublishAsync(settings: new { opensAt = DateTimeOffset.UtcNow.AddDays(2), answerRelease = "AfterSubmit" });
        (await Code(await learner.PostAsync($"{Library}/{closedWindow.Resource}/attempts", null, Ct))).ShouldBe("assessment.not_open");
    }
}
