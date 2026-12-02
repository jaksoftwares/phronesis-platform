using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Phronesis.Api.Tests.Identity;
using Phronesis.Api.Tests.Infrastructure;
using Phronesis.Application.Authorization;
using Phronesis.Application.Content;
using Phronesis.Application.Features;
using Phronesis.Domain.Content;
using Phronesis.Infrastructure.Persistence;
using Phronesis.Infrastructure.Persistence.Seeding;

namespace Phronesis.Api.Tests.Content;

/// <summary>Documents (P5.4): PDF uploads, signed 5-minute links, watermarked copies, previews, downloads and the access log.</summary>
[Collection(nameof(SharedDatabase))]
public sealed class ResourceFileTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
{
    private const string Staff = "/api/v1/admin/resources";
    private const string Review = "/api/v1/admin/content-review";
    private const string Library = "/api/v1/library/resources";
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

    private static async Task<string> Code(HttpResponseMessage response) => (await Body(response)).GetProperty("code").GetString()!;

    private static bool Says(byte[] pdf, string text) => Pdfs.Text(pdf).Contains(text, StringComparison.Ordinal);

    private async Task<(HttpClient Manager, Guid Id)> DraftAsync(string type = "Notes", int pages = 5, object? classification = null)
    {
        var (manager, _) = await factory.SignInAsAsync(Roles.ContentManager);
        var id = (await Body(await manager.PostAsJsonAsync(Staff, new { type, title = $"Forces {Guid.NewGuid():N}" }, Ct))).GetProperty("id").GetGuid();
        (await manager.PutAsJsonAsync($"{Staff}/{id}/classification", classification ?? new { grades = new[] { 7 }, subjects = new[] { "mathematics" } }, Ct))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        (await Pdfs.UploadAsync(manager, Staff, id, pages, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await Pdfs.ExamAsync(manager, Staff, id, type, Ct);
        return (manager, id);
    }

    private async Task<(HttpClient Manager, Guid Id)> PublishedAsync(string type = "Notes", int pages = 5, object? classification = null)
    {
        var (manager, id) = await DraftAsync(type, pages, classification);
        var (reviewer, _) = await factory.SignInAsAsync(Roles.AcademicReviewer);
        await manager.PostAsJsonAsync($"{Staff}/{id}/submit", new { }, Ct);
        await reviewer.PostAsync($"{Review}/{id}/start", null, Ct);
        await reviewer.PutAsJsonAsync($"{Review}/{id}/checks", new { checks = AllChecks }, Ct);
        await reviewer.PostAsJsonAsync($"{Review}/{id}/approve", new { }, Ct);
        (await manager.PostAsJsonAsync($"{Staff}/{id}/publish", new { }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        return (manager, id);
    }

    private static async Task<(HttpResponseMessage Response, byte[] Pdf)> OpenAsync(HttpClient client, JsonElement link)
    {
        var response = await client.GetAsync(link.GetProperty("url").GetString(), Ct);
        return (response, await response.Content.ReadAsByteArrayAsync(Ct));
    }

    [Fact]
    public async Task Only_readable_pdfs_are_accepted_and_a_document_is_needed_before_review()
    {
        var (manager, _) = await factory.SignInAsAsync(Roles.ContentManager);
        var id = (await Body(await manager.PostAsJsonAsync(Staff, new { type = "Notes", title = "Needs a file" }, Ct))).GetProperty("id").GetGuid();
        await manager.PutAsJsonAsync($"{Staff}/{id}/classification", new { grades = new[] { 7 }, subjects = new[] { "mathematics" } }, Ct);
        (await Code(await manager.PostAsJsonAsync($"{Staff}/{id}/submit", new { }, Ct))).ShouldBe("common.validation_failed");

        using (var word = Pdfs.Form("not a pdf"u8.ToArray(), "notes.docx"))
        {
            (await Code(await manager.PostAsync($"{Staff}/{id}/file", word, Ct))).ShouldBe("files.type_not_allowed");
        }

        using (var broken = Pdfs.Form("%PDF-1.7 this is not really a PDF"u8.ToArray()))
        {
            (await Code(await manager.PostAsync($"{Staff}/{id}/file", broken, Ct))).ShouldBe("content.pdf_unreadable");
        }

        var uploaded = await Body(await Pdfs.UploadAsync(manager, Staff, id, 4, Ct));
        var file = uploaded.GetProperty("versions")[0].GetProperty("file");
        (file.GetProperty("name").GetString(), file.GetProperty("pages").GetInt32()).ShouldBe(("notes.pdf", 4));
        (await manager.PostAsJsonAsync($"{Staff}/{id}/submit", new { }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Staff_open_a_whole_watermarked_copy_through_a_short_lived_link_and_each_opening_is_logged()
    {
        var (manager, id) = await DraftAsync(pages: 5);

        var link = await Body(await manager.GetAsync($"{Staff}/{id}/file-link", Ct));
        link.GetProperty("mode").GetString().ShouldBe("View");
        (link.GetProperty("expiresAt").GetDateTimeOffset() - DateTimeOffset.UtcNow).ShouldBeLessThanOrEqualTo(TimeSpan.FromMinutes(5));

        var anonymous = factory.CreateClient();
        var (response, pdf) = await OpenAsync(anonymous, link);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, "the link is the permission");
        response.Content.Headers.ContentType!.MediaType.ShouldBe("application/pdf");
        response.Headers.CacheControl!.NoStore.ShouldBeTrue();
        response.Content.Headers.ContentDisposition.ShouldBeNull("view-only documents are shown, not downloaded");
        Pdfs.PageCount(pdf).ShouldBe(5);
        Says(pdf, "Licensed to").ShouldBeTrue();

        await using var scope = factory.Services.CreateAsyncScope();
        var log = await scope.ServiceProvider.GetRequiredService<PhronesisDbContext>().Set<ResourceFileAccess>()
            .Where(a => a.ResourceId == id).ToListAsync(Ct);
        log.ShouldHaveSingleItem().Mode.ShouldBe(FileAccessMode.View);
        log[0].UserId.ShouldNotBeNull();
    }

    [Fact]
    public async Task Links_cannot_be_altered_or_used_after_they_expire()
    {
        var (manager, id) = await DraftAsync();
        var url = (await Body(await manager.GetAsync($"{Staff}/{id}/file-link", Ct))).GetProperty("url").GetString()!;

        var anonymous = factory.CreateClient();
        (await Code(await anonymous.GetAsync(url[..^2] + (url[^2] == 'A' ? "BB" : "AA"), Ct))).ShouldBe("content.link_expired");
        (await Code(await anonymous.GetAsync("/api/v1/files/resources/not-a-link", Ct))).ShouldBe("content.link_expired");

        var signer = factory.Services.GetRequiredService<IFileLinkSigner>();
        var now = factory.Services.GetRequiredService<Phronesis.Application.Abstractions.IClock>().UtcNow;
        var old = signer.Sign(new FileTicket(id, 1, null, FileAccessMode.View, null, now.AddSeconds(-1)));
        (await anonymous.GetAsync(FileLinks.Route + old, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Learners_without_premium_get_the_preview_pages_and_locked_documents_stay_closed()
    {
        var (_, notes) = await PublishedAsync(pages: 5);
        var (learner, _) = await factory.SignInAsAsync(Roles.Learner);

        var link = await Body(await learner.GetAsync($"{Library}/{notes}/file-link", Ct));
        (link.GetProperty("mode").GetString(), link.GetProperty("pages").GetInt32()).ShouldBe(("Preview", 2));
        var (_, pdf) = await OpenAsync(learner, link);
        Pdfs.PageCount(pdf).ShouldBe(2, "only the preview pages are ever sent");
        Says(pdf, "Preview from Phronesis").ShouldBeTrue();

        var (_, paper) = await PublishedAsync(type: "PastPaper");
        var locked = await learner.GetAsync($"{Library}/{paper}/file-link", Ct);
        locked.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await Code(locked)).ShouldBe("content.locked");
    }

    [Fact]
    public async Task Free_worksheets_download_in_full_for_everyone()
    {
        var (manager, _) = await factory.SignInAsAsync(Roles.ContentManager);
        var code = $"fil_{Guid.NewGuid():N}"[..20];
        await manager.PostAsJsonAsync($"{Curriculum}/subjects", new { code, name = "File Science" }, Ct);
        await manager.PutAsJsonAsync($"{Curriculum}/grades/7/subjects/{code}", new { offered = true }, Ct);
        var outline = await Body(await manager.PostAsJsonAsync($"{Curriculum}/grades/7/subjects/{code}/strands", new { number = "1.0", name = "Forces" }, Ct));
        outline = await Body(await manager.PostAsJsonAsync($"{Curriculum}/strands/{outline.GetProperty("strands")[0].GetProperty("id").GetGuid()}/sub-strands", new { number = "1.1", name = "Friction" }, Ct));
        var topic = outline.GetProperty("strands")[0].GetProperty("subStrands")[0].GetProperty("id").GetGuid();

        var (_, id) = await PublishedAsync(type: "Exercise", pages: 3, classification: new { grades = new[] { 7 }, subjects = new[] { code }, topics = new[] { topic } });
        (await manager.PutAsJsonAsync($"{Staff}/{id}/access", new { access = "Free" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        var anonymous = factory.CreateClient();
        var link = await Body(await anonymous.GetAsync($"{Library}/{id}/file-link", Ct));
        link.GetProperty("mode").GetString().ShouldBe("Download");
        var (response, pdf) = await OpenAsync(anonymous, link);
        response.Content.Headers.ContentDisposition!.DispositionType.ShouldBe("attachment");
        Pdfs.PageCount(pdf).ShouldBe(3);
    }
}
