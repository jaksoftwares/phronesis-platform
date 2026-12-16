using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Phronesis.Api.Tests.Identity;
using Phronesis.Api.Tests.Infrastructure;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Commerce;
using Phronesis.Application.Features;
using Phronesis.Domain.Identity;
using Phronesis.Domain.People;
using Phronesis.Infrastructure.Persistence;
using Phronesis.Infrastructure.Persistence.Seeding;

namespace Phronesis.Api.Tests.Commerce;

/// <summary>Subscriptions (P7.6): suspend, resume, cancel with access following at once; ending on time; renewal reminders.</summary>
[Collection(nameof(SharedDatabase))]
public sealed class SubscriptionTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
{
    private const string Admin = "/api/v1/admin/subscriptions";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SeedRunner>().RunAsync(Ct);
        await scope.ServiceProvider.GetRequiredService<PhronesisDbContext>().Database
            .ExecuteSqlAsync($"UPDATE admin.feature_flags SET enabled = true WHERE key = 'plans'", Ct);
        factory.Services.GetRequiredService<IFeatureFlags>().Invalidate();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static async Task<JsonElement> Body(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    private static async Task<string> Code(HttpResponseMessage response) => (await Body(response)).GetProperty("code").GetString()!;

    private async Task InDb(Func<PhronesisDbContext, Task> work)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await work(scope.ServiceProvider.GetRequiredService<PhronesisDbContext>());
    }

    /// <summary>Places and pays an order for a month of premium; another finance admin confirms it. Returns the subscription id.</summary>
    private async Task<Guid> SubscribeAsync(HttpClient payer, Guid holderId, Guid? forLearner = null)
    {
        var (finance, _) = await factory.SignInAsAsync(Roles.FinanceAdmin);
        var plan = (await Body(await finance.PostAsJsonAsync("/api/v1/admin/plans", new
        {
            code = $"p-{Guid.NewGuid():N}"[..20], audience = "Learner", name = "Monthly", description = (string?)null, price = 8000m, duration = "P1M",
            entitlements = new object[] { new { key = "content.premium" } }, sortOrder = 0,
        }, Ct))).GetProperty("id").GetGuid();
        await finance.PostAsync($"/api/v1/admin/plans/{plan}/offer", null, Ct);

        var order = (await Body(await payer.PostAsJsonAsync("/api/v1/me/orders", new { planId = plan, forLearnerId = forLearner }, Ct))).GetProperty("id").GetGuid();
        var form = new MultipartFormDataContent
        {
            { new StringContent("S" + Guid.NewGuid().ToString("N")[..9].ToUpperInvariant()), "code" },
            { new StringContent("8000"), "amount" },
            { new StringContent("0712345678"), "phone" },
            { new StringContent(factory.Time.GetUtcNow().AddMinutes(-2).ToString("O")), "paidAt" },
        };
        var payment = (await Body(await payer.PostAsync($"/api/v1/me/orders/{order}/payments", form, Ct))).GetProperty("id").GetGuid();
        (await finance.PostAsJsonAsync($"/api/v1/admin/payments/{payment}/confirm", new { }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        var held = await Body(await finance.GetAsync($"/api/v1/admin/users/{holderId}/subscriptions", Ct));
        return held.EnumerateArray().Single(s => s.GetProperty("orderId").GetGuid() == order).GetProperty("id").GetGuid();
    }

    private static async Task<string> PremiumAsync(HttpClient holder) =>
        (await Body(await holder.GetAsync("/api/v1/me/entitlements", Ct))).EnumerateArray()
            .Single(e => e.GetProperty("key").GetString() == "content.premium").GetProperty("state").GetString()!;

    private async Task<int> SweepAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<ICommandHandler<SweepSubscriptions, int>>().Handle(new SweepSubscriptions(), Ct)).Value;
    }

