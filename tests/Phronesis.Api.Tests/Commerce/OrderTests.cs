using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Phronesis.Api.Tests.Content;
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

/// <summary>Orders and invoices (P7.3): PHX- references, Paybill instructions, invoice PDFs, cancelling and expiry.</summary>
[Collection(nameof(SharedDatabase))]
public sealed class OrderTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
{
    private const string Mine = "/api/v1/me/orders";
    private const string Admin = "/api/v1/admin/orders";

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

    private static bool Payable(JsonElement order) => order.TryGetProperty("pay", out var pay) && pay.ValueKind == JsonValueKind.Object;

    private async Task InDb(Func<PhronesisDbContext, Task> work)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await work(scope.ServiceProvider.GetRequiredService<PhronesisDbContext>());
    }

    /// <summary>A plan put on sale by Finance.</summary>
    private async Task<Guid> PlanAsync(string audience = "Learner", bool onSale = true)
    {
        var (finance, _) = await factory.SignInAsAsync(Roles.FinanceAdmin);
        var key = audience == "Learner" ? "content.premium" : "teacher.arena_access";
        var plan = await Body(await finance.PostAsJsonAsync("/api/v1/admin/plans", new
        {
            code = $"p-{Guid.NewGuid():N}"[..20], audience, name = "Monthly", description = (string?)null, price = 8000, duration = "P1M",
            entitlements = new[] { new { key } }, sortOrder = 0,
        }, Ct));
        var id = plan.GetProperty("id").GetGuid();
        if (onSale)
        {
            (await finance.PostAsync($"/api/v1/admin/plans/{id}/offer", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        return id;
    }

    /// <summary>A learner, and a guardian linked to them.</summary>
    private async Task<(HttpClient Learner, User LearnerUser, Guid LearnerId, HttpClient Guardian, User GuardianUser)> FamilyAsync()
    {
        var (learner, learnerUser) = await factory.SignInAsAsync(Roles.Learner);
        var (guardian, guardianUser) = await factory.SignInAsAsync(Roles.Guardian);
        var profile = LearnerProfile.Create(learnerUser.Id, $"PH26-{RandomNumberGenerator.GetInt32(100000, 999999)}", new DateOnly(2013, 5, 4), 7, 47,
            ["mathematics"], DateTimeOffset.UtcNow, DateOnly.FromDateTime(DateTime.UtcNow)).Value;
        profile.ClearDomainEvents();
        var link = GuardianLink.InviteGuardian(profile.Id, $"g{Guid.NewGuid():N}@example.test", DateTimeOffset.UtcNow);
        link.AcceptAsGuardian(guardianUser.Id, Relationship.Mother, true, DateTimeOffset.UtcNow).IsSuccess.ShouldBeTrue();
        link.ClearDomainEvents();
        await InDb(db => { db.Add(profile); db.Add(link); return db.SaveChangesAsync(Ct); });
        return (learner, learnerUser, profile.Id, guardian, guardianUser);
    }

    [Fact]
    public async Task A_guardian_buys_a_plan_for_their_learner_and_gets_an_invoice_to_pay_on_mpesa()
    {
        var plan = await PlanAsync();
        var family = await FamilyAsync();

        var order = await Body(await family.Guardian.PostAsJsonAsync(Mine, new { planId = plan, forLearnerId = family.LearnerId }, Ct));
        var id = order.GetProperty("id").GetGuid();
        var reference = order.GetProperty("reference").GetString()!;
        reference.ShouldStartWith("PHX-");
        (order.GetProperty("status").GetString(), order.GetProperty("total").GetDecimal(), order.GetProperty("forName").GetString())
            .ShouldBe(("AwaitingPayment", 8000m, family.LearnerUser.DisplayName));
        var pay = order.GetProperty("pay");
        (pay.GetProperty("paybillNumber").GetString(), pay.GetProperty("account").GetString(), pay.GetProperty("amount").GetDecimal())
            .ShouldBe(("123456", reference, 8000m));
        order.GetProperty("items")[0].GetProperty("duration").GetString().ShouldBe("P1M");

        (await Body(await family.Guardian.PostAsJsonAsync(Mine, new { planId = plan, forLearnerId = family.LearnerId }, Ct)))
            .GetProperty("id").GetGuid().ShouldBe(id, "the open invoice is returned rather than a second one");

        (await Body(await family.Learner.GetAsync(Mine, Ct))).EnumerateArray().Single().GetProperty("reference").GetString().ShouldBe(reference);
        (await family.Learner.PostAsync($"{Mine}/{id}/cancel", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound, "only the payer cancels");

        var pdf = await family.Guardian.GetAsync($"{Mine}/{id}/invoice", Ct);
        (pdf.StatusCode, pdf.Content.Headers.ContentType!.MediaType).ShouldBe((HttpStatusCode.OK, "application/pdf"));
        var text = Pdfs.Text(await pdf.Content.ReadAsByteArrayAsync(Ct));
        text.ShouldContain(reference);
        text.ShouldContain("Business number: 123456");
        text.ShouldContain("KES 8,000.00");
        text.ShouldContain("Phronesis Homeschool", customMessage: "the organisation profile heads it");

        var (stranger, _) = await factory.SignInAsAsync(Roles.Guardian);
        (await stranger.GetAsync($"{Mine}/{id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await stranger.GetAsync($"{Mine}/{id}/invoice", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await Code(await stranger.PostAsJsonAsync(Mine, new { planId = plan, forLearnerId = family.LearnerId }, Ct))).ShouldBe("commerce.not_your_learner");

        var (finance, _) = await factory.SignInAsAsync(Roles.FinanceAdmin);
        var found = await Body(await finance.GetAsync($"{Admin}?search={reference.ToLowerInvariant()}", Ct));
        found.GetProperty("data").EnumerateArray().Single().GetProperty("payerName").GetString().ShouldBe(family.GuardianUser.DisplayName);
        (await finance.GetAsync($"{Admin}/{id}/invoice", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Invoices_follow_the_time_to_pay_and_the_organisation_profile_staff_set()
    {
        var plan = await PlanAsync();
        var family = await FamilyAsync();
        var (admin, _) = await factory.SignInAsAsync(Roles.Admin);
        try
        {
            (await admin.PutAsJsonAsync("/api/v1/admin/settings/payments.invoice_days", new { value = 9 }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
            (await admin.PutAsJsonAsync("/api/v1/admin/organisation", new
            {
                name = "Phronesis Academy", legalName = "Phronesis Learning Ltd", kraPin = "P051234567X", email = "pay@example.com", phone = "0712345678", address = "Ngong Road, Nairobi",
            }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

            var order = await Body(await family.Guardian.PostAsJsonAsync(Mine, new { planId = plan, forLearnerId = family.LearnerId }, Ct));
            (order.GetProperty("dueAt").GetDateTimeOffset() - order.GetProperty("issuedAt").GetDateTimeOffset()).ShouldBe(TimeSpan.FromDays(9));

            var pdf = await family.Guardian.GetAsync($"{Mine}/{order.GetProperty("id").GetGuid()}/invoice", Ct);
            var text = Pdfs.Text(await pdf.Content.ReadAsByteArrayAsync(Ct));
            foreach (var line in new[] { "Phronesis Academy", "Phronesis Learning Ltd", "Ngong Road, Nairobi", "+254712345678, pay@example.com", "KRA PIN: P051234567X" })
            {
                text.ShouldContain(line);
            }
        }
        finally
        {
            // The database is shared with other tests.
            await InDb(db => db.Database.ExecuteSqlRawAsync("DELETE FROM admin.system_settings; DELETE FROM admin.organisation_profile;"));
            factory.Services.GetRequiredService<Phronesis.Application.Administration.IPlatformConfiguration>().Invalidate();
        }
    }

    [Fact]
    public async Task Only_plans_on_sale_for_the_right_kind_of_account_are_sold()
    {
        var (learner, _) = await factory.SignInAsAsync(Roles.Learner);
        (await Code(await learner.PostAsJsonAsync(Mine, new { planId = await PlanAsync(onSale: false) }, Ct))).ShouldBe("commerce.plan_not_on_sale");
        (await Code(await learner.PostAsJsonAsync(Mine, new { planId = await PlanAsync("Teacher") }, Ct))).ShouldBe("commerce.plan_not_for_them");
        (await learner.PostAsJsonAsync(Mine, new { planId = Guid.NewGuid() }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        var (guardian, _) = await factory.SignInAsAsync(Roles.Guardian);
        (await Code(await guardian.PostAsJsonAsync(Mine, new { planId = await PlanAsync() }, Ct))).ShouldBe("commerce.plan_not_for_them", "guardians buy learner plans for their learners");
    }

    [Fact]
    public async Task Unpaid_invoices_can_be_cancelled_and_expire_on_time()
    {
        var plan = await PlanAsync();
        var (learner, _) = await factory.SignInAsAsync(Roles.Learner);
        var first = (await Body(await learner.PostAsJsonAsync(Mine, new { planId = plan }, Ct))).GetProperty("id").GetGuid();

        var cancelled = await Body(await learner.PostAsync($"{Mine}/{first}/cancel", null, Ct));
        (cancelled.GetProperty("status").GetString(), Payable(cancelled)).ShouldBe(("Cancelled", false));
        (await Code(await learner.PostAsync($"{Mine}/{first}/cancel", null, Ct))).ShouldBe("commerce.order_not_open");

        var second = (await Body(await learner.PostAsJsonAsync(Mine, new { planId = plan }, Ct))).GetProperty("id").GetGuid();
        second.ShouldNotBe(first);
        await InDb(db => db.Database.ExecuteSqlAsync($"UPDATE commerce.orders SET due_at = {factory.Time.GetUtcNow().AddMinutes(-1)} WHERE id = {second}", Ct));

        var seen = await Body(await learner.GetAsync($"{Mine}/{second}", Ct));
        (seen.GetProperty("status").GetString(), Payable(seen)).ShouldBe(("Expired", false), "expired as soon as its time passes");

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var expired = await scope.ServiceProvider.GetRequiredService<ICommandHandler<ExpireUnpaidOrders, int>>().Handle(new ExpireUnpaidOrders(), Ct);
            expired.Value.ShouldBeGreaterThanOrEqualTo(1);
        }

        await InDb(async db =>
            (await db.Database.SqlQuery<string>($"SELECT status AS \"Value\" FROM commerce.orders WHERE id = {second}").SingleAsync(Ct)).ShouldBe("Expired"));

        var (finance, _) = await factory.SignInAsAsync(Roles.FinanceAdmin);
        var expiredList = await Body(await finance.GetAsync($"{Admin}?status=Expired&size=100", Ct));
        expiredList.GetProperty("data").EnumerateArray().ShouldContain(o => o.GetProperty("id").GetGuid() == second);
        var third = (await Body(await learner.PostAsJsonAsync(Mine, new { planId = plan }, Ct))).GetProperty("id").GetGuid();
        third.ShouldNotBe(second, "an expired invoice isn't revived");
    }
}
