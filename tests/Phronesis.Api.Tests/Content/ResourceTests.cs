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

namespace Phronesis.Api.Tests.Content;

/// <summary>Learning resources (P5.1): drafts, classification against the curriculum, licences, who sees and edits what.</summary>
[Collection(nameof(SharedDatabase))]
public sealed class ResourceTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
{
    private const string Mine = "/api/v1/me/resources";
    private const string Staff = "/api/v1/admin/resources";
    private const string Curriculum = "/api/v1/admin/curriculum";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SeedRunner>().RunAsync(Ct);
        await SetContributions(true);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task SetContributions(bool enabled)
    {
        await InDb(db => db.Database.ExecuteSqlAsync($"UPDATE admin.feature_flags SET enabled = {enabled} WHERE key = 'contributions'", Ct));
        factory.Services.GetRequiredService<IFeatureFlags>().Invalidate();
    }

    private async Task<T> InDb<T>(Func<PhronesisDbContext, Task<T>> work)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<PhronesisDbContext>());
    }

    private static async Task<JsonElement> Body(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    private static async Task<string> Code(HttpResponseMessage response) => (await Body(response)).GetProperty("code").GetString()!;

    /// <summary>A teacher at a given point: applying, agreement accepted but fee unpaid, active, or suspended.</summary>
    private async Task<(HttpClient Client, User User)> TeacherAsync(bool agreement = true, bool feePaid = true, bool suspended = false)
    {
        var (client, user) = await factory.SignInAsAsync(Roles.Teacher);
        await InDb(async db =>
        {
            var now = DateTimeOffset.UtcNow;
            var profile = TeacherProfile.Start(user.Id);
            if (agreement)
            {
                profile.MarkVerified();
                profile.AcceptAgreement(1, now).IsSuccess.ShouldBeTrue();
                if (feePaid)
                {
                    profile.RecordOnboardingFee(now);
                }
            }

            if (suspended)
            {
                profile.Suspend(Guid.CreateVersion7(), "Under investigation", now).IsSuccess.ShouldBeTrue();
            }

            db.Add(profile);
            profile.ClearDomainEvents();
            return await db.SaveChangesAsync(Ct);
        });
        return (client, user);
    }

    /// <summary>A fresh subject offered in Grades 7 and 8, with a strand, two sub-strands and an outcome in Grade 7.</summary>
    private static async Task<(string Subject, Guid Topic, Guid OtherTopic, Guid Outcome)> CurriculumAsync(HttpClient manager)
    {
        var code = $"res_{Guid.NewGuid():N}"[..20];
        (await manager.PostAsJsonAsync($"{Curriculum}/subjects", new { code, name = "Resource Science" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        foreach (var grade in new[] { 7, 8 })
        {
            (await manager.PutAsJsonAsync($"{Curriculum}/grades/{grade}/subjects/{code}", new { offered = true }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        var outline = await Body(await manager.PostAsJsonAsync($"{Curriculum}/grades/7/subjects/{code}/strands", new { number = "1.0", name = "Living Things" }, Ct));
        var strand = outline.GetProperty("strands")[0].GetProperty("id").GetGuid();
        await manager.PostAsJsonAsync($"{Curriculum}/strands/{strand}/sub-strands", new { number = "1.1", name = "Cells", lessons = 6 }, Ct);
        outline = await Body(await manager.PostAsJsonAsync($"{Curriculum}/strands/{strand}/sub-strands", new { number = "1.2", name = "Classification", lessons = 4 }, Ct));
        var subs = outline.GetProperty("strands")[0].GetProperty("subStrands");
        var cells = subs[0].GetProperty("id").GetGuid();
        outline = await Body(await manager.PostAsJsonAsync($"{Curriculum}/sub-strands/{cells}/outcomes", new { text = "describe the parts of a cell" }, Ct));
        var outcome = outline.GetProperty("strands")[0].GetProperty("subStrands")[0].GetProperty("outcomes")[0].GetProperty("id").GetGuid();
        return (code, cells, subs[1].GetProperty("id").GetGuid(), outcome);
    }

    private static Task<HttpResponseMessage> Create(HttpClient client, string root, string title = "Cells: revision notes", string type = "Notes") =>
        client.PostAsJsonAsync(root, new { type, title, description = "Short notes with diagrams." }, Ct);

    [Fact]
    public async Task Content_staff_create_a_draft_for_Phronesis_with_a_reference_and_version_1()
    {
        var (manager, user) = await factory.SignInAsAsync(Roles.ContentManager);
        var response = await Create(manager, Staff, $"Staff notes {Guid.NewGuid():N}");

        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        var resource = await Body(response);
        response.Headers.Location!.ToString().ShouldEndWith($"{Staff}/{resource.GetProperty("id").GetGuid()}");
        resource.GetProperty("reference").GetString()!.ShouldMatch(@"^R\d{6}$");
        resource.GetProperty("status").GetString().ShouldBe("Draft");
        resource.GetProperty("author").GetProperty("id").GetGuid().ShouldBe(user.Id);
        resource.GetProperty("licence").GetProperty("type").GetString().ShouldBe("PhronesisOriginal");
        resource.GetProperty("licence").GetProperty("rightsHolder").GetString().ShouldBe("Phronesis");
        resource.GetProperty("versions").EnumerateArray().Select(v => v.GetProperty("number").GetInt32()).ShouldBe([1]);

        var reference = resource.GetProperty("reference").GetString()!;
        var found = await Body(await manager.GetAsync($"{Staff}?search={reference}", Ct));
        found.GetProperty("data").EnumerateArray().Select(i => i.GetProperty("reference").GetString()).ShouldBe([reference]);

        (await Code(await manager.PostAsJsonAsync(Staff, new { type = "Notes", title = " " }, Ct))).ShouldBe("common.validation_failed");
    }

    [Fact]
    public async Task A_teacher_contributes_only_once_onboarding_is_complete_and_not_while_suspended()
    {
        var (applicant, _) = await TeacherAsync(agreement: false);
        (await Code(await Create(applicant, Mine))).ShouldBe("content.not_contributor");

        var (unpaid, _) = await TeacherAsync(feePaid: false);
        (await Code(await Create(unpaid, Mine))).ShouldBe("content.not_contributor", "the onboarding fee comes first (D-030)");

        var (suspended, _) = await TeacherAsync(suspended: true);
        var refused = await Create(suspended, Mine);
        refused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await Code(refused)).ShouldBe("content.not_contributor");

        var (teacher, user) = await TeacherAsync();
        var resource = await Body(await Create(teacher, Mine));
        resource.GetProperty("licence").GetProperty("type").GetString().ShouldBe("ContributorLicence");
        resource.GetProperty("licence").GetProperty("rightsHolder").GetString().ShouldBe(user.DisplayName);
    }

    [Fact]
    public async Task Teachers_see_and_change_only_their_own_resources_and_staff_see_all()
    {
        var (teacher, _) = await TeacherAsync();
        var (other, _) = await TeacherAsync();
        var (manager, _) = await factory.SignInAsAsync(Roles.ContentManager);
        var id = (await Body(await Create(teacher, Mine))).GetProperty("id").GetGuid();

        (await other.GetAsync($"{Mine}/{id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await Code(await other.PutAsJsonAsync($"{Mine}/{id}", new { type = "Notes", title = "Taken over" }, Ct))).ShouldBe("content.not_found");
        (await other.PostAsync($"{Mine}/{id}/archive", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await Body(await other.GetAsync(Mine, Ct))).GetProperty("data").EnumerateArray().ShouldNotContain(i => i.GetProperty("id").GetGuid() == id);

        (await Body(await teacher.GetAsync(Mine, Ct))).GetProperty("data").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()).ShouldBe([id]);
        var renamed = await Body(await teacher.PutAsJsonAsync($"{Mine}/{id}", new { type = "Exercise", title = "Cells: practice questions" }, Ct));
        renamed.GetProperty("type").GetString().ShouldBe("Exercise");

        (await manager.GetAsync($"{Staff}/{id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await manager.PutAsJsonAsync($"{Staff}/{id}", new { type = "Exercise", title = "Cells: practice questions (edited)" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Classification_must_fit_the_curriculum()
    {
        var (manager, _) = await factory.SignInAsAsync(Roles.ContentManager);
        var (subject, cells, classification, outcome) = await CurriculumAsync(manager);
        var (teacher, _) = await TeacherAsync();
        var id = (await Body(await Create(teacher, Mine))).GetProperty("id").GetGuid();
        var url = $"{Mine}/{id}/classification";

        async Task<HttpResponseMessage> Classify(object body) => await teacher.PutAsJsonAsync(url, body, Ct);

        (await Code(await Classify(new { grades = new[] { 99 } }))).ShouldBe("common.validation_failed");
        (await Code(await Classify(new { subjects = new[] { subject } }))).ShouldBe("common.validation_failed");
        (await Code(await Classify(new { grades = new[] { 9 }, subjects = new[] { subject } }))).ShouldBe("common.validation_failed");
        (await Code(await Classify(new { grades = new[] { 7 }, subjects = new[] { "english" }, topics = new[] { cells } }))).ShouldBe("common.validation_failed");
        (await Code(await Classify(new { grades = new[] { 7 }, subjects = new[] { subject }, topics = new[] { classification }, objectives = new[] { outcome } })))
            .ShouldBe("common.validation_failed");

        var placed = await Body(await Classify(new
        {
            grades = new[] { 8, 7 },
            subjects = new[] { subject },
            topics = new[] { cells, classification },
            objectives = new[] { outcome },
            tags = new[] { "Revision", "  revision ", "Diagrams  and Labels" },
        }));
        var c = placed.GetProperty("classification");
        c.GetProperty("grades").EnumerateArray().Select(g => g.GetInt32()).ShouldBe([7, 8]);
        c.GetProperty("subjects")[0].GetProperty("name").GetString().ShouldBe("Resource Science");
        c.GetProperty("topics").EnumerateArray().Select(t => t.GetProperty("number").GetString()).ShouldBe(["1.1", "1.2"]);
        c.GetProperty("objectives")[0].GetProperty("text").GetString().ShouldBe("describe the parts of a cell");
        c.GetProperty("tags").EnumerateArray().Select(t => t.GetString()).ShouldBe(["revision", "diagrams and labels"]);

        var listed = await Body(await manager.GetAsync($"{Staff}?grade=8&subject={subject}", Ct));
        listed.GetProperty("data").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()).ShouldBe([id]);

        // An archived sub-strand can't be chosen any more.
        await manager.PatchAsJsonAsync($"{Curriculum}/sub-strands/{classification}", new { archived = true, setLessons = false }, Ct);
        (await Code(await Classify(new { grades = new[] { 7 }, subjects = new[] { subject }, topics = new[] { classification } }))).ShouldBe("common.validation_failed");
    }

    [Fact]
    public async Task Content_staff_record_the_licence_and_third_party_work_needs_its_permission()
    {
        var (manager, _) = await factory.SignInAsAsync(Roles.ContentManager);
        var id = (await Body(await Create(manager, Staff))).GetProperty("id").GetGuid();
        var url = $"{Staff}/{id}/licence";

        (await Code(await manager.PutAsJsonAsync(url, new { type = "ThirdPartyLicence", rightsHolder = "Moran Publishers" }, Ct))).ShouldBe("common.validation_failed");
        (await Code(await manager.PutAsJsonAsync(url, new { type = "OpenLicence", rightsHolder = "OpenStax" }, Ct))).ShouldBe("common.validation_failed");

        var licensed = await Body(await manager.PutAsJsonAsync(url, new
        {
            type = "ThirdPartyLicence",
            rightsHolder = "Moran Publishers",
            reference = "Letter of 14 November 2026, signed by the rights manager",
            expiresOn = "2028-12-31",
        }, Ct));
        licensed.GetProperty("licence").GetProperty("type").GetString().ShouldBe("ThirdPartyLicence");
        licensed.GetProperty("licence").GetProperty("expiresOn").GetString().ShouldBe("2028-12-31");
    }

    [Fact]
    public async Task An_archived_draft_is_kept_but_can_no_longer_be_changed_and_every_change_is_audited()
    {
        var (teacher, user) = await TeacherAsync();
        var id = (await Body(await Create(teacher, Mine))).GetProperty("id").GetGuid();
        await teacher.PutAsJsonAsync($"{Mine}/{id}/classification", new { tags = new[] { "notes" } }, Ct);

        var archived = await Body(await teacher.PostAsync($"{Mine}/{id}/archive", null, Ct));
        archived.GetProperty("status").GetString().ShouldBe("Archived");
        (await Code(await teacher.PutAsJsonAsync($"{Mine}/{id}", new { type = "Notes", title = "Too late" }, Ct))).ShouldBe("content.not_editable");
        (await Code(await teacher.PostAsync($"{Mine}/{id}/archive", null, Ct))).ShouldBe("content.not_editable");
        (await teacher.GetAsync($"{Mine}/{id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        var actions = await InDb(db => db.Set<AuditEntry>().Where(e => e.TargetId == id.ToString()).Select(e => e.Action).ToListAsync(Ct));
        actions.ShouldBe(["content.resource_create", "content.resource_classify", "content.resource_archive"], ignoreOrder: true);
        (await InDb(db => db.Set<AuditEntry>().Where(e => e.TargetId == id.ToString()).AllAsync(e => e.ActorUserId == user.Id, Ct))).ShouldBeTrue();
    }

    [Fact]
    public async Task Teacher_contributions_stay_hidden_until_the_module_is_released()
    {
        var (teacher, _) = await TeacherAsync();
        await SetContributions(false);
        try
        {
            (await Create(teacher, Mine)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            var (manager, _) = await factory.SignInAsAsync(Roles.ContentManager);
            (await Create(manager, Staff)).StatusCode.ShouldBe(HttpStatusCode.Created, "staff work on content before release");
        }
        finally
        {
            await SetContributions(true);
        }
    }
}