    [Fact]
    public async Task Staff_suspend_resume_and_cancel_with_access_following_at_once_and_holder_and_payer_told()
    {
        var (learner, learnerUser) = await factory.SignInAsAsync(Roles.Learner);
        var (guardian, guardianUser) = await factory.SignInAsAsync(Roles.Guardian);
        var profile = LearnerProfile.Create(learnerUser.Id, $"PH26-{RandomNumberGenerator.GetInt32(100000, 999999)}", new DateOnly(2013, 5, 4), 7, 47,
            ["mathematics"], DateTimeOffset.UtcNow, DateOnly.FromDateTime(DateTime.UtcNow)).Value;
        profile.ClearDomainEvents();
        var link = GuardianLink.InviteGuardian(profile.Id, $"g{Guid.NewGuid():N}@example.test", DateTimeOffset.UtcNow);
        link.AcceptAsGuardian(guardianUser.Id, Relationship.Father, true, DateTimeOffset.UtcNow).IsSuccess.ShouldBeTrue();
        link.ClearDomainEvents();
        await InDb(db => { db.Add(profile); db.Add(link); return db.SaveChangesAsync(Ct); });

        var id = await SubscribeAsync(guardian, learnerUser.Id, profile.Id);
        var mine = (await Body(await learner.GetAsync("/api/v1/me/subscriptions", Ct))).EnumerateArray().Single();
        (mine.GetProperty("state").GetString(), mine.GetProperty("planName").GetString()).ShouldBe(("Running", "Monthly"));
        (await PremiumAsync(learner)).ShouldBe("Active");
        var paidFor = (await Body(await guardian.GetAsync("/api/v1/me/subscriptions", Ct))).EnumerateArray().Single();
        (paidFor.GetProperty("id").GetGuid(), paidFor.GetProperty("holderName").GetString()).ShouldBe((id, learnerUser.DisplayName), "the guardian sees what they paid for");

        var (staff, _) = await factory.SignInAsAsync(Roles.FinanceAdmin);
        var suspended = await Body(await staff.PostAsJsonAsync($"{Admin}/{id}/suspend", new { reason = "Chargeback under review." }, Ct));
        (suspended.GetProperty("state").GetString(), suspended.GetProperty("reason").GetString()).ShouldBe(("Suspended", "Chargeback under review."));
        (await PremiumAsync(learner)).ShouldBe("Suspended", "access pauses at once");

        (await Code(await staff.PostAsJsonAsync($"{Admin}/{id}/suspend", new { reason = "Again" }, Ct))).ShouldBe("commerce.subscription_state");
        (await staff.PostAsJsonAsync($"{Admin}/{id}/resume", new { reason = " " }, Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        (await Body(await staff.PostAsJsonAsync($"{Admin}/{id}/resume", new { reason = "Bank confirmed the payment." }, Ct)))
            .GetProperty("state").GetString().ShouldBe("Running");
        (await PremiumAsync(learner)).ShouldBe("Active");

        (await Body(await staff.PostAsJsonAsync($"{Admin}/{id}/cancel", new { reason = "Refunded at the family's request." }, Ct)))
            .GetProperty("state").GetString().ShouldBe("Cancelled");
        (await PremiumAsync(learner)).ShouldBe("Revoked");
        (await Code(await staff.PostAsJsonAsync($"{Admin}/{id}/resume", new { reason = "Oops" }, Ct))).ShouldBe("commerce.subscription_state");

        await factory.DispatchOutboxAsync();
        var told = factory.Emails.To(learnerUser.Email).Single(m => m.Subject == "Monthly is suspended");
        told.HtmlBody.ShouldContain("Your Monthly plan has been suspended");
        told.HtmlBody.ShouldContain("Chargeback under review.");
        factory.Emails.To(guardianUser.Email).Single(m => m.Subject == "Monthly is suspended").HtmlBody
            .ShouldContain($"{learnerUser.DisplayName}&#x27;s Monthly plan has been suspended");
        factory.Emails.To(learnerUser.Email).ShouldContain(m => m.Subject == "Monthly is active again");
        factory.Emails.To(guardianUser.Email).Single(m => m.Subject == "Monthly has been cancelled").HtmlBody
            .ShouldContain("Refunded at the family&#x27;s request.");
    }

    [Fact]
    public async Task Staff_cannot_change_a_subscription_they_hold_and_unknown_ones_are_not_found()
    {
        var (finance, financeUser) = await factory.SignInAsAsync(Roles.FinanceAdmin, Roles.Learner);
        var id = await SubscribeAsync(finance, financeUser.Id);

        var own = await finance.PostAsJsonAsync($"{Admin}/{id}/cancel", new { reason = "Mine" }, Ct);
        (own.StatusCode, await Code(own)).ShouldBe((HttpStatusCode.Forbidden, "commerce.own_subscription"));
        (await finance.PostAsJsonAsync($"{Admin}/{Guid.NewGuid()}/cancel", new { reason = "x" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await finance.GetAsync($"/api/v1/admin/users/{Guid.NewGuid()}/subscriptions", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Holders_are_reminded_once_before_the_end_and_told_when_it_ends()
    {
        var (learner, learnerUser) = await factory.SignInAsAsync(Roles.Learner);
        var id = await SubscribeAsync(learner, learnerUser.Id);

        var now = DateTimeOffset.UtcNow;
        var soon = now.AddDays(2);
        var started = now.AddDays(-28);
        await InDb(db => db.Database.ExecuteSqlAsync($"UPDATE commerce.subscriptions SET starts_at = {started}, ends_at = {soon} WHERE id = {id}", Ct));
        await SweepAsync();
        await SweepAsync();
        await factory.DispatchOutboxAsync();
        var reminder = factory.Emails.To(learnerUser.Email).Single(m => m.Subject == "Monthly ends soon");
        reminder.HtmlBody.ShouldContain("Your Monthly plan ends on");
        reminder.HtmlBody.ShouldContain("/plans");

        var past = now.AddMinutes(-1);
        await InDb(db => db.Database.ExecuteSqlAsync($"UPDATE commerce.subscriptions SET ends_at = {past} WHERE id = {id}", Ct));
        await SweepAsync();
        (await Body(await learner.GetAsync("/api/v1/me/subscriptions", Ct))).EnumerateArray().Single().GetProperty("state").GetString().ShouldBe("Ended");
        await InDb(async db => (await db.Set<Domain.Commerce.Subscription>().SingleAsync(s => s.Id == id, Ct)).Status
            .ShouldBe(Domain.Commerce.SubscriptionStatus.Ended, "the sweep records the end"));

        var (staff, _) = await factory.SignInAsAsync(Roles.FinanceAdmin);
        (await Code(await staff.PostAsJsonAsync($"{Admin}/{id}/suspend", new { reason = "Late" }, Ct))).ShouldBe("commerce.subscription_state");

        await factory.DispatchOutboxAsync();
        factory.Emails.To(learnerUser.Email).Single(m => m.Subject == "Monthly has ended").HtmlBody.ShouldContain("premium access has stopped");
    }
}
