using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Phronesis.Api.Tests.Identity;
using Phronesis.Api.Tests.Infrastructure;
using Phronesis.Application.Authorization;
using Phronesis.Application.Features;
using Phronesis.Domain.Identity;
using Phronesis.Infrastructure.Persistence;
using Phronesis.Infrastructure.Persistence.Seeding;

namespace Phronesis.Api.Tests.Commerce;

/// <summary>Refunds, reconciliation against the Paybill statement, and CSV exports (P7.8).</summary>
[Collection(nameof(SharedDatabase))]
public sealed class FinanceReportTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
{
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

    private static string NewCode() => "S" + Guid.NewGuid().ToString("N")[..9].ToUpperInvariant();

    private static async Task<Guid> PlanAsync(HttpClient finance)
    {
        var plan = (await Body(await finance.PostAsJsonAsync("/api/v1/admin/plans", new
        {
            code = $"p-{Guid.NewGuid():N}"[..20], audience = "Learner", name = "Monthly", description = (string?)null, price = 8000m, duration = "P1M",
            entitlements = new object[] { new { key = "content.premium" } }, sortOrder = 0,
        }, Ct))).GetProperty("id").GetGuid();
        await finance.PostAsync($"/api/v1/admin/plans/{plan}/offer", null, Ct);
        return plan;
    }

    private static async Task<(Guid Order, string Reference)> OrderAsync(HttpClient payer, Guid plan)
    {
        var order = await Body(await payer.PostAsJsonAsync("/api/v1/me/orders", new { planId = plan }, Ct));
        return (order.GetProperty("id").GetGuid(), order.GetProperty("reference").GetString()!);
    }

    private async Task<Guid> PayAsync(HttpClient payer, Guid order, decimal amount, string code)
    {
        var form = new MultipartFormDataContent
        {
            { new StringContent(code), "code" },
            { new StringContent(amount.ToString(CultureInfo.InvariantCulture)), "amount" },
            { new StringContent("0712345678"), "phone" },
            { new StringContent(factory.Time.GetUtcNow().AddMinutes(-2).ToString("O")), "paidAt" },
        };
        return (await Body(await payer.PostAsync($"/api/v1/me/orders/{order}/payments", form, Ct))).GetProperty("id").GetGuid();
    }

    /// <summary>A learner's paid order for a month of premium, confirmed by <paramref name="finance"/>.</summary>
    private async Task<(HttpClient Learner, User User, Guid Order, string Reference, string Code)> PaidAsync(HttpClient finance, Guid plan, decimal confirmAs = 8000)
    {
        var (learner, user) = await factory.SignInAsAsync(Roles.Learner);
        var (order, reference) = await OrderAsync(learner, plan);
        var code = NewCode();
        var payment = await PayAsync(learner, order, 8000, code);
        (await finance.PostAsJsonAsync($"/api/v1/admin/payments/{payment}/confirm", new { amount = confirmAs, differenceReason = confirmAs == 8000 ? null : "Agreed" }, Ct))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        return (learner, user, order, reference, code);
    }

