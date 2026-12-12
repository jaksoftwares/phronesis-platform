using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Phronesis.Api.Tests.Content;
using Phronesis.Api.Tests.Identity;
using Phronesis.Api.Tests.Infrastructure;
using Phronesis.Application.Authorization;
using Phronesis.Application.Features;
using Phronesis.Domain.People;
using Phronesis.Infrastructure.Persistence;
using Phronesis.Infrastructure.Persistence.Seeding;

namespace Phronesis.Api.Tests.Commerce;

/// <summary>Buyers, the cart and checkout (P7.13): a buyer account with phone and county, one invoice per cart.</summary>
[Collection(nameof(SharedDatabase))]
public sealed class StoreCartTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
{
    private const string Resources = "/api/v1/admin/resources";
    private const string Review = "/api/v1/admin/content-review";
    private const string Curriculum = "/api/v1/admin/curriculum";
    private const string Admin = "/api/v1/admin/store/products";
    private const string Cart = "/api/v1/me/cart";
    private const string Details = "/api/v1/me/buyer-details";
    private const string Orders = "/api/v1/me/orders";

    private static readonly string[] AllChecks = ["CurriculumFit", "Accuracy", "Language", "Rights", "Safeguarding"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SeedRunner>().RunAsync(Ct);
        await SetFlagAsync("exam-store", true);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task SetFlagAsync(string key, bool enabled)
    {
        await InDb(db => db.Database.ExecuteSqlAsync($"UPDATE admin.feature_flags SET enabled = {enabled} WHERE key = {key}", Ct));
        factory.Services.GetRequiredService<IFeatureFlags>().Invalidate();
    }

    private async Task InDb(Func<PhronesisDbContext, Task> work)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await work(scope.ServiceProvider.GetRequiredService<PhronesisDbContext>());
    }

