using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Phronesis.Api.Tests.Identity;
using Phronesis.Api.Tests.Infrastructure;
using Phronesis.Application.Authorization;
using Phronesis.Application.Features;
using Phronesis.Infrastructure.Persistence;
using Phronesis.Infrastructure.Persistence.Auditing;
using Phronesis.Infrastructure.Persistence.Seeding;

namespace Phronesis.Api.Tests.Content;

/// <summary>Exam papers (P5.7): exam details, a linked marking scheme that stays restricted, and the rights record.</summary>
[Collection(nameof(SharedDatabase))]
public sealed class ExamPaperTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
{
    private const string Staff = "/api/v1/admin/resources";
    private const string Review = "/api/v1/admin/content-review";
    private const string Library = "/api/v1/library/resources";

    private static readonly string[] AllChecks = ["CurriculumFit", "Accuracy", "Language", "Rights", "Safeguarding"];

    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52];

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

    private static async Task<string> Code(HttpResponseMessage response) => (await Body(response)).GetProperty("code").GetString()!;

    private static async Task<Guid> DraftAsync(HttpClient manager, string type, string title)
    {
        var id = (await Body(await manager.PostAsJsonAsync(Staff, new { type, title }, Ct))).GetProperty("id").GetGuid();
        await manager.PutAsJsonAsync($"{Staff}/{id}/classification", new { grades = new[] { 9 }, subjects = new[] { "mathematics" } }, Ct);
        await Pdfs.UploadAsync(manager, Staff, id, ct: Ct);
        return id;
    }

    [Fact]
    public async Task A_past_paper_needs_its_exam_details_before_review_and_learners_see_them()
    {
        var (manager, _) = await factory.SignInAsAsync(Roles.ContentManager);
        var id = await DraftAsync(manager, "PastPaper", "Mathematics Paper 1, 2024");
        var exam = $"{Staff}/{id}/exam";

        (await Code(await manager.PostAsJsonAsync($"{Staff}/{id}/submit", new { }, Ct))).ShouldBe("common.validation_failed");
        (await Code(await manager.PutAsJsonAsync(exam, new { kind = "PastPaper", year = 1800, durationMinutes = 150, totalMarks = 100 }, Ct))).ShouldBe("common.validation_failed");
        (await Code(await manager.PutAsJsonAsync(exam, new { kind = "CountyOrZonal", year = 2024, durationMinutes = 150, totalMarks = 100 }, Ct)))
            .ShouldBe("common.validation_failed", "county papers say which county set them");

        var set = await Body(await manager.PutAsJsonAsync(exam, new { kind = "CountyOrZonal", year = 2024, term = 2, paperNumber = 1, durationMinutes = 150, totalMarks = 100, source = "Nakuru County" }, Ct));
        var details = set.GetProperty("exam");
        (details.GetProperty("kind").GetString(), details.GetProperty("source").GetString(), details.GetProperty("totalMarks").GetInt32())
            .ShouldBe(("CountyOrZonal", "Nakuru County", 100));

        await manager.PostAsJsonAsync($"{Staff}/{id}/submit", new { }, Ct);
        var (reviewer, _) = await factory.SignInAsAsync(Roles.AcademicReviewer);
        await reviewer.PostAsync($"{Review}/{id}/start", null, Ct);
        await reviewer.PutAsJsonAsync($"{Review}/{id}/checks", new { checks = AllChecks }, Ct);
        (await reviewer.PostAsJsonAsync($"{Review}/{id}/approve", new { publish = true }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        var seen = await Body(await factory.CreateClient().GetAsync($"{Library}/{id}", Ct));
        seen.GetProperty("exam").GetProperty("year").GetInt32().ShouldBe(2024);
        seen.GetProperty("hasMarkingScheme").GetBoolean().ShouldBeFalse();

        var notes = await DraftAsync(manager, "Notes", "Not a paper");
        (await Code(await manager.PutAsJsonAsync($"{Staff}/{notes}/exam", new { kind = "PastPaper", year = 2024, durationMinutes = 150, totalMarks = 100 }, Ct)))
            .ShouldBe("common.validation_failed", "only past papers and exams have exam details");
    }

    [Fact]
    public async Task Marking_schemes_stay_staff_only_and_link_to_their_paper()
    {
        var (manager, _) = await factory.SignInAsAsync(Roles.ContentManager);
        var paper = await DraftAsync(manager, "PastPaper", "Biology Paper 2, 2023");
        var scheme = (await Body(await manager.PostAsJsonAsync(Staff, new { type = "MarkingScheme", title = "Biology Paper 2, 2023: marking scheme" }, Ct)));
        var schemeId = scheme.GetProperty("id").GetGuid();
        scheme.GetProperty("access").GetProperty("level").GetString().ShouldBe("StaffOnly");
        (await Code(await manager.PutAsJsonAsync($"{Staff}/{schemeId}/access", new { access = "Premium" }, Ct))).ShouldBe("common.validation_failed");

        // A notes resource turned into a marking scheme becomes staff only too.
        var turned = await DraftAsync(manager, "Notes", "Answers");
        (await Body(await manager.PutAsJsonAsync($"{Staff}/{turned}", new { type = "MarkingScheme", title = "Answers" }, Ct)))
            .GetProperty("access").GetProperty("level").GetString().ShouldBe("StaffOnly");

        var notes = await DraftAsync(manager, "Notes", "Revision notes");
        (await Code(await manager.PutAsJsonAsync($"{Staff}/{paper}/marking-scheme", new { markingSchemeId = notes }, Ct))).ShouldBe("common.validation_failed");
        var linked = await Body(await manager.PutAsJsonAsync($"{Staff}/{paper}/marking-scheme", new { markingSchemeId = schemeId }, Ct));
        linked.GetProperty("markingScheme").GetProperty("title").GetString().ShouldBe("Biology Paper 2, 2023: marking scheme");

        var unlinked = await Body(await manager.PutAsJsonAsync($"{Staff}/{paper}/marking-scheme", new { markingSchemeId = (Guid?)null }, Ct));
        unlinked.GetProperty("markingScheme").ValueKind.ShouldBe(JsonValueKind.Null);
    }

    [Fact]
    public async Task Rights_evidence_is_kept_privately_and_every_opening_is_audited()
    {
        var (manager, _) = await factory.SignInAsAsync(Roles.ContentManager);
        var id = await DraftAsync(manager, "PastPaper", "Chemistry Paper 1, 2022");
        (await manager.GetAsync($"{Staff}/{id}/rights-evidence", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        var file = new ByteArrayContent(Png);
        file.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        using var form = new MultipartFormDataContent { { file, "file", "permission-letter.png" } };
        var added = await Body(await manager.PostAsync($"{Staff}/{id}/rights-evidence", form, Ct));
        added.GetProperty("rightsEvidence").GetProperty("name").GetString().ShouldBe("permission-letter.png");

        var opened = await manager.GetAsync($"{Staff}/{id}/rights-evidence", Ct);
        opened.StatusCode.ShouldBe(HttpStatusCode.OK);
        opened.Headers.CacheControl!.NoStore.ShouldBeTrue();
        (await opened.Content.ReadAsByteArrayAsync(Ct)).ShouldBe(Png);

        await using var scope = factory.Services.CreateAsyncScope();
        (await scope.ServiceProvider.GetRequiredService<PhronesisDbContext>().Set<AuditEntry>()
            .CountAsync(e => e.TargetId == id.ToString() && e.Action == "content.rights_evidence_open", Ct)).ShouldBe(1);
    }
}