    [Fact]
    public async Task Finance_records_a_refund_that_ends_access_and_the_payer_is_told()
    {
        var (finance, _) = await factory.SignInAsAsync(Roles.FinanceAdmin);
        var plan = await PlanAsync(finance);
        var (learner, user, order, reference, _) = await PaidAsync(finance, plan);
        var refunds = $"/api/v1/admin/orders/{order}/refunds";
        var code = NewCode();

        var tooMuch = await finance.PostAsJsonAsync(refunds, new { amount = 9000, reason = "Unused", code, refundedAt = factory.Time.GetUtcNow(), endAccess = true }, Ct);
        tooMuch.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        var refunded = await Body(await finance.PostAsJsonAsync(refunds, new { amount = 8000, reason = "Bought by mistake.", code, refundedAt = factory.Time.GetUtcNow(), endAccess = true }, Ct));
        refunded.GetProperty("amountRefunded").GetDecimal().ShouldBe(8000m);
        var listed = (await Body(await finance.GetAsync(refunds, Ct))).EnumerateArray().Single();
        (listed.GetProperty("code").GetString(), listed.GetProperty("endedAccess").GetBoolean()).ShouldBe((code, true));

        (await Body(await learner.GetAsync("/api/v1/me/subscriptions", Ct))).EnumerateArray().Single().GetProperty("state").GetString().ShouldBe("Cancelled");
        (await Body(await learner.GetAsync("/api/v1/me/entitlements", Ct))).EnumerateArray().Single().GetProperty("state").GetString().ShouldBe("Revoked");
        (await Code(await finance.PostAsJsonAsync(refunds, new { amount = 1, reason = "Again", code = NewCode(), refundedAt = factory.Time.GetUtcNow(), endAccess = false }, Ct)))
            .ShouldBe("commerce.nothing_to_refund");

        await factory.DispatchOutboxAsync();
        var told = factory.Emails.To(user.Email).Single(m => m.Subject == $"Refund for {reference}");
        told.HtmlBody.ShouldContain(code);
        told.HtmlBody.ShouldContain("Bought by mistake.");

        // The same M-PESA code can't be recorded twice, and finance can't refund their own order.
        var (_, _, other, _, _) = await PaidAsync(finance, plan);
        (await Code(await finance.PostAsJsonAsync($"/api/v1/admin/orders/{other}/refunds", new { amount = 100, reason = "x", code, refundedAt = factory.Time.GetUtcNow(), endAccess = false }, Ct)))
            .ShouldBe("commerce.refund_code_taken");
        var (self, _) = await factory.SignInAsAsync(Roles.FinanceAdmin, Roles.Learner);
        var (own, _) = await OrderAsync(self, plan);
        (await Code(await self.PostAsJsonAsync($"/api/v1/admin/orders/{own}/refunds", new { amount = 100, reason = "x", code = NewCode(), refundedAt = factory.Time.GetUtcNow(), endAccess = false }, Ct)))
            .ShouldBe("commerce.own_refund");
    }

