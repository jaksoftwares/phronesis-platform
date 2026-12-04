using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Phronesis.Api.Tests.Identity;
using Phronesis.Api.Tests.Infrastructure;
using Phronesis.Application.Authorization;
using Phronesis.Application.Features;
using Phronesis.Domain.Identity;
using Phronesis.Domain.People;
using Phronesis.Infrastructure.Persistence;
using Phronesis.Infrastructure.Persistence.Seeding;

namespace Phronesis.Api.Tests.Assessments;

/// <summary>Assessments (P6.4): built from the bank, configured, frozen for review and published through their resource.</summary>
[Collection(nameof(SharedDatabase))]
public sealed class AssessmentTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
{
    private const string Assessments = "/api/v1/admin/assessments";
    private const string MyAssessments = "/api/v1/me/assessments";
    private const string Questions = "/api/v1/admin/questions";
    private const string MyQuestions = "/api/v1/me/questions";
    private const string Resources = "/api/v1/admin/resources";
    private const string Review = "/api/v1/admin/content-review";

    private static readonly string[] AllChecks = ["CurriculumFit", "Accuracy", "Language", "Rights", "Safeguarding"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SeedRunner>().RunAsync(Ct);
        await scope.ServiceProvider.GetRequiredService<PhronesisDbContext>().Database
            .ExecuteSqlAsync($"UPDATE admin.feature_flags SET enabled = true WHERE key = 'contributions'", Ct);
        factory.Services.GetRequiredService<IFeatureFlags>().Invalidate();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static async Task<JsonElement> Body(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    private static async Task<string> Code(HttpResponseMessage response) => (await Body(response)).GetProperty("code").GetString()!;

    private async Task<(HttpClient Client, User User)> ActiveTeacherAsync()
    {
        var (client, user) = await factory.SignInAsAsync(Roles.Teacher);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PhronesisDbContext>();
        var now = DateTimeOffset.UtcNow;
        var profile = TeacherProfile.Start(user.Id);
        profile.MarkVerified();
        profile.AcceptAgreement(1, now).IsSuccess.ShouldBeTrue();
        profile.RecordOnboardingFee(now);
        db.Add(profile);
        profile.ClearDomainEvents();
        await db.SaveChangesAsync(Ct);
        return (client, user);
    }

    private static async Task<Guid> QuestionAsync(HttpClient client, string root = Questions, int marks = 2) =>
        (await Body(await client.PostAsJsonAsync(root, new
        {
            type = "TrueFalse",
            stem = $"Water boils at 100 °C at sea level. ({Guid.NewGuid():N})",
            marks,
            difficulty = "Easy",
            trueAnswer = true,
        }, Ct))).GetProperty("id").GetGuid();

    private static async Task<JsonElement> CreateAsync(HttpClient client, string kind = "TopicalExercise", string root = Assessments)
    {
        var response = await client.PostAsJsonAsync(root, new { kind, title = $"States of matter practice {Guid.NewGuid():N}" }, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return await Body(response);
    }

    private static Task<HttpResponseMessage> ClassifyResourceAsync(HttpClient client, Guid resource, string root = Resources) =>
        client.PutAsJsonAsync($"{root}/{resource}/classification", new { grades = new[] { 7 }, subjects = new[] { "mathematics" } }, Ct);

    [Fact]
    public async Task An_assessment_is_published_as_a_resource_with_defaults_for_its_kind()
    {
        var (manager, _) = await factory.SignInAsAsync(Roles.ContentManager);

        var exercise = await CreateAsync(manager);
        exercise.GetProperty("reference").GetString()!.ShouldMatch(@"^A\d{6}$");
        exercise.GetProperty("settings").GetProperty("answerRelease").GetString().ShouldBe("AfterSubmit");
        exercise.GetProperty("settings").GetProperty("maxAttempts").ValueKind.ShouldBe(JsonValueKind.Null, "practice has unlimited tries");
        var resource = await Body(await manager.GetAsync($"{Resources}/{exercise.GetProperty("resourceId").GetGuid()}", Ct));
        (resource.GetProperty("type").GetString(), resource.GetProperty("assessmentId").GetGuid()).ShouldBe(("TopicalQuestions", exercise.GetProperty("id").GetGuid()));

        var mock = await CreateAsync(manager, "MockExam");
        (mock.GetProperty("settings").GetProperty("timeLimitMinutes").GetInt32(), mock.GetProperty("settings").GetProperty("answerRelease").GetString())
            .ShouldBe((120, "AfterClose"));
        (await Body(await manager.GetAsync($"{Resources}/{mock.GetProperty("resourceId").GetGuid()}", Ct))).GetProperty("type").GetString().ShouldBe("Exam");
    }

    [Fact]
    public async Task Settings_are_checked_and_teachers_use_only_their_own_questions()
    {
        var (manager, _) = await factory.SignInAsAsync(Roles.ContentManager);
        var staffQuestion = await QuestionAsync(manager);
        var timed = (await CreateAsync(manager, "TimedTest")).GetProperty("id").GetGuid();

        (await Code(await manager.PutAsJsonAsync($"{Assessments}/{timed}/settings", new { answerRelease = "AfterSubmit" }, Ct))).ShouldBe("common.validation_failed", "no time limit");
        (await Code(await manager.PutAsJsonAsync($"{Assessments}/{timed}/settings", new { timeLimitMinutes = 30, answerRelease = "AfterClose" }, Ct)))
            .ShouldBe("common.validation_failed", "answers after closing need a closing time");
        var configured = await Body(await manager.PutAsJsonAsync($"{Assessments}/{timed}/settings", new
        {
            timeLimitMinutes = 30, maxAttempts = 2, closesAt = DateTimeOffset.UtcNow.AddDays(7), answerRelease = "AfterClose", shuffleQuestions = true, instructions = "Answer every question.",
        }, Ct));
        configured.GetProperty("settings").GetProperty("maxAttempts").GetInt32().ShouldBe(2);

        var (teacher, _) = await ActiveTeacherAsync();
        var own = await QuestionAsync(teacher, MyQuestions);
        var theirs = (await CreateAsync(teacher, root: MyAssessments)).GetProperty("id").GetGuid();
        (await Code(await teacher.PutAsJsonAsync($"{MyAssessments}/{theirs}/questions", new { questions = new[] { staffQuestion } }, Ct))).ShouldBe("common.validation_failed");
        (await teacher.PutAsJsonAsync($"{MyAssessments}/{theirs}/questions", new { questions = new[] { own } }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await teacher.GetAsync($"{MyAssessments}/{timed}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound, "someone else's assessment");
    }

    [Fact]
    public async Task Sending_it_for_review_freezes_the_questions_the_reviewer_checks_and_later_edits_dont_change_them()
    {
        var (manager, _) = await factory.SignInAsAsync(Roles.ContentManager);
        var (reviewer, _) = await factory.SignInAsAsync(Roles.AcademicReviewer);
        var first = await QuestionAsync(manager, marks: 2);
        var second = await QuestionAsync(manager, marks: 3);
        var assessment = await CreateAsync(manager);
        var (id, resource) = (assessment.GetProperty("id").GetGuid(), assessment.GetProperty("resourceId").GetGuid());
        await ClassifyResourceAsync(manager, resource);

        (await Code(await manager.PostAsJsonAsync($"{Resources}/{resource}/submit", new { }, Ct))).ShouldBe("common.validation_failed", "no questions yet");
        var set = await Body(await manager.PutAsJsonAsync($"{Assessments}/{id}/questions", new { questions = new[] { first, second } }, Ct));
        set.GetProperty("totalMarks").GetInt32().ShouldBe(5);

        var submitted = await Body(await manager.PostAsJsonAsync($"{Resources}/{resource}/submit", new { }, Ct));
        submitted.GetProperty("status").GetString().ShouldBe("Submitted");
        submitted.GetProperty("versions")[0].GetProperty("assessmentVersion").GetInt32().ShouldBe(1);
        (await Body(await manager.GetAsync($"{Questions}/{first}", Ct))).GetProperty("current").GetProperty("isLocked").GetBoolean().ShouldBeTrue();
        (await Code(await manager.PutAsJsonAsync($"{Assessments}/{id}/questions", new { questions = new[] { first } }, Ct))).ShouldBe("content.not_editable");

        // A later edit to a question makes a new version; the frozen assessment keeps the one it was sent with.
        await manager.PutAsJsonAsync($"{Questions}/{first}", new { type = "TrueFalse", stem = "Edited after sending", marks = 9, difficulty = "Hard", trueAnswer = false }, Ct);

        await reviewer.PostAsync($"{Review}/{resource}/start", null, Ct);
        var frozen = await Body(await reviewer.GetAsync($"{Review}/{resource}/assessment", Ct));
        frozen.GetProperty("totalMarks").GetInt32().ShouldBe(5);
        var questions = frozen.GetProperty("questions").EnumerateArray().ToList();
        questions.Select(q => q.GetProperty("questionId").GetGuid()).ShouldBe([first, second]);
        questions[0].GetProperty("content").GetProperty("version").GetInt32().ShouldBe(1);
        questions[0].GetProperty("content").GetProperty("key").GetProperty("trueAnswer").GetBoolean().ShouldBeTrue("reviewers see the answer key");

        await reviewer.PutAsJsonAsync($"{Review}/{resource}/checks", new { checks = AllChecks }, Ct);
        (await reviewer.PostAsJsonAsync($"{Review}/{resource}/approve", new { }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await manager.PostAsJsonAsync($"{Resources}/{resource}/publish", new { }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await Body(await manager.GetAsync($"{Resources}/{resource}", Ct))).GetProperty("status").GetString().ShouldBe("Published");
    }

    [Fact]
    public async Task A_mock_exam_needs_no_paper_details_but_an_archived_question_stops_it_being_sent()
    {
        var (manager, _) = await factory.SignInAsAsync(Roles.ContentManager);
        var question = await QuestionAsync(manager);
        var mock = await CreateAsync(manager, "MockExam");
        var (id, resource) = (mock.GetProperty("id").GetGuid(), mock.GetProperty("resourceId").GetGuid());
        await ClassifyResourceAsync(manager, resource);
        await manager.PutAsJsonAsync($"{Assessments}/{id}/settings", new { timeLimitMinutes = 120, maxAttempts = 1, answerRelease = "AfterSubmit" }, Ct);
        await manager.PutAsJsonAsync($"{Assessments}/{id}/questions", new { questions = new[] { question } }, Ct);

        await manager.PostAsync($"{Questions}/{question}/archive", null, Ct);
        (await Code(await manager.PostAsJsonAsync($"{Resources}/{resource}/submit", new { }, Ct))).ShouldBe("assessment.question_unavailable");

        var replacement = await QuestionAsync(manager);
        await manager.PutAsJsonAsync($"{Assessments}/{id}/questions", new { questions = new[] { replacement } }, Ct);
        (await manager.PostAsJsonAsync($"{Resources}/{resource}/submit", new { }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK, "no exam-paper details needed for an online mock");
    }
}
