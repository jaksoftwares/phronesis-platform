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

/// <summary>Publishing events (P5.6): the author hears about review decisions and publication, after commit, through the outbox.</summary>
[Collection(nameof(SharedDatabase))]
public sealed class ResourceNotificationTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
{
    private const string Mine = "/api/v1/me/resources";
    private const string Staff = "/api/v1/admin/resources";
    private const string Review = "/api/v1/admin/content-review";

    private static readonly string[] AllChecks = ["CurriculumFit", "Accuracy", "Language", "Rights", "Safeguarding"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SeedRunner>().RunAsync(Ct);
        await scope.ServiceProvider.GetRequiredService<PhronesisDbContext>().Database
            .ExecuteSqlAsync($"UPDATE admin.feature_flags SET enabled = true WHERE key = 'contributions'", Ct);
        factory.Services.GetRequiredService<IFeatureFlags>().Invalidate();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static async Task<JsonElement> Body(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    private async Task<IReadOnlyList<string>> SubjectsTo(string email)
    {
        await factory.DispatchOutboxAsync();
        return factory.Emails.To(email).Select(m => m.Subject).ToList();
    }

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

    private static async Task<Guid> SubmittedAsync(HttpClient author, string root, string title)
    {
        var id = (await Body(await author.PostAsJsonAsync(root, new { type = "Notes", title }, Ct))).GetProperty("id").GetGuid();
        await author.PutAsJsonAsync($"{root}/{id}/classification", new { grades = new[] { 7 }, subjects = new[] { "mathematics" } }, Ct);
        await Pdfs.UploadAsync(author, root, id, ct: Ct);
        (await author.PostAsJsonAsync($"{root}/{id}/submit", new { }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        return id;
    }

    private static async Task ReviewAsync(HttpClient reviewer, Guid id)
    {
        await reviewer.PostAsync($"{Review}/{id}/start", null, Ct);
        await reviewer.PutAsJsonAsync($"{Review}/{id}/checks", new { checks = AllChecks }, Ct);
    }

    [Fact]
    public async Task The_teacher_hears_about_changes_requested_approval_and_publication()
    {
        var (teacher, user) = await ActiveTeacherAsync();
        var (reviewer, _) = await factory.SignInAsAsync(Roles.AcademicReviewer);
        var id = await SubmittedAsync(teacher, Mine, "Ratios and rates");

        await reviewer.PostAsync($"{Review}/{id}/start", null, Ct);
        await reviewer.PostAsJsonAsync($"{Review}/{id}/request-changes", new { message = "Add a worked example on unit rates." }, Ct);
        (await SubjectsTo(user.Email)).ShouldContain("Changes requested: Ratios and rates");
        var email = factory.Emails.To(user.Email).Last(m => m.Subject == "Changes requested: Ratios and rates");
        email.HtmlBody.ShouldContain("Add a worked example on unit rates.");
        email.HtmlBody.ShouldContain($"/teach/resources/{id}");

        (await teacher.PostAsJsonAsync($"{Mine}/{id}/submit", new { }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await ReviewAsync(reviewer, id);
        await reviewer.PostAsJsonAsync($"{Review}/{id}/approve", new { note = "Clear examples.", publish = true }, Ct);

        var subjects = await SubjectsTo(user.Email);
        subjects.ShouldContain("Approved: Ratios and rates");
        subjects.ShouldContain("Published: Ratios and rates");
        factory.Emails.To(user.Email).Last(m => m.Subject == "Approved: Ratios and rates").HtmlBody.ShouldContain("Clear examples.");
    }

    [Fact]
    public async Task A_rejected_new_version_says_the_published_one_stays_live()
    {
        var (teacher, user) = await ActiveTeacherAsync();
        var (reviewer, _) = await factory.SignInAsAsync(Roles.AcademicReviewer);
        var id = await SubmittedAsync(teacher, Mine, "Probability");
        await ReviewAsync(reviewer, id);
        await reviewer.PostAsJsonAsync($"{Review}/{id}/approve", new { publish = true }, Ct);

        await teacher.PostAsync($"{Mine}/{id}/versions", null, Ct);
        await teacher.PostAsJsonAsync($"{Mine}/{id}/submit", new { }, Ct);
        await reviewer.PostAsync($"{Review}/{id}/start", null, Ct);
        await reviewer.PostAsJsonAsync($"{Review}/{id}/reject", new { reason = "The new tree diagrams are wrong." }, Ct);

        (await SubjectsTo(user.Email)).ShouldContain("Not approved: Probability");
        var email = factory.Emails.To(user.Email).Last(m => m.Subject == "Not approved: Probability").HtmlBody;
        email.ShouldContain("stays live");
        email.ShouldContain("The new tree diagrams are wrong.");
    }

    [Fact]
    public async Task Staff_authors_are_sent_to_the_staff_console_and_not_told_about_their_own_publishing()
    {
        var (manager, user) = await factory.SignInAsAsync(Roles.ContentManager);
        var (reviewer, _) = await factory.SignInAsAsync(Roles.AcademicReviewer);
        var id = await SubmittedAsync(manager, Staff, "Simultaneous equations");
        await ReviewAsync(reviewer, id);
        await reviewer.PostAsJsonAsync($"{Review}/{id}/approve", new { }, Ct);
        (await manager.PostAsJsonAsync($"{Staff}/{id}/publish", new { }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        var subjects = await SubjectsTo(user.Email);
        subjects.ShouldContain("Approved: Simultaneous equations");
        subjects.ShouldNotContain("Published: Simultaneous equations", "they published it themselves");
        factory.Emails.To(user.Email).Last(m => m.Subject == "Approved: Simultaneous equations").HtmlBody.ShouldContain($"/staff/content/{id}");
    }
}
