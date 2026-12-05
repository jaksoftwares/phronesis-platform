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
using Phronesis.Infrastructure.Persistence.Seeding;

namespace Phronesis.Api.Tests.Commerce;

/// <summary>Payment submissions (P7.4): M-PESA codes used once, idempotent reports, proof kept privately, finance told every time.</summary>
[Collection(nameof(SharedDatabase))]
public sealed class PaymentTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
{
    private const string Mine = "/api/v1/me/orders";

    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, .. new byte[64]];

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

    /// <summary>A fresh code each time: the shared database keeps every code used.</summary>
    private static string NewCode() => "S" + Guid.NewGuid().ToString("N")[..9].ToUpperInvariant();

    private async Task<(HttpClient Learner, Guid Order, string Reference)> OrderAsync()
    {
        var (finance, _) = await factory.SignInAsAsync(Roles.FinanceAdmin);
        var plan = (await Body(await finance.PostAsJsonAsync("/api/v1/admin/plans", new
        {
            code = $"p-{Guid.NewGuid():N}"[..20], audience = "Learner", name = "Monthly", description = (string?)null, price = 8000, duration = "P1M",
            entitlements = new[] { new { key = "content.premium" } }, sortOrder = 0,
        }, Ct))).GetProperty("id").GetGuid();
        await finance.PostAsync($"/api/v1/admin/plans/{plan}/offer", null, Ct);
        var (learner, _) = await factory.SignInAsAsync(Roles.Learner);
        var order = await Body(await learner.PostAsJsonAsync(Mine, new { planId = plan }, Ct));
        return (learner, order.GetProperty("id").GetGuid(), order.GetProperty("reference").GetString()!);
    }

    private static Task<HttpResponseMessage> PayAsync(
        HttpClient client, Guid order, string code, DateTimeOffset? paidAt = null, (byte[] Bytes, string Name, string Type)? proof = null, string phone = "0712 345 678")
    {
        var form = new MultipartFormDataContent
        {
            { new StringContent(code), "code" },
            { new StringContent("8000"), "amount" },
            { new StringContent(phone), "phone" },
            { new StringContent((paidAt ?? DateTimeOffset.UtcNow.AddMinutes(-5)).ToString("O")), "paidAt" },
        };
        if (proof is { } p)
        {
            var file = new ByteArrayContent(p.Bytes);
            file.Headers.ContentType = new MediaTypeHeaderValue(p.Type);
            form.Add(file, "proof", p.Name);
        }

        return client.PostAsync($"{Mine}/{order}/payments", form, Ct);
    }

    [Fact]
    public async Task A_payer_reports_a_payment_once_and_finance_is_told_and_sees_the_proof()
    {
        var (finance, financeUser) = await factory.SignInAsAsync(Roles.FinanceAdmin);
        var (learner, order, reference) = await OrderAsync();
        var code = NewCode();

        var first = await PayAsync(learner, order, code.ToLowerInvariant(), proof: (Png, "mpesa.png", "image/png"));
        first.StatusCode.ShouldBe(HttpStatusCode.OK);
        var payment = await Body(first);
        (payment.GetProperty("code").GetString(), payment.GetProperty("phone").GetString(), payment.GetProperty("status").GetString(), payment.GetProperty("proofName").GetString())
            .ShouldBe((code, "+254712345678", "Submitted", "mpesa.png"));
        var id = payment.GetProperty("id").GetGuid();

        (await Body(await PayAsync(learner, order, code))).GetProperty("id").GetGuid().ShouldBe(id, "the same report again changes nothing");
        (await Body(await learner.GetAsync($"{Mine}/{order}", Ct))).GetProperty("status").GetString().ShouldBe("AwaitingConfirmation");
        (await Body(await learner.GetAsync($"{Mine}/{order}/payments", Ct))).GetArrayLength().ShouldBe(1);

        await factory.DispatchOutboxAsync();
        var email = factory.Emails.To(financeUser.Email).Single(m => m.Subject == $"Payment to check: {reference}, KES 8,000");
        email.HtmlBody.ShouldContain(code);
        email.HtmlBody.ShouldContain($"/staff/orders/{order}");

        (await Body(await finance.GetAsync($"/api/v1/admin/orders/{order}/payments", Ct))).GetArrayLength().ShouldBe(1);
        var proof = await finance.GetAsync($"/api/v1/admin/payments/{id}/proof", Ct);
        (proof.StatusCode, proof.Content.Headers.ContentType!.MediaType).ShouldBe((HttpStatusCode.OK, "image/png"));

        var (other, _, _) = await OrderAsync();
        var (_, otherOrder, _) = await OrderAsync();
        (await Code(await PayAsync(other, otherOrder, code))).ShouldBe("commerce.order_not_found", "only the payer or recipient reports");
        var (someoneElse, theirOrder, _) = await OrderAsync();
        var reused = await PayAsync(someoneElse, theirOrder, code);
        (reused.StatusCode, await Code(reused)).ShouldBe((HttpStatusCode.Conflict, "commerce.code_already_used"));
    }

    [Fact]
    public async Task Reports_are_checked_and_proof_must_be_a_real_image_or_pdf()
    {
        var (learner, order, _) = await OrderAsync();

        var bad = await PayAsync(learner, order, "12345", phone: "12345");
        bad.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await Body(bad)).GetProperty("errors").EnumerateObject().Select(p => p.Name).ShouldBe(["code", "phone"], ignoreOrder: true);

        var fake = await PayAsync(learner, order, NewCode(), proof: ("not an image"u8.ToArray(), "mpesa.png", "image/png"));
        (await Body(fake)).GetProperty("errors").GetProperty("proof")[0].GetString()!.ShouldNotBeNullOrEmpty();
        (await Body(await learner.GetAsync($"{Mine}/{order}", Ct))).GetProperty("status").GetString().ShouldBe("AwaitingPayment", "nothing was recorded");
    }

    [Fact]
    public async Task A_payment_made_in_time_counts_even_when_reported_after_the_invoice_expired()
    {
        var (learner, order, _) = await OrderAsync();
        var due = DateTimeOffset.UtcNow.AddMinutes(-30);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<PhronesisDbContext>().Database
                .ExecuteSqlAsync($"UPDATE commerce.orders SET due_at = {due}, issued_at = {due.AddDays(-3)} WHERE id = {order}", Ct);
        }

        (await Code(await PayAsync(learner, order, NewCode(), paidAt: due.AddMinutes(5)))).ShouldBe("commerce.order_expired_when_paid");
        (await PayAsync(learner, order, NewCode(), paidAt: due.AddHours(-1))).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await Body(await learner.GetAsync($"{Mine}/{order}", Ct))).GetProperty("status").GetString().ShouldBe("AwaitingConfirmation");
    }
}
