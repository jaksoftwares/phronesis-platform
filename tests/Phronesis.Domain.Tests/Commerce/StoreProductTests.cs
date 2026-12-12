using Phronesis.Domain.Commerce;
using Phronesis.Domain.Common;

namespace Phronesis.Domain.Tests.Commerce;

public sealed class StoreProductTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 9, 0, 0, TimeSpan.Zero);

    private static readonly Guid A = Guid.CreateVersion7();
    private static readonly Guid B = Guid.CreateVersion7();

    private static Result<StoreProduct> Make(
        StoreProductKind kind = StoreProductKind.Paper, Guid[]? papers = null, decimal price = 100, decimal? sale = null,
        DateTimeOffset? saleStarts = null, DateTimeOffset? saleEnds = null, int? preview = null, string slug = "grade-8-maths-term-2") =>
        StoreProduct.Create(slug, "Grade 8 Maths, Term 2", null, kind, papers ?? [A], price, sale, saleStarts, saleEnds, preview);

    private static Dictionary<string, string[]> Errors(Result<StoreProduct> result) => result.Error.ShouldBeOfType<ValidationError>().Errors.ToDictionary();

    [Fact]
    public void A_new_product_is_a_draft_with_a_two_page_preview()
    {
        var product = Make().Value;

        (product.Status, product.PreviewPages, product.Price, product.IsSold).ShouldBe((StoreProductStatus.Draft, 2, 100m, false));
        product.PaperIds.ShouldBe([A]);
    }

    [Fact]
    public void A_single_paper_sells_one_paper_and_a_bundle_two_or_more_never_twice()
    {
        Errors(Make(papers: [A, B])).Keys.ShouldContain("paperIds");
        Errors(Make(StoreProductKind.SubjectBundle, [A])).Keys.ShouldContain("paperIds");
        Errors(Make(StoreProductKind.FullSet, [A, A])).Keys.ShouldContain("paperIds");
        Make(StoreProductKind.GradeTermBundle, [A, B]).IsSuccess.ShouldBeTrue();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(99.5)]
    [InlineData(100_001)]
    public void Prices_are_whole_shillings(double price) => Errors(Make(price: (decimal)price)).Keys.ShouldContain("price");

    [Fact]
    public void A_sale_price_is_below_the_price_and_ends_after_it_starts()
    {
        Errors(Make(sale: 100)).Keys.ShouldContain("salePrice");
        Errors(Make(sale: 80, saleStarts: Now, saleEnds: Now)).Keys.ShouldContain("saleEndsAt");
        Errors(Make(preview: 4)).Keys.ShouldContain("previewPages");
    }

    [Fact]
    public void The_sale_price_applies_only_while_the_sale_runs()
    {
        var product = Make(sale: 80, saleStarts: Now, saleEnds: Now.AddDays(7)).Value;

        product.PriceAt(Now.AddMinutes(-1)).ShouldBe(100);
        product.PriceAt(Now).ShouldBe(80);
        product.IsSaleOnAt(Now.AddDays(3)).ShouldBeTrue();
        product.PriceAt(Now.AddDays(7)).ShouldBe(100);
        Make(sale: 80).Value.PriceAt(Now).ShouldBe(80, "a sale without dates runs until removed");
    }

    [Fact]
    public void Addresses_are_lowercase_words_joined_by_hyphens()
    {
        StoreProduct.SlugFrom("Grade 8 Maths — Term 2 (2026)").ShouldBe("grade-8-maths-term-2-2026");
        Errors(Make(slug: "Grade 8!")).Keys.ShouldContain("slug");
        Errors(Make(slug: "a--b")).Keys.ShouldContain("slug");
    }

    [Fact]
    public void Listing_unlisting_featuring_and_retiring()
    {
        var product = Make().Value;
        product.Feature(true).Error!.Code.ShouldBe("commerce.product_not_listed");

        product.List(Now).IsSuccess.ShouldBeTrue();
        (product.Status, product.ListedAt, product.IsSold, product.IsNewAt(Now.AddDays(29))).ShouldBe((StoreProductStatus.Listed, Now, true, true));
        product.IsNewAt(Now.AddDays(30)).ShouldBeFalse();
        product.List(Now).Error!.Code.ShouldBe("commerce.product_listed");
        product.Feature(true).IsSuccess.ShouldBeTrue();

        product.Unlist().IsSuccess.ShouldBeTrue();
        (product.Status, product.IsFeatured, product.IsSold, product.IsNewAt(Now)).ShouldBe((StoreProductStatus.Unlisted, false, true, false));
        product.List(Now.AddDays(5)).IsSuccess.ShouldBeTrue();
        product.ListedAt.ShouldBe(Now, "new means first listed");

        product.Retire(Now.AddDays(6)).IsSuccess.ShouldBeTrue();
        (product.Status, product.IsSold, product.RetiredAt).ShouldBe((StoreProductStatus.Retired, false, Now.AddDays(6)));
        product.List(Now).Error!.Code.ShouldBe("commerce.product_retired");
        product.Update("New", null, StoreProductKind.Paper, [A], 50, null, null, null, null).Error!.Code.ShouldBe("commerce.product_retired");
    }
}
