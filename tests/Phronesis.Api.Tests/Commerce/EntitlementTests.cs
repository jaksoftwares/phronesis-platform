using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Phronesis.Api.Tests.Content;
using Phronesis.Api.Tests.Identity;
using Phronesis.Api.Tests.Infrastructure;
using Phronesis.Application.Authorization;
using Phronesis.Application.Commerce;
using Phronesis.Application.Features;
using Phronesis.Domain.Commerce;
using Phronesis.Infrastructure.Persistence;
using Phronesis.Infrastructure.Persistence.Seeding;

namespace Phronesis.Api.Tests.Commerce;

/// <summary>The entitlement engine (P7.2): access follows what someone holds now, grants and revocations are traced, credits are used once.</summary>
[Collection(nameof(SharedDatabase))]
public sealed class EntitlementTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
{
    private const string Staff = "/api/v1/admin/resources";
    private const string Review = "/api/v1/admin/content-review";
    private const string Library = "/api/v1/library/resources";

    private static readonly string[] AllChecks = ["CurriculumFit", "Accuracy", "Language", "Rights", "Safeguarding"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SeedRunner>().RunAsync(Ct);
        await scope.ServiceProvider.GetRequiredService<PhronesisDbContext>().Database
            .ExecuteSqlAsync($"UPDATE admin.feature_flags SET enabled = true WHERE key IN ('plans', 'library')", Ct);
        factory.Services.GetRequiredService<IFeatureFlags>().Invalidate();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static async Task<JsonElement> Body(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    /// <summary>Premium notes for Grade 7, reviewed and published.</summary>
    private async Task<Guid> PremiumNotesAsync()
    {
        var (manager, _) = await factory.SignInAsAsync(Roles.ContentManager);
        var (reviewer, _) = await factory.SignInAsAsync(Roles.AcademicReviewer);
        var id = (await Body(await manager.PostAsJsonAsync(Staff, new { type = "Notes", title = $"Fractions {Guid.NewGuid():N}" }, Ct))).GetProperty("id").GetGuid();
        await manager.PutAsJsonAsync($"{Staff}/{id}/classification", new { grades = new[] { 7 }, subjects = new[] { "mathematics" }, topics = Array.Empty<Guid>() }, Ct);
        (await Pdfs.UploadAsync(manager, Staff, id, ct: Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await manager.PostAsJsonAsync($"{Staff}/{id}/submit", new { }, Ct);
        await reviewer.PostAsync($"{Review}/{id}/start", null, Ct);
        await reviewer.PutAsJsonAsync($"{Review}/{id}/checks", new { checks = AllChecks }, Ct);
        await reviewer.PostAsJsonAsync($"{Review}/{id}/approve", new { }, Ct);
        (await manager.PostAsJsonAsync($"{Staff}/{id}/publish", new { }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        return id;
    }

    private static async Task<string> Mode(HttpClient client, Guid resource) =>
        (await Body(await client.GetAsync($"{Library}/{resource}", Ct))).GetProperty("access").GetProperty("mode").GetString()!;

    [Fact]
    public async Task A_grant_opens_premium_for_its_grades_and_a_revocation_closes_it_again()
    {
        var notes = await PremiumNotesAsync();
        var (finance, _) = await factory.SignInAsAsync(Roles.FinanceAdmin);
        var (learner, me) = await factory.SignInAsAsync(Roles.Learner);
        var grants = $"/api/v1/admin/users/{me.Id}/entitlements";
        (await Mode(learner, notes)).ShouldBe("Preview");

        var wrongGrade = await Body(await finance.PostAsJsonAsync(grants, new { key = "content.premium", grades = new[] { 8 }, reason = "Scholarship" }, Ct));
        wrongGrade.GetProperty("state").GetString().ShouldBe("Active");
        (await Mode(learner, notes)).ShouldBe("Preview", "a Grade 8 grant doesn't open Grade 7 notes");

        var granted = await Body(await finance.PostAsJsonAsync(grants, new { key = "content.premium", grades = new[] { 7 }, reason = "Scholarship" }, Ct));
        (await Mode(learner, notes)).ShouldBe("Full");

        var mine = await Body(await learner.GetAsync("/api/v1/me/entitlements", Ct));
        mine.GetArrayLength().ShouldBe(2);
        mine[0].GetProperty("reason").GetString().ShouldBe("Scholarship");

        var id = granted.GetProperty("id").GetGuid();
        var revoked = await Body(await finance.PostAsJsonAsync($"/api/v1/admin/entitlements/{id}/revoke", new { reason = "Granted to the wrong learner" }, Ct));
        (revoked.GetProperty("state").GetString(), revoked.GetProperty("revokedReason").GetString()).ShouldBe(("Revoked", "Granted to the wrong learner"));
        (await Mode(learner, notes)).ShouldBe("Preview");
        (await Body(await finance.PostAsJsonAsync($"/api/v1/admin/entitlements/{id}/revoke", new { reason = "Again" }, Ct)))
            .GetProperty("code").GetString().ShouldBe("commerce.entitlement_revoked");

        (await Body(await finance.GetAsync(grants, Ct))).GetArrayLength().ShouldBe(2, "records are kept");
    }

    [Fact]
    public async Task Grants_need_a_reason_a_real_person_and_someone_else()
    {
        var (finance, self) = await factory.SignInAsAsync(Roles.FinanceAdmin);
        var (_, learner) = await factory.SignInAsAsync(Roles.Learner);

        var noReason = await finance.PostAsJsonAsync($"/api/v1/admin/users/{learner.Id}/entitlements", new { key = "class.session_credits", reason = " " }, Ct);
        noReason.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await Body(noReason)).GetProperty("errors").EnumerateObject().Select(p => p.Name).ShouldBe(["quantity", "reason"], ignoreOrder: true);

        var toSelf = await finance.PostAsJsonAsync($"/api/v1/admin/users/{self.Id}/entitlements", new { key = "content.premium", reason = "Mine" }, Ct);
        (toSelf.StatusCode, (await Body(toSelf)).GetProperty("code").GetString()).ShouldBe((HttpStatusCode.Forbidden, "commerce.grant_to_self"));

        (await finance.PostAsJsonAsync($"/api/v1/admin/users/{Guid.NewGuid()}/entitlements", new { key = "content.premium", reason = "x" }, Ct))
            .StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Credits_are_used_once_per_booking_given_back_and_never_spent_twice_at_once()
    {
        var (_, learner) = await factory.SignInAsAsync(Roles.Learner);

        async Task<T> InScope<T>(Func<EntitlementLedger, Task<T>> work)
        {
            await using var scope = factory.Services.CreateAsyncScope();
            var result = await work(scope.ServiceProvider.GetRequiredService<EntitlementLedger>());
            await scope.ServiceProvider.GetRequiredService<PhronesisDbContext>().SaveChangesAsync(Ct);
            return result;
        }

        (await InScope(ledger => Task.FromResult(ledger.Grant(
            learner.Id, EntitlementCatalogue.SessionCredits, 2, null, factory.Time.GetUtcNow().AddMinutes(-1), DateTimeOffset.UtcNow.AddMonths(1),
            EntitlementSource.Subscription, Guid.CreateVersion7(), null, null).IsSuccess))).ShouldBeTrue();

        (await InScope(l => l.ConsumeAsync(learner.Id, EntitlementCatalogue.SessionCredits, 1, "booking-1", Ct))).IsSuccess.ShouldBeTrue();
        (await InScope(l => l.ConsumeAsync(learner.Id, EntitlementCatalogue.SessionCredits, 1, "booking-1", Ct))).IsSuccess.ShouldBeTrue();
        (await InScope(l => l.ConsumeAsync(learner.Id, EntitlementCatalogue.SessionCredits, 1, "booking-2", Ct))).IsSuccess.ShouldBeTrue();
        (await InScope(l => l.ConsumeAsync(learner.Id, EntitlementCatalogue.SessionCredits, 1, "booking-3", Ct))).Error!.Code.ShouldBe("commerce.entitlement_none");

        await InScope(async l => { await l.ReturnAsync(learner.Id, EntitlementCatalogue.SessionCredits, "booking-2", Ct); return true; });

        // Two bookings racing for the last credit: the second save is refused, not double-spent.
        await using var first = factory.Services.CreateAsyncScope();
        await using var second = factory.Services.CreateAsyncScope();
        (await first.ServiceProvider.GetRequiredService<EntitlementLedger>().ConsumeAsync(learner.Id, EntitlementCatalogue.SessionCredits, 1, "booking-4", Ct)).IsSuccess.ShouldBeTrue();
        (await second.ServiceProvider.GetRequiredService<EntitlementLedger>().ConsumeAsync(learner.Id, EntitlementCatalogue.SessionCredits, 1, "booking-5", Ct)).IsSuccess.ShouldBeTrue();
        await first.ServiceProvider.GetRequiredService<PhronesisDbContext>().SaveChangesAsync(Ct);
        await Should.ThrowAsync<DbUpdateConcurrencyException>(() => second.ServiceProvider.GetRequiredService<PhronesisDbContext>().SaveChangesAsync(Ct));

        await using var check = factory.Services.CreateAsyncScope();
        var held = await check.ServiceProvider.GetRequiredService<IEntitlementRepository>().ForUserAsync(learner.Id, Ct);
        held.Single().Uses.Select(u => u.Reference).ShouldBe(["booking-1", "booking-4"]);
    }
}
