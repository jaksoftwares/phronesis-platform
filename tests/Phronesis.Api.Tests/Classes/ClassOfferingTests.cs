using System.Net;
using System.Net.Http.Json;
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

namespace Phronesis.Api.Tests.Classes;

/// <summary>Class offerings (P8.1, O-05): staff set up one-to-one and group classes; active teachers offer their own one-to-one classes; learners find published ones.</summary>
[Collection(nameof(SharedDatabase))]
public sealed class ClassOfferingTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
{
    private const string Admin = "/api/v1/admin/classes";
    private const string Mine = "/api/v1/teacher/classes";
    private const string Classes = "/api/v1/classes";
    private const string Resources = "/api/v1/admin/resources";
    private const string Review = "/api/v1/admin/content-review";

    private static readonly string[] AllChecks = ["CurriculumFit", "Accuracy", "Language", "Rights", "Safeguarding"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SeedRunner>().RunAsync(Ct);
        await scope.ServiceProvider.GetRequiredService<PhronesisDbContext>().Database
            .ExecuteSqlAsync($"UPDATE admin.feature_flags SET enabled = true WHERE key = 'classes'", Ct);
        factory.Services.GetRequiredService<IFeatureFlags>().Invalidate();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static async Task<JsonElement> Body(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    private static async Task<string?> Code(HttpResponseMessage response) => (await Body(response)).GetProperty("code").GetString();

    private static async Task<IReadOnlyList<string>> Fields(HttpResponseMessage response)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync(Ct));
        return (await Body(response)).GetProperty("errors").EnumerateObject().Select(p => p.Name).ToList();
    }

    /// <summary>A teacher, active (verified, agreement accepted, fee paid) unless <paramref name="active"/> is false, approved for Grade 7 mathematics.</summary>
    private async Task<(HttpClient Client, User User)> TeacherAsync(bool active = true)
    {
        var (client, user) = await factory.SignInAsAsync(Roles.Teacher);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PhronesisDbContext>();
        var now = DateTimeOffset.UtcNow;
        var profile = TeacherProfile.Start(user.Id);
        profile.SetCompetences([new TeacherCompetence(7, "mathematics")]);
        if (active)
        {
            profile.MarkVerified();
            profile.AcceptAgreement(1, now).IsSuccess.ShouldBeTrue();
            profile.RecordOnboardingFee(now);
        }

        db.Add(profile);
        profile.ClearDomainEvents();
        await db.SaveChangesAsync(Ct);
        return (client, user);
    }

    private async Task SuspendAsync(Guid teacherUserId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PhronesisDbContext>();
        var profile = await db.Set<TeacherProfile>().SingleAsync(t => t.UserId == teacherUserId, Ct);
        profile.Suspend(Guid.CreateVersion7(), "Under review.", DateTimeOffset.UtcNow).IsSuccess.ShouldBeTrue();
        profile.ClearDomainEvents();
        await db.SaveChangesAsync(Ct);
    }

