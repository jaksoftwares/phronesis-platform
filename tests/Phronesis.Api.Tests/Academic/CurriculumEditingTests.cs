using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Phronesis.Api.Tests.Identity;
using Phronesis.Api.Tests.Infrastructure;
using Phronesis.Application.Authorization;
using Phronesis.Infrastructure.Persistence;
using Phronesis.Infrastructure.Persistence.Auditing;
using Phronesis.Infrastructure.Persistence.Seeding;

namespace Phronesis.Api.Tests.Academic;

/// <summary>Content Managers edit the taxonomy (P4.1, P4.2); learners read it from cached public outlines (P4.4).</summary>
[Collection(nameof(SharedDatabase))]
public sealed class CurriculumEditingTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
{
    private const string Admin = "/api/v1/admin/curriculum";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SeedRunner>().RunAsync(Ct);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static async Task<JsonElement> Body(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    private static async Task<string> Code(HttpResponseMessage response) => (await Body(response)).GetProperty("code").GetString()!;

    /// <summary>A Content Manager and a new subject of their own, offered in Grades 7 and 8.</summary>
    private async Task<(HttpClient Client, string Subject)> Editor()
    {
        var (client, _) = await factory.SignInAsAsync(Roles.ContentManager);
        var code = $"test_{Guid.NewGuid():N}"[..20];
        (await client.PostAsJsonAsync($"{Admin}/subjects", new { code, name = "Test Subject" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        foreach (var grade in new[] { 7, 8 })
        {
            (await client.PutAsJsonAsync($"{Admin}/grades/{grade}/subjects/{code}", new { offered = true }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        return (client, code);
    }

    private static Guid StrandId(JsonElement outline, string number) =>
        outline.GetProperty("strands").EnumerateArray().Single(s => s.GetProperty("number").GetString() == number).GetProperty("id").GetGuid();

    private static JsonElement Sub(JsonElement outline, string number) =>
        outline.GetProperty("strands").EnumerateArray().SelectMany(s => s.GetProperty("subStrands").EnumerateArray())
            .Single(s => s.GetProperty("number").GetString() == number);

    [Fact]
    public async Task A_content_manager_builds_an_outline_that_learners_can_read()
    {
        var (editor, subject) = await Editor();
        var strands = $"{Admin}/grades/7/subjects/{subject}/strands";

        (await Code(await editor.PostAsJsonAsync(strands, new { number = "one", name = "Numbers" }, Ct))).ShouldBe("common.validation_failed");
        var outline = await Body(await editor.PostAsJsonAsync(strands, new { number = "1.0", name = "Numbers" }, Ct));
        (await Code(await editor.PostAsJsonAsync(strands, new { number = "1.0", name = "Again" }, Ct))).ShouldBe("curriculum.taken");
        outline = await Body(await editor.PostAsJsonAsync(strands, new { number = "2.0", name = "Measurement" }, Ct));

        var numbers = StrandId(outline, "1.0");
        outline = await Body(await editor.PostAsJsonAsync($"{Admin}/strands/{numbers}/sub-strands", new { number = "1.1", name = "Whole numbers", lessons = 8 }, Ct));
        outline = await Body(await editor.PostAsJsonAsync($"{Admin}/strands/{numbers}/sub-strands", new { number = "1.2", name = "Fractions", lessons = (int?)null }, Ct));
        var whole = Sub(outline, "1.1").GetProperty("id").GetGuid();
        outline = await Body(await editor.PostAsJsonAsync($"{Admin}/sub-strands/{whole}/outcomes", new { text = "read and write numbers up to 1,000,000" }, Ct));
        outline = await Body(await editor.PostAsJsonAsync($"{Admin}/sub-strands/{whole}/outcomes", new { text = "round off numbers to the nearest 1,000" }, Ct));
        Sub(outline, "1.1").GetProperty("lessons").GetInt32().ShouldBe(8);
        Sub(outline, "1.1").GetProperty("outcomes").GetArrayLength().ShouldBe(2);

        // Reorder: Measurement first. The list must name every strand.
        var measurement = StrandId(outline, "2.0");
        var offeringId = await factory.Services.CreateAsyncScope().ServiceProvider.GetRequiredService<PhronesisDbContext>()
            .Set<Phronesis.Domain.Academic.Strand>().Where(s => s.Id == numbers).Select(s => s.OfferingId).SingleAsync(Ct);
        (await Code(await editor.PutAsJsonAsync($"{Admin}/order", new { kind = "Strand", parentId = offeringId, ids = new[] { measurement } }, Ct)))
            .ShouldBe("curriculum.reorder_mismatch");
        outline = await Body(await editor.PutAsJsonAsync($"{Admin}/order", new { kind = "Strand", parentId = offeringId, ids = new[] { measurement, numbers } }, Ct));
        outline.GetProperty("strands")[0].GetProperty("number").GetString().ShouldBe("2.0");

        // Archive the fractions sub-strand: editors still see it, learners don't.
        var fractions = Sub(outline, "1.2").GetProperty("id").GetGuid();
        await editor.PatchAsJsonAsync($"{Admin}/sub-strands/{fractions}", new { archived = true, setLessons = false }, Ct);

        var learnerView = await Body(await factory.CreateClient().GetAsync($"/api/v1/curriculum/grades/7/subjects/{subject}", Ct));
        var publicSubs = learnerView.GetProperty("strands").EnumerateArray().SelectMany(s => s.GetProperty("subStrands").EnumerateArray()).Select(s => s.GetProperty("number").GetString());
        publicSubs.ShouldBe(["1.1"]);
        (await Body(await editor.GetAsync($"{Admin}/grades/7/subjects/{subject}", Ct))).GetProperty("strands").EnumerateArray()
            .SelectMany(s => s.GetProperty("subStrands").EnumerateArray()).Count().ShouldBe(2);

        await using var scope = factory.Services.CreateAsyncScope();
        var actions = await scope.ServiceProvider.GetRequiredService<PhronesisDbContext>().Set<AuditEntry>()
            .Where(e => e.Action.StartsWith("curriculum.")).Select(e => e.Action).Distinct().ToListAsync(Ct);
        actions.ShouldContain("curriculum.strand_create");
        actions.ShouldContain("curriculum.sub_strand_update");
        actions.ShouldContain("curriculum.reorder");
    }

    [Fact]
    public async Task Learners_see_changes_at_once_and_only_what_is_offered()
    {
        var (editor, subject) = await Editor();
        var anonymous = factory.CreateClient();
        var path = $"/api/v1/curriculum/grades/7/subjects/{subject}";

        var empty = await anonymous.GetAsync(path, Ct);
        empty.Headers.CacheControl!.Public.ShouldBeTrue();
        (await Body(empty)).GetProperty("strands").GetArrayLength().ShouldBe(0);

        await editor.PostAsJsonAsync($"{Admin}/grades/7/subjects/{subject}/strands", new { number = "1.0", name = "Numbers" }, Ct);
        (await Body(await anonymous.GetAsync(path, Ct))).GetProperty("strands").GetArrayLength().ShouldBe(1, "the cached outline is replaced on change");

        await editor.PutAsJsonAsync($"{Admin}/grades/7/subjects/{subject}", new { offered = false }, Ct);
        (await anonymous.GetAsync(path, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await anonymous.GetAsync("/api/v1/curriculum/grades/7/subjects/no_such_subject", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Prerequisites_stay_within_the_subject_and_never_go_round_in_a_circle()
    {
        var (editor, subject) = await Editor();
        var g7 = await Body(await editor.PostAsJsonAsync($"{Admin}/grades/7/subjects/{subject}/strands", new { number = "1.0", name = "Numbers" }, Ct));
        g7 = await Body(await editor.PostAsJsonAsync($"{Admin}/strands/{StrandId(g7, "1.0")}/sub-strands", new { number = "1.1", name = "Whole numbers" }, Ct));
        var basic = Sub(g7, "1.1").GetProperty("id").GetGuid();

        var g8 = await Body(await editor.PostAsJsonAsync($"{Admin}/grades/8/subjects/{subject}/strands", new { number = "1.0", name = "Numbers" }, Ct));
        g8 = await Body(await editor.PostAsJsonAsync($"{Admin}/strands/{StrandId(g8, "1.0")}/sub-strands", new { number = "1.1", name = "Integers" }, Ct));
        var advanced = Sub(g8, "1.1").GetProperty("id").GetGuid();

        var linked = await Body(await editor.PatchAsJsonAsync($"{Admin}/sub-strands/{advanced}", new { setLessons = false, prerequisites = new[] { basic } }, Ct));
        var prereq = Sub(linked, "1.1").GetProperty("prerequisites").EnumerateArray().ShouldHaveSingleItem();
        prereq.GetProperty("grade").GetInt32().ShouldBe(7);

        (await Code(await editor.PatchAsJsonAsync($"{Admin}/sub-strands/{basic}", new { setLessons = false, prerequisites = new[] { advanced } }, Ct)))
            .ShouldBe("common.validation_failed", "a circle");

        var english = await Body(await editor.GetAsync($"{Admin}/grades/7/subjects/english", Ct));
        if (english.GetProperty("strands").GetArrayLength() == 0)
        {
            english = await Body(await editor.PostAsJsonAsync($"{Admin}/grades/7/subjects/english/strands", new { number = "9.0", name = "Test strand" }, Ct));
            english = await Body(await editor.PostAsJsonAsync($"{Admin}/strands/{StrandId(english, "9.0")}/sub-strands", new { number = "9.1", name = "Test" }, Ct));
        }

        var otherSubject = english.GetProperty("strands")[0].GetProperty("subStrands")[0].GetProperty("id").GetGuid();
        (await Code(await editor.PatchAsJsonAsync($"{Admin}/sub-strands/{basic}", new { setLessons = false, prerequisites = new[] { otherSubject } }, Ct)))
            .ShouldBe("common.validation_failed", "another subject");
    }

    [Fact]
    public async Task Subjects_are_renamed_archived_and_offered_and_the_reference_list_follows()
    {
        var (editor, subject) = await Editor();
        (await Code(await editor.PostAsJsonAsync($"{Admin}/subjects", new { code = subject, name = "Duplicate" }, Ct))).ShouldBe("curriculum.taken");

        var overview = await Body(await editor.PatchAsJsonAsync($"{Admin}/subjects/{subject}", new { name = "Renamed Subject" }, Ct));
        overview.GetProperty("subjects").EnumerateArray().Single(s => s.GetProperty("code").GetString() == subject).GetProperty("name").GetString().ShouldBe("Renamed Subject");
        var grade7 = (await factory.CreateClient().GetFromJsonAsync<JsonElement>("/api/v1/reference", Ct)).GetProperty("grades")[0];
        grade7.GetProperty("subjects").EnumerateArray().ShouldContain(s => s.GetProperty("name").GetString() == "Renamed Subject");

        await editor.PatchAsJsonAsync($"{Admin}/subjects/{subject}", new { archived = true }, Ct);
        grade7 = (await factory.CreateClient().GetFromJsonAsync<JsonElement>("/api/v1/reference", Ct)).GetProperty("grades")[0];
        grade7.GetProperty("subjects").EnumerateArray().ShouldNotContain(s => s.GetProperty("code").GetString() == subject);
        (await editor.PatchAsJsonAsync($"{Admin}/planets/x", new { }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }
}
