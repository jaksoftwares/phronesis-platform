using Phronesis.Api.Authorization;
using Phronesis.Api.Errors;
using Phronesis.Api.Security;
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
/// <param name="DownloadLimit">Downloads of each paper a buyer gets, 1 to 20 (default 5). Viewing in the browser isn't counted.</param>
/// <param name="LinkMinutes">How long a buyer's file link lasts, 5 to 60 minutes (default 15).</param>
/// <param name="MarkingSchemesIncluded">Marking schemes come with the product: released at once and free on request (default false).</param>
/// <param name="MarkingSchemePrice">What each marking scheme costs once a request is approved, whole shillings; free when left out.</param>
public sealed record CreateStoreProductRequest(
    string? Slug, string Title, string? Description, StoreProductKind Kind, IReadOnlyList<Guid> PaperIds, decimal Price,
    decimal? SalePrice, DateTimeOffset? SaleStartsAt, DateTimeOffset? SaleEndsAt, int? PreviewPages, int? DownloadLimit, int? LinkMinutes,
    bool? MarkingSchemesIncluded, decimal? MarkingSchemePrice);

/// <param name="DownloadLimit">Downloads of each paper a buyer gets, 1 to 20; left out keeps the current limit.</param>
/// <param name="LinkMinutes">How long a buyer's file link lasts, 5 to 60 minutes; left out keeps the current length.</param>
/// <param name="MarkingSchemesIncluded">Left out keeps the current setting.</param>
/// <param name="MarkingSchemePrice">Whole shillings; left out makes marking schemes free (like the sale price, it is replaced).</param>
public sealed record UpdateStoreProductRequest(
    string Title, string? Description, StoreProductKind Kind, IReadOnlyList<Guid> PaperIds, decimal Price,
    decimal? SalePrice, DateTimeOffset? SaleStartsAt, DateTimeOffset? SaleEndsAt, int? PreviewPages, int? DownloadLimit, int? LinkMinutes,
    bool? MarkingSchemesIncluded, decimal? MarkingSchemePrice);

/// <param name="ProductIds">Products to put in the cart; several carry over a cart started before signing in.</param>
public sealed record AddToCartRequest(IReadOnlyList<Guid> ProductIds);

/// <param name="ForLearnerId">Buy for a learner linked to you; leave out to buy for yourself.</param>
public sealed record CheckOutRequest(Guid? ForLearnerId);

/// <param name="ForLearnerId">As a guardian, ask for the scheme of a paper a linked learner holds.</param>
/// <param name="Reason">Optional: why you need it.</param>
public sealed record RequestMarkingSchemeRequest(Guid PaperId, Guid? ForLearnerId, string? Reason);

/// <param name="Reason">Why, and what the requester can do next.</param>
public sealed record DeclineMarkingSchemeRequestBody(string Reason);

/// <param name="PhoneNumber">A Kenyan mobile number, any usual form (0712 345 678, +254712345678).</param>
/// <param name="CountyCode">Official county code, 1 to 47.</param>
public sealed record SaveBuyerDetailsRequest(string PhoneNumber, int CountyCode);

