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
using Phronesis.Infrastructure.Persistence.Seeding;

namespace Phronesis.Api.Tests.Content;

/// <summary>Teacher collaboration (P9.4): co-authors work on a lead author's draft, with attribution and a contribution history.</summary>
[Collection(nameof(SharedDatabase))]
public sealed class CollaborationTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
{
    private const string Mine = "/api/v1/me/resources";
    private const string Review = "/api/v1/admin/content-review";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SeedRunner>().RunAsync(Ct);
        await scope.ServiceProvider.GetRequiredService<PhronesisDbContext>().Database
            .ExecuteSqlAsync($"UPDATE admin.feature_flags SET enabled = true WHERE key IN ('contributions', 'library')", Ct);
        factory.Services.GetRequiredService<IFeatureFlags>().Invalidate();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static async Task<JsonElement> Body(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    private static async Task<string?> Code(HttpResponseMessage response) =>
        (await Body(response)).TryGetProperty("code", out var code) ? code.GetString() : null;

    private async Task<(HttpClient Client, User User)> ActiveTeacherAsync()
    {
        var (client, user) = await factory.SignInAsAsync(Roles.Teacher);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PhronesisDbContext>();
        var now = DateTimeOffset.UtcNow;
        var profile = TeacherProfile.Start(user.Id);
        profile.MarkVerified();
        profile.AcceptAgreement(1, now).IsSuccess.ShouldBeTrue();
        profile.RecordOnboardingFee(now);
        db.Add(profile);
        profile.ClearDomainEvents();
        await db.SaveChangesAsync(Ct);
        return (client, user);
    }

    private static async Task<Guid> DraftAsync(HttpClient author, string title) =>
        (await Body(await author.PostAsJsonAsync(Mine, new { type = "Notes", title }, Ct))).GetProperty("id").GetGuid();

    [Fact]
    public async Task A_co_author_edits_and_comments_but_only_the_lead_author_sends_it_for_review()
    {
        var (lead, _) = await ActiveTeacherAsync();
        var (helper, helperUser) = await ActiveTeacherAsync();
        var (outsider, _) = await ActiveTeacherAsync();
        var id = await DraftAsync(lead, "Fractions in the kitchen");

        // Invited by the address they sign in with, in any case.
        var added = await lead.PostAsJsonAsync($"{Mine}/{id}/co-authors", new { email = helperUser.Email.ToUpperInvariant() }, Ct);
        added.StatusCode.ShouldBe(HttpStatusCode.OK);
        var coAuthors = (await Body(added)).GetProperty("coAuthors");
        coAuthors.GetArrayLength().ShouldBe(1);
        coAuthors[0].GetProperty("id").GetGuid().ShouldBe(helperUser.Id);
        (await Code(await lead.PostAsJsonAsync($"{Mine}/{id}/co-authors", new { email = helperUser.Email }, Ct))).ShouldBe("content.already_co_author");

        await factory.DispatchOutboxAsync();
        factory.Emails.To(helperUser.Email).Select(m => m.Subject).ShouldContain("You're a co-author of Fractions in the kitchen");

        // The co-author finds it in their list and works on it.
        var list = await Body(await helper.GetAsync(Mine, Ct));
        list.GetProperty("data").EnumerateArray().Select(r => r.GetProperty("id").GetGuid()).ShouldContain(id);
        (await helper.PutAsJsonAsync($"{Mine}/{id}", new { type = "Notes", title = "Fractions in the kitchen, with recipes" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await helper.PutAsJsonAsync($"{Mine}/{id}/classification", new { grades = new[] { 7 }, subjects = new[] { "mathematics" } }, Ct))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        await Pdfs.UploadAsync(helper, Mine, id, ct: Ct);
        (await helper.PostAsJsonAsync($"{Mine}/{id}/comments", new { body = "Added the recipe cards." }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        // Only the lead author sends it for review, withdraws it, or invites others.
        (await Code(await helper.PostAsJsonAsync($"{Mine}/{id}/submit", new { }, Ct))).ShouldBe("content.not_author");
        (await Code(await helper.PostAsync($"{Mine}/{id}/archive", null, Ct))).ShouldBe("content.not_lead");
        (await Code(await helper.PostAsJsonAsync($"{Mine}/{id}/co-authors", new { email = "someone@example.com" }, Ct))).ShouldBe("content.not_lead");

        // Other teachers still can't see it.
        (await outsider.GetAsync($"{Mine}/{id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await outsider.GetAsync($"{Mine}/{id}/contributions", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        (await lead.PostAsJsonAsync($"{Mine}/{id}/submit", new { }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        var history = await Body(await lead.GetAsync($"{Mine}/{id}/contributions", Ct));
        var helped = history.EnumerateArray().Where(c => c.GetProperty("person").GetProperty("id").GetGuid() == helperUser.Id)
            .Select(c => c.GetProperty("action").GetString()).ToList();
        helped.ShouldContain("content.resource_update");
        helped.ShouldContain("content.resource_classify");
        helped.ShouldContain("content.comment");
        history.EnumerateArray().Select(c => c.GetProperty("action").GetString()).ShouldContain("content.resource_submit");
        history[0].GetProperty("action").GetString().ShouldBe("content.resource_submit");
    }

    [Fact]
    public async Task Only_active_teachers_can_co_author_and_a_co_author_who_leaves_keeps_their_credit()
    {
        var (lead, _) = await ActiveTeacherAsync();
        var (helper, helperUser) = await ActiveTeacherAsync();
        var (_, learner) = await factory.SignInAsAsync(Roles.Learner);
        var id = await DraftAsync(lead, "Water cycle notes");

        // Same answer for a learner and an unknown address, so the form doesn't reveal accounts.
        (await Code(await lead.PostAsJsonAsync($"{Mine}/{id}/co-authors", new { email = learner.Email }, Ct))).ShouldBe("content.not_a_teacher");
        (await Code(await lead.PostAsJsonAsync($"{Mine}/{id}/co-authors", new { email = "nobody-here@example.com" }, Ct))).ShouldBe("content.not_a_teacher");
        (await lead.PostAsJsonAsync($"{Mine}/{id}/co-authors", new { email = "not an email" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        (await lead.PostAsJsonAsync($"{Mine}/{id}/co-authors", new { email = helperUser.Email }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await helper.PutAsJsonAsync($"{Mine}/{id}", new { type = "Notes", title = "Water cycle notes and diagrams" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        // A co-author may only remove themselves.
        (await helper.DeleteAsync($"{Mine}/{id}/co-authors/{helperUser.Id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await helper.GetAsync($"{Mine}/{id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await helper.PutAsJsonAsync($"{Mine}/{id}", new { type = "Notes", title = "Sneaky edit" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        var detail = await Body(await lead.GetAsync($"{Mine}/{id}", Ct));
        detail.GetProperty("coAuthors").GetArrayLength().ShouldBe(0);
        detail.GetProperty("title").GetString().ShouldBe("Water cycle notes and diagrams");
        var history = await Body(await lead.GetAsync($"{Mine}/{id}/contributions", Ct));
        history.EnumerateArray().ShouldContain(c => c.GetProperty("person").GetProperty("id").GetGuid() == helperUser.Id
            && c.GetProperty("action").GetString() == "content.resource_update");
    }

    [Fact]
    public async Task Co_authors_hear_review_decisions_and_are_credited_in_the_library()
    {
        var (lead, _) = await ActiveTeacherAsync();
        var (_, helperUser) = await ActiveTeacherAsync();
        var (reviewer, _) = await factory.SignInAsAsync(Roles.AcademicReviewer);
        var (manager, _) = await factory.SignInAsAsync(Roles.ContentManager);
        var id = await DraftAsync(lead, "Kiswahili methali");
        (await lead.PostAsJsonAsync($"{Mine}/{id}/co-authors", new { email = helperUser.Email }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await lead.PutAsJsonAsync($"{Mine}/{id}/classification", new { grades = new[] { 7 }, subjects = new[] { "mathematics" } }, Ct);
        await Pdfs.UploadAsync(lead, Mine, id, ct: Ct);
        (await lead.PostAsJsonAsync($"{Mine}/{id}/submit", new { }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        await reviewer.PostAsync($"{Review}/{id}/start", null, Ct);
        await reviewer.PutAsJsonAsync($"{Review}/{id}/checks", new { checks = new[] { "CurriculumFit", "Accuracy", "Language", "Rights", "Safeguarding" } }, Ct);
        (await reviewer.PostAsJsonAsync($"{Review}/{id}/approve", new { }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await manager.PostAsJsonAsync($"/api/v1/admin/resources/{id}/publish", new { }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        await factory.DispatchOutboxAsync();
        var subjects = factory.Emails.To(helperUser.Email).Select(m => m.Subject).ToList();
        subjects.ShouldContain(s => s.Contains("Kiswahili methali") && s.StartsWith("Approved", StringComparison.Ordinal));
        subjects.ShouldContain("Published: Kiswahili methali");

        var library = await Body(await manager.GetAsync($"/api/v1/library/resources/{id}", Ct));
        library.GetProperty("coAuthors").EnumerateArray().Select(a => a.GetProperty("id").GetGuid()).ShouldBe([helperUser.Id]);
    }
}
