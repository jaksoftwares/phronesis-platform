using Phronesis.Domain.Commerce;
using Phronesis.Domain.Common;

namespace Phronesis.Domain.Tests.Commerce;

public sealed class StoreCartTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 9, 0, 0, TimeSpan.Zero);

    private static StoreProduct Listed(string slug, decimal price, decimal? sale = null, params Guid[] papers)
    {
        var kind = papers.Length > 1 ? StoreProductKind.SubjectBundle : StoreProductKind.Paper;
        var product = StoreProduct.Create(slug, slug, null, kind, papers, price, sale, null, null, null).Value;
        product.List(Now.AddDays(-1)).IsSuccess.ShouldBeTrue();
        return product;
    }

    [Fact]
    public void A_cart_holds_each_product_once_in_the_order_added()
    {
        var cart = StoreCart.For(Guid.CreateVersion7());
        var (a, b) = (Guid.CreateVersion7(), Guid.CreateVersion7());

        cart.Add(a, Now).Value.ShouldBeTrue();
        cart.Add(b, Now.AddMinutes(1)).Value.ShouldBeTrue();
        cart.Add(a, Now.AddMinutes(2)).Value.ShouldBeFalse();

        cart.Lines.Select(l => (l.ProductId, l.AddedAt)).ShouldBe([(a, Now), (b, Now.AddMinutes(1))]);
        cart.Remove(a).ShouldBeTrue();
        cart.Remove(a).ShouldBeFalse();
        cart.Clear();
        cart.Lines.ShouldBeEmpty();
    }

    [Fact]
    public void A_cart_is_limited_in_size()
    {
        var cart = StoreCart.For(Guid.CreateVersion7());
        for (var i = 0; i < StoreCart.MaxLines; i++)
        {
            cart.Add(Guid.CreateVersion7(), Now).IsSuccess.ShouldBeTrue();
        }

        cart.Add(Guid.CreateVersion7(), Now).Error.ShouldBe(StoreCart.Full);
    }

    [Theory]
    [InlineData("0712 345 678", "+254712345678")]
    [InlineData("+254 110 000 111", "+254110000111")]
    public void Buyer_details_keep_the_phone_in_international_form(string typed, string kept) =>
        BuyerDetails.Create(Guid.CreateVersion7(), typed, 47).Value.PhoneNumber.ShouldBe(kept);

    [Fact]
    public void Buyer_details_need_a_kenyan_mobile_number()
    {
        var details = BuyerDetails.Create(Guid.CreateVersion7(), "0712345678", 1).Value;

        BuyerDetails.Create(Guid.CreateVersion7(), "020 123 4567", 1).IsFailure.ShouldBeTrue();
        details.Update("12345", 2).IsFailure.ShouldBeTrue();
        (details.PhoneNumber, details.CountyCode).ShouldBe(("+254712345678", 1), "a refused change keeps the details");
    }

    [Fact]
    public void A_store_order_sells_each_product_at_todays_price_and_keeps_its_papers()
    {
        var (p1, p2, p3) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        var single = Listed("chemistry-paper-1", 150, null, p1);
        var bundle = Listed("chemistry-set", 400, 300, p2, p3);
        var payer = Guid.CreateVersion7();

        var order = Order.ForStoreProducts([single, bundle], payer, payer, 10_001, Now, TimeSpan.FromDays(3));

        (order.Total, order.Currency, order.Status, order.DueAt).ShouldBe((450m, "KES", OrderStatus.AwaitingPayment, Now.AddDays(3)));
        order.Items.Select(i => (i.Type, i.ReferenceId, i.Code, i.UnitPrice, i.Quantity))
            .ShouldBe([(OrderItemType.StoreProduct, single.Id, "chemistry-paper-1", 150m, 1), (OrderItemType.StoreProduct, bundle.Id, "chemistry-set", 300m, 1)]);
        order.Items[1].PaperIds.ShouldBe([p2, p3]);
    }

    [Fact]
    public void A_store_order_sells_only_products_on_sale_each_once()
    {
        var on = Listed("on-sale", 100, null, Guid.CreateVersion7());
        var draft = StoreProduct.Create("draft", "draft", null, StoreProductKind.Paper, [Guid.CreateVersion7()], 100, null, null, null, null).Value;
        var payer = Guid.CreateVersion7();

        Should.Throw<ArgumentException>(() => Order.ForStoreProducts([], payer, payer, 1, Now, TimeSpan.FromDays(1)));
        Should.Throw<ArgumentException>(() => Order.ForStoreProducts([draft], payer, payer, 1, Now, TimeSpan.FromDays(1)));
        Should.Throw<ArgumentException>(() => Order.ForStoreProducts([on, on], payer, payer, 1, Now, TimeSpan.FromDays(1)));
    }

    [Fact]
    public void A_purchased_paper_is_its_own_entitlement_held_for_good()
    {
        var paper = Guid.CreateVersion7();
        var key = EntitlementCatalogue.StorePaper(paper);

        EntitlementCatalogue.StorePaperOf(key).ShouldBe(paper);
        EntitlementCatalogue.StorePaperOf("store.paper:not-a-guid").ShouldBeNull();
        EntitlementCatalogue.StorePaperOf(EntitlementCatalogue.ContentPremium).ShouldBeNull();

        var held = Entitlement.Grant(Guid.CreateVersion7(), key, null, null, Now, null, EntitlementSource.Purchase, Guid.CreateVersion7(), null, null).Value;
        (held.Quantity, held.Grades, held.EndsAt, held.IsActiveAt(Now.AddYears(5))).ShouldBe((null, null, null, true));
        Entitlement.Grant(Guid.CreateVersion7(), key, null, [8], Now, null, EntitlementSource.Purchase, null, null, null).IsFailure.ShouldBeTrue();
        Entitlement.Grant(Guid.CreateVersion7(), "store.paper:x", null, null, Now, null, EntitlementSource.Purchase, null, null, null).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public void Plans_cannot_grant_store_papers() =>
        EntitlementCatalogue.Kinds.ContainsKey(EntitlementCatalogue.StorePaper(Guid.CreateVersion7())).ShouldBeFalse();

    [Fact]
    public void A_product_allows_five_downloads_and_fifteen_minute_links_unless_set()
    {
        var product = StoreProduct.Create("p", "p", null, StoreProductKind.Paper, [Guid.CreateVersion7()], 100, null, null, null, null).Value;
        (product.DownloadLimit, product.LinkMinutes).ShouldBe((5, 15));

        product.Update("p", null, StoreProductKind.Paper, product.PaperIds, 100, null, null, null, null, 3, 30).IsSuccess.ShouldBeTrue();
        (product.DownloadLimit, product.LinkMinutes).ShouldBe((3, 30));
        product.Update("p", null, StoreProductKind.Paper, product.PaperIds, 100, null, null, null, null).IsSuccess.ShouldBeTrue();
        (product.DownloadLimit, product.LinkMinutes).ShouldBe((3, 30), "left out keeps the policy");

        var refused = product.Update("p", null, StoreProductKind.Paper, product.PaperIds, 100, null, null, null, null, 0, 61);
        refused.Error.ShouldBeOfType<ValidationError>().Errors.Keys.ShouldBe(["downloadLimit", "linkMinutes"], ignoreOrder: true);
    }
}
