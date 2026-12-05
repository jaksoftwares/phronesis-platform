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

/// <summary>Progress analytics (P6.6) and who may see them: the learner, a linked guardian, an assigned teacher (D-033) and staff.</summary>
[Collection(nameof(SharedDatabase))]
public sealed class ProgressTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
{
    private const string Curriculum = "/api/v1/admin/curriculum";
    private const string Resources = "/api/v1/admin/resources";
    private const string Questions = "/api/v1/admin/questions";
    private const string Assessments = "/api/v1/admin/assessments";
    private const string Review = "/api/v1/admin/content-review";
    private const string Assignments = "/api/v1/admin/teacher-assignments";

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

    private async Task<T> InDb<T>(Func<PhronesisDbContext, Task<T>> work)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<PhronesisDbContext>());
    }

    private sealed record Learner(HttpClient Client, User User, Guid ProfileId);

    /// <summary>
    /// A fresh Grade 7 subject with one sub-strand: premium notes and a free one-question exercise (4 marks); and a
    /// learner taking that subject and mathematics, who finished both (the exercise with 4 of 4).
    /// </summary>
    private async Task<(string Subject, Guid Notes, Guid Exercise, Learner Learner)> WorldAsync()
    {
        var (manager, _) = await factory.SignInAsAsync(Roles.ContentManager);
        var (reviewer, _) = await factory.SignInAsAsync(Roles.AcademicReviewer);
        var code = $"pg_{Guid.NewGuid():N}"[..20];
        await manager.PostAsJsonAsync($"{Curriculum}/subjects", new { code, name = "Progress Science" }, Ct);
        await manager.PutAsJsonAsync($"{Curriculum}/grades/7/subjects/{code}", new { offered = true }, Ct);
        var outline = await Body(await manager.PostAsJsonAsync($"{Curriculum}/grades/7/subjects/{code}/strands", new { number = "1.0", name = "Forces" }, Ct));
        outline = await Body(await manager.PostAsJsonAsync($"{Curriculum}/strands/{outline.GetProperty("strands")[0].GetProperty("id").GetGuid()}/sub-strands", new { number = "1.1", name = "Friction" }, Ct));
        var topic = outline.GetProperty("strands")[0].GetProperty("subStrands")[0].GetProperty("id").GetGuid();

        async Task PublishAsync(Guid resource)
        {
            await manager.PutAsJsonAsync($"{Resources}/{resource}/classification", new { grades = new[] { 7 }, subjects = new[] { code }, topics = new[] { topic } }, Ct);
            (await manager.PostAsJsonAsync($"{Resources}/{resource}/submit", new { }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
            await reviewer.PostAsync($"{Review}/{resource}/start", null, Ct);
            await reviewer.PutAsJsonAsync($"{Review}/{resource}/checks", new { checks = AllChecks }, Ct);
            await reviewer.PostAsJsonAsync($"{Review}/{resource}/approve", new { }, Ct);
            (await manager.PostAsJsonAsync($"{Resources}/{resource}/publish", new { }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        var notes = (await Body(await manager.PostAsJsonAsync(Resources, new { type = "Notes", title = "Friction notes" }, Ct))).GetProperty("id").GetGuid();
        await Pdfs.UploadAsync(manager, Resources, notes, ct: Ct);
        await PublishAsync(notes);

        var question = (await Body(await manager.PostAsJsonAsync(Questions, new { type = "TrueFalse", stem = "Friction slows things down.", marks = 4, difficulty = "Easy", trueAnswer = true }, Ct)))
            .GetProperty("id").GetGuid();
        var assessment = await Body(await manager.PostAsJsonAsync(Assessments, new { kind = "TopicalExercise", title = "Friction check" }, Ct));
        await manager.PutAsJsonAsync($"{Assessments}/{assessment.GetProperty("id").GetGuid()}/questions", new { questions = new[] { question } }, Ct);
        var exercise = assessment.GetProperty("resourceId").GetGuid();
        await PublishAsync(exercise);
        await manager.PutAsJsonAsync($"{Resources}/{exercise}/access", new { access = "Free" }, Ct);

        var (client, user) = await factory.SignInAsAsync(Roles.Learner);
        var profile = LearnerProfile.Create(user.Id, $"PH26-{RandomNumberGenerator.GetInt32(100000, 999999)}", new DateOnly(2013, 5, 4), 7, 47,
            ["mathematics", code], DateTimeOffset.UtcNow, DateOnly.FromDateTime(DateTime.UtcNow)).Value;
        profile.ClearDomainEvents();
        await InDb(db => { db.Add(profile); return db.SaveChangesAsync(Ct); });

        await client.PostAsJsonAsync($"/api/v1/me/learning/resources/{notes}/activity", new { kind = "Completed" }, Ct);
        var attempt = (await Body(await client.PostAsync($"/api/v1/library/resources/{exercise}/attempts", null, Ct))).GetProperty("id").GetGuid();
        await client.PutAsJsonAsync($"/api/v1/me/attempts/{attempt}/answers/{question}", new { trueFalse = true }, Ct);
        await client.PostAsync($"/api/v1/me/attempts/{attempt}/submit", null, Ct);
        await factory.DispatchOutboxAsync();
        return (code, notes, exercise, new Learner(client, user, profile.Id));
    }

    /// <summary>An active teacher who teaches Grade 7 in the given subjects.</summary>
    private async Task<(HttpClient Client, User User)> TeacherAsync(params string[] subjects)
    {
        var (client, user) = await factory.SignInAsAsync(Roles.Teacher);
        var now = DateTimeOffset.UtcNow;
        var profile = TeacherProfile.Start(user.Id);
        profile.SetCompetences(subjects.Select(s => new TeacherCompetence(7, s)));
        profile.MarkVerified();
        profile.AcceptAgreement(1, now).IsSuccess.ShouldBeTrue();
        profile.RecordOnboardingFee(now);
        profile.ClearDomainEvents();
        await InDb(db => { db.Add(profile); return db.SaveChangesAsync(Ct); });
        return (client, user);
    }

    [Fact]
    public async Task The_learner_sees_mastery_results_and_a_timeline()
    {
        var w = await WorldAsync();

        var report = await Body(await w.Learner.Client.GetAsync("/api/v1/me/learning/progress", Ct));
        var subject = report.GetProperty("subjects").EnumerateArray().Single(s => s.GetProperty("code").GetString() == w.Subject);
        (subject.GetProperty("resourcesAvailable").GetInt32(), subject.GetProperty("resourcesCompleted").GetInt32()).ShouldBe((2, 2));
        (subject.GetProperty("topicsAssessed").GetInt32(), subject.GetProperty("masteryPercent").GetDecimal(), subject.GetProperty("averageScorePercent").GetDecimal())
            .ShouldBe((1, 100m, 100m));
        report.GetProperty("assessments").EnumerateArray().Single().GetProperty("scorePercent").GetDecimal().ShouldBe(100m);
        report.GetProperty("timeline").EnumerateArray().Select(e => e.GetProperty("kind").GetString())
            .ShouldBe(["ResourceCompleted", "ResourceCompleted", "AssessmentCompleted"], ignoreOrder: true, "the notes, the exercise's resource and the exercise itself");
    }

    [Fact]
    public async Task A_linked_guardian_sees_it_when_the_link_allows_and_nobody_else_does()
    {
        var w = await WorldAsync();
        var (guardian, guardianUser) = await factory.SignInAsAsync(Roles.Guardian);
        var (stranger, _) = await factory.SignInAsAsync(Roles.Guardian);
        await InDb(db =>
        {
            var link = GuardianLink.InviteGuardian(w.Learner.ProfileId, $"g{Guid.NewGuid():N}@example.test", DateTimeOffset.UtcNow);
            link.AcceptAsGuardian(guardianUser.Id, Relationship.Mother, false, DateTimeOffset.UtcNow).IsSuccess.ShouldBeTrue();
            link.ClearDomainEvents();
            db.Add(link);
            return db.SaveChangesAsync(Ct);
        });

        var seen = await Body(await guardian.GetAsync($"/api/v1/guardian/learners/{w.Learner.ProfileId}/progress", Ct));
        seen.GetProperty("name").GetString().ShouldBe(w.Learner.User.DisplayName);
        seen.GetProperty("subjects").GetArrayLength().ShouldBe(2);
        (await stranger.GetAsync($"/api/v1/guardian/learners/{w.Learner.ProfileId}/progress", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        var (reviewer, _) = await factory.SignInAsAsync(Roles.AcademicReviewer);
        (await reviewer.GetAsync($"/api/v1/admin/learners/{w.Learner.ProfileId}/progress", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK, "staff see progress in full");
    }

    [Fact]
    public async Task Staff_assign_an_active_qualified_teacher_who_then_sees_only_that_subject()
    {
        var w = await WorldAsync();
        var (admin, _) = await factory.SignInAsAsync(Roles.Admin);
        var (teacher, teacherUser) = await TeacherAsync("mathematics", w.Subject);
        var (unqualified, unqualifiedUser) = await TeacherAsync("english");

        (await teacher.GetAsync($"/api/v1/teacher/learners/{w.Learner.ProfileId}/progress", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound, "not assigned yet");
        (await Code(await admin.PostAsJsonAsync(Assignments, new { teacherUserId = unqualifiedUser.Id, learnerId = w.Learner.ProfileId, subjectCode = "mathematics" }, Ct)))
            .ShouldBe("learning.teacher_not_qualified");
        (await Code(await admin.PostAsJsonAsync(Assignments, new { teacherUserId = teacherUser.Id, learnerId = w.Learner.ProfileId, subjectCode = "chemistry" }, Ct)))
            .ShouldBe("learning.subject_not_offered");

        var assigned = await Body(await admin.PostAsJsonAsync(Assignments, new { teacherUserId = teacherUser.Id, learnerId = w.Learner.ProfileId, subjectCode = "mathematics" }, Ct));
        (await Code(await admin.PostAsJsonAsync(Assignments, new { teacherUserId = teacherUser.Id, learnerId = w.Learner.ProfileId, subjectCode = "mathematics" }, Ct)))
            .ShouldBe("learning.already_assigned");

        (await Body(await teacher.GetAsync("/api/v1/teacher/learners", Ct))).EnumerateArray().Single().GetProperty("learnerId").GetGuid().ShouldBe(w.Learner.ProfileId);
        var mathsOnly = await Body(await teacher.GetAsync($"/api/v1/teacher/learners/{w.Learner.ProfileId}/progress", Ct));
        mathsOnly.GetProperty("subjects").EnumerateArray().Select(s => s.GetProperty("code").GetString()).ShouldBe(["mathematics"]);
        mathsOnly.GetProperty("assessments").GetArrayLength().ShouldBe(0, "the exercise is in a subject the teacher isn't assigned for");

        (await admin.DeleteAsync($"{Assignments}/{assigned.GetProperty("id").GetGuid()}", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await teacher.GetAsync($"/api/v1/teacher/learners/{w.Learner.ProfileId}/progress", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound, "the assignment ended");
    }

    [Fact]
    public async Task Staff_find_a_learner_and_the_teachers_qualified_to_take_them()
    {
        var w = await WorldAsync();
        var (admin, _) = await factory.SignInAsAsync(Roles.Admin);
        var (_, teacherUser) = await TeacherAsync(w.Subject);
        await TeacherAsync("english");
        var admission = (await InDb(db => db.Set<LearnerProfile>().SingleAsync(l => l.Id == w.Learner.ProfileId, Ct))).AdmissionNumber;

        var found = await Body(await admin.GetAsync($"/api/v1/admin/learners?search={admission}", Ct));
        var learner = found.GetProperty("data").EnumerateArray().Single();
        (learner.GetProperty("id").GetGuid(), learner.GetProperty("name").GetString(), learner.GetProperty("grade").GetInt32())
            .ShouldBe((w.Learner.ProfileId, w.Learner.User.DisplayName, 7));
        learner.GetProperty("subjectCodes").EnumerateArray().Select(c => c.GetString()).ShouldBe(["mathematics", w.Subject]);
        (await Body(await admin.GetAsync($"/api/v1/admin/learners?search={admission}&grade=8", Ct))).GetProperty("data").GetArrayLength().ShouldBe(0);

        var qualified = await Body(await admin.GetAsync($"{Assignments}/qualified-teachers?learner={w.Learner.ProfileId}&subject={w.Subject}", Ct));
        qualified.EnumerateArray().Select(t => t.GetProperty("userId").GetGuid()).ShouldBe([teacherUser.Id], "only active teachers of that subject in Grade 7");
        qualified[0].GetProperty("learnersAssigned").GetInt32().ShouldBe(0);

        await admin.PostAsJsonAsync(Assignments, new { teacherUserId = teacherUser.Id, learnerId = w.Learner.ProfileId, subjectCode = w.Subject }, Ct);
        (await Body(await admin.GetAsync($"/api/v1/admin/learners/{w.Learner.ProfileId}", Ct))).GetProperty("teachersAssigned").GetInt32().ShouldBe(1);
        (await Body(await admin.GetAsync($"{Assignments}/qualified-teachers?learner={w.Learner.ProfileId}&subject={w.Subject}", Ct)))[0]
            .GetProperty("learnersAssigned").GetInt32().ShouldBe(1);
        (await admin.GetAsync($"/api/v1/admin/learners/{Guid.NewGuid()}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_teacher_sets_work_for_their_learners_who_see_it_with_how_far_they_got()
    {
        var w = await WorldAsync();
        var (admin, _) = await factory.SignInAsAsync(Roles.Admin);
        var (teacher, teacherUser) = await TeacherAsync("mathematics", w.Subject);
        var (other, _) = await TeacherAsync(w.Subject);
        foreach (var subject in new[] { w.Subject, "mathematics" })
        {
            await admin.PostAsJsonAsync(Assignments, new { teacherUserId = teacherUser.Id, learnerId = w.Learner.ProfileId, subjectCode = subject }, Ct);
        }

        var resources = await Body(await teacher.GetAsync($"/api/v1/teacher/work/resources?grade=7&subject={w.Subject}", Ct));
        resources.GetProperty("data").EnumerateArray().Select(r => r.GetProperty("id").GetGuid()).ShouldBe([w.Notes, w.Exercise], ignoreOrder: true);

        (await Code(await teacher.PostAsJsonAsync("/api/v1/teacher/work", new { resourceId = w.Exercise, subjectCode = w.Subject, learnerIds = new[] { Guid.NewGuid() } }, Ct)))
            .ShouldBe("learning.not_your_learners");
        (await Code(await teacher.PostAsJsonAsync("/api/v1/teacher/work", new { resourceId = w.Exercise, subjectCode = "mathematics", learnerIds = new[] { w.Learner.ProfileId } }, Ct)))
            .ShouldBe("learning.work_not_suitable", "the exercise is classified for the other subject");
        (await Code(await other.PostAsJsonAsync("/api/v1/teacher/work", new { resourceId = w.Exercise, subjectCode = w.Subject, learnerIds = new[] { w.Learner.ProfileId } }, Ct)))
            .ShouldBe("learning.not_your_learners", "this teacher isn't assigned to the learner");

        var due = DateTimeOffset.UtcNow.AddDays(3);
        var set = await Body(await teacher.PostAsJsonAsync("/api/v1/teacher/work", new { resourceId = w.Exercise, subjectCode = w.Subject, learnerIds = new[] { w.Learner.ProfileId }, note = " Try it twice. ", dueAt = due }, Ct));
        set.GetProperty("note").GetString().ShouldBe("Try it twice.");
        var learner = set.GetProperty("learners").EnumerateArray().Single();
        (learner.GetProperty("state").GetString(), learner.GetProperty("scorePercent").GetDecimal()).ShouldBe(("Done", 100m), "the learner already took it");

        var mine = await Body(await w.Learner.Client.GetAsync("/api/v1/me/learning/assigned-work", Ct));
        var item = mine.EnumerateArray().Single();
        (item.GetProperty("resourceId").GetGuid(), item.GetProperty("teacherName").GetString(), item.GetProperty("state").GetString())
            .ShouldBe((w.Exercise, teacherUser.DisplayName, "Done"));

        var id = set.GetProperty("id").GetGuid();
        (await other.DeleteAsync($"/api/v1/teacher/work/{id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound, "only the teacher who set it");
        (await teacher.DeleteAsync($"/api/v1/teacher/work/{id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await Body(await w.Learner.Client.GetAsync("/api/v1/me/learning/assigned-work", Ct))).GetArrayLength().ShouldBe(0);
        (await Body(await teacher.GetAsync("/api/v1/teacher/work", Ct))).GetArrayLength().ShouldBe(0);
    }

    [Fact]
    public async Task Teachers_who_havent_paid_the_onboarding_fee_cant_be_assigned()
    {
        var w = await WorldAsync();
        var (admin, _) = await factory.SignInAsAsync(Roles.Admin);
        var (_, waitingUser) = await factory.SignInAsAsync(Roles.Teacher);
        await InDb(db =>
        {
            var profile = TeacherProfile.Start(waitingUser.Id);
            profile.SetCompetences([new TeacherCompetence(7, "mathematics")]);
            profile.MarkVerified();
            profile.AcceptAgreement(1, DateTimeOffset.UtcNow);
            profile.ClearDomainEvents();
            db.Add(profile);
            return db.SaveChangesAsync(Ct);
        });

        (await Code(await admin.PostAsJsonAsync(Assignments, new { teacherUserId = waitingUser.Id, learnerId = w.Learner.ProfileId, subjectCode = "mathematics" }, Ct)))
            .ShouldBe("learning.teacher_not_active");
    }
}
