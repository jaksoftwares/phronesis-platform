using Phronesis.Api.Authorization;
using Phronesis.Api.Errors;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Commerce;
using Phronesis.Application.Content;
using Phronesis.Application.Features;
using Phronesis.Domain.Commerce;
using Phronesis.Domain.Content;

namespace Phronesis.Api.Endpoints.Commerce;

/// <param name="Slug">The product's address; made from the title when left out. Lowercase letters, digits and single hyphens.</param>
/// <param name="Price">Whole Kenyan shillings.</param>
/// <param name="SalePrice">A lower price while the sale runs, from <c>SaleStartsAt</c> (or now) to <c>SaleEndsAt</c> (or until removed).</param>
/// <param name="PreviewPages">Pages in the free preview: the cover and instructions, 1 to 3 (default 2).</param>
public sealed record CreateStoreProductRequest(
    string? Slug, string Title, string? Description, StoreProductKind Kind, IReadOnlyList<Guid> PaperIds, decimal Price,
    decimal? SalePrice, DateTimeOffset? SaleStartsAt, DateTimeOffset? SaleEndsAt, int? PreviewPages);

public sealed record UpdateStoreProductRequest(
    string Title, string? Description, StoreProductKind Kind, IReadOnlyList<Guid> PaperIds, decimal Price,
    decimal? SalePrice, DateTimeOffset? SaleStartsAt, DateTimeOffset? SaleEndsAt, int? PreviewPages);