    private static async Task<JsonElement> Body(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    private static async Task<string?> Code(HttpResponseMessage response) => (await Body(response)).GetProperty("code").GetString();

    private static async Task<JsonElement> Ok(Task<HttpResponseMessage> request)
    {
        using var response = await request;
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return await Body(response);
    }

    private async Task<Guid> PaperAsync(HttpClient manager, string subject, string title)
    {
        var id = (await Body(await manager.PostAsJsonAsync(Resources, new { type = "PastPaper", title }, Ct))).GetProperty("id").GetGuid();
        await manager.PutAsJsonAsync($"{Resources}/{id}/classification", new { grades = new[] { 8 }, subjects = new[] { subject }, tags = Array.Empty<string>() }, Ct);
        (await Pdfs.UploadAsync(manager, Resources, id, 4, Ct)).EnsureSuccessStatusCode();
        (await manager.PutAsJsonAsync($"{Resources}/{id}/exam", new { kind = "EndOfTerm", year = 2026, term = 2, paperNumber = 1, durationMinutes = 150, totalMarks = 100 }, Ct))
            .EnsureSuccessStatusCode();
        await manager.PostAsJsonAsync($"{Resources}/{id}/submit", new { }, Ct);
        var (reviewer, _) = await factory.SignInAsAsync(Roles.AcademicReviewer);
        await reviewer.PostAsync($"{Review}/{id}/start", null, Ct);
        await reviewer.PutAsJsonAsync($"{Review}/{id}/checks", new { checks = AllChecks }, Ct);
        (await reviewer.PostAsJsonAsync($"{Review}/{id}/approve", new { publish = true }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        return id;
    }

    /// <summary>A listed product over these papers.</summary>
    private static async Task<Guid> ProductAsync(HttpClient manager, string title, string kind, Guid[] papers, decimal price)
    {
        var product = await Ok(manager.PostAsJsonAsync(Admin, new { title = $"{title} {Guid.NewGuid():N}"[..40], kind, paperIds = papers, price }, Ct));
        var id = product.GetProperty("id").GetGuid();
        await Ok(manager.PostAsync($"{Admin}/{id}/list", null, Ct));
        return id;
    }

    /// <summary>Two papers in one subject: each sold alone, and a bundle holding both.</summary>
    private async Task<(HttpClient Manager, Guid First, Guid Second, Guid Bundle)> CatalogueAsync()
    {
        var (manager, _) = await factory.SignInAsAsync(Roles.ContentManager);
        var subject = $"sc_{Guid.NewGuid():N}"[..20];
        await manager.PostAsJsonAsync($"{Curriculum}/subjects", new { code = subject, name = "Chemistry" }, Ct);
        await manager.PutAsJsonAsync($"{Curriculum}/grades/8/subjects/{subject}", new { offered = true }, Ct);
        var p1 = await PaperAsync(manager, subject, "Chemistry Paper 1");
        var p2 = await PaperAsync(manager, subject, "Chemistry Paper 2");
        return (manager,
            await ProductAsync(manager, "Chemistry Paper 1", "Paper", [p1], 150),
            await ProductAsync(manager, "Chemistry Paper 2", "Paper", [p2], 300),
            await ProductAsync(manager, "Chemistry set", "SubjectBundle", [p1, p2], 400));
    }

    [Fact]
    public async Task A_buyer_fills_a_cart_and_checks_it_out_into_one_invoice()
    {
        var (_, first, second, bundle) = await CatalogueAsync();
        var (buyer, _) = await factory.SignInAsAsync(Roles.Buyer);

        var empty = await Ok(buyer.GetAsync(Cart, Ct));
        (empty.GetProperty("lines").GetArrayLength(), empty.GetProperty("hasBuyerDetails").GetBoolean(), empty.GetProperty("canCheckOut").GetBoolean())
            .ShouldBe((0, false, false));

        var cart = await Ok(buyer.PostAsJsonAsync($"{Cart}/items", new { productIds = new[] { first, second, Guid.NewGuid() } }, Ct));
        (cart.GetProperty("lines").GetArrayLength(), cart.GetProperty("total").GetDecimal()).ShouldBe((2, 450m), "unknown products are skipped");
        cart = await Ok(buyer.PostAsJsonAsync($"{Cart}/items", new { productIds = new[] { first } }, Ct));
        cart.GetProperty("lines").GetArrayLength().ShouldBe(2, "each product is in the cart once");
        (await Code(await buyer.PostAsJsonAsync($"{Cart}/items", new { productIds = new[] { Guid.NewGuid() } }, Ct))).ShouldBe("store.product_not_on_sale");

        (await Code(await buyer.PostAsJsonAsync($"{Cart}/checkout", new { }, Ct))).ShouldBe("store.buyer_details_needed");
        (await buyer.PutAsJsonAsync(Details, new { phoneNumber = "12345", countyCode = 47 }, Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await buyer.PutAsJsonAsync(Details, new { phoneNumber = "0712 345 678", countyCode = 99 }, Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var details = await Ok(buyer.PutAsJsonAsync(Details, new { phoneNumber = "0712 345 678", countyCode = 47 }, Ct));
        (details.GetProperty("phoneNumber").GetString(), details.GetProperty("countyCode").GetInt32(), details.GetProperty("saved").GetBoolean())
            .ShouldBe(("+254712345678", 47, true));

        cart = await Ok(buyer.PostAsJsonAsync($"{Cart}/items", new { productIds = new[] { bundle } }, Ct));
        (cart.GetProperty("overlaps").GetArrayLength(), cart.GetProperty("canCheckOut").GetBoolean()).ShouldBe((2, false), "the bundle repeats both papers");
        (await Code(await buyer.PostAsJsonAsync($"{Cart}/checkout", new { }, Ct))).ShouldBe("store.cart_overlap");
        cart = await Ok(buyer.DeleteAsync($"{Cart}/items/{bundle}", Ct));
        (cart.GetProperty("overlaps").GetArrayLength(), cart.GetProperty("canCheckOut").GetBoolean()).ShouldBe((0, true));

        var order = await Ok(buyer.PostAsJsonAsync($"{Cart}/checkout", new { }, Ct));
        var reference = order.GetProperty("reference").GetString()!;
        (order.GetProperty("status").GetString(), order.GetProperty("total").GetDecimal()).ShouldBe(("AwaitingPayment", 450m));
        order.GetProperty("items").EnumerateArray().Select(i => (i.GetProperty("type").GetString(), i.GetProperty("total").GetDecimal()))
            .ShouldBe([("StoreProduct", 150m), ("StoreProduct", 300m)]);
        order.GetProperty("pay").GetProperty("account").GetString().ShouldBe(reference);

        (await Ok(buyer.GetAsync(Cart, Ct))).GetProperty("lines").GetArrayLength().ShouldBe(0, "checking out empties the cart");
        (await Code(await buyer.PostAsJsonAsync($"{Cart}/checkout", new { }, Ct))).ShouldBe("store.cart_empty");
        (await Ok(buyer.GetAsync($"{Orders}/{order.GetProperty("id").GetGuid()}", Ct))).GetProperty("reference").GetString().ShouldBe(reference);
    }

    [Fact]
    public async Task A_product_taken_off_sale_stays_in_the_cart_but_stops_checkout()
    {
        var (manager, first, second, _) = await CatalogueAsync();
        var (buyer, _) = await factory.SignInAsAsync(Roles.Buyer);
        await Ok(buyer.PutAsJsonAsync(Details, new { phoneNumber = "0722000111", countyCode = 1 }, Ct));
        await Ok(buyer.PostAsJsonAsync($"{Cart}/items", new { productIds = new[] { first, second } }, Ct));

        await Ok(manager.PostAsync($"{Admin}/{second}/retire", null, Ct));
        var cart = await Ok(buyer.GetAsync(Cart, Ct));
        cart.GetProperty("lines").EnumerateArray().Select(l => l.GetProperty("available").GetBoolean()).ShouldBe([true, false]);
        (cart.GetProperty("total").GetDecimal(), cart.GetProperty("canCheckOut").GetBoolean()).ShouldBe((150m, false));
        (await Code(await buyer.PostAsJsonAsync($"{Cart}/checkout", new { }, Ct))).ShouldBe("store.cart_item_unavailable");
        (await Code(await buyer.PostAsJsonAsync($"{Cart}/items", new { productIds = new[] { second } }, Ct))).ShouldBe("store.product_not_on_sale");

        await Ok(buyer.DeleteAsync($"{Cart}/items/{second}", Ct));
        (await Ok(buyer.PostAsJsonAsync($"{Cart}/checkout", new { }, Ct))).GetProperty("total").GetDecimal().ShouldBe(150m);
    }

    [Fact]
    public async Task A_guardian_is_offered_their_profile_details_and_buys_only_for_their_own_learners()
    {
        var (_, first, _, _) = await CatalogueAsync();
        var (guardian, guardianUser) = await factory.SignInAsAsync(Roles.Guardian);
        var profile = GuardianProfile.Create(guardianUser.Id, 22, "0733 111 222").Value;
        await InDb(db => { db.Add(profile); return db.SaveChangesAsync(Ct); });

        var offered = await Ok(guardian.GetAsync(Details, Ct));
        (offered.GetProperty("name").GetString(), offered.GetProperty("phoneNumber").GetString(), offered.GetProperty("countyCode").GetInt32(), offered.GetProperty("saved").GetBoolean())
            .ShouldBe((guardianUser.DisplayName, "+254733111222", 22, false));
        (await Ok(guardian.GetAsync(Cart, Ct))).GetProperty("hasBuyerDetails").GetBoolean().ShouldBeFalse("offered details still have to be saved");

        await Ok(guardian.PutAsJsonAsync(Details, new { phoneNumber = "0733 111 222", countyCode = 22 }, Ct));
        await Ok(guardian.PostAsJsonAsync($"{Cart}/items", new { productIds = new[] { first } }, Ct));
        (await Code(await guardian.PostAsJsonAsync($"{Cart}/checkout", new { forLearnerId = Guid.NewGuid() }, Ct))).ShouldBe("commerce.not_your_learner");
        (await Ok(guardian.GetAsync(Cart, Ct))).GetProperty("lines").GetArrayLength().ShouldBe(1, "a refused checkout keeps the cart");
    }

    [Fact]
    public async Task Invoices_open_with_the_store_alone_but_plans_still_need_the_plans_module()
    {
        var (_, first, _, _) = await CatalogueAsync();
        var (buyer, _) = await factory.SignInAsAsync(Roles.Buyer);
        await SetFlagAsync("plans", false);
        try
        {
            await Ok(buyer.PutAsJsonAsync(Details, new { phoneNumber = "0711222333", countyCode = 30 }, Ct));
            await Ok(buyer.PostAsJsonAsync($"{Cart}/items", new { productIds = new[] { first } }, Ct));
            var order = await Ok(buyer.PostAsJsonAsync($"{Cart}/checkout", new { }, Ct));
            (await buyer.GetAsync(Orders, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
            (await buyer.GetAsync($"{Orders}/{order.GetProperty("id").GetGuid()}/invoice", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
            (await buyer.PostAsJsonAsync(Orders, new { planId = Guid.NewGuid() }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await Code(await buyer.PostAsJsonAsync(Orders, new { planId = Guid.NewGuid() }, Ct))).ShouldBe("common.not_found");
        }
        finally
        {
            await SetFlagAsync("plans", true);
        }

        await SetFlagAsync("exam-store", false);
        try
        {
            (await buyer.GetAsync(Cart, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound, "the cart is part of the store");
        }
        finally
        {
            await SetFlagAsync("exam-store", true);
        }
    }
}
