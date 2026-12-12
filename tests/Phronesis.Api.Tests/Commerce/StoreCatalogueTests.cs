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
using Phronesis.Infrastructure.Persistence;
using Phronesis.Infrastructure.Persistence.Seeding;

namespace Phronesis.Api.Tests.Commerce;

/// <summary>The exam papers store catalogue (P7.11): products over sellable papers, listing rules, the public catalogue and free previews.</summary>
[Collection(nameof(SharedDatabase))]
public sealed class StoreCatalogueTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
{
    private const string Resources = "/api/v1/admin/resources";
    private const string Review = "/api/v1/admin/content-review";
    private const string Curriculum = "/api/v1/admin/curriculum";
    private const string Admin = "/api/v1/admin/store/products";
    private const string Store = "/api/v1/store/products";

    private static readonly string[] AllChecks = ["CurriculumFit", "Accuracy", "Language", "Rights", "Safeguarding"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SeedRunner>().RunAsync(Ct);
        await scope.ServiceProvider.GetRequiredService<PhronesisDbContext>().Database
            .ExecuteSqlAsync($"UPDATE admin.feature_flags SET enabled = true WHERE key = 'exam-store'", Ct);
        factory.Services.GetRequiredService<IFeatureFlags>().Invalidate();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static async Task<JsonElement> Body(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    private static async Task<string?> Code(HttpResponseMessage response) => (await Body(response)).GetProperty("code").GetString();

    private static async Task<string> SubjectAsync(HttpClient manager, string name)
    {
        var code = $"st_{Guid.NewGuid():N}"[..20];
        await manager.PostAsJsonAsync($"{Curriculum}/subjects", new { code, name }, Ct);
        await manager.PutAsJsonAsync($"{Curriculum}/grades/8/subjects/{code}", new { offered = true }, Ct);
        return code;
    }

    /// <summary>A past paper written by content staff (a Phronesis original), published unless <paramref name="publish"/> is false.</summary>
    private async Task<Guid> PaperAsync(
        HttpClient manager, string subject, string title, bool publish = true, int pages = 6, object? licence = null, string kind = "EndOfTerm", int year = 2026, int term = 2)
    {
        var id = (await Body(await manager.PostAsJsonAsync(Resources, new { type = "PastPaper", title }, Ct))).GetProperty("id").GetGuid();
        await manager.PutAsJsonAsync($"{Resources}/{id}/classification", new { grades = new[] { 8 }, subjects = new[] { subject }, tags = Array.Empty<string>() }, Ct);
        (await Pdfs.UploadAsync(manager, Resources, id, pages, Ct)).EnsureSuccessStatusCode();
        using var exam = await manager.PutAsJsonAsync($"{Resources}/{id}/exam", new { kind, year, term, paperNumber = 1, durationMinutes = 150, totalMarks = 100, source = kind == "Mock" ? "Kiambu Zone" : null }, Ct);
        exam.EnsureSuccessStatusCode();
        if (licence is not null)
        {
            (await manager.PutAsJsonAsync($"{Resources}/{id}/licence", licence, Ct)).EnsureSuccessStatusCode();
        }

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

    private static async Task<JsonElement> CreateAsync(HttpClient manager, string title, string kind, Guid[] papers, decimal price = 150, object? extra = null)
    {
        var body = new Dictionary<string, object?> { ["title"] = title, ["kind"] = kind, ["paperIds"] = papers, ["price"] = price };
        foreach (var p in extra?.GetType().GetProperties() ?? [])
        {
            body[p.Name] = p.GetValue(extra);
        }

        var response = await manager.PostAsJsonAsync(Admin, body, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return await Body(response);
    }

    [Fact]
    public async Task A_listed_paper_is_in_the_catalogue_with_its_exam_details_and_a_watermarked_preview_of_its_opening_pages()
    {
        var (manager, _) = await factory.SignInAsAsync(Roles.ContentManager);
        var maths = await SubjectAsync(manager, "Mathematics");
        var paper = await PaperAsync(manager, maths, "Grade 8 Mathematics End of Term 2 2026");
        var unique = Guid.NewGuid().ToString("N")[..6];

        var draft = await CreateAsync(manager, $"Grade 8 Maths Term 2 {unique}", "Paper", [paper], extra: new { salePrice = 100m });
        var id = draft.GetProperty("id").GetGuid();
        var slug = draft.GetProperty("slug").GetString()!;
        (slug, draft.GetProperty("status").GetString(), draft.GetProperty("priceNow").GetDecimal()).ShouldBe(($"grade-8-maths-term-2-{unique}", "Draft", 100m));
        draft.GetProperty("papers")[0].GetProperty("sellable").GetBoolean().ShouldBeTrue();

        var anonymous = factory.CreateClient();
        (await anonymous.GetAsync($"{Store}/{slug}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound, "drafts aren't public");

        var listed = await Body(await manager.PostAsync($"{Admin}/{id}/list", null, Ct));
        (listed.GetProperty("status").GetString(), listed.GetProperty("isNew").GetBoolean()).ShouldBe(("Listed", true));
        await manager.PostAsync($"{Admin}/{id}/feature", null, Ct);

        var catalogue = await Body(await anonymous.GetAsync($"{Store}?featured=true&size=100", Ct));
        var item = catalogue.GetProperty("data").EnumerateArray().Single(p => p.GetProperty("slug").GetString() == slug);
        (item.GetProperty("price").GetDecimal(), item.GetProperty("priceNow").GetDecimal(), item.GetProperty("saleOn").GetBoolean()).ShouldBe((150m, 100m, true));
        item.GetProperty("subjects")[0].GetProperty("name").GetString().ShouldBe("Mathematics");
        item.GetProperty("examKinds")[0].GetString().ShouldBe("EndOfTerm");

        var page = await Body(await anonymous.GetAsync($"{Store}/{slug}", Ct));
        var shown = page.GetProperty("papers").EnumerateArray().Single();
        (shown.GetProperty("exam").GetProperty("term").GetInt32(), shown.GetProperty("pages").GetInt32(), page.GetProperty("previewPages").GetInt32()).ShouldBe((2, 6, 2));

        var link = await Body(await anonymous.GetAsync($"{Store}/{slug}/papers/{paper}/preview-link", Ct));
        (link.GetProperty("mode").GetString(), link.GetProperty("pages").GetInt32()).ShouldBe(("Preview", 2));
        var file = await anonymous.GetByteArrayAsync(link.GetProperty("url").GetString(), Ct);
        Pdfs.PageCount(file).ShouldBe(2, "the cover and instructions only");
        Pdfs.Text(file).ShouldContain("Preview from Phronesis");

        (await anonymous.GetAsync($"{Store}/{slug}/papers/{Guid.NewGuid()}/preview-link", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_product_is_listed_only_when_every_paper_may_be_sold_and_the_bundle_holds_together()
    {
        var (manager, _) = await factory.SignInAsAsync(Roles.ContentManager);
        var maths = await SubjectAsync(manager, "Mathematics");
        var science = await SubjectAsync(manager, "Integrated Science");
        var published = await PaperAsync(manager, maths, "Maths paper 1");
        var unpublished = await PaperAsync(manager, maths, "Maths paper 2", publish: false);
        var licensed = await PaperAsync(
            manager, maths, "Maths paper 3 (Moran)", licence: new { type = "ThirdPartyLicence", rightsHolder = "Moran Publishers", reference = "Letter of 3 Dec 2026" });
        var other = await PaperAsync(manager, science, "Science paper 1");

        var bundle = await CreateAsync(manager, $"Maths set {Guid.NewGuid():N}", "SubjectBundle", [published, unpublished, licensed], 300);
        var id = bundle.GetProperty("id").GetGuid();
        var refused = await manager.PostAsync($"{Admin}/{id}/list", null, Ct);
        refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var problems = (await Body(refused)).GetProperty("errors").GetProperty("paperIds").EnumerateArray().Select(e => e.GetString()!).ToList();
        problems.ShouldContain(p => p.Contains("Maths paper 2") && p.Contains("isn't published"), string.Join(" | ", problems));
        problems.ShouldContain(p => p.Contains("Maths paper 3") && p.Contains("written licence"));

        var view = await Body(await manager.GetAsync($"{Admin}/{id}", Ct));
        view.GetProperty("papers").EnumerateArray().Select(p => p.GetProperty("sellable").GetBoolean()).ShouldBe([true, false, false]);

        using var evidence = Pdfs.Form(Pdfs.Sample(1), "moran-licence.pdf");
        (await manager.PostAsync($"{Resources}/{licensed}/rights-evidence", evidence, Ct)).EnsureSuccessStatusCode();
        var mixed = new { title = "Maths set", kind = "SubjectBundle", paperIds = new[] { published, licensed, other }, price = 300 };
        (await manager.PutAsJsonAsync($"{Admin}/{id}", mixed, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK, "a draft may be saved while incomplete");
        var notTogether = await Body(await manager.PostAsync($"{Admin}/{id}/list", null, Ct));
        notTogether.GetProperty("errors").GetProperty("paperIds")[0].GetString().ShouldBe("A subject bundle's papers share a subject.");

        var fixedUp = new { title = "Maths set", kind = "SubjectBundle", paperIds = new[] { published, licensed }, price = 300 };
        await manager.PutAsJsonAsync($"{Admin}/{id}", fixedUp, Ct);
        (await manager.PostAsync($"{Admin}/{id}/list", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        var breaking = new { title = "Maths set", kind = "SubjectBundle", paperIds = new[] { published, unpublished }, price = 300 };
        (await manager.PutAsJsonAsync($"{Admin}/{id}", breaking, Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest, "a product on sale stays sellable");
    }

    [Fact]
    public async Task Unlisted_products_open_by_link_only_and_retired_ones_not_at_all()
    {
        var (manager, _) = await factory.SignInAsAsync(Roles.ContentManager);
        var maths = await SubjectAsync(manager, "Mathematics");
        var paper = await PaperAsync(manager, maths, "Opener paper");
        var product = await CreateAsync(manager, $"Opener {Guid.NewGuid():N}", "Paper", [paper], 80);
        var id = product.GetProperty("id").GetGuid();
        var slug = product.GetProperty("slug").GetString()!;
        await manager.PostAsync($"{Admin}/{id}/list", null, Ct);
        var anonymous = factory.CreateClient();

        (await manager.PostAsync($"{Admin}/{id}/unlist", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await anonymous.GetAsync($"{Store}/{slug}", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        var catalogue = await Body(await anonymous.GetAsync($"{Store}?size=100", Ct));
        catalogue.GetProperty("data").EnumerateArray().ShouldNotContain(p => p.GetProperty("slug").GetString() == slug);

        (await manager.PostAsync($"{Admin}/{id}/retire", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await anonymous.GetAsync($"{Store}/{slug}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await Code(await manager.PostAsync($"{Admin}/{id}/list", null, Ct))).ShouldBe("commerce.product_retired");
        (await Body(await manager.GetAsync($"{Admin}?status=Retired&search={slug}", Ct))).EnumerateArray().Single().GetProperty("id").GetGuid().ShouldBe(id);
    }

    [Fact]
    public async Task Products_sell_past_papers_and_exams_only_under_an_unused_address()
    {
        var (manager, _) = await factory.SignInAsAsync(Roles.ContentManager);
        var maths = await SubjectAsync(manager, "Mathematics");
        var notes = (await Body(await manager.PostAsJsonAsync(Resources, new { type = "Notes", title = "Fractions notes" }, Ct))).GetProperty("id").GetGuid();
        var refused = await manager.PostAsJsonAsync(Admin, new { title = "Notes", kind = "Paper", paperIds = new[] { notes }, price = 50 }, Ct);
        refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        var paper = await PaperAsync(manager, maths, "Mock paper", publish: false);
        var slug = $"mock-{Guid.NewGuid():N}";
        await CreateAsync(manager, "Mock", "Paper", [paper], extra: new { slug });
        (await Code(await manager.PostAsJsonAsync(Admin, new { slug, title = "Mock again", kind = "Paper", paperIds = new[] { paper }, price = 50 }, Ct)))
            .ShouldBe("commerce.slug_taken");

        var choices = await Body(await manager.GetAsync("/api/v1/admin/store/papers?search=Mock paper", Ct));
        var choice = choices.EnumerateArray().First(p => p.GetProperty("id").GetGuid() == paper);
        (choice.GetProperty("sellable").GetBoolean(), choice.GetProperty("problems")[0].GetString()).ShouldBe((false, "It isn't published. Papers pass content review before they are sold."));
    }

    [Fact]
    public async Task Buyers_search_filter_and_sort_the_catalogue_with_counts_for_each_filter()
    {
        var (manager, _) = await factory.SignInAsAsync(Roles.ContentManager);
        var subject = await SubjectAsync(manager, "Kiswahili");
        var mock = await PaperAsync(manager, subject, "Kiswahili mock 2025", kind: "Mock", year: 2025, term: 1);
        var endOfTerm = await PaperAsync(manager, subject, "Kiswahili end of term 2026");
        var tag = Guid.NewGuid().ToString("N")[..8];
        var b = await CreateAsync(manager, $"Kiswahili Mock {tag}", "Paper", [mock], 60);
        var a = await CreateAsync(manager, $"Kiswahili Insha {tag}", "Paper", [endOfTerm], 90);
        await manager.PostAsync($"{Admin}/{b.GetProperty("id").GetGuid()}/list", null, Ct);
        await manager.PostAsync($"{Admin}/{a.GetProperty("id").GetGuid()}/list", null, Ct);
        var (slugA, slugB) = (a.GetProperty("slug").GetString()!, b.GetProperty("slug").GetString()!);
        var anonymous = factory.CreateClient();

        async Task<List<string>> Slugs(string query) =>
            (await Body(await anonymous.GetAsync($"{Store}?subject={subject}&{query}", Ct))).GetProperty("data").EnumerateArray()
                .Select(p => p.GetProperty("slug").GetString()!).ToList();

        (await Slugs("")).ShouldBe([slugA, slugB], "recommended: newest first when nothing is featured");
        (await Slugs("examKind=Mock")).ShouldBe([slugB]);
        (await Slugs("year=2026&term=2&grade=8")).ShouldBe([slugA]);
        (await Slugs("q=insha")).ShouldBe([slugA]);
        (await Slugs("year=2024")).ShouldBeEmpty();

        var facets = await Body(await anonymous.GetAsync($"/api/v1/store/facets?subject={subject}&year=2026", Ct));
        facets.GetProperty("years").EnumerateArray().Select(y => (y.GetProperty("value").GetInt32(), y.GetProperty("count").GetInt32()))
            .ShouldBe([(2026, 1), (2025, 1)], "a filter's own values ignore that filter");
        facets.GetProperty("examKinds").EnumerateArray().Single().GetProperty("value").GetString().ShouldBe("EndOfTerm");
        // Other tests list papers too: only this subject's entry is checked.
        var kiswahili = facets.GetProperty("subjects").EnumerateArray().Single(s => s.GetProperty("code").GetString() == subject);
        (kiswahili.GetProperty("name").GetString(), kiswahili.GetProperty("count").GetInt32()).ShouldBe(("Kiswahili", 1));

        var (learner, _) = await factory.SignInAsAsync(Roles.Learner);
        foreach (var viewer in new[] { anonymous, anonymous, learner })
        {
            (await viewer.GetAsync($"{Store}/{slugB}/papers/{mock}/preview-link", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        (await Slugs("sort=Popular")).ShouldBe([slugB, slugA]);
        (await Slugs("sort=Newest")).ShouldBe([slugA, slugB]);

        var sitemap = (await Body(await anonymous.GetAsync("/api/v1/store/sitemap", Ct))).EnumerateArray().Select(e => e.GetProperty("slug").GetString()).ToList();
        sitemap.ShouldContain(slugA);
        sitemap.ShouldContain(slugB);
    }
}