/// <summary>
/// The exam papers store catalogue (P7.11): staff wrap sellable exam papers in products (one paper or a bundle)
/// with a price in KES, and list, unlist, retire or feature them; anyone may browse listed products and open
/// each paper's free, watermarked preview once the store is released. Buying arrives with the cart (P7.13).
/// </summary>
internal sealed class StoreEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        var store = api.MapGroup("/store")
            .WithTags("Store")
            .AllowAnonymous()
            .RequireFeature(Features.ExamStore);

        store.MapGet("/products", async (
                string? q, int? grade, string? subject, ExamKind? examKind, int? year, int? term, StoreSort? sort, bool? featured, int? page, int? size,
                IQueryHandler<BrowseStore, PagedResult<StoreListing>> handler, CancellationToken ct) =>
                (await handler.Handle(new BrowseStore(
                    new StoreQuery(q, grade, subject, examKind, year, term), sort ?? StoreSort.Recommended, featured ?? false, page ?? 1, size ?? PageRequest.DefaultSize), ct)).ToPage())
            .WithName("BrowseStore")
            .WithSummary("Listed products by words, grade, subject, exam type, year and term; recommended (featured first, then newest), newest or popular (most previewed in 30 days)")
            .Produces<PageEnvelope<StoreListing>>();

        store.MapGet("/facets", async (
                string? q, int? grade, string? subject, ExamKind? examKind, int? year, int? term, IQueryHandler<GetStoreFacets, StoreFacetCounts> handler, CancellationToken ct) =>
                (await handler.Handle(new GetStoreFacets(new StoreQuery(q, grade, subject, examKind, year, term)), ct)).ToOk())
            .WithName("GetStoreFacets")
            .WithSummary("How many listed products each grade, subject, exam type, year and term would show, given the other filters")
            .Produces<StoreFacetCounts>();

        store.MapGet("/sitemap", async (IQueryHandler<GetStoreSitemap, IReadOnlyList<StoreSitemapEntry>> handler, CancellationToken ct) =>
                (await handler.Handle(new GetStoreSitemap(), ct)).ToOk())
            .WithName("GetStoreSitemap")
            .WithSummary("Listed products' addresses and when each last changed, for the sitemap")
            .Produces<IReadOnlyList<StoreSitemapEntry>>();

        store.MapGet("/products/{slug}", async (string slug, IQueryHandler<GetStoreProductPage, StoreProductPage> handler, CancellationToken ct) =>
                (await handler.Handle(new GetStoreProductPage(slug), ct)).ToOk())
            .WithName("GetStoreProductPage")
            .WithSummary("A product on sale: its papers with their exam details, and how many pages each free preview shows")
            .Produces<StoreProductPage>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        store.MapGet("/products/{slug}/papers/{paperId:guid}/preview-link", async (
                string slug, Guid paperId, ICommandHandler<IssueStorePreviewLink, FileLink> handler, HttpContext http, CancellationToken ct) =>
            {
                http.Response.Headers.CacheControl = "private, no-store";
                return (await handler.Handle(new IssueStorePreviewLink(slug, paperId), ct)).ToOk();
            })
            .WithName("GetStorePreviewLink")
            .WithSummary("A short-lived link to a paper's free preview: its cover and instructions only, watermarked as a preview")
            .Produces<FileLink>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        var admin = api.MapGroup("/admin/store")
            .WithTags("Staff Console: store")
            .RequirePermission(Permissions.Store.Manage);

        admin.MapGet("/products", async (StoreProductStatus? status, string? search, IQueryHandler<ListStoreProducts, IReadOnlyList<StoreProductSummary>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListStoreProducts(status, search), ct)).ToOk())
            .WithName("ListStoreProducts")
            .WithSummary("Every product, newest first, by status and by words in the title or address")
            .Produces<IReadOnlyList<StoreProductSummary>>();

        admin.MapPost("/products", async (CreateStoreProductRequest body, ICommandHandler<CreateStoreProduct, StoreProductView> handler, CancellationToken ct) =>
                (await handler.Handle(new CreateStoreProduct(
                    body.Slug, body.Title, body.Description, body.Kind, body.PaperIds, body.Price, body.SalePrice, body.SaleStartsAt, body.SaleEndsAt, body.PreviewPages), ct)).ToOk())
            .WithName("CreateStoreProduct")
            .WithSummary("Create a product as a draft over past papers or exams")
            .Produces<StoreProductView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict);

        admin.MapGet("/products/{id:guid}", async (Guid id, IQueryHandler<GetStoreProduct, StoreProductView> handler, CancellationToken ct) =>
                (await handler.Handle(new GetStoreProduct(id), ct)).ToOk())
            .WithName("GetStoreProduct")
            .WithSummary("A product with each paper and whether it may be sold now")
            .Produces<StoreProductView>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        admin.MapPut("/products/{id:guid}", async (Guid id, UpdateStoreProductRequest body, ICommandHandler<UpdateStoreProduct, StoreProductView> handler, CancellationToken ct) =>
                (await handler.Handle(new UpdateStoreProduct(
                    id, body.Title, body.Description, body.Kind, body.PaperIds, body.Price, body.SalePrice, body.SaleStartsAt, body.SaleEndsAt, body.PreviewPages), ct)).ToOk())
            .WithName("UpdateStoreProduct")
            .WithSummary("Change a product's terms or papers; a product on sale must still be sellable")
            .Produces<StoreProductView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        admin.MapPost("/products/{id:guid}/list", async (Guid id, ICommandHandler<ListStoreProduct, StoreProductView> handler, CancellationToken ct) =>
                (await handler.Handle(new ListStoreProduct(id), ct)).ToOk())
            .WithName("ListStoreProduct")
            .WithSummary("Put a product in the catalogue once every paper may be sold (published, rights on file) and the bundle holds together")
            .Produces<StoreProductView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        foreach (var (path, action, summary) in new[]
        {
            ("unlist", StoreProductAction.Unlist, "Take a product out of the catalogue; still sold to people with the link"),
            ("retire", StoreProductAction.Retire, "Stop selling a product for good"),
            ("feature", StoreProductAction.Feature, "Show a listed product at the top of the store"),
            ("unfeature", StoreProductAction.Unfeature, "Stop featuring a product"),
        })
        {
            admin.MapPost($"/products/{{id:guid}}/{path}", async (Guid id, ICommandHandler<ChangeStoreProduct, StoreProductView> handler, CancellationToken ct) =>
                    (await handler.Handle(new ChangeStoreProduct(id, action), ct)).ToOk())
                .WithName($"{char.ToUpperInvariant(path[0])}{path[1..]}StoreProduct")
                .WithSummary(summary)
                .Produces<StoreProductView>()
                .ProducesProblem(StatusCodes.Status404NotFound)
                .ProducesProblem(StatusCodes.Status409Conflict);
        }

        admin.MapGet("/papers", async (string? search, IQueryHandler<ListSellablePapers, IReadOnlyList<SellablePaper>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListSellablePapers(search), ct)).ToOk())
            .WithName("ListSellablePapers")
            .WithSummary("Past papers and exams to put in products, each with whether it may be sold and why not")
            .Produces<IReadOnlyList<SellablePaper>>();
    }
}