    [Fact]
    public async Task The_paybill_statement_is_reconciled_problems_first_and_downloads_as_csv()
    {
        var (finance, _) = await factory.SignInAsAsync(Roles.FinanceAdmin);
        var plan = await PlanAsync(finance);
        var matched = await PaidAsync(finance, plan);
        var differs = await PaidAsync(finance, plan);
        var missing = await PaidAsync(finance, plan);
        var (waitingLearner, _) = await factory.SignInAsAsync(Roles.Learner);
        var (waitingOrder, _) = await OrderAsync(waitingLearner, plan);
        var waitingCode = NewCode();
        await PayAsync(waitingLearner, waitingOrder, 8000, waitingCode);
        var (silentLearner, _) = await factory.SignInAsAsync(Roles.Learner);
        var (silentOrder, silentReference) = await OrderAsync(silentLearner, plan);
        var silentCode = NewCode();
        var refundCode = NewCode();
        (await finance.PostAsJsonAsync($"/api/v1/admin/orders/{differs.Order}/refunds",
            new { amount = 500, reason = "Goodwill", code = refundCode, refundedAt = factory.Time.GetUtcNow(), endAccess = false }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        var eat = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(3));
        string At(int minutes) => eat.AddMinutes(minutes).ToString("dd-MM-yyyy HH:mm:ss", CultureInfo.InvariantCulture);
        var statement = new StringBuilder()
            .AppendLine("Organization Name,Phronesis Homeschool")
            .AppendLine("Receipt No.,Completion Time,Details,Transaction Status,Paid In,Withdrawn,Balance,Other Party Info,A/C No.")
            .AppendLine($"{matched.Code},{At(-30)},Pay Bill from 2547******78,Completed,\"8,000.00\",,,2547******78 - A,{matched.Reference}")
            .AppendLine($"{differs.Code},{At(-20)},Pay Bill from 2547******79,Completed,7000.00,,,2547******79 - B,{differs.Reference}")
            .AppendLine($"{waitingCode},{At(-10)},Pay Bill from 2547******80,Completed,8000.00,,,2547******80 - C,X")
            .AppendLine($"{silentCode},{At(-5)},Pay Bill from 2547******81,Completed,8000.00,,,2547******81 - D,{silentReference.ToLowerInvariant()}")
            .AppendLine($"{refundCode},{At(5)},Business Payment to 2547******79,Completed,,-500.00,,2547******79 - B,")
            .AppendLine($"{NewCode()},{At(6)},Pay Bill Charges,Completed,,-33.00,,,")
            .AppendLine($"{NewCode()},{At(30)},Pay Bill from 2547******82,Completed,100.00,,,2547******82 - E,")
            .ToString();

        HttpContent Upload(string text) => new MultipartFormDataContent
        {
            { new ByteArrayContent(Encoding.UTF8.GetBytes(text)) { Headers = { ContentType = new("text/csv") } }, "statement", "statement.csv" },
        };

        var report = await Body(await finance.PostAsync("/api/v1/admin/reconciliation", Upload(statement), Ct));
        report.GetProperty("statementLines").GetInt32().ShouldBe(7);
        report.GetProperty("paidIn").GetDecimal().ShouldBe(31100m);
        var lines = report.GetProperty("lines").EnumerateArray().ToList();
        string Outcome(string code) => lines.Single(l => l.GetProperty("code").GetString() == code).GetProperty("outcome").GetString()!;
        Outcome(matched.Code).ShouldBe("Matched");
        Outcome(differs.Code).ShouldBe("AmountDiffers");
        Outcome(waitingCode).ShouldBe("AwaitingCheck");
        Outcome(missing.Code).ShouldBe("MissingFromStatement");
        Outcome(refundCode).ShouldBe("RefundMatched");
        var silent = lines.Single(l => l.GetProperty("code").GetString() == silentCode);
        (silent.GetProperty("outcome").GetString(), silent.GetProperty("reference").GetString(), silent.GetProperty("orderId").GetGuid())
            .ShouldBe(("NotReported", silentReference, silentOrder), "the account number names the invoice");
        lines.ShouldNotContain(l => l.GetProperty("statementAmount").ValueKind == JsonValueKind.Number && l.GetProperty("statementAmount").GetDecimal() == 33m, "bank charges aren't refunds");
        lines.First().GetProperty("outcome").GetString().ShouldNotBe("Matched", "problems come first");

        var csv = await finance.PostAsync("/api/v1/admin/reconciliation?format=csv", Upload(statement), Ct);
        csv.Content.Headers.ContentType!.MediaType.ShouldBe("text/csv");
        var text = Encoding.UTF8.GetString(await csv.Content.ReadAsByteArrayAsync(Ct));
        text.ShouldContain($"MissingFromStatement,{missing.Code}");

        var refused = await finance.PostAsync("/api/v1/admin/reconciliation", Upload("Name,Email\nMary,mary@example.test"), Ct);
        (refused.StatusCode, (await Body(refused)).GetProperty("errors").TryGetProperty("file", out _)).ShouldBe((HttpStatusCode.BadRequest, true));
    }

    [Fact]
    public async Task Orders_payments_and_refunds_export_as_csv_for_a_period()
    {
        var (finance, _) = await factory.SignInAsAsync(Roles.FinanceAdmin);
        var plan = await PlanAsync(finance);
        var paid = await PaidAsync(finance, plan);
        var refundCode = NewCode();
        await finance.PostAsJsonAsync($"/api/v1/admin/orders/{paid.Order}/refunds",
            new { amount = 1000, reason = "=cmd|' /C calc'!A0", code = refundCode, refundedAt = factory.Time.GetUtcNow(), endAccess = false }, Ct);

        var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(3)).DateTime);
        async Task<string> Export(string kind)
        {
            var response = await finance.GetAsync($"/api/v1/admin/finance-exports/{kind}?from={today.AddDays(-1):yyyy-MM-dd}&to={today:yyyy-MM-dd}", Ct);
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
            response.Content.Headers.ContentDisposition!.FileNameStar.ShouldStartWith($"Phronesis {kind.ToLowerInvariant()}");
            return Encoding.UTF8.GetString(await response.Content.ReadAsByteArrayAsync(Ct));
        }

        (await Export("Orders")).ShouldContain($"{paid.Reference},");
        (await Export("Payments")).ShouldContain($"{paid.Code},{paid.Reference}");
        var refunds = await Export("Refunds");
        refunds.ShouldContain($"{refundCode},{paid.Reference}");
        refunds.ShouldContain("'=cmd", Case.Sensitive, "formulas are defused");

        (await finance.GetAsync($"/api/v1/admin/finance-exports/Orders?from={today:yyyy-MM-dd}&to={today.AddDays(-1):yyyy-MM-dd}", Ct))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }
}
