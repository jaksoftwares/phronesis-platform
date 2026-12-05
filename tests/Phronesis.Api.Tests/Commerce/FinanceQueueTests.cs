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

/// <summary>
/// The finance queue (P7.5): confirm, part payments, reject, separation of duties, overdue reminders, receipts;
/// and the Phase 7 journey: a guardian pays, finance confirms, the learner reads premium content at once.
/// </summary>
[Collection(nameof(SharedDatabase))]
public sealed class FinanceQueueTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
{
    private const string Mine = "/api/v1/me/orders";
    private const string Payments = "/api/v1/admin/payments";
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

    private static async Task<string> Code(HttpResponseMessage response) => (await Body(response)).GetProperty("code").GetString()!;

    private static string NewCode() => "S" + Guid.NewGuid().ToString("N")[..9].ToUpperInvariant();

    private async Task InDb(Func<PhronesisDbContext, Task> work)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await work(scope.ServiceProvider.GetRequiredService<PhronesisDbContext>());
    }

    private async Task<Guid> PlanAsync(decimal price = 8000)
    {
        var (finance, _) = await factory.SignInAsAsync(Roles.FinanceAdmin);
        var plan = (await Body(await finance.PostAsJsonAsync("/api/v1/admin/plans", new
        {
            code = $"p-{Guid.NewGuid():N}"[..20], audience = "Learner", name = "Monthly", description = (string?)null, price, duration = "P1M",
            entitlements = new object[] { new { key = "content.premium" }, new { key = "class.session_credits", quantity = 4 } }, sortOrder = 0,
        }, Ct))).GetProperty("id").GetGuid();
        await finance.PostAsync($"/api/v1/admin/plans/{plan}/offer", null, Ct);
        return plan;
    }

    private static async Task<Guid> PayAsync(HttpClient client, Guid order, decimal amount, string? code = null)
    {
        var form = new MultipartFormDataContent
        {
            { new StringContent(code ?? NewCode()), "code" },
            { new StringContent(amount.ToString(System.Globalization.CultureInfo.InvariantCulture)), "amount" },
            { new StringContent("0712345678"), "phone" },
            { new StringContent(DateTimeOffset.UtcNow.AddMinutes(-2).ToString("O")), "paidAt" },
        };
        var response = await client.PostAsync($"{Mine}/{order}/payments", form, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return (await Body(response)).GetProperty("id").GetGuid();
    }

    private async Task<Guid> PremiumNotesAsync()
    {
        var (manager, _) = await factory.SignInAsAsync(Roles.ContentManager);
        var (reviewer, _) = await factory.SignInAsAsync(Roles.AcademicReviewer);
        const string Staff = "/api/v1/admin/resources";
        const string Review = "/api/v1/admin/content-review";
        var id = (await Body(await manager.PostAsJsonAsync(Staff, new { type = "Notes", title = $"Fractions {Guid.NewGuid():N}" }, Ct))).GetProperty("id").GetGuid();
        await manager.PutAsJsonAsync($"{Staff}/{id}/classification", new { grades = new[] { 7 }, subjects = new[] { "mathematics" }, topics = Array.Empty<Guid>() }, Ct);
        await Pdfs.UploadAsync(manager, Staff, id, ct: Ct);
        await manager.PostAsJsonAsync($"{Staff}/{id}/submit", new { }, Ct);
        await reviewer.PostAsync($"{Review}/{id}/start", null, Ct);
        await reviewer.PutAsJsonAsync($"{Review}/{id}/checks", new { checks = AllChecks }, Ct);
        await reviewer.PostAsJsonAsync($"{Review}/{id}/approve", new { }, Ct);
        (await manager.PostAsJsonAsync($"{Staff}/{id}/publish", new { }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        return id;
    }

    [Fact]
    public async Task A_guardian_pays_finance_confirms_and_the_learner_reads_premium_content_at_once()
    {
        var notes = await PremiumNotesAsync();
        var plan = await PlanAsync();
        var (learner, learnerUser) = await factory.SignInAsAsync(Roles.Learner);
        var (guardian, guardianUser) = await factory.SignInAsAsync(Roles.Guardian);
        var profile = LearnerProfile.Create(learnerUser.Id, $"PH26-{RandomNumberGenerator.GetInt32(100000, 999999)}", new DateOnly(2013, 5, 4), 7, 47,
            ["mathematics"], DateTimeOffset.UtcNow, DateOnly.FromDateTime(DateTime.UtcNow)).Value;
        profile.ClearDomainEvents();
        var link = GuardianLink.InviteGuardian(profile.Id, $"g{Guid.NewGuid():N}@example.test", DateTimeOffset.UtcNow);
        link.AcceptAsGuardian(guardianUser.Id, Relationship.Father, true, DateTimeOffset.UtcNow).IsSuccess.ShouldBeTrue();
        link.ClearDomainEvents();
        await InDb(db => { db.Add(profile); db.Add(link); return db.SaveChangesAsync(Ct); });

        async Task<string> Mode() => (await Body(await learner.GetAsync($"/api/v1/library/resources/{notes}", Ct))).GetProperty("access").GetProperty("mode").GetString()!;
        (await Mode()).ShouldBe("Preview");

        var order = await Body(await guardian.PostAsJsonAsync(Mine, new { planId = plan, forLearnerId = profile.Id }, Ct));
        var orderId = order.GetProperty("id").GetGuid();
        var payment = await PayAsync(guardian, orderId, 8000);

        var (finance, _) = await factory.SignInAsAsync(Roles.FinanceAdmin);
        var waiting = await Body(await finance.GetAsync($"{Payments}?status=Submitted&search={order.GetProperty("reference").GetString()}", Ct));
        var item = waiting.GetProperty("data").EnumerateArray().Single();
        (item.GetProperty("forName").GetString(), item.GetProperty("overdue").GetBoolean()).ShouldBe((learnerUser.DisplayName, false));

        var paid = await Body(await finance.PostAsJsonAsync($"{Payments}/{payment}/confirm", new { }, Ct));
        (paid.GetProperty("status").GetString(), paid.GetProperty("balance").GetDecimal()).ShouldBe(("Paid", 0m));
        (await Mode()).ShouldBe("Full", "access follows the moment finance confirms");

        var held = await Body(await learner.GetAsync("/api/v1/me/entitlements", Ct));
        held.EnumerateArray().Select(e => e.GetProperty("key").GetString()).ShouldBe(["content.premium", "class.session_credits"], ignoreOrder: true);
        held.EnumerateArray().Single(e => e.GetProperty("key").GetString() == "class.session_credits").GetProperty("remaining").GetInt32().ShouldBe(4);

        await factory.DispatchOutboxAsync();
        factory.Emails.To(guardianUser.Email).Single(m => m.Subject == $"Payment confirmed: {paid.GetProperty("reference").GetString()}")
            .HtmlBody.ShouldContain($"/account/orders/{orderId}");

        var receipt = await guardian.GetAsync($"{Mine}/{orderId}/receipt", Ct);
        receipt.StatusCode.ShouldBe(HttpStatusCode.OK);
        var text = Pdfs.Text(await receipt.Content.ReadAsByteArrayAsync(Ct));
        text.ShouldContain("Receipt " + paid.GetProperty("reference").GetString());
        text.ShouldContain("Payments received");

        (await Code(await finance.PostAsJsonAsync($"{Payments}/{payment}/confirm", new { }, Ct))).ShouldBe("commerce.payment_decided");
    }

    [Fact]
    public async Task Finance_cannot_decide_payments_for_their_own_orders()
    {
        var plan = await PlanAsync();
        var (finance, financeUser) = await factory.SignInAsAsync(Roles.FinanceAdmin, Roles.Learner);
        var placed = await Body(await finance.PostAsJsonAsync(Mine, new { planId = plan }, Ct));
        var order = placed.GetProperty("id").GetGuid();
        var reference = placed.GetProperty("reference").GetString()!;
        var payment = await PayAsync(finance, order, 8000);

        var own = await finance.PostAsJsonAsync($"{Payments}/{payment}/confirm", new { }, Ct);
        (own.StatusCode, await Code(own)).ShouldBe((HttpStatusCode.Forbidden, "commerce.own_payment"));
        (await Code(await finance.PostAsJsonAsync($"{Payments}/{payment}/reject", new { reason = "x" }, Ct))).ShouldBe("commerce.own_payment");

        await factory.DispatchOutboxAsync();
        factory.Emails.To(financeUser.Email).ShouldNotContain(m => m.Subject.Contains(reference, StringComparison.Ordinal), "never told about your own payment");
    }

    [Fact]
    public async Task A_part_payment_leaves_a_balance_and_a_rejected_code_can_be_reported_again()
    {
        var plan = await PlanAsync();
        var (learner, learnerUser) = await factory.SignInAsAsync(Roles.Learner);
        var (finance, _) = await factory.SignInAsAsync(Roles.FinanceAdmin);
        var order = (await Body(await learner.PostAsJsonAsync(Mine, new { planId = plan }, Ct))).GetProperty("id").GetGuid();

        var part = await Body(await finance.PostAsJsonAsync($"{Payments}/{await PayAsync(learner, order, 5000)}/confirm", new { }, Ct));
        (part.GetProperty("status").GetString(), part.GetProperty("balance").GetDecimal(), part.GetProperty("pay").GetProperty("amount").GetDecimal())
            .ShouldBe(("AwaitingPayment", 3000m, 3000m));
        (await Body(await learner.GetAsync("/api/v1/me/entitlements", Ct))).GetArrayLength().ShouldBe(0, "nothing is granted until paid in full");

        var code = NewCode();
        var wrong = await PayAsync(learner, order, 3000, code);
        var rejected = await finance.PostAsJsonAsync($"{Payments}/{wrong}/reject", new { reason = "That code isn't on the Paybill statement." }, Ct);
        (await Body(rejected)).GetProperty("status").GetString().ShouldBe("AwaitingPayment");
        await factory.DispatchOutboxAsync();
        factory.Emails.To(learnerUser.Email).Single(m => m.Subject.StartsWith("We couldn't confirm your payment", StringComparison.Ordinal))
            .HtmlBody.ShouldContain("That code isn&#x27;t on the Paybill statement.");

        var again = await PayAsync(learner, order, 3000, code);
        again.ShouldNotBe(wrong, "a rejected code is free to report again");
        var full = await Body(await finance.PostAsJsonAsync($"{Payments}/{again}/confirm", new { amount = 3100 }, Ct));
        full.GetProperty("errors").GetProperty("differenceReason")[0].GetString()!.ShouldContain("KES 8,100");
        full = await Body(await finance.PostAsJsonAsync($"{Payments}/{again}/confirm", new { amount = 3100, differenceReason = "Overpaid by KES 100; refund due." }, Ct));
        (full.GetProperty("status").GetString(), full.GetProperty("settlementNote").GetString()).ShouldBe(("Paid", "Overpaid by KES 100; refund due."));
    }

    [Fact]
    public async Task Finance_is_reminded_once_when_a_payment_waits_past_its_time()
    {
        var plan = await PlanAsync();
        var (learner, _) = await factory.SignInAsAsync(Roles.Learner);
        var (_, financeUser) = await factory.SignInAsAsync(Roles.FinanceAdmin);
        var order = await Body(await learner.PostAsJsonAsync(Mine, new { planId = plan }, Ct));
        var payment = await PayAsync(learner, order.GetProperty("id").GetGuid(), 8000);
        var reported = DateTimeOffset.UtcNow.AddDays(-5);
        await InDb(db => db.Database.ExecuteSqlAsync($"UPDATE commerce.payment_submissions SET submitted_at = {reported} WHERE id = {payment}", Ct));

        async Task<int> RemindAsync()
        {
            await using var scope = factory.Services.CreateAsyncScope();
            return (await scope.ServiceProvider.GetRequiredService<ICommandHandler<RemindOverduePayments, int>>().Handle(new RemindOverduePayments(), Ct)).Value;
        }

        (await RemindAsync()).ShouldBeGreaterThanOrEqualTo(1);
        await RemindAsync();
        await factory.DispatchOutboxAsync();
        var reference = order.GetProperty("reference").GetString();
        factory.Emails.To(financeUser.Email).Count(m => m.Subject == $"Overdue: payment to check for {reference}").ShouldBe(1);
    }

    [Fact]
    public async Task Two_finance_admins_deciding_one_payment_at_once_cannot_both_win()
    {
        var plan = await PlanAsync();
        var (learner, _) = await factory.SignInAsAsync(Roles.Learner);
        var (finance, _) = await factory.SignInAsAsync(Roles.FinanceAdmin);
        var order = (await Body(await learner.PostAsJsonAsync(Mine, new { planId = plan }, Ct))).GetProperty("id").GetGuid();
        var payment = await PayAsync(learner, order, 8000);

        // The second admin opened the payment before the first confirmed it.
        await using var second = factory.Services.CreateAsyncScope();
        var stale = (await second.ServiceProvider.GetRequiredService<IPaymentSubmissionRepository>().FindAsync(payment, Ct))!;
        (await finance.PostAsJsonAsync($"{Payments}/{payment}/confirm", new { }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        var result = await second.ServiceProvider.GetRequiredService<IUnitOfWork>().ExecuteInTransaction(_ =>
        {
            stale.Reject("Not on the statement.", Guid.NewGuid(), DateTimeOffset.UtcNow).IsSuccess.ShouldBeTrue("it still looks undecided here");
            return Task.FromResult(Phronesis.Domain.Common.Result.Success(true));
        }, Ct);
        result.Error!.Code.ShouldBe("common.changed_meanwhile");
    }
}
