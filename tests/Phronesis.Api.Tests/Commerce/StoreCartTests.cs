using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Phronesis.Api.Tests.Content;
using Phronesis.Api.Tests.Identity;
using Phronesis.Api.Tests.Infrastructure;
using Phronesis.Application.Authorization;
using Phronesis.Application.Features;
using Phronesis.Domain.Commerce;
using Phronesis.Domain.People;
using Phronesis.Infrastructure.Persistence;
using Phronesis.Infrastructure.Persistence.Seeding;

namespace Phronesis.Api.Tests.Commerce;

/// <summary>Buyers, the cart and checkout (P7.13), and what a confirmed payment grants (P7.14).</summary>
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
    private const string Payments = "/api/v1/admin/payments";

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

    private async Task<Guid> PaperAsync(HttpClient manager, string subject, string title, Guid? scheme = null)
    {
        var id = (await Body(await manager.PostAsJsonAsync(Resources, new { type = scheme is null && title.EndsWith("scheme", StringComparison.Ordinal) ? "MarkingScheme" : "PastPaper", title }, Ct))).GetProperty("id").GetGuid();
        await manager.PutAsJsonAsync($"{Resources}/{id}/classification", new { grades = new[] { 8 }, subjects = new[] { subject }, tags = Array.Empty<string>() }, Ct);
        (await Pdfs.UploadAsync(manager, Resources, id, 4, Ct)).EnsureSuccessStatusCode();
        if (!title.EndsWith("scheme", StringComparison.Ordinal))
        {
            (await manager.PutAsJsonAsync($"{Resources}/{id}/exam", new { kind = "EndOfTerm", year = 2026, term = 2, paperNumber = 1, durationMinutes = 150, totalMarks = 100 }, Ct))
                .EnsureSuccessStatusCode();
        }

        if (scheme is { } linked)
        {
            (await manager.PutAsJsonAsync($"{Resources}/{id}/marking-scheme", new { markingSchemeId = linked }, Ct)).EnsureSuccessStatusCode();
        }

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

    private static string NewCode() => "S" + Guid.NewGuid().ToString("N")[..9].ToUpperInvariant();

    /// <summary>Reports paying the order in full and has finance confirm it.</summary>
    private async Task PayAndConfirmAsync(HttpClient payer, Guid order, decimal amount)
    {
        var form = new MultipartFormDataContent
        {
            { new StringContent(NewCode()), "code" },
            { new StringContent(amount.ToString(System.Globalization.CultureInfo.InvariantCulture)), "amount" },
            { new StringContent("0712345678"), "phone" },
            { new StringContent(factory.Time.GetUtcNow().AddMinutes(-2).ToString("O")), "paidAt" },
        };
        var payment = (await Ok(payer.PostAsync($"{Orders}/{order}/payments", form, Ct))).GetProperty("id").GetGuid();
        var (finance, _) = await factory.SignInAsAsync(Roles.FinanceAdmin);
        (await Ok(finance.PostAsJsonAsync($"{Payments}/{payment}/confirm", new { }, Ct))).GetProperty("status").GetString().ShouldBe("Paid");
    }

    private async Task<List<(Guid User, string Key, bool Revoked)>> GrantsAsync(Guid order)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<PhronesisDbContext>().Set<Entitlement>()
                .Where(e => e.SourceId == order).ToListAsync(Ct))
            .Select(e => (e.UserId, e.Key, e.RevokedAt is not null)).ToList();
    }

    private async Task<List<Guid>> PapersOfAsync(Guid product)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<PhronesisDbContext>().Set<StoreProduct>().SingleAsync(p => p.Id == product, Ct)).PaperIds.ToList();
    }

    [Fact]
    public async Task A_confirmed_payment_gives_a_guardian_and_their_learner_each_paper_for_good_until_refunded()
    {
        var (_, _, _, bundle) = await CatalogueAsync();
        var (_, learnerUser) = await factory.SignInAsAsync(Roles.Learner);
        var (guardian, guardianUser) = await factory.SignInAsAsync(Roles.Guardian);
        var profile = LearnerProfile.Create(learnerUser.Id, $"PH26-{RandomNumberGenerator.GetInt32(100000, 999999)}", new DateOnly(2013, 5, 4), 8, 47,
            ["mathematics"], DateTimeOffset.UtcNow, DateOnly.FromDateTime(DateTime.UtcNow)).Value;
        profile.ClearDomainEvents();
        var link = GuardianLink.InviteGuardian(profile.Id, $"g{Guid.NewGuid():N}@example.test", DateTimeOffset.UtcNow);
        link.AcceptAsGuardian(guardianUser.Id, Relationship.Mother, true, DateTimeOffset.UtcNow).IsSuccess.ShouldBeTrue();
        link.ClearDomainEvents();
        await InDb(db => { db.Add(profile); db.Add(link); return db.SaveChangesAsync(Ct); });

        await Ok(guardian.PutAsJsonAsync(Details, new { phoneNumber = "0733 444 555", countyCode = 22 }, Ct));
        await Ok(guardian.PostAsJsonAsync($"{Cart}/items", new { productIds = new[] { bundle } }, Ct));
        var order = await Ok(guardian.PostAsJsonAsync($"{Cart}/checkout", new { forLearnerId = profile.Id }, Ct));
        var orderId = order.GetProperty("id").GetGuid();
        (await GrantsAsync(orderId)).ShouldBeEmpty("nothing is granted before the payment is confirmed");

        await PayAndConfirmAsync(guardian, orderId, 400);

        var papers = await PapersOfAsync(bundle);
        var expected = from user in new[] { learnerUser.Id, guardianUser.Id } from paper in papers select (user, EntitlementCatalogue.StorePaper(paper), false);
        (await GrantsAsync(orderId)).ShouldBe(expected, ignoreOrder: true);

        await factory.DispatchOutboxAsync();
        var reference = order.GetProperty("reference").GetString()!;
        foreach (var email in new[] { guardianUser.Email, learnerUser.Email })
        {
            var ready = factory.Emails.To(email).Single(m => m.Subject == "Your papers are ready");
            ready.HtmlBody.ShouldContain(reference);
            ready.HtmlBody.ShouldContain("/account/purchases");
        }

        var (finance, _) = await factory.SignInAsAsync(Roles.FinanceAdmin);
        await Ok(finance.PostAsJsonAsync($"/api/v1/admin/orders/{orderId}/refunds",
            new { amount = 400, reason = "Bought by mistake", code = NewCode(), refundedAt = factory.Time.GetUtcNow(), endAccess = true }, Ct));
        (await GrantsAsync(orderId)).ShouldAllBe(g => g.Revoked, "a refund that ends access takes the papers back");
    }

    [Fact]
    public async Task A_buyer_paying_for_themselves_holds_the_papers_once_paid_in_full()
    {
        var (_, first, second, _) = await CatalogueAsync();
        var (buyer, buyerUser) = await factory.SignInAsAsync(Roles.Buyer);
        await Ok(buyer.PutAsJsonAsync(Details, new { phoneNumber = "0700111222", countyCode = 3 }, Ct));
        await Ok(buyer.PostAsJsonAsync($"{Cart}/items", new { productIds = new[] { first, second } }, Ct));
        var orderId = (await Ok(buyer.PostAsJsonAsync($"{Cart}/checkout", new { }, Ct))).GetProperty("id").GetGuid();

        await PayAndConfirmAsync(buyer, orderId, 450);

        var papers = (await PapersOfAsync(first)).Concat(await PapersOfAsync(second));
        (await GrantsAsync(orderId)).ShouldBe(papers.Select(p => (buyerUser.Id, EntitlementCatalogue.StorePaper(p), false)), ignoreOrder: true);
    }

    [Fact]
    public async Task A_buyer_views_and_downloads_personalised_copies_within_the_products_limit()
    {
        var (manager, _) = await factory.SignInAsAsync(Roles.ContentManager);
        var subject = $"sd_{Guid.NewGuid():N}"[..20];
        await manager.PostAsJsonAsync($"{Curriculum}/subjects", new { code = subject, name = "Biology" }, Ct);
        await manager.PutAsJsonAsync($"{Curriculum}/grades/8/subjects/{subject}", new { offered = true }, Ct);
        var paper = await PaperAsync(manager, subject, "Biology Paper 1");
        var product = (await Ok(manager.PostAsJsonAsync(Admin, new
        {
            title = $"Biology Paper 1 {Guid.NewGuid():N}"[..30], kind = "Paper", paperIds = new[] { paper }, price = 120, downloadLimit = 2, linkMinutes = 5,
        }, Ct)));
        (product.GetProperty("downloadLimit").GetInt32(), product.GetProperty("linkMinutes").GetInt32()).ShouldBe((2, 5));
        var productId = product.GetProperty("id").GetGuid();
        await Ok(manager.PostAsync($"{Admin}/{productId}/list", null, Ct));

        var (buyer, buyerUser) = await factory.SignInAsAsync(Roles.Buyer);
        (await Ok(buyer.GetAsync("/api/v1/me/purchases", Ct))).GetArrayLength().ShouldBe(0);
        (await Code(await buyer.GetAsync($"/api/v1/me/purchases/{paper}/link", Ct))).ShouldBe("store.paper_not_held");
        await Ok(buyer.PutAsJsonAsync(Details, new { phoneNumber = "0711 000 222", countyCode = 47 }, Ct));
        await Ok(buyer.PostAsJsonAsync($"{Cart}/items", new { productIds = new[] { productId } }, Ct));
        var order = await Ok(buyer.PostAsJsonAsync($"{Cart}/checkout", new { }, Ct));
        var orderId = order.GetProperty("id").GetGuid();
        var reference = order.GetProperty("reference").GetString()!;
        await PayAndConfirmAsync(buyer, orderId, 120);

        var held = (await Ok(buyer.GetAsync("/api/v1/me/purchases", Ct))).EnumerateArray().Single();
        (held.GetProperty("paperId").GetGuid(), held.GetProperty("orderReference").GetString(), held.GetProperty("downloadLimit").GetInt32(),
            held.GetProperty("downloadsLeft").GetInt32(), held.GetProperty("available").GetBoolean()).ShouldBe((paper, reference, 2, 2, true));
        held.GetProperty("exam").GetProperty("year").GetInt32().ShouldBe(2026);

        async Task<HttpResponseMessage> Open(string mode)
        {
            var link = await Ok(buyer.GetAsync($"/api/v1/me/purchases/{paper}/link?mode={mode}", Ct));
            (link.GetProperty("expiresAt").GetDateTimeOffset() - DateTimeOffset.UtcNow).TotalMinutes.ShouldBeLessThanOrEqualTo(5.1);
            return await factory.CreateClient().GetAsync(link.GetProperty("url").GetString(), Ct);
        }

        using var viewed = await Open("View");
        viewed.StatusCode.ShouldBe(HttpStatusCode.OK);
        viewed.Content.Headers.ContentDisposition.ShouldBeNull("viewing shows the paper in the browser");
        var text = Pdfs.Text(await viewed.Content.ReadAsByteArrayAsync(Ct));
        foreach (var expected in new[] { $"Licensed to {buyerUser.DisplayName}", buyerUser.Email, "+254711000222", $"Order {reference}", "Do not share" })
        {
            text.ShouldContain(expected);
        }

        Pdfs.PageCount(await viewed.Content.ReadAsByteArrayAsync(Ct)).ShouldBe(4, "the whole paper, not the preview");
        (await Open("Download")).Content.Headers.ContentDisposition!.DispositionType.ShouldBe("attachment");
        (await Open("Download")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await Code(await buyer.GetAsync($"/api/v1/me/purchases/{paper}/link?mode=Download", Ct))).ShouldBe("store.download_limit");
        (await Open("View")).StatusCode.ShouldBe(HttpStatusCode.OK, "viewing isn't counted");
        (await Ok(buyer.GetAsync("/api/v1/me/purchases", Ct)))[0].GetProperty("downloadsLeft").GetInt32().ShouldBe(0);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var logged = await scope.ServiceProvider.GetRequiredService<PhronesisDbContext>().Set<StoreDownload>()
                .Where(d => d.OrderId == orderId).Select(d => d.Mode).ToListAsync(Ct);
            logged.ShouldBe([StoreFileMode.View, StoreFileMode.Download, StoreFileMode.Download, StoreFileMode.View], ignoreOrder: true);
        }

        // A purchase link opens only through the purchases route; a library link never opens a purchase.
        var token = (await Ok(buyer.GetAsync($"/api/v1/me/purchases/{paper}/link", Ct))).GetProperty("url").GetString()!.Split('/').Last();
        (await factory.CreateClient().GetAsync($"/api/v1/files/resources/{token}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        var (finance, _) = await factory.SignInAsAsync(Roles.FinanceAdmin);
        await Ok(finance.PostAsJsonAsync($"/api/v1/admin/orders/{orderId}/refunds",
            new { amount = 120, reason = "Wrong paper", code = NewCode(), refundedAt = factory.Time.GetUtcNow(), endAccess = true }, Ct));
        (await factory.CreateClient().GetAsync($"/api/v1/files/purchases/{token}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound, "a refund closes links already issued");
        (await Ok(buyer.GetAsync("/api/v1/me/purchases", Ct))).GetArrayLength().ShouldBe(0);
    }

    private const string Schemes = "/api/v1/me/marking-scheme-requests";
    private const string Queue = "/api/v1/admin/store/marking-scheme-requests";

    /// <summary>A listed single-paper product whose paper has a published marking scheme.</summary>
    private async Task<(Guid Paper, Guid Scheme, Guid Product)> PaperWithSchemeAsync(object? schemeTerms = null)
    {
        var (manager, _) = await factory.SignInAsAsync(Roles.ContentManager);
        var subject = $"sm_{Guid.NewGuid():N}"[..20];
        await manager.PostAsJsonAsync($"{Curriculum}/subjects", new { code = subject, name = "Physics" }, Ct);
        await manager.PutAsJsonAsync($"{Curriculum}/grades/8/subjects/{subject}", new { offered = true }, Ct);
        var scheme = await PaperAsync(manager, subject, "Physics Paper 1 marking scheme");
        var paper = await PaperAsync(manager, subject, "Physics Paper 1", scheme);
        var body = new Dictionary<string, object?> { ["title"] = $"Physics Paper 1 {Guid.NewGuid():N}"[..30], ["kind"] = "Paper", ["paperIds"] = new[] { paper }, ["price"] = 100 };
        foreach (var prop in schemeTerms?.GetType().GetProperties() ?? [])
        {
            body[prop.Name] = prop.GetValue(schemeTerms);
        }

        var product = (await Ok(manager.PostAsJsonAsync(Admin, body, Ct))).GetProperty("id").GetGuid();
        await Ok(manager.PostAsync($"{Admin}/{product}/list", null, Ct));
        return (paper, scheme, product);
    }

    private async Task<HttpClient> BuyAsync(HttpClient client, Guid product, decimal price)
    {
        await Ok(client.PutAsJsonAsync(Details, new { phoneNumber = "0712 999 000", countyCode = 47 }, Ct));
        await Ok(client.PostAsJsonAsync($"{Cart}/items", new { productIds = new[] { product } }, Ct));
        var order = (await Ok(client.PostAsJsonAsync($"{Cart}/checkout", new { }, Ct))).GetProperty("id").GetGuid();
        await PayAndConfirmAsync(client, order, price);
        return client;
    }

    [Fact]
    public async Task A_learner_is_reviewed_after_a_day_then_pays_for_a_priced_scheme_and_downloads_it()
    {
        var (paper, scheme, product) = await PaperWithSchemeAsync(new { markingSchemePrice = 50 });
        var (learner, learnerUser) = await factory.SignInAsAsync(Roles.Learner);
        await BuyAsync(learner, product, 100);

        var request = await Ok(learner.PostAsJsonAsync(Schemes, new { paperId = paper, reason = "To mark my attempt" }, Ct));
        var id = request.GetProperty("id").GetGuid();
        (request.GetProperty("status").GetString(), request.GetProperty("role").GetString()).ShouldBe(("UnderReview", "learner"));
        request.GetProperty("reviewableFrom").GetDateTimeOffset().ShouldBeGreaterThan(DateTimeOffset.UtcNow.AddHours(23));
        (await Ok(learner.PostAsJsonAsync(Schemes, new { paperId = paper }, Ct))).GetProperty("id").GetGuid().ShouldBe(id, "asking again returns the open request");

        var (reviewer, _) = await factory.SignInAsAsync(Roles.AcademicReviewer);
        (await Ok(reviewer.GetAsync($"{Queue}?status=UnderReview&size=100", Ct))).GetProperty("data").EnumerateArray()
            .Single(r => r.GetProperty("id").GetGuid() == id).GetProperty("requesterName").GetString().ShouldBe(learnerUser.DisplayName);
        (await Code(await reviewer.PostAsync($"{Queue}/{id}/approve", null, Ct))).ShouldBe("store.scheme_not_yet");

        await InDb(db => db.Database.ExecuteSqlAsync($"UPDATE store.marking_scheme_requests SET reviewable_from = {factory.Time.GetUtcNow().AddMinutes(-1)} WHERE id = {id}", Ct));
        var approved = await Ok(reviewer.PostAsync($"{Queue}/{id}/approve", null, Ct));
        (approved.GetProperty("status").GetString(), approved.GetProperty("price").GetDecimal(), approved.GetProperty("approval").GetString())
            .ShouldBe(("AwaitingPayment", 50m, "Reviewed"));
        var order = approved.GetProperty("orderId").GetGuid();

        await PayAndConfirmAsync(learner, order, 50);
        (await Ok(learner.GetAsync(Schemes, Ct))).EnumerateArray().Single().GetProperty("status").GetString().ShouldBe("Fulfilled");
        (await Ok(learner.GetAsync("/api/v1/me/purchases", Ct))).EnumerateArray().Select(p => p.GetProperty("paperId").GetGuid()).ShouldBe([scheme, paper], ignoreOrder: true);
        var link = await Ok(learner.GetAsync($"/api/v1/me/purchases/{scheme}/link", Ct));
        var copy = await factory.CreateClient().GetByteArrayAsync(link.GetProperty("url").GetString(), Ct);
        Pdfs.Text(copy).ShouldContain($"Licensed to {learnerUser.DisplayName}");
        (await Code(await learner.PostAsJsonAsync(Schemes, new { paperId = paper }, Ct))).ShouldBe("store.scheme_already_held");

        await factory.DispatchOutboxAsync();
        factory.Emails.To(learnerUser.Email).Select(m => m.Subject).ShouldContain("Your marking scheme is approved: pay to receive it");
        factory.Emails.To(learnerUser.Email).Select(m => m.Subject).ShouldContain("Your marking scheme is ready");
    }

    [Fact]
    public async Task A_paper_taken_down_is_closed_to_its_buyers_too_until_it_is_restored()
    {
        const string takedowns = "/api/v1/admin/takedowns";
        var (paper, _, product) = await PaperWithSchemeAsync();
        var (buyer, _) = await factory.SignInAsAsync(Roles.Buyer);
        await BuyAsync(buyer, product, 100);
        var old = (await Ok(buyer.GetAsync($"/api/v1/me/purchases/{paper}/link", Ct))).GetProperty("url").GetString();

        var (lead, _) = await factory.SignInAsAsync(Roles.SafeguardingLead);
        (await lead.PostAsJsonAsync($"{takedowns}/{paper}", new { reason = "" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var concern = (await Ok(buyer.PostAsJsonAsync("/api/v1/me/concerns", new { subject = "Resource", subjectId = paper, description = "Page 2 names a child." }, Ct))).GetProperty("id").GetGuid();
        await Ok(lead.PostAsJsonAsync($"{takedowns}/{paper}", new { reason = "It names a child.", concernId = concern }, Ct));
        (await lead.PostAsJsonAsync($"{takedowns}/{paper}", new { reason = "Again" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await Ok(lead.GetAsync($"/api/v1/admin/concerns/{concern}", Ct))).GetProperty("records").EnumerateArray().Single().GetProperty("kind").GetString().ShouldBe("Action");
        (await Ok(lead.GetAsync($"{takedowns}?pending=true&size=100", Ct))).GetProperty("data").EnumerateArray().ShouldContain(t => t.GetProperty("resourceId").GetGuid() == paper);

        (await buyer.GetAsync($"/api/v1/me/purchases/{paper}/link", Ct)).IsSuccessStatusCode.ShouldBeFalse();
        (await factory.CreateClient().GetAsync(old, Ct)).IsSuccessStatusCode.ShouldBeFalse("links already given out stop working");

        (await lead.PostAsync($"{takedowns}/{paper}/restore", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await Ok(buyer.GetAsync($"/api/v1/me/purchases/{paper}/link", Ct));
        await InDb(async db =>
        {
            var back = await db.Set<Phronesis.Domain.Content.Resource>().SingleAsync(r => r.Id == paper, Ct);
            (back.Status, back.ArchivedAt, back.TakenDownAt).ShouldBe((Phronesis.Domain.Content.ResourceStatus.Published, null, null));
        });

        await Ok(lead.PostAsJsonAsync($"{takedowns}/{paper}", new { reason = "It names a child." }, Ct));
        (await lead.PostAsync($"{takedowns}/{paper}/withdraw", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await lead.PostAsync($"{takedowns}/{paper}/restore", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await buyer.GetAsync($"/api/v1/me/purchases/{paper}/link", Ct)).IsSuccessStatusCode.ShouldBeFalse();
    }

    [Fact]
    public async Task Guardians_get_free_schemes_at_once_and_bundled_products_release_them_to_anyone()
    {
        var (paper, scheme, product) = await PaperWithSchemeAsync();
        var (guardian, _) = await factory.SignInAsAsync(Roles.Guardian);
        await BuyAsync(guardian, product, 100);
        var released = await Ok(guardian.PostAsJsonAsync(Schemes, new { paperId = paper }, Ct));
        (released.GetProperty("status").GetString(), released.GetProperty("approval").GetString()).ShouldBe(("Fulfilled", "Role"));
        (await Ok(guardian.GetAsync("/api/v1/me/purchases", Ct))).EnumerateArray().Select(p => p.GetProperty("paperId").GetGuid()).ShouldContain(scheme);

        var bundled = await PaperWithSchemeAsync(new { markingSchemesIncluded = true, markingSchemePrice = 80 });
        var (buyer, _) = await factory.SignInAsAsync(Roles.Buyer);
        await BuyAsync(buyer, bundled.Product, 100);
        var included = await Ok(buyer.PostAsJsonAsync(Schemes, new { paperId = bundled.Paper }, Ct));
        (included.GetProperty("status").GetString(), included.GetProperty("approval").GetString()).ShouldBe(("Fulfilled", "Bundled"));
        included.GetProperty("price").ValueKind.ShouldBe(JsonValueKind.Null, "included schemes are never priced");
    }

    [Fact]
    public async Task Reviewers_decline_with_a_reason_and_requesters_may_withdraw()
    {
        var (paper, _, product) = await PaperWithSchemeAsync();
        var (buyer, buyerUser) = await factory.SignInAsAsync(Roles.Buyer);
        (await Code(await buyer.PostAsJsonAsync(Schemes, new { paperId = paper }, Ct))).ShouldBe("store.paper_not_held");
        await BuyAsync(buyer, product, 100);

        var first = (await Ok(buyer.PostAsJsonAsync(Schemes, new { paperId = paper }, Ct))).GetProperty("id").GetGuid();
        var (manager, _) = await factory.SignInAsAsync(Roles.ContentManager);
        (await manager.PostAsJsonAsync($"{Queue}/{first}/decline", new { reason = "" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var declined = await Ok(manager.PostAsJsonAsync($"{Queue}/{first}/decline", new { reason = "Ask your teacher to request it for the class." }, Ct));
        declined.GetProperty("status").GetString().ShouldBe("Declined");
        (await Code(await manager.PostAsync($"{Queue}/{first}/approve", null, Ct))).ShouldBe("store.scheme_request_closed");

        var second = (await Ok(buyer.PostAsJsonAsync(Schemes, new { paperId = paper }, Ct))).GetProperty("id").GetGuid();
        second.ShouldNotBe(first, "a declined request can be made again");
        (await Ok(buyer.PostAsync($"{Schemes}/{second}/cancel", null, Ct))).GetProperty("status").GetString().ShouldBe("Cancelled");
        (await Code(await buyer.PostAsync($"{Schemes}/{second}/cancel", null, Ct))).ShouldBe("store.scheme_request_closed");

        await factory.DispatchOutboxAsync();
        factory.Emails.To(buyerUser.Email).Single(m => m.Subject == "About your marking-scheme request").HtmlBody.ShouldContain("Ask your teacher");

        var (plain, _, plainProduct) = await PaperWithSchemeAsync();
        await InDb(db => db.Database.ExecuteSqlAsync($"UPDATE content.resources SET marking_scheme_id = NULL WHERE id = {plain}", Ct));
        var (other, _) = await factory.SignInAsAsync(Roles.Buyer);
        await BuyAsync(other, plainProduct, 100);
        (await Code(await other.PostAsJsonAsync(Schemes, new { paperId = plain }, Ct))).ShouldBe("store.no_marking_scheme");
    }

    private const string Files = "/api/v1/files/purchases/";

    private async Task<HttpResponseMessage> OpenFromAsync(string token, string address)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Files + token);
        request.Headers.Add(TestClientAddress.Header, address);
        return await factory.CreateClient().SendAsync(request, Ct);
    }

    [Fact]
    public async Task Staff_see_store_sales_and_the_downloads_log_and_a_link_opened_in_too_many_places_is_refused()
    {
        var (manager, first, _, _) = await CatalogueAsync();
        var (buyer, buyerUser) = await factory.SignInAsAsync(Roles.Buyer);
        await BuyAsync(buyer, first, 150);
        var paper = (await PapersOfAsync(first)).Single();

        var token = (await Ok(buyer.GetAsync($"/api/v1/me/purchases/{paper}/link", Ct))).GetProperty("url").GetString()!.Split('/').Last();
        (await OpenFromAsync(token, "198.51.100.1")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await OpenFromAsync(token, "198.51.100.1")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await OpenFromAsync(token, "198.51.100.2")).StatusCode.ShouldBe(HttpStatusCode.OK, "a second place (Wi-Fi to mobile data) is flagged, not refused");
        using (var third = await OpenFromAsync(token, "203.0.113.9"))
        {
            third.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
            (await Code(third)).ShouldBe("store.link_shared");
        }

        var fresh = (await Ok(buyer.GetAsync($"/api/v1/me/purchases/{paper}/link", Ct))).GetProperty("url").GetString()!.Split('/').Last();
        (await OpenFromAsync(fresh, "203.0.113.9")).StatusCode.ShouldBe(HttpStatusCode.OK, "the buyer opens it again from their purchases");

        var sales = await Ok(manager.GetAsync($"/api/v1/admin/store/sales?search={Uri.EscapeDataString(buyerUser.Email)}", Ct));
        var sale = sales.GetProperty("data").EnumerateArray().ShouldHaveSingleItem();
        sale.GetProperty("status").GetString().ShouldBe("Paid");

        var log = await Ok(manager.GetAsync($"/api/v1/admin/store/downloads?userId={buyerUser.Id}", Ct));
        log.GetProperty("data").GetArrayLength().ShouldBe(4, "refused openings serve nothing and aren't logged");
        var flagged = (await Ok(manager.GetAsync($"/api/v1/admin/store/downloads?userId={buyerUser.Id}&flagged=true", Ct))).GetProperty("data")
            .EnumerateArray().ShouldHaveSingleItem();
        flagged.GetProperty("concern").GetString().ShouldBe("SharedLink");
        flagged.GetProperty("ipAddress").GetString().ShouldBe("198.51.100.2");
        flagged.GetProperty("email").GetString().ShouldBe(buyerUser.Email);
        flagged.GetProperty("orderReference").GetString().ShouldStartWith("PHX-");

        var (finance, _) = await factory.SignInAsAsync(Roles.FinanceAdmin);
        (await finance.GetAsync("/api/v1/admin/store/sales", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden, "the store's staff see its sales; finance works from orders");
        (await buyer.GetAsync("/api/v1/admin/store/downloads", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Store_sales_hold_only_store_orders()
    {
        var (manager, first, _, _) = await CatalogueAsync();
        var (buyer, _) = await factory.SignInAsAsync(Roles.Buyer);
        await BuyAsync(buyer, first, 150);

        var sales = await Ok(manager.GetAsync("/api/v1/admin/store/sales?size=100", Ct));
        sales.GetProperty("data").GetArrayLength().ShouldBeGreaterThan(0);
        foreach (var order in sales.GetProperty("data").EnumerateArray())
        {
            order.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("type").GetString())
                .ShouldAllBe(t => t == "StoreProduct" || t == "MarkingScheme");
        }
    }

    [Fact]
    public async Task Buyers_hear_when_a_paper_they_bought_is_revised()
    {
        var (manager, first, _, _) = await CatalogueAsync();
        var (buyer, buyerUser) = await factory.SignInAsAsync(Roles.Buyer);
        await BuyAsync(buyer, first, 150);
        var paper = (await PapersOfAsync(first)).Single();
        await factory.DispatchOutboxAsync();

        (await manager.PostAsync($"{Resources}/{paper}/versions", null, Ct)).EnsureSuccessStatusCode();
        (await Pdfs.UploadAsync(manager, Resources, paper, 5, Ct)).EnsureSuccessStatusCode();
        (await manager.PostAsJsonAsync($"{Resources}/{paper}/submit", new { }, Ct)).EnsureSuccessStatusCode();
        var (reviewer, _) = await factory.SignInAsAsync(Roles.AcademicReviewer);
        await reviewer.PostAsync($"{Review}/{paper}/start", null, Ct);
        await reviewer.PutAsJsonAsync($"{Review}/{paper}/checks", new { checks = AllChecks }, Ct);
        (await reviewer.PostAsJsonAsync($"{Review}/{paper}/approve", new { publish = true }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await factory.DispatchOutboxAsync();

        var notice = factory.Emails.To(buyerUser.Email).Single(m => m.Subject == "A paper you bought has been updated");
        notice.HtmlBody.ShouldContain("/account/purchases");
        (await Ok(buyer.GetAsync("/api/v1/me/purchases", Ct)))[0].GetProperty("pages").GetInt32().ShouldBe(5, "the buyer now gets the new edition");
    }

    [Fact]
    public async Task Store_reports_break_sales_down_by_paper_subject_and_county_with_preview_conversion()
    {
        var (manager, first, _, bundle) = await CatalogueAsync();
        var papers = await PapersOfAsync(bundle);
        var p1 = (await PapersOfAsync(first)).Single();
        var p2 = papers.Single(p => p != p1);
        var slug = (await Ok(manager.GetAsync($"{Admin}/{first}", Ct))).GetProperty("slug").GetString();
        foreach (var address in new[] { "192.0.2.10", "192.0.2.11", "192.0.2.11" })
        {
            using var preview = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/store/products/{slug}/papers/{p1}/preview-link");
            preview.Headers.Add(TestClientAddress.Header, address);
            (await factory.CreateClient().SendAsync(preview, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        var (one, _) = await factory.SignInAsAsync(Roles.Buyer);
        await BuyAsync(one, first, 150);
        var (two, _) = await factory.SignInAsAsync(Roles.Buyer);
        await BuyAsync(two, bundle, 400);

        var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(3)).DateTime);
        var range = $"from={today.AddDays(-1):yyyy-MM-dd}&to={today.AddDays(1):yyyy-MM-dd}";
        var report = await Ok(manager.GetAsync($"/api/v1/admin/store/report?{range}&groupBy=Day", Ct));

        var rows = report.GetProperty("papers").EnumerateArray().ToDictionary(p => p.GetProperty("paperId").GetGuid());
        rows[p1].GetProperty("copies").GetInt32().ShouldBe(2);
        rows[p1].GetProperty("revenue").GetDecimal().ShouldBe(350m, "150 alone plus half the 400 bundle");
        rows[p1].GetProperty("previews").GetInt32().ShouldBe(2, "one preview per viewer a day");
        rows[p1].GetProperty("conversionPercent").GetDecimal().ShouldBe(100m);
        rows[p2].GetProperty("copies").GetInt32().ShouldBe(1);
        rows[p2].GetProperty("revenue").GetDecimal().ShouldBe(200m);
        rows[p2].GetProperty("conversionPercent").ValueKind.ShouldBe(JsonValueKind.Null);

        var subject = report.GetProperty("subjects").EnumerateArray().Single(x => x.GetProperty("name").GetString() == "Chemistry"
            && x.GetProperty("revenue").GetDecimal() == 550m);
        subject.GetProperty("orders").GetInt32().ShouldBe(2);
        subject.GetProperty("copies").GetInt32().ShouldBe(3);
        report.GetProperty("counties").EnumerateArray().ShouldContain(c => c.GetProperty("name").GetString() == "Nairobi City");
        report.GetProperty("periods").GetArrayLength().ShouldBeGreaterThan(0);
        report.GetProperty("totals").GetProperty("revenue").GetDecimal().ShouldBeGreaterThanOrEqualTo(550m);

        var csv = await manager.GetAsync($"/api/v1/admin/store/report/sales.csv?{range}", Ct);
        csv.StatusCode.ShouldBe(HttpStatusCode.OK);
        csv.Content.Headers.ContentType!.MediaType.ShouldBe("text/csv");
        var text = await csv.Content.ReadAsStringAsync(Ct);
        text.ShouldContain("Invoice,Paid at (EAT),Product,Paper,Title,Grades,Subjects,County,Amount (KES)");
        text.ShouldContain("Chemistry Paper 2");

        (await manager.GetAsync($"/api/v1/admin/store/report?from={today:yyyy-MM-dd}&to={today.AddDays(-1):yyyy-MM-dd}", Ct))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }
}
