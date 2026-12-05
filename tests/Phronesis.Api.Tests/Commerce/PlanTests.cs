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

namespace Phronesis.Api.Tests.Commerce;

/// <summary>Plans as data (P7.1): Finance sets them up and puts them on sale; anyone compares those on sale.</summary>
[Collection(nameof(SharedDatabase))]
public sealed class PlanTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
{
    private const string Plans = "/api/v1/admin/plans";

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

    private static string NewCode() => $"plan-{Guid.NewGuid():N}"[..20];

    private static object Month(string code) => new
    {
        code,
        audience = "Learner",
        name = "Monthly",
        description = "Every premium resource for a month, with four live sessions.",
        price = 8000,
        duration = "P1M",
        entitlements = new object[] { new { key = "content.premium" }, new { key = "class.session_credits", quantity = 4 } },
        sortOrder = 2,
    };

    [Fact]
    public async Task Finance_sets_up_a_plan_puts_it_on_sale_and_anyone_sees_it_until_it_is_withdrawn()
    {
        var (finance, _) = await factory.SignInAsAsync(Roles.FinanceAdmin);
        var anyone = factory.CreateClient();
        var code = NewCode();

        var created = await Body(await finance.PostAsJsonAsync(Plans, Month(code), Ct));
        var id = created.GetProperty("id").GetGuid();
        (created.GetProperty("status").GetString(), created.GetProperty("currency").GetString(), created.GetProperty("price").GetDecimal()).ShouldBe(("Draft", "KES", 8000m));
        (await Body(await finance.PostAsJsonAsync(Plans, Month(code), Ct))).GetProperty("code").GetString().ShouldBe("commerce.plan_code_taken");

        async Task<bool> Listed() => (await Body(await anyone.GetAsync("/api/v1/plans?audience=Learner", Ct)))
            .EnumerateArray().Any(p => p.GetProperty("code").GetString() == code);
        (await Listed()).ShouldBeFalse("drafts aren't shown");

        (await finance.PostAsync($"{Plans}/{id}/offer", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await Listed()).ShouldBeTrue();

        var changed = await Body(await finance.PutAsJsonAsync($"{Plans}/{id}", new
        {
            name = "Monthly",
            description = (string?)null,
            price = 8500,
            duration = "P30D",
            entitlements = new object[] { new { key = "content.premium", grades = new[] { 8, 7 } } },
            sortOrder = 2,
        }, Ct));
        (changed.GetProperty("price").GetDecimal(), changed.GetProperty("duration").GetString()).ShouldBe((8500m, "P30D"));
        changed.GetProperty("entitlements")[0].GetProperty("grades").EnumerateArray().Select(g => g.GetInt32()).ShouldBe([7, 8]);

        (await finance.PostAsync($"{Plans}/{id}/withdraw", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await Listed()).ShouldBeFalse("withdrawn plans aren't sold");
        (await Body(await finance.GetAsync($"{Plans}?status=Withdrawn", Ct))).EnumerateArray().Any(p => p.GetProperty("id").GetGuid() == id).ShouldBeTrue();
    }

    [Fact]
    public async Task Terms_are_checked_field_by_field()
    {
        var (finance, _) = await factory.SignInAsAsync(Roles.FinanceAdmin);
        var response = await finance.PostAsJsonAsync(Plans, new
        {
            code = NewCode(),
            audience = "Teacher",
            name = "Licence",
            price = 99.5,
            duration = "P1M2D",
            entitlements = new object[] { new { key = "content.premium" } },
            sortOrder = 0,
        }, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var errors = (await Body(response)).GetProperty("errors");
        errors.EnumerateObject().Select(e => e.Name).ShouldBe(["price", "duration", "entitlements"], ignoreOrder: true);
    }
}
