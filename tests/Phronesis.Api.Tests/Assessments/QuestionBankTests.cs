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
using Phronesis.Infrastructure.Persistence.Auditing;
using Phronesis.Infrastructure.Persistence.Seeding;

namespace Phronesis.Api.Tests.Assessments;

/// <summary>The question bank (P6.3): every question type with its answer key, classification, versions and who may write what.</summary>
[Collection(nameof(SharedDatabase))]
public sealed class QuestionBankTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
{
    private const string Staff = "/api/v1/admin/questions";
    private const string Mine = "/api/v1/me/questions";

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

    /// <summary>A teacher who has accepted the agreement, and optionally paid the onboarding fee (active, D-030).</summary>
    private async Task<(HttpClient Client, User User)> TeacherAsync(bool feePaid = true)
    {
        var (client, user) = await factory.SignInAsAsync(Roles.Teacher);
        await InDb(async db =>
        {
            var now = DateTimeOffset.UtcNow;
            var profile = TeacherProfile.Start(user.Id);
            profile.MarkVerified();
            profile.AcceptAgreement(1, now).IsSuccess.ShouldBeTrue();
            if (feePaid)
            {
                profile.RecordOnboardingFee(now);
            }

            db.Add(profile);
            profile.ClearDomainEvents();
            return await db.SaveChangesAsync(Ct);
        });
        return (client, user);
    }

    private static object Choice(int marks = 2) => new
    {
        type = "MultipleChoice",
        stem = $"What is 3/4 + 1/8? ({Guid.NewGuid():N})",
        marks,
        difficulty = "Medium",
        explanation = "Convert to eighths: 6/8 + 1/8 = 7/8.",
        options = new[] { new { text = "5/8", correct = false }, new { text = "7/8", correct = true }, new { text = "4/12", correct = false } },
    };

    [Fact]
    public async Task Content_staff_write_every_type_of_question_with_its_answer_key()
    {
        var (manager, _) = await factory.SignInAsAsync(Roles.ContentManager);
        object[] questions =
        [
            Choice(),
            new { type = "MultipleSelect", stem = "Which are prime?", marks = 3, difficulty = "Easy", options = new[] { new { text = "2", correct = true }, new { text = "4", correct = false }, new { text = "5", correct = true } } },
            new { type = "TrueFalse", stem = "The sun is a star.", marks = 1, difficulty = "Easy", trueAnswer = true },
            new { type = "ShortAnswer", stem = "Name the gas plants take in.", marks = 1, difficulty = "Easy", acceptedAnswers = new[] { "carbon dioxide", "CO2" } },
            new { type = "LongAnswer", stem = "Discuss the causes of soil erosion.", marks = 10, difficulty = "Hard", gradingGuide = "Water, wind and overgrazing, two marks each with an example." },
            new { type = "Matching", stem = "Match each organ to its job.", marks = 3, difficulty = "Medium", pairs = new[] { new { prompt = "Heart", answer = "Pumps blood" }, new { prompt = "Lungs", answer = "Exchange gases" } } },
            new { type = "Ordering", stem = "Order the stages of mitosis.", marks = 4, difficulty = "Hard", order = new[] { "Prophase", "Metaphase", "Anaphase", "Telophase" } },
        ];

        foreach (var question in questions)
        {
            var response = await manager.PostAsJsonAsync(Staff, question, Ct);
            response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        }

        var created = await Body(await manager.PostAsJsonAsync(Staff, Choice(), Ct));
        created.GetProperty("reference").GetString()!.ShouldMatch(@"^Q\d{6}$");
        var key = created.GetProperty("current").GetProperty("key").GetProperty("options");
        key.EnumerateArray().Select(o => (o.GetProperty("id").GetString(), o.GetProperty("correct").GetBoolean())).ShouldBe([("o1", false), ("o2", true), ("o3", false)]);

        (await Code(await manager.PostAsJsonAsync(Staff, new { type = "LongAnswer", stem = "Essay", marks = 5, difficulty = "Hard" }, Ct))).ShouldBe("common.validation_failed");
        (await Code(await manager.PostAsJsonAsync(Staff, new { type = "MultipleChoice", stem = "Two right?", marks = 1, difficulty = "Easy",
            options = new[] { new { text = "a", correct = true }, new { text = "b", correct = true } } }, Ct))).ShouldBe("common.validation_failed");
    }

    [Fact]
    public async Task Questions_are_classified_against_the_curriculum_and_found_by_filters()
    {
        var (manager, _) = await factory.SignInAsAsync(Roles.ContentManager);
        var id = (await Body(await manager.PostAsJsonAsync(Staff, Choice(), Ct))).GetProperty("id").GetGuid();

        (await Code(await manager.PutAsJsonAsync($"{Staff}/{id}/classification", new { grades = new[] { 9 }, subjects = new[] { "chemistry" } }, Ct)))
            .ShouldBe("common.validation_failed", "chemistry isn't taught in Grade 9");
        var placed = await Body(await manager.PutAsJsonAsync($"{Staff}/{id}/classification", new { grades = new[] { 7 }, subjects = new[] { "mathematics" }, tags = new[] { "Fractions" } }, Ct));
        placed.GetProperty("classification").GetProperty("subjects")[0].GetProperty("name").GetString().ShouldBe("Mathematics");

        var reference = placed.GetProperty("reference").GetString();
        var byReference = await Body(await manager.GetAsync($"{Staff}?search={reference}", Ct));
        byReference.GetProperty("data").EnumerateArray().Select(q => q.GetProperty("id").GetGuid()).ShouldBe([id]);
        var filtered = await Body(await manager.GetAsync($"{Staff}?grade=7&subject=mathematics&type=MultipleChoice&difficulty=Medium&size=100", Ct));
        filtered.GetProperty("data").EnumerateArray().ShouldContain(q => q.GetProperty("id").GetGuid() == id);
        (await Body(await manager.GetAsync($"{Staff}?difficulty=Hard&search={reference}", Ct))).GetProperty("data").GetArrayLength().ShouldBe(0);
    }

