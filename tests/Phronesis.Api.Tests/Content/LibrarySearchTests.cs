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

namespace Phronesis.Api.Tests.Content;

/// <summary>Discovery (P5.5): search with typos tolerated, filters, facets, sorting, and the featured, recent and popular lists.</summary>
[Collection(nameof(SharedDatabase))]
public sealed class LibrarySearchTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
{
    private const string Staff = "/api/v1/admin/resources";
    private const string Review = "/api/v1/admin/content-review";
    private const string Library = "/api/v1/library";
    private const string Curriculum = "/api/v1/admin/curriculum";

    private static readonly string[] AllChecks = ["CurriculumFit", "Accuracy", "Language", "Rights", "Safeguarding"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SeedRunner>().RunAsync(Ct);
        await scope.ServiceProvider.GetRequiredService<PhronesisDbContext>().Database
            .ExecuteSqlAsync($"UPDATE admin.feature_flags SET enabled = true WHERE key = 'library'", Ct);
        factory.Services.GetRequiredService<IFeatureFlags>().Invalidate();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static async Task<JsonElement> Body(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    private static IEnumerable<string> Titles(JsonElement items) => items.EnumerateArray().Select(i => i.GetProperty("title").GetString()!);

    /// <summary>A fresh subject offered in Grades 7 and 8, so each test sees only its own resources.</summary>
    private static async Task<string> SubjectAsync(HttpClient manager)
    {
        var code = $"lib_{Guid.NewGuid():N}"[..20];
        await manager.PostAsJsonAsync($"{Curriculum}/subjects", new { code, name = "Library Science" }, Ct);
        foreach (var grade in new[] { 7, 8 })
        {
            await manager.PutAsJsonAsync($"{Curriculum}/grades/{grade}/subjects/{code}", new { offered = true }, Ct);
        }

        return code;
    }

    /// <summary>Writes, reviews and publishes a resource in one go (the reviewer publishes on approval, D-031).</summary>
    private async Task<Guid> PublishAsync(HttpClient manager, string subject, string title, string type = "Notes", string? description = null, int grade = 7, string[]? tags = null)
    {
        var id = (await Body(await manager.PostAsJsonAsync(Staff, new { type, title, description }, Ct))).GetProperty("id").GetGuid();
        await manager.PutAsJsonAsync($"{Staff}/{id}/classification", new { grades = new[] { grade }, subjects = new[] { subject }, tags = tags ?? [] }, Ct);
        await Pdfs.UploadAsync(manager, Staff, id, ct: Ct);
        await Pdfs.ExamAsync(manager, Staff, id, type, Ct);
        await manager.PostAsJsonAsync($"{Staff}/{id}/submit", new { }, Ct);
        var (reviewer, _) = await factory.SignInAsAsync(Roles.AcademicReviewer);
        await reviewer.PostAsync($"{Review}/{id}/start", null, Ct);
        await reviewer.PutAsJsonAsync($"{Review}/{id}/checks", new { checks = AllChecks }, Ct);
        (await reviewer.PostAsJsonAsync($"{Review}/{id}/approve", new { publish = true }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        return id;
    }

    private async Task<JsonElement> SearchAsync(string query)
    {
        var response = await factory.CreateClient().GetAsync($"{Library}/search?{query}", Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.ShouldBeTrue();
        return await Body(response);
    }

    [Fact]
    public async Task Odd_requests_are_answered_not_errors()
    {
        var client = factory.CreateClient();

        // A page far past the end, and a zero byte, which PostgreSQL cannot store or compare.
        (await client.GetAsync($"{Library}/search?page={int.MaxValue}&size=100", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.GetAsync($"{Library}/search?q=a%00b", Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Words_find_resources_by_title_description_and_tag_even_when_misspelt()
    {
        var (manager, _) = await factory.SignInAsAsync(Roles.ContentManager);
        var subject = await SubjectAsync(manager);
        await PublishAsync(manager, subject, "Photosynthesis in green plants", description: "How leaves make food from sunlight.");
        await PublishAsync(manager, subject, "Respiration", description: "Cells release energy; photosynthesis stores it.", tags: ["energy"]);
        await PublishAsync(manager, subject, "Mapenzi ya Kiswahili", description: "Hadithi fupi na maswali.");

        var found = await SearchAsync($"subject={subject}&q=photosynthesis");
        Titles(found.GetProperty("items")).ShouldBe(["Photosynthesis in green plants", "Respiration"], "a title match ranks above a description match");
        found.GetProperty("total").GetInt64().ShouldBe(2);

        Titles((await SearchAsync($"subject={subject}&q=photosinthesis")).GetProperty("items")).ShouldContain("Photosynthesis in green plants");
        Titles((await SearchAsync($"subject={subject}&q=hadithi")).GetProperty("items")).ShouldBe(["Mapenzi ya Kiswahili"], "plain words match, not only English stems");
        Titles((await SearchAsync($"subject={subject}&q=energy")).GetProperty("items")).ShouldBe(["Respiration"]);
        (await SearchAsync($"subject={subject}&q=volcano")).GetProperty("total").GetInt64().ShouldBe(0);
    }

    [Fact]
    public async Task Filters_narrow_the_results_and_facets_count_them()
    {
        var (manager, _) = await factory.SignInAsAsync(Roles.ContentManager);
        var subject = await SubjectAsync(manager);
        await PublishAsync(manager, subject, "Fractions notes");
        await PublishAsync(manager, subject, "Fractions worksheet", type: "Exercise");
        await PublishAsync(manager, subject, "Fractions paper", type: "PastPaper", grade: 8);

        var all = await SearchAsync($"subject={subject}");
        all.GetProperty("total").GetInt64().ShouldBe(3);
        var facets = all.GetProperty("facets");
        facets.GetProperty("types").EnumerateArray().Select(f => (f.GetProperty("value").GetString(), f.GetProperty("count").GetInt32()))
            .ShouldBe([("Exercise", 1), ("Notes", 1), ("PastPaper", 1)], ignoreOrder: true);
        facets.GetProperty("grades").EnumerateArray().Select(f => (f.GetProperty("value").GetString(), f.GetProperty("count").GetInt32()))
            .ShouldBe([("7", 2), ("8", 1)]);
        facets.GetProperty("access").EnumerateArray().Single().GetProperty("value").GetString().ShouldBe("Premium");

        Titles((await SearchAsync($"subject={subject}&type=Exercise")).GetProperty("items")).ShouldBe(["Fractions worksheet"]);
        Titles((await SearchAsync($"subject={subject}&grade=8")).GetProperty("items")).ShouldBe(["Fractions paper"]);
        Titles((await SearchAsync($"subject={subject}&sort=Title")).GetProperty("items")).ShouldBe(["Fractions notes", "Fractions paper", "Fractions worksheet"]);
        (await SearchAsync($"subject={subject}&access=Free")).GetProperty("total").GetInt64().ShouldBe(0);

        var card = (await SearchAsync($"subject={subject}&type=Notes")).GetProperty("items")[0];
        card.GetProperty("reference").GetString()!.ShouldMatch(@"^R\d{6}$");
        card.GetProperty("subjects")[0].GetProperty("name").GetString().ShouldBe("Library Science");
        card.GetProperty("access").GetProperty("mode").GetString().ShouldBe("Preview");
    }

    [Fact]
    public async Task Staff_only_and_withdrawn_resources_stay_out_of_learners_results()
    {
        var (manager, _) = await factory.SignInAsAsync(Roles.ContentManager);
        var subject = await SubjectAsync(manager);
        var internalGuide = await PublishAsync(manager, subject, "Marking guide for teachers");
        var withdrawn = await PublishAsync(manager, subject, "Old syllabus notes");
        await PublishAsync(manager, subject, "Current notes");
        await manager.PutAsJsonAsync($"{Staff}/{internalGuide}/access", new { access = "StaffOnly" }, Ct);
        await manager.PostAsync($"{Staff}/{withdrawn}/archive", null, Ct);

        Titles((await SearchAsync($"subject={subject}")).GetProperty("items")).ShouldBe(["Current notes"]);
        var staffView = await Body(await manager.GetAsync($"{Library}/search?subject={subject}", Ct));
        Titles(staffView.GetProperty("items")).ShouldBe(["Current notes", "Marking guide for teachers"], ignoreOrder: true);
    }

    [Fact]
    public async Task Featured_recent_and_popular_lists()
    {
        var (manager, _) = await factory.SignInAsAsync(Roles.ContentManager);
        var subject = await SubjectAsync(manager);
        var first = await PublishAsync(manager, subject, "First published");
        var second = await PublishAsync(manager, subject, "Second published");
        await PublishAsync(manager, subject, "Third published");

        async Task<IEnumerable<string>> List(string list) =>
            Titles(await Body(await factory.CreateClient().GetAsync($"{Library}/lists/{list}?subject={subject}", Ct))).ToList();

        (await List("Recent")).ShouldBe(["Third published", "Second published", "First published"]);
        (await List("Featured")).ShouldBeEmpty();
        (await List("Popular")).ShouldBeEmpty("nothing has been opened yet");

        await manager.PutAsJsonAsync($"{Staff}/{first}/featured", new { featured = true }, Ct);
        (await List("Featured")).ShouldBe(["First published"]);

        // Opening a document counts towards popularity.
        var learner = factory.CreateClient();
        for (var i = 0; i < 2; i++)
        {
            var link = await Body(await learner.GetAsync($"{Library}/resources/{second}/file-link", Ct));
            await learner.GetAsync(link.GetProperty("url").GetString(), Ct);
        }

        var preview = await Body(await learner.GetAsync($"{Library}/resources/{first}/file-link", Ct));
        await learner.GetAsync(preview.GetProperty("url").GetString(), Ct);
        (await List("Popular")).ShouldBe(["Second published", "First published"]);
        Titles((await SearchAsync($"subject={subject}&sort=Popular")).GetProperty("items")).First().ShouldBe("Second published");
    }
}
