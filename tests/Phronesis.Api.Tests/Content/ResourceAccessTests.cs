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

/// <summary>Access rules (P5.3, D-026): free samples, premium with previews, staff only, and the library view of published resources.</summary>
[Collection(nameof(SharedDatabase))]
public sealed class ResourceAccessTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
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
        await SetLibrary(true);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task SetLibrary(bool enabled)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<PhronesisDbContext>().Database
            .ExecuteSqlAsync($"UPDATE admin.feature_flags SET enabled = {enabled} WHERE key = 'library'", Ct);
        factory.Services.GetRequiredService<IFeatureFlags>().Invalidate();
    }

    private static async Task<JsonElement> Body(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    private static async Task<string> Code(HttpResponseMessage response) => (await Body(response)).GetProperty("code").GetString()!;

    private static JsonElement Access(JsonElement library) => library.GetProperty("access");

    /// <summary>A sub-strand in a fresh subject offered in Grade 7.</summary>
    private static async Task<(string Subject, Guid Topic)> TopicAsync(HttpClient manager)
    {
        var code = $"acc_{Guid.NewGuid():N}"[..20];
        await manager.PostAsJsonAsync($"{Curriculum}/subjects", new { code, name = "Access Science" }, Ct);
        await manager.PutAsJsonAsync($"{Curriculum}/grades/7/subjects/{code}", new { offered = true }, Ct);
        var outline = await Body(await manager.PostAsJsonAsync($"{Curriculum}/grades/7/subjects/{code}/strands", new { number = "1.0", name = "Matter" }, Ct));
        var strand = outline.GetProperty("strands")[0].GetProperty("id").GetGuid();
        outline = await Body(await manager.PostAsJsonAsync($"{Curriculum}/strands/{strand}/sub-strands", new { number = "1.1", name = "States of Matter" }, Ct));
        return (code, outline.GetProperty("strands")[0].GetProperty("subStrands")[0].GetProperty("id").GetGuid());
    }

    /// <summary>A resource written by a content manager, reviewed by someone else and published.</summary>
    private async Task<(Guid Id, HttpClient Manager, HttpClient Reviewer)> PublishedAsync(string type = "Notes", string? subject = null, Guid? topic = null)
    {
        var (manager, _) = await factory.SignInAsAsync(Roles.ContentManager);
        var (reviewer, _) = await factory.SignInAsAsync(Roles.AcademicReviewer);
        var id = (await Body(await manager.PostAsJsonAsync(Staff, new { type, title = $"States of matter {Guid.NewGuid():N}" }, Ct))).GetProperty("id").GetGuid();
        await manager.PutAsJsonAsync($"{Staff}/{id}/classification", new
        {
            grades = new[] { 7 },
            subjects = new[] { subject ?? "mathematics" },
            topics = topic is { } t ? new[] { t } : Array.Empty<Guid>(),
        }, Ct);
        (await Pdfs.UploadAsync(manager, Staff, id, ct: Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await Pdfs.ExamAsync(manager, Staff, id, type, Ct);
        await manager.PostAsJsonAsync($"{Staff}/{id}/submit", new { }, Ct);
        await reviewer.PostAsync($"{Review}/{id}/start", null, Ct);
        await reviewer.PutAsJsonAsync($"{Review}/{id}/checks", new { checks = AllChecks }, Ct);
        await reviewer.PostAsJsonAsync($"{Review}/{id}/approve", new { }, Ct);
        (await manager.PostAsJsonAsync($"{Staff}/{id}/publish", new { }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        return (id, manager, reviewer);
    }

    [Fact]
    public async Task Premium_notes_show_their_preview_to_everyone_and_open_in_full_for_staff_and_the_author()
    {
        var (id, manager, reviewer) = await PublishedAsync();
        var (learner, _) = await factory.SignInAsAsync(Roles.Learner);

        var anonymous = await factory.CreateClient().GetAsync($"{Library}/{id}", Ct);
        anonymous.Headers.CacheControl!.NoStore.ShouldBeTrue();
        var seen = Access(await Body(anonymous));
        seen.GetProperty("level").GetString().ShouldBe("Premium");
        seen.GetProperty("mode").GetString().ShouldBe("Preview");
        seen.GetProperty("reason").GetString().ShouldBe("SignInRequired");
        seen.GetProperty("previewPages").GetInt32().ShouldBe(2, "notes preview their first pages by default (D-026)");

        var asLearner = Access(await Body(await learner.GetAsync($"{Library}/{id}", Ct)));
        (asLearner.GetProperty("mode").GetString(), asLearner.GetProperty("reason").GetString()).ShouldBe(("Preview", "NotEntitled"));

        Access(await Body(await manager.GetAsync($"{Library}/{id}", Ct))).GetProperty("mode").GetString().ShouldBe("Full");
        Access(await Body(await reviewer.GetAsync($"{Library}/{id}", Ct))).GetProperty("reason").GetString().ShouldBe("Staff");
    }

    [Fact]
    public async Task Premium_without_a_preview_is_locked_and_staff_only_is_hidden_from_learners()
    {
        var (id, manager, _) = await PublishedAsync(type: "PastPaper");
        var (learner, _) = await factory.SignInAsAsync(Roles.Learner);

        Access(await Body(await learner.GetAsync($"{Library}/{id}", Ct))).GetProperty("mode").GetString().ShouldBe("Locked");

        var withPreview = await Body(await manager.PutAsJsonAsync($"{Staff}/{id}/access", new { access = "Premium", previewPages = 1 }, Ct));
        withPreview.GetProperty("access").GetProperty("previewPages").GetInt32().ShouldBe(1);
        Access(await Body(await learner.GetAsync($"{Library}/{id}", Ct))).GetProperty("mode").GetString().ShouldBe("Preview");
        (await Code(await manager.PutAsJsonAsync($"{Staff}/{id}/access", new { access = "Premium", previewPages = 99 }, Ct))).ShouldBe("common.validation_failed");

        await manager.PutAsJsonAsync($"{Staff}/{id}/access", new { access = "StaffOnly", previewPages = 1 }, Ct);
        (await learner.GetAsync($"{Library}/{id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await factory.CreateClient().GetAsync($"{Library}/{id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        var staffView = Access(await Body(await manager.GetAsync($"{Library}/{id}", Ct)));
        (staffView.GetProperty("level").GetString(), staffView.GetProperty("mode").GetString()).ShouldBe(("StaffOnly", "Full"));
    }

    [Fact]
    public async Task Each_sub_strand_has_one_free_sample_which_opens_for_everyone()
    {
        var (manager, _) = await factory.SignInAsAsync(Roles.ContentManager);
        var (subject, topic) = await TopicAsync(manager);
        var (unplaced, _, _) = await PublishedAsync();
        (await Code(await manager.PutAsJsonAsync($"{Staff}/{unplaced}/access", new { access = "Free" }, Ct))).ShouldBe("common.validation_failed");

        var (sample, _, _) = await PublishedAsync(subject: subject, topic: topic);
        var free = await Body(await manager.PutAsJsonAsync($"{Staff}/{sample}/access", new { access = "Free", previewPages = 2 }, Ct));
        free.GetProperty("access").GetProperty("level").GetString().ShouldBe("Free");
        free.GetProperty("access").GetProperty("previewPages").ValueKind.ShouldBe(JsonValueKind.Null, "free resources open in full; no preview");

        var seen = Access(await Body(await factory.CreateClient().GetAsync($"{Library}/{sample}", Ct)));
        (seen.GetProperty("mode").GetString(), seen.GetProperty("reason").GetString()).ShouldBe(("Full", "Free"));

        var (second, _, _) = await PublishedAsync(subject: subject, topic: topic);
        var taken = await manager.PutAsJsonAsync($"{Staff}/{second}/access", new { access = "Free" }, Ct);
        taken.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await Body(taken)).GetProperty("title").GetString()!.ShouldContain("1.1 States of Matter");

        // Once the first stops being free, the second can be the sample.
        await manager.PutAsJsonAsync($"{Staff}/{sample}/access", new { access = "Premium" }, Ct);
        (await manager.PutAsJsonAsync($"{Staff}/{second}/access", new { access = "Free" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Learners_see_only_the_published_version_and_nothing_unpublished_or_withdrawn()
    {
        var (id, manager, _) = await PublishedAsync();
        var title = (await Body(await factory.CreateClient().GetAsync($"{Library}/{id}", Ct))).GetProperty("title").GetString();

        await manager.PostAsync($"{Staff}/{id}/versions", null, Ct);
        await manager.PutAsJsonAsync($"{Staff}/{id}", new { type = "Notes", title = "Second edition, not yet reviewed" }, Ct);
        var live = await Body(await factory.CreateClient().GetAsync($"{Library}/{id}", Ct));
        live.GetProperty("title").GetString().ShouldBe(title);
        live.GetProperty("version").GetInt32().ShouldBe(1);

        var draft = (await Body(await manager.PostAsJsonAsync(Staff, new { type = "Notes", title = "Never published" }, Ct))).GetProperty("id").GetGuid();
        (await factory.CreateClient().GetAsync($"{Library}/{draft}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        await manager.PostAsync($"{Staff}/{id}/archive", null, Ct);
        (await factory.CreateClient().GetAsync($"{Library}/{id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task The_library_stays_hidden_until_it_is_released()
    {
        var (id, _, _) = await PublishedAsync();
        await SetLibrary(false);
        try
        {
            (await factory.CreateClient().GetAsync($"{Library}/{id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        }
        finally
        {
            await SetLibrary(true);
        }
    }
}