    [Fact]
    public async Task Only_active_teachers_write_questions_and_only_their_own()
    {
        var (waiting, _) = await TeacherAsync(feePaid: false);
        (await Code(await waiting.PostAsJsonAsync(Mine, Choice(), Ct))).ShouldBe("content.not_contributor");

        var (teacher, _) = await TeacherAsync();
        var (other, _) = await TeacherAsync();
        var id = (await Body(await teacher.PostAsJsonAsync(Mine, Choice(), Ct))).GetProperty("id").GetGuid();

        (await other.GetAsync($"{Mine}/{id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await Code(await other.PutAsJsonAsync($"{Mine}/{id}", Choice(), Ct))).ShouldBe("assessment.question_not_found");
        (await Body(await other.GetAsync(Mine, Ct))).GetProperty("data").EnumerateArray().ShouldNotContain(q => q.GetProperty("id").GetGuid() == id);
        (await Body(await teacher.GetAsync(Mine, Ct))).GetProperty("data").EnumerateArray().Select(q => q.GetProperty("id").GetGuid()).ShouldBe([id]);

        var (manager, _) = await factory.SignInAsAsync(Roles.ContentManager);
        (await manager.GetAsync($"{Staff}/{id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK, "content staff see every question");
    }

    [Fact]
    public async Task Teachers_filter_their_own_questions_by_curriculum_kind_and_difficulty()
    {
        var (teacher, _) = await TeacherAsync();
        var placed = (await Body(await teacher.PostAsJsonAsync(Mine, Choice(), Ct))).GetProperty("id").GetGuid();
        var unplaced = (await Body(await teacher.PostAsJsonAsync(Mine, Choice(), Ct))).GetProperty("id").GetGuid();
        (await teacher.PutAsJsonAsync($"{Mine}/{placed}/classification", new { grades = new[] { 7 }, subjects = new[] { "mathematics" } }, Ct))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        var (manager, _) = await factory.SignInAsAsync(Roles.ContentManager);
        var others = (await Body(await manager.PostAsJsonAsync(Staff, Choice(), Ct))).GetProperty("id").GetGuid();
        await manager.PutAsJsonAsync($"{Staff}/{others}/classification", new { grades = new[] { 7 }, subjects = new[] { "mathematics" } }, Ct);

        var ids = async (string query) => (await Body(await teacher.GetAsync($"{Mine}?{query}", Ct)))
            .GetProperty("data").EnumerateArray().Select(q => q.GetProperty("id").GetGuid()).ToList();
        (await ids("grade=7&subject=mathematics&type=MultipleChoice&difficulty=Medium")).ShouldBe([placed], "only their own, and only the placed one");
        (await ids("difficulty=Hard")).ShouldBeEmpty();
        (await ids("size=100")).ShouldBe([unplaced, placed], ignoreOrder: true);
    }

    [Fact]
    public async Task Edits_change_a_draft_in_place_and_archived_questions_are_kept_but_frozen()
    {
        var (manager, user) = await factory.SignInAsAsync(Roles.ContentManager);
        var id = (await Body(await manager.PostAsJsonAsync(Staff, Choice(marks: 2), Ct))).GetProperty("id").GetGuid();

        var edited = await Body(await manager.PutAsJsonAsync($"{Staff}/{id}", Choice(marks: 4), Ct));
        edited.GetProperty("current").GetProperty("marks").GetInt32().ShouldBe(4);
        edited.GetProperty("versions").GetArrayLength().ShouldBe(1, "no assessment uses it yet, so it changes in place");

        (await Body(await manager.PostAsync($"{Staff}/{id}/archive", null, Ct))).GetProperty("status").GetString().ShouldBe("Archived");
        (await Code(await manager.PutAsJsonAsync($"{Staff}/{id}", Choice(), Ct))).ShouldBe("assessment.question_archived");
        (await Body(await manager.GetAsync(Staff + "?size=100", Ct))).GetProperty("data").EnumerateArray().ShouldNotContain(q => q.GetProperty("id").GetGuid() == id);
        (await Body(await manager.GetAsync(Staff + "?archived=true&size=100", Ct))).GetProperty("data").EnumerateArray().ShouldContain(q => q.GetProperty("id").GetGuid() == id);

        var actions = await InDb(db => db.Set<AuditEntry>().Where(e => e.TargetId == id.ToString()).Select(e => new { e.Action, e.ActorUserId }).ToListAsync(Ct));
        actions.Select(a => a.Action).ShouldBe(["assessment.question_create", "assessment.question_update", "assessment.question_archive"], ignoreOrder: true);
        actions.ShouldAllBe(a => a.ActorUserId == user.Id);
    }
}