/// <summary>
/// The exam papers store catalogue (P7.11): staff wrap sellable exam papers in products (one paper or a bundle)
/// with a price in KES, and list, unlist, retire or feature them; anyone may browse listed products and open
/// each paper's free, watermarked preview once the store is released. Signed-in buyers keep a cart and check it out
/// into one invoice, paid through the Paybill flow (P7.13).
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
            .RequireRateLimiting(RateLimits.StoreFiles)
            .WithName("GetStorePreviewLink")
            .WithSummary("A short-lived link to a paper's free preview: its cover and instructions only, watermarked as a preview")
            .Produces<FileLink>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        var cart = api.MapGroup("/me/cart")
            .WithTags("Account: store cart")
            .RequireAuthorization(Policies.Authenticated)
            .RequireFeature(Features.ExamStore);

        cart.MapGet("/", async (IQueryHandler<GetMyCart, CartView> handler, CancellationToken ct) =>
                (await handler.Handle(new GetMyCart(), ct)).ToOk())
            .WithName("GetMyCart")
            .WithSummary("Your cart: each product at today's price, the total, papers held by two products, and whether you can check out")
            .Produces<CartView>();

        cart.MapPost("/items", async (AddToCartRequest body, ICommandHandler<AddToCart, CartView> handler, CancellationToken ct) =>
                (await handler.Handle(new AddToCart(body.ProductIds ?? []), ct)).ToOk())
            .WithName("AddToCart")
            .WithSummary("Put products in your cart (each once). Products no longer on sale are skipped; refused if none is on sale")
            .Produces<CartView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        cart.MapDelete("/items/{productId:guid}", async (Guid productId, ICommandHandler<RemoveFromCart, CartView> handler, CancellationToken ct) =>
                (await handler.Handle(new RemoveFromCart(productId), ct)).ToOk())
            .WithName("RemoveFromCart")
            .WithSummary("Take a product out of your cart")
            .Produces<CartView>();

        cart.MapPost("/checkout", async (CheckOutRequest? body, ICommandHandler<CheckOutCart, OrderView> handler, CancellationToken ct) =>
                (await handler.Handle(new CheckOutCart(body?.ForLearnerId), ct)).ToOk())
            .WithName("CheckOutCart")
            .WithSummary("Check out the cart into one order and invoice, for you or a linked learner; returns the invoice with how to pay")
            .Produces<OrderView>()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status409Conflict);

        var purchases = api.MapGroup("/me/purchases")
            .WithTags("Account: purchases")
            .RequireAuthorization(Policies.Authenticated)
            .RequireFeature(Features.ExamStore);

        purchases.MapGet("/", async (IQueryHandler<ListMyPurchases, IReadOnlyList<PurchasedPaperView>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListMyPurchases(), ct)).ToOk())
            .WithName("ListMyPurchases")
            .WithSummary("Papers you hold from the store, newest first, with how many downloads each has left")
            .Produces<IReadOnlyList<PurchasedPaperView>>();

        purchases.MapGet("/{paperId:guid}/link", async (Guid paperId, StoreFileMode? mode, ICommandHandler<IssuePurchaseLink, FileLink> handler, CancellationToken ct) =>
                (await handler.Handle(new IssuePurchaseLink(paperId, mode ?? StoreFileMode.View), ct)).ToOk())
            .RequireRateLimiting(RateLimits.StoreFiles)
            .WithName("GetPurchaseLink")
            .WithSummary("A short-lived link to a paper you bought: View (not counted) or Download (counted against the limit). Every copy carries your name, contact and order number")
            .Produces<FileLink>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        // The token is the permission: issued moments ago to the buyer, checked again when opened.
        api.MapGet("/files/purchases/{token}", async (string token, ICommandHandler<OpenPurchasedFile, OpenedFile> handler, HttpContext http, CancellationToken ct) =>
            {
                var opened = await handler.Handle(new OpenPurchasedFile(token), ct);
                if (opened.IsFailure)
                {
                    return opened.ToProblem();
                }

                http.Response.Headers.CacheControl = "no-store, private";
                http.Response.Headers["X-Content-Type-Options"] = "nosniff";
                http.Response.Headers.ContentSecurityPolicy = "sandbox";
                return opened.Value.AsAttachment
                    ? Results.File(opened.Value.Content, opened.Value.ContentType, opened.Value.FileName)
                    : Results.File(opened.Value.Content, opened.Value.ContentType, fileDownloadName: null, enableRangeProcessing: false);
            })
            .AllowAnonymous()
            .RequireRateLimiting(RateLimits.StoreFiles)
            .WithTags("Account: purchases")
            .WithName("OpenPurchasedFile")
            .WithSummary("Open a bought paper through a link the API issued: a personalised, watermarked copy, logged; downloads are counted. A link opened from too many places is refused")
            .Produces(StatusCodes.Status200OK, contentType: "application/pdf")
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        var schemes = api.MapGroup("/me/marking-scheme-requests")
            .WithTags("Account: purchases")
            .RequireAuthorization(Policies.Authenticated)
            .RequireFeature(Features.ExamStore);

        schemes.MapGet("/", async (IQueryHandler<ListMyMarkingSchemeRequests, IReadOnlyList<MarkingSchemeRequestView>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListMyMarkingSchemeRequests(), ct)).ToOk())
            .WithName("ListMyMarkingSchemeRequests")
            .WithSummary("Your marking-scheme requests, newest first, and how each stands")
            .Produces<IReadOnlyList<MarkingSchemeRequestView>>();

        schemes.MapPost("/", async (RequestMarkingSchemeRequest body, ICommandHandler<RequestMarkingScheme, MarkingSchemeRequestView> handler, CancellationToken ct) =>
                (await handler.Handle(new RequestMarkingScheme(body.PaperId, body.ForLearnerId, body.Reason), ct)).ToOk())
            .WithName("RequestMarkingScheme")
            .WithSummary("Ask for the marking scheme of a paper you (or a linked learner) bought. Guardians, verified teachers and products that include schemes are approved at once; others are reviewed a day after buying. Priced schemes open an invoice once approved")
            .Produces<MarkingSchemeRequestView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        schemes.MapPost("/{id:guid}/cancel", async (Guid id, ICommandHandler<CancelMarkingSchemeRequest, MarkingSchemeRequestView> handler, CancellationToken ct) =>
                (await handler.Handle(new CancelMarkingSchemeRequest(id), ct)).ToOk())
            .WithName("CancelMarkingSchemeRequest")
            .WithSummary("Withdraw a request before it is fulfilled; its open invoice is cancelled too")
            .Produces<MarkingSchemeRequestView>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        var queue = api.MapGroup("/admin/store/marking-scheme-requests")
            .WithTags("Staff Console: store")
            .RequirePermission(Permissions.Store.MarkingSchemes);

        queue.MapGet("/", async (MarkingSchemeRequestStatus? status, int? page, int? size, IQueryHandler<ListMarkingSchemeRequests, PagedResult<MarkingSchemeRequestView>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListMarkingSchemeRequests(status, page ?? 1, size ?? PageRequest.DefaultSize), ct)).ToPage())
            .WithName("ListMarkingSchemeRequests")
            .WithSummary("Marking-scheme requests by status, oldest first (those ready for review soonest first)")
            .Produces<PageEnvelope<MarkingSchemeRequestView>>();

        queue.MapPost("/{id:guid}/approve", async (Guid id, ICommandHandler<ApproveMarkingSchemeRequest, MarkingSchemeRequestView> handler, CancellationToken ct) =>
                (await handler.Handle(new ApproveMarkingSchemeRequest(id), ct)).ToOk())
            .WithName("ApproveMarkingSchemeRequest")
            .WithSummary("Release a marking scheme: straight to the requester's purchases, or an invoice first when the product prices schemes. Not before the release delay")
            .Produces<MarkingSchemeRequestView>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        queue.MapPost("/{id:guid}/decline", async (Guid id, DeclineMarkingSchemeRequestBody body, ICommandHandler<DeclineMarkingSchemeRequest, MarkingSchemeRequestView> handler, CancellationToken ct) =>
                (await handler.Handle(new DeclineMarkingSchemeRequest(id, body.Reason), ct)).ToOk())
            .WithName("DeclineMarkingSchemeRequest")
            .WithSummary("Decline a request, saying why and what the requester can do next")
            .Produces<MarkingSchemeRequestView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        var buyer = api.MapGroup("/me/buyer-details")
            .WithTags("Account: store cart")
            .RequireAuthorization(Policies.Authenticated)
            .RequireFeature(Features.ExamStore);

        buyer.MapGet("/", async (IQueryHandler<GetMyBuyerDetails, BuyerDetailsView> handler, CancellationToken ct) =>
                (await handler.Handle(new GetMyBuyerDetails(), ct)).ToOk())
            .WithName("GetMyBuyerDetails")
            .WithSummary("Your name, email, phone and county as printed on papers you buy; until saved, details from your profile are offered")
            .Produces<BuyerDetailsView>();

        buyer.MapPut("/", async (SaveBuyerDetailsRequest body, ICommandHandler<SaveMyBuyerDetails, BuyerDetailsView> handler, CancellationToken ct) =>
                (await handler.Handle(new SaveMyBuyerDetails(body.PhoneNumber, body.CountyCode), ct)).ToOk())
            .WithName("SaveMyBuyerDetails")
            .WithSummary("Save the phone number and county checkout needs")
            .Produces<BuyerDetailsView>()
            .ProducesValidationProblem();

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
                    body.Slug, body.Title, body.Description, body.Kind, body.PaperIds, body.Price, body.SalePrice, body.SaleStartsAt, body.SaleEndsAt, body.PreviewPages,
                    body.DownloadLimit, body.LinkMinutes, body.MarkingSchemesIncluded, body.MarkingSchemePrice), ct)).ToOk())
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
                    id, body.Title, body.Description, body.Kind, body.PaperIds, body.Price, body.SalePrice, body.SaleStartsAt, body.SaleEndsAt, body.PreviewPages,
                    body.DownloadLimit, body.LinkMinutes, body.MarkingSchemesIncluded, body.MarkingSchemePrice), ct)).ToOk())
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

        admin.MapGet("/sales", async (string? search, OrderStatus? status, int? page, int? size, IQueryHandler<ListStoreSales, PagedResult<OrderView>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListStoreSales(search, status, page ?? 1, size ?? PageRequest.DefaultSize), ct)).ToPage())
            .WithName("ListStoreSales")
            .WithSummary("Store orders (papers, bundles, marking schemes), newest first, by reference, buyer name or email, and status")
            .Produces<PageEnvelope<OrderView>>();

        admin.MapGet("/downloads", async (Guid? paperId, Guid? userId, bool? flagged, int? page, int? size, IQueryHandler<ListStoreDownloads, PagedResult<StoreDownloadView>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListStoreDownloads(paperId, userId, flagged ?? false, page ?? 1, size ?? PageRequest.DefaultSize), ct)).ToPage())
            .WithName("ListStoreDownloads")
            .WithSummary("The downloads log: every opening of a bought paper, newest first, by paper or person; flagged=true for links opened in several places and bursts")
            .Produces<PageEnvelope<StoreDownloadView>>();

        admin.MapGet("/report", async (DateOnly from, DateOnly to, StoreReportGrouping? groupBy, IQueryHandler<GetStoreReport, StoreReport> handler, CancellationToken ct) =>
                (await handler.Handle(new GetStoreReport(from, to, groupBy ?? StoreReportGrouping.Month), ct)).ToOk())
            .WithName("GetStoreReport")
            .WithSummary("Store reports between two dates (EAT, both included, up to a year): sales by period, paper, subject, grade and county; preview-to-purchase conversion; marking-scheme volumes and turnaround")
            .Produces<StoreReport>()
            .ProducesValidationProblem();

        admin.MapGet("/report/sales.csv", async (DateOnly from, DateOnly to, IQueryHandler<ExportStoreSales, CsvFile> handler, HttpContext http, CancellationToken ct) =>
            {
                var file = await handler.Handle(new ExportStoreSales(from, to), ct);
                if (file.IsFailure)
                {
                    return file.ToProblem();
                }

                http.Response.Headers.CacheControl = "no-store, private";
                http.Response.Headers["X-Content-Type-Options"] = "nosniff";
                return Results.File(file.Value.Content, "text/csv; charset=utf-8", file.Value.FileName);
            })
            .WithName("ExportStoreSales")
            .WithSummary("Every paper sold between two dates (EAT, both included, up to a year) as CSV: order, paper, subjects, grades, buyer's county and its share of the price")
            .Produces(StatusCodes.Status200OK, contentType: "text/csv")
            .ProducesValidationProblem();

        admin.MapGet("/papers", async (string? search, IQueryHandler<ListSellablePapers, IReadOnlyList<SellablePaper>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListSellablePapers(search), ct)).ToOk())
            .WithName("ListSellablePapers")
            .WithSummary("Past papers and exams to put in products, each with whether it may be sold and why not")
            .Produces<IReadOnlyList<SellablePaper>>();
    }
}