    /// <summary>Grade 7 mathematics notes by content staff, published unless <paramref name="publish"/> is false.</summary>
    private async Task<Guid> NotesAsync(HttpClient manager, string title, bool publish = true)
    {
        var id = (await Body(await manager.PostAsJsonAsync(Resources, new { type = "Notes", title }, Ct))).GetProperty("id").GetGuid();
        await manager.PutAsJsonAsync($"{Resources}/{id}/classification", new { grades = new[] { 7 }, subjects = new[] { "mathematics" }, tags = Array.Empty<string>() }, Ct);
        (await Pdfs.UploadAsync(manager, Resources, id, ct: Ct)).EnsureSuccessStatusCode();
        if (publish)
        {
            await manager.PostAsJsonAsync($"{Resources}/{id}/submit", new { }, Ct);
            var (reviewer, _) = await factory.SignInAsAsync(Roles.AcademicReviewer);
            await reviewer.PostAsync($"{Review}/{id}/start", null, Ct);
            await reviewer.PutAsJsonAsync($"{Review}/{id}/checks", new { checks = AllChecks }, Ct);
            (await reviewer.PostAsJsonAsync($"{Review}/{id}/approve", new { publish = true }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        return id;
    }

    private static object Group(string title, Guid? teacher = null, Guid[]? materials = null, int grade = 7, string subject = "mathematics", int capacity = 20) =>
        new { kind = "Group", title, grade, subjectCode = subject, capacity, durationMinutes = 60, materialIds = materials ?? [], teacherUserId = teacher };

    private static object OneToOne(string title, int grade = 7, string subject = "mathematics", int duration = 45) =>
        new { title, grade, subjectCode = subject, durationMinutes = duration };

    private static async Task<List<Guid>> BrowseAsync(HttpClient client, string query) =>
        (await Body(await client.GetAsync($"{Classes}?{query}&size=100", Ct))).GetProperty("data").EnumerateArray().Select(c => c.GetProperty("id").GetGuid()).ToList();

    [Fact]
    public async Task Staff_schedule_a_group_class_with_a_teacher_and_learners_find_it_while_the_teacher_may_teach()
    {
        var (admin, _) = await factory.SignInAsAsync(Roles.Admin);
        var (manager, _) = await factory.SignInAsAsync(Roles.ContentManager);
        var (_, teacher) = await TeacherAsync();
        var (_, inactive) = await TeacherAsync(active: false);
        var notes = await NotesAsync(manager, "Fractions explained");
        var title = $"Fractions bootcamp {Guid.NewGuid():N}"[..30];

        var draft = await Body(await admin.PostAsJsonAsync(Admin, Group(title, materials: [notes]), Ct));
        var id = draft.GetProperty("id").GetGuid();
        (draft.GetProperty("status").GetString(), draft.GetProperty("capacity").GetInt32(), draft.GetProperty("subject").GetProperty("name").GetString())
            .ShouldBe(("Draft", 20, "Mathematics"));
        draft.GetProperty("materials")[0].GetProperty("title").GetString().ShouldBe("Fractions explained");

        using (var noTeacher = await admin.PostAsync($"{Admin}/{id}/publish", null, Ct))
        {
            noTeacher.StatusCode.ShouldBe(HttpStatusCode.Conflict);
            (await Code(noTeacher)).ShouldBe("classes.teacher_required");
        }

        (await Fields(await admin.PutAsJsonAsync($"{Admin}/{id}", Group(title, inactive.Id, [notes]), Ct))).ShouldBe(["teacherUserId"]);
        var assigned = await Body(await admin.PutAsJsonAsync($"{Admin}/{id}", Group(title, teacher.Id, [notes]), Ct));
        assigned.GetProperty("teacher").GetProperty("userId").GetGuid().ShouldBe(teacher.Id);
        (await Body(await admin.PostAsync($"{Admin}/{id}/publish", null, Ct))).GetProperty("status").GetString().ShouldBe("Published");

        var (learner, _) = await factory.SignInAsAsync(Roles.Learner);
        (await BrowseAsync(learner, "grade=7&subject=Mathematics&kind=Group")).ShouldContain(id);
        (await BrowseAsync(learner, "grade=8")).ShouldNotContain(id);
        var page = await Body(await learner.GetAsync($"{Classes}/{id}", Ct));
        (page.GetProperty("title").GetString(), page.GetProperty("teacher").GetProperty("name").GetString()).ShouldBe((title, teacher.DisplayName));
        page.GetProperty("teacher").TryGetProperty("email", out _).ShouldBeFalse();

        await SuspendAsync(teacher.Id);
        (await BrowseAsync(learner, "grade=7")).ShouldNotContain(id, "a suspended teacher's classes drop out of discovery");
        (await learner.GetAsync($"{Classes}/{id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        (await Body(await admin.PostAsync($"{Admin}/{id}/archive", null, Ct))).GetProperty("status").GetString().ShouldBe("Archived");
        (await admin.PutAsJsonAsync($"{Admin}/{id}", Group(title, teacher.Id), Ct)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Classes_fit_the_curriculum_and_link_only_published_resources_for_learners()
    {
        var (admin, _) = await factory.SignInAsAsync(Roles.Admin);
        var (manager, _) = await factory.SignInAsAsync(Roles.ContentManager);
        var draftNotes = await NotesAsync(manager, "Unpublished notes", publish: false);

        (await Fields(await admin.PostAsJsonAsync(Admin, Group("Algebra", grade: 42), Ct))).ShouldBe(["grade"]);
        (await Fields(await admin.PostAsJsonAsync(Admin, Group("Algebra", subject: "no-such-subject"), Ct))).ShouldBe(["subjectCode"]);
        (await Fields(await admin.PostAsJsonAsync(Admin, Group("Algebra", materials: [draftNotes]), Ct))).ShouldBe(["materialIds"]);
        (await Fields(await admin.PostAsJsonAsync(Admin, Group("Algebra", capacity: 26), Ct))).ShouldBe(["capacity"]);
        (await Fields(await admin.PostAsJsonAsync(Admin, new { kind = "OneToOne", title = "Algebra", grade = 7, subjectCode = "mathematics", capacity = 1, durationMinutes = 60 }, Ct)))
            .ShouldBe(["teacherUserId"]);

        var published = await NotesAsync(manager, $"Algebra notes {Guid.NewGuid():N}"[..20]);
        var materials = await Body(await admin.GetAsync($"{Admin}/materials?search=Algebra notes", Ct));
        materials.EnumerateArray().Select(m => m.GetProperty("id").GetGuid()).ShouldContain(published);
        materials.EnumerateArray().Select(m => m.GetProperty("id").GetGuid()).ShouldNotContain(draftNotes);
    }

    [Fact]
    public async Task An_active_teacher_offers_their_own_one_to_one_classes_in_what_they_are_approved_to_teach()
    {
        var (pending, _) = await TeacherAsync(active: false);
        using (var notYet = await pending.PostAsJsonAsync(Mine, OneToOne("Ratio practice"), Ct))
        {
            notYet.StatusCode.ShouldBe(HttpStatusCode.Conflict);
            (await Code(notYet)).ShouldBe("classes.teacher_not_active");
        }

        var (teacher, me) = await TeacherAsync();
        (await Fields(await teacher.PostAsJsonAsync(Mine, OneToOne("Ratio practice", grade: 8), Ct))).ShouldBe(["teacherUserId"]);
        (await Fields(await teacher.PostAsJsonAsync(Mine, OneToOne("Ratio practice", duration: 50), Ct))).ShouldBe(["durationMinutes"]);

        var created = await Body(await teacher.PostAsJsonAsync(Mine, OneToOne("Ratio practice"), Ct));
        var id = created.GetProperty("id").GetGuid();
        (created.GetProperty("kind").GetString(), created.GetProperty("capacity").GetInt32(), created.GetProperty("teacher").GetProperty("userId").GetGuid())
            .ShouldBe(("OneToOne", 1, me.Id));
        (await Body(await teacher.PutAsJsonAsync($"{Mine}/{id}", OneToOne("Ratio and rate practice", duration: 60), Ct))).GetProperty("durationMinutes").GetInt32().ShouldBe(60);
        (await Body(await teacher.PostAsync($"{Mine}/{id}/publish", null, Ct))).GetProperty("status").GetString().ShouldBe("Published");

        var (learner, _) = await factory.SignInAsAsync(Roles.Learner);
        (await BrowseAsync(learner, $"teacherUserId={me.Id}")).ShouldBe([id]);

        var (other, _) = await TeacherAsync();
        (await other.GetAsync($"{Mine}/{id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await other.PostAsync($"{Mine}/{id}/archive", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_teacher_sees_group_classes_they_are_assigned_to_but_only_staff_change_them()
    {
        var (admin, _) = await factory.SignInAsAsync(Roles.Admin);
        var (teacher, me) = await TeacherAsync();
        var id = (await Body(await admin.PostAsJsonAsync(Admin, Group("Geometry club", me.Id), Ct))).GetProperty("id").GetGuid();

        var mine = await Body(await teacher.GetAsync(Mine, Ct));
        mine.EnumerateArray().Select(c => c.GetProperty("id").GetGuid()).ShouldBe([id]);
        (await teacher.GetAsync($"{Mine}/{id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        using var change = await teacher.PostAsync($"{Mine}/{id}/publish", null, Ct);
        change.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await Code(change)).ShouldBe("classes.teacher_group");
    }

    [Fact]
    public async Task Classes_are_hidden_while_the_module_is_unreleased()
    {
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<PhronesisDbContext>().Database
                .ExecuteSqlAsync($"UPDATE admin.feature_flags SET enabled = false WHERE key = 'classes'", Ct);
        }

        factory.Services.GetRequiredService<IFeatureFlags>().Invalidate();
        try
        {
            var (learner, _) = await factory.SignInAsAsync(Roles.Learner);
            (await learner.GetAsync(Classes, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        }
        finally
        {
            await InitializeAsync();
        }
    }
}
