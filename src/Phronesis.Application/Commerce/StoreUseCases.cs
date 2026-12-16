using Phronesis.Application.Abstractions;
using Phronesis.Application.Academic;
using Phronesis.Application.Administration;
using Phronesis.Application.Content;
using Phronesis.Application.Identity;
using Phronesis.Domain.Commerce;
using Phronesis.Domain.Common;
using Phronesis.Domain.Content;

namespace Phronesis.Application.Commerce;

// ---------------------------------------------------------------- ports

public interface IStoreProductRepository
{
    void Add(StoreProduct product);

    Task<StoreProduct?> FindAsync(Guid id, CancellationToken cancellationToken);

    Task<StoreProduct?> FindBySlugAsync(string slug, CancellationToken cancellationToken);

    /// <summary>The products with these ids that exist, in no particular order.</summary>
    Task<IReadOnlyList<StoreProduct>> FindManyAsync(IEnumerable<Guid> ids, CancellationToken cancellationToken);

    Task<bool> SlugTakenAsync(string slug, CancellationToken cancellationToken);

    /// <summary>Every product, for staff: newest first, optionally by status and by words in the title or slug.</summary>
    Task<IReadOnlyList<StoreProduct>> ListAsync(StoreProductStatus? status, string? search, CancellationToken cancellationToken);

    /// <summary>Listed products matching the search, in the order asked. Popular counts preview viewers since <paramref name="popularSince"/>.</summary>
    Task<PagedResult<StoreProduct>> CatalogueAsync(
        StoreQuery query, StoreSort sort, bool featuredOnly, DateTimeOffset popularSince, PageRequest page, CancellationToken cancellationToken);

    /// <summary>The catalogue facts of every listed product matching the words, for counting filters.</summary>
    Task<IReadOnlyList<StoreFacets>> ListedFacetsAsync(string? text, CancellationToken cancellationToken);

    /// <summary>Listed products' addresses and when each last changed, for the sitemap.</summary>
    Task<IReadOnlyList<StoreSitemapEntry>> SitemapAsync(CancellationToken cancellationToken);

    void Add(StorePreviewOpen open);

    /// <summary>Whether this viewer already opened this paper's preview in this product since <paramref name="since"/>.</summary>
    Task<bool> PreviewedSinceAsync(Guid productId, Guid paperId, string viewer, DateTimeOffset since, CancellationToken cancellationToken);
}

/// <summary>What buyers search the catalogue by: words in the title or description, and the papers' grade, subject, exam type, year and term.</summary>
public sealed record StoreQuery(string? Text, int? Grade, string? Subject, ExamKind? ExamKind, int? Year, int? Term)
{
    public static readonly StoreQuery All = new(null, null, null, null, null, null);

    public StoreQuery Normalised() => this with
    {
        Text = string.IsNullOrWhiteSpace(Text) ? null : Text.Trim()[..Math.Min(Text.Trim().Length, 100)],
        Subject = string.IsNullOrWhiteSpace(Subject) ? null : Subject.Trim().ToLowerInvariant(),
    };

    /// <summary>Whether a product's facts match every filter but the one named (for counting that filter's values).</summary>
    public bool Matches(StoreFacets f, string? except = null) =>
        (except == "grade" || Grade is null || f.Grades.Contains(Grade.Value))
        && (except == "subject" || Subject is null || f.SubjectCodes.Contains(Subject, StringComparer.Ordinal))
        && (except == "examKind" || ExamKind is null || f.ExamKinds.Contains(ExamKind.Value.ToString(), StringComparer.Ordinal))
        && (except == "year" || Year is null || f.Years.Contains(Year.Value))
        && (except == "term" || Term is null || f.Terms.Contains(Term.Value));
}

public sealed record StoreSitemapEntry(string Slug, DateTimeOffset UpdatedAt);

/// <summary>Exam papers as the content module holds them (P5.7), for deciding what the store may sell.</summary>
public interface IStorePapers
{
    Task<IReadOnlyList<Resource>> FindAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

    /// <summary>Past papers and exams not withdrawn, by words in the title or the reference, newest first.</summary>
    Task<IReadOnlyList<Resource>> SearchAsync(string? search, int limit, CancellationToken cancellationToken);
}

// ---------------------------------------------------------------- views

/// <summary>A paper in a product, for staff: whether it may be sold now and, if not, why.</summary>
public sealed record StoreProductPaper(Guid Id, string Reference, string Title, bool Sellable, IReadOnlyList<string> Problems);

/// <summary>An exam paper staff can put in a product, and whether it may be sold.</summary>
public sealed record SellablePaper(
    Guid Id, string Reference, string Title, ResourceType Type, ExamDetails? Exam, IReadOnlyList<int> Grades, IReadOnlyList<string> SubjectCodes,
    bool Sellable, IReadOnlyList<string> Problems);

public sealed record StoreProductSummary(
    Guid Id, string Slug, string Title, StoreProductKind Kind, int Papers, decimal Price, decimal PriceNow, bool SaleOn, StoreProductStatus Status,
    bool IsFeatured, bool IsNew, DateTimeOffset? ListedAt)
{
    public static StoreProductSummary Of(StoreProduct p, DateTimeOffset now) => new(
        p.Id, p.Slug, p.Title, p.Kind, p.PaperIds.Count, p.Price, p.PriceAt(now), p.IsSaleOnAt(now), p.Status, p.IsFeatured, p.IsNewAt(now), p.ListedAt);
}

public sealed record StoreProductView(
    Guid Id, string Slug, string Title, string? Description, StoreProductKind Kind, decimal Price, decimal? SalePrice,
    DateTimeOffset? SaleStartsAt, DateTimeOffset? SaleEndsAt, decimal PriceNow, bool SaleOn, int PreviewPages, StoreProductStatus Status,
    bool IsFeatured, bool IsNew, DateTimeOffset? ListedAt, DateTimeOffset? RetiredAt, IReadOnlyList<StoreProductPaper> Papers,
    int DownloadLimit, int LinkMinutes, bool MarkingSchemesIncluded, decimal? MarkingSchemePrice);

/// <summary>A paper as buyers see it on a product page.</summary>
public sealed record StorePaperView(
    Guid Id, string Reference, string Title, ResourceType Type, ExamDetails? Exam, IReadOnlyList<int> Grades, IReadOnlyList<ClassifiedSubject> Subjects,
    int Pages, bool HasMarkingScheme);

/// <summary>A product in the public catalogue.</summary>
public sealed record StoreListing(
    Guid Id, string Slug, string Title, StoreProductKind Kind, decimal Price, decimal PriceNow, string Currency, bool SaleOn, DateTimeOffset? SaleEndsAt,
    bool IsFeatured, bool IsNew, int Papers, IReadOnlyList<int> Grades, IReadOnlyList<ClassifiedSubject> Subjects, IReadOnlyList<ExamKind> ExamKinds,
    IReadOnlyList<int> Years);

/// <summary>
/// A product page: what it sells, what it costs, the free preview of each paper, and how marking schemes are released:
/// included (on request, at once), or on request at <paramref name="MarkingSchemePrice"/> (free when not set).
/// </summary>
public sealed record StoreProductPage(
    StoreListing Product, string? Description, int PreviewPages, IReadOnlyList<StorePaperView> Papers, bool MarkingSchemesIncluded, decimal? MarkingSchemePrice);

public static class StoreErrors
{
    public static readonly Error NotFound = Error.NotFound("commerce.product_not_found", "There is no such product.");

    public static readonly Error PaperNotInProduct = Error.NotFound("commerce.paper_not_in_product", "This paper isn't part of the product.");

    public static Error SlugTaken(string slug) => Error.Conflict("commerce.slug_taken", $"Another product already uses the address \"{slug}\".");
}

// ---------------------------------------------------------------- the rules

/// <summary>
/// Which papers the store may sell (decisions §6, O-18): published past papers or exams with their exam details
/// and a PDF, not a free library sample, and with the rights on file: a Phronesis original, a teacher's paper
/// under the teacher agreement, or a third-party paper whose written licence is attached and current. Open-licence
/// papers are not sold. Bundles must hold together: one subject, or one grade and term.
/// </summary>
public sealed class StoreCatalogue(IStorePapers papers, ICurriculumCatalogue curriculum, IClock clock)
{
    public static readonly IReadOnlySet<ResourceType> PaperTypes = new HashSet<ResourceType> { ResourceType.PastPaper, ResourceType.Exam };

    /// <summary>The papers, in the order asked, with any reason each can't be sold (null where there is no such paper).</summary>
    public async Task<IReadOnlyList<(Guid Id, Resource? Paper, IReadOnlyList<string> Problems)>> CheckAsync(
        IReadOnlyList<Guid> ids, CancellationToken cancellationToken)
    {
        var found = (await papers.FindAsync(ids.Distinct().ToList(), cancellationToken)).ToDictionary(r => r.Id);
        var today = DateOnly.FromDateTime(clock.UtcNow.UtcDateTime);
        return ids.Select(id => (id, found.GetValueOrDefault(id), ProblemsOf(found.GetValueOrDefault(id), today))).ToList();
    }

    public static IReadOnlyList<string> ProblemsOf(Resource? paper, DateOnly today)
    {
        if (paper is null)
        {
            return ["There is no such paper."];
        }

        if (!PaperTypes.Contains(paper.Type))
        {
            return ["Only past papers and exams are sold."];
        }

        var problems = new List<string>();
        if (paper.PublishedVersion is null || paper.Status == ResourceStatus.Archived)
        {
            problems.Add("It isn't published. Papers pass content review before they are sold.");
        }
        else if (Live(paper).File is null)
        {
            problems.Add("Its published version has no PDF.");
        }

        if (paper.Exam is null)
        {
            problems.Add("Its exam details (type, year, marks) aren't recorded.");
        }

        if (paper.Access == AccessLevel.Free)
        {
            problems.Add("It is a free sample in the library, so it isn't sold.");
        }

        switch (paper.LicenceType)
        {
            case LicenceType.OpenLicence:
                problems.Add("Open-licence papers aren't sold: only Phronesis papers and papers licensed in writing.");
                break;
            case LicenceType.ThirdPartyLicence when paper.Evidence is null:
                problems.Add("Attach the written licence as rights evidence before selling it.");
                break;
        }

        if (paper.LicenceExpiresOn is { } expires && expires < today)
        {
            problems.Add($"Its licence expired on {expires:d MMM yyyy}.");
        }

        return problems;
    }

    /// <summary>Why the papers don't make the kind of bundle chosen, if they don't.</summary>
    public static string? BundleProblem(StoreProductKind kind, IReadOnlyList<Resource> papers)
    {
        if (papers.Count < 2)
        {
            return null;
        }

        switch (kind)
        {
            case StoreProductKind.SubjectBundle when papers.Select(p => Live(p).SubjectCodes).Aggregate((a, b) => a.Intersect(b, StringComparer.Ordinal).ToList()).Count == 0:
                return "A subject bundle's papers share a subject.";
            case StoreProductKind.GradeTermBundle when papers.Select(p => Live(p).Grades).Aggregate((a, b) => a.Intersect(b).ToList()).Count == 0
                || papers.Select(p => p.Exam?.Term).Distinct().Count() != 1 || papers[0].Exam?.Term is null:
                return "A grade and term bundle's papers share a grade and are all for the same term.";
            default:
                return null;
        }
    }

    /// <summary>The catalogue facts of the papers, kept with the product.</summary>
    public static StoreFacets FacetsOf(IEnumerable<Resource> papers)
    {
        var list = papers.ToList();
        return new StoreFacets(
            list.SelectMany(p => Live(p).Grades).Distinct().Order().ToList(),
            list.SelectMany(p => Live(p).SubjectCodes).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList(),
            list.Where(p => p.Exam is not null).Select(p => p.Exam!.Kind.ToString()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList(),
            list.Where(p => p.Exam is not null).Select(p => p.Exam!.Year).Distinct().OrderDescending().ToList(),
            list.Where(p => p.Exam?.Term is not null).Select(p => p.Exam!.Term!.Value).Distinct().Order().ToList());
    }

    /// <summary>What buyers see of a paper: its published version (or the working copy while unpublished).</summary>
    public static (IReadOnlyList<int> Grades, IReadOnlyList<string> SubjectCodes, string Title, ResourceFile? File) Live(Resource paper)
    {
        var live = paper.PublishedVersion is { } n ? paper.Versions.FirstOrDefault(v => v.Number == n) : null;
        return live is null
            ? (paper.Grades, paper.SubjectCodes, paper.Title, null)
            : (live.Grades, live.SubjectCodes, live.Title ?? paper.Title, live.File);
    }

    /// <summary>Checks a product's papers can be sold together, and keeps their facts with it. Returns the problems, empty when it may be sold.</summary>
    public async Task<IReadOnlyList<string>> ReadyToSellAsync(StoreProduct product, CancellationToken cancellationToken)
    {
        var checks = await CheckAsync(product.PaperIds, cancellationToken);
        var problems = checks
            .Where(c => c.Problems.Count > 0)
            .SelectMany(c => c.Problems.Select(p => c.Paper is null ? p : $"{c.Paper.Reference} {Live(c.Paper).Title}: {p}"))
            .ToList();
        var resources = checks.Where(c => c.Paper is not null).Select(c => c.Paper!).ToList();
        if (BundleProblem(product.Kind, resources) is { } bundle)
        {
            problems.Add(bundle);
        }

        product.Describe(FacetsOf(resources));
        return problems;
    }

    public async Task<IReadOnlyList<ClassifiedSubject>> SubjectsAsync(IEnumerable<string> codes, CancellationToken cancellationToken)
    {
        var snapshot = await curriculum.CurrentAsync(cancellationToken);
        return codes.Select(c => new ClassifiedSubject(c, snapshot.FindSubject(c)?.Name ?? c)).ToList();
    }

    internal static ValidationError NotSellable(IReadOnlyList<string> problems) =>
        new(new Dictionary<string, string[]> { ["paperIds"] = [.. problems] });
}

// ---------------------------------------------------------------- staff

public sealed record ListStoreProducts(StoreProductStatus? Status, string? Search) : IQuery<IReadOnlyList<StoreProductSummary>>;

internal sealed class ListStoreProductsHandler(IStoreProductRepository products, IClock clock) : IQueryHandler<ListStoreProducts, IReadOnlyList<StoreProductSummary>>
{
    public async Task<Result<IReadOnlyList<StoreProductSummary>>> Handle(ListStoreProducts query, CancellationToken cancellationToken) =>
        Result.Success<IReadOnlyList<StoreProductSummary>>(
            (await products.ListAsync(query.Status, string.IsNullOrWhiteSpace(query.Search) ? null : query.Search.Trim(), cancellationToken))
                .Select(p => StoreProductSummary.Of(p, clock.UtcNow)).ToList());
}

public sealed record GetStoreProduct(Guid Id) : IQuery<StoreProductView>;

internal sealed class GetStoreProductHandler(IStoreProductRepository products, StoreCatalogue catalogue, IClock clock) : IQueryHandler<GetStoreProduct, StoreProductView>
{
    public async Task<Result<StoreProductView>> Handle(GetStoreProduct query, CancellationToken cancellationToken) =>
        await products.FindAsync(query.Id, cancellationToken) is { } product
            ? await StoreViews.OfAsync(product, catalogue, clock.UtcNow, cancellationToken)
            : StoreErrors.NotFound;
}

/// <summary>Exam papers staff can put in products, each with whether it may be sold and why not.</summary>
public sealed record ListSellablePapers(string? Search) : IQuery<IReadOnlyList<SellablePaper>>;

internal sealed class ListSellablePapersHandler(IStorePapers papers, IClock clock) : IQueryHandler<ListSellablePapers, IReadOnlyList<SellablePaper>>
{
    public async Task<Result<IReadOnlyList<SellablePaper>>> Handle(ListSellablePapers query, CancellationToken cancellationToken)
    {
        var today = DateOnly.FromDateTime(clock.UtcNow.UtcDateTime);
        var found = await papers.SearchAsync(string.IsNullOrWhiteSpace(query.Search) ? null : query.Search.Trim(), 50, cancellationToken);
        return Result.Success<IReadOnlyList<SellablePaper>>(found.Select(r =>
        {
            var live = StoreCatalogue.Live(r);
            var problems = StoreCatalogue.ProblemsOf(r, today);
            return new SellablePaper(r.Id, r.Reference, live.Title, r.Type, r.Exam, live.Grades, live.SubjectCodes, problems.Count == 0, problems);
        }).ToList());
    }
}

internal static class StoreViews
{
    public static async Task<StoreProductView> OfAsync(StoreProduct p, StoreCatalogue catalogue, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var papers = (await catalogue.CheckAsync(p.PaperIds, cancellationToken))
            .Select(c => new StoreProductPaper(
                c.Id, c.Paper?.Reference ?? string.Empty, c.Paper is null ? "Unknown paper" : StoreCatalogue.Live(c.Paper).Title, c.Problems.Count == 0, c.Problems))
            .ToList();
        return new StoreProductView(
            p.Id, p.Slug, p.Title, p.Description, p.Kind, p.Price, p.SalePrice, p.SaleStartsAt, p.SaleEndsAt, p.PriceAt(now), p.IsSaleOnAt(now),
            p.PreviewPages, p.Status, p.IsFeatured, p.IsNewAt(now), p.ListedAt, p.RetiredAt, papers, p.DownloadLimit, p.LinkMinutes, p.MarkingSchemesIncluded, p.MarkingSchemePrice);
    }

    public static object Terms(StoreProduct p) =>
        new { p.Slug, p.Title, p.Kind, p.PaperIds, p.Price, p.SalePrice, p.SaleStartsAt, p.SaleEndsAt, p.PreviewPages, p.DownloadLimit, p.LinkMinutes, p.MarkingSchemesIncluded, p.MarkingSchemePrice };
}

/// <summary>A new product, as a draft. Its papers must be past papers or exams; whether they may be sold is checked when it is listed.</summary>
[Audited("store.product_create")]
public sealed record CreateStoreProduct(
    string? Slug, string Title, string? Description, StoreProductKind Kind, IReadOnlyList<Guid> PaperIds, decimal Price,
    decimal? SalePrice, DateTimeOffset? SaleStartsAt, DateTimeOffset? SaleEndsAt, int? PreviewPages,
    int? DownloadLimit = null, int? LinkMinutes = null, bool? MarkingSchemesIncluded = null, decimal? MarkingSchemePrice = null) : ICommand<StoreProductView>;

internal sealed class CreateStoreProductHandler(IStoreProductRepository products, StoreCatalogue catalogue, IAuditTrail audit, IClock clock)
    : ICommandHandler<CreateStoreProduct, StoreProductView>
{
    public async Task<Result<StoreProductView>> Handle(CreateStoreProduct command, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var slug = string.IsNullOrWhiteSpace(command.Slug) ? StoreProduct.SlugFrom(command.Title) : command.Slug;
        var created = StoreProduct.Create(
            slug, command.Title, command.Description, command.Kind, command.PaperIds ?? [], command.Price, command.SalePrice, command.SaleStartsAt,
            command.SaleEndsAt, command.PreviewPages, command.DownloadLimit, command.LinkMinutes, command.MarkingSchemesIncluded, command.MarkingSchemePrice);
        if (created.IsFailure)
        {
            return created.Error;
        }

        var product = created.Value;
        if (await products.SlugTakenAsync(product.Slug, cancellationToken))
        {
            return StoreErrors.SlugTaken(product.Slug);
        }

        var checks = await catalogue.CheckAsync(product.PaperIds, cancellationToken);
        if (checks.FirstOrDefault(c => c.Paper is null || !StoreCatalogue.PaperTypes.Contains(c.Paper.Type)) is { Problems: [var problem, ..] })
        {
            return StoreCatalogue.NotSellable([problem]);
        }

        product.Describe(StoreCatalogue.FacetsOf(checks.Select(c => c.Paper!)));
        products.Add(product);
        audit.Record("store.product_create", nameof(StoreProduct), product.Id.ToString(), after: StoreViews.Terms(product));
        return await StoreViews.OfAsync(product, catalogue, now, cancellationToken);
    }
}

/// <summary>Changes a product's terms or papers. A product on sale must still be sellable afterwards.</summary>
[Audited("store.product_update")]
public sealed record UpdateStoreProduct(
    Guid Id, string Title, string? Description, StoreProductKind Kind, IReadOnlyList<Guid> PaperIds, decimal Price,
    decimal? SalePrice, DateTimeOffset? SaleStartsAt, DateTimeOffset? SaleEndsAt, int? PreviewPages,
    int? DownloadLimit = null, int? LinkMinutes = null, bool? MarkingSchemesIncluded = null, decimal? MarkingSchemePrice = null) : ICommand<StoreProductView>;

internal sealed class UpdateStoreProductHandler(IStoreProductRepository products, StoreCatalogue catalogue, IAuditTrail audit, IClock clock)
    : ICommandHandler<UpdateStoreProduct, StoreProductView>
{
    public async Task<Result<StoreProductView>> Handle(UpdateStoreProduct command, CancellationToken cancellationToken)
    {
        if (await products.FindAsync(command.Id, cancellationToken) is not { } product)
        {
            return StoreErrors.NotFound;
        }

        var before = StoreViews.Terms(product);
        var updated = product.Update(
            command.Title, command.Description, command.Kind, command.PaperIds ?? [], command.Price, command.SalePrice, command.SaleStartsAt,
            command.SaleEndsAt, command.PreviewPages, command.DownloadLimit, command.LinkMinutes, command.MarkingSchemesIncluded, command.MarkingSchemePrice);
        if (updated.IsFailure)
        {
            return updated.Error;
        }

        var problems = await catalogue.ReadyToSellAsync(product, cancellationToken);
        if (product.IsSold && problems.Count > 0)
        {
            return StoreCatalogue.NotSellable(problems);
        }

        audit.Record("store.product_update", nameof(StoreProduct), product.Id.ToString(), before, StoreViews.Terms(product));
        return await StoreViews.OfAsync(product, catalogue, clock.UtcNow, cancellationToken);
    }
}

/// <summary>Puts a product in the catalogue, once every paper may be sold and the bundle holds together.</summary>
[Audited("store.product_list")]
public sealed record ListStoreProduct(Guid Id) : ICommand<StoreProductView>;

internal sealed class ListStoreProductHandler(IStoreProductRepository products, StoreCatalogue catalogue, IAuditTrail audit, IClock clock)
    : ICommandHandler<ListStoreProduct, StoreProductView>
{
    public async Task<Result<StoreProductView>> Handle(ListStoreProduct command, CancellationToken cancellationToken)
    {
        if (await products.FindAsync(command.Id, cancellationToken) is not { } product)
        {
            return StoreErrors.NotFound;
        }

        if (product.Status == StoreProductStatus.Draft || product.Status == StoreProductStatus.Unlisted)
        {
            var problems = await catalogue.ReadyToSellAsync(product, cancellationToken);
            if (problems.Count > 0)
            {
                return StoreCatalogue.NotSellable(problems);
            }
        }

        var now = clock.UtcNow;
        var listed = product.List(now);
        if (listed.IsFailure)
        {
            return listed.Error;
        }

        audit.Record("store.product_list", nameof(StoreProduct), product.Id.ToString(), after: new { product.Slug, Price = product.PriceAt(now), Papers = product.PaperIds.Count });
        return await StoreViews.OfAsync(product, catalogue, now, cancellationToken);
    }
}

public enum StoreProductAction
{
    Unlist,
    Retire,
    Feature,
    Unfeature,
}

/// <summary>Unlists, retires, features or stops featuring a product.</summary>
[Audited("store.product_change")]
public sealed record ChangeStoreProduct(Guid Id, StoreProductAction Action) : ICommand<StoreProductView>;

internal sealed class ChangeStoreProductHandler(IStoreProductRepository products, StoreCatalogue catalogue, IAuditTrail audit, IClock clock)
    : ICommandHandler<ChangeStoreProduct, StoreProductView>
{
    public async Task<Result<StoreProductView>> Handle(ChangeStoreProduct command, CancellationToken cancellationToken)
    {
        if (await products.FindAsync(command.Id, cancellationToken) is not { } product)
        {
            return StoreErrors.NotFound;
        }

        var now = clock.UtcNow;
        var before = new { product.Status, product.IsFeatured };
        var changed = command.Action switch
        {
            StoreProductAction.Unlist => product.Unlist(),
            StoreProductAction.Retire => product.Retire(now),
            StoreProductAction.Feature => product.Feature(true),
            StoreProductAction.Unfeature => product.Feature(false),
            _ => Result.Failure(new ValidationError(new Dictionary<string, string[]> { ["action"] = ["Choose what to do."] })),
        };
        if (changed.IsFailure)
        {
            return changed.Error;
        }

        audit.Record("store.product_change", nameof(StoreProduct), product.Id.ToString(), before, new { command.Action, product.Status, product.IsFeatured });
        return await StoreViews.OfAsync(product, catalogue, now, cancellationToken);
    }
}

// ---------------------------------------------------------------- the public catalogue

/// <summary>
/// The public catalogue (P7.12): listed products matching the search, recommended (featured first, then newest),
/// newest, or popular (most preview viewers lately; staff set how many days count). Anyone may browse once the store is released.
/// </summary>
public sealed record BrowseStore(StoreQuery Query, StoreSort Sort = StoreSort.Recommended, bool FeaturedOnly = false, int Page = 1, int Size = PageRequest.DefaultSize)
    : IQuery<PagedResult<StoreListing>>;

internal sealed class BrowseStoreHandler(IStoreProductRepository products, StoreCatalogue catalogue, IPlatformConfiguration platform, IClock clock)
    : IQueryHandler<BrowseStore, PagedResult<StoreListing>>
{
    public async Task<Result<PagedResult<StoreListing>>> Handle(BrowseStore query, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var popularSince = now.AddDays(-await platform.SettingAsync(SystemSettings.PopularDays, cancellationToken));
        var page = await products.CatalogueAsync(
            query.Query.Normalised(), query.Sort, query.FeaturedOnly, popularSince, new PageRequest(query.Page, query.Size), cancellationToken);
        var items = new List<StoreListing>();
        foreach (var p in page.Items)
        {
            items.Add(await StoreListings.OfAsync(p, catalogue, now, cancellationToken));
        }

        return new PagedResult<StoreListing>(items, page.Page, page.Size, page.TotalItems);
    }
}

public sealed record FacetCount(int Value, int Count);

public sealed record SubjectFacetCount(string Code, string Name, int Count);

public sealed record ExamKindFacetCount(ExamKind Value, int Count);

/// <summary>How many listed products each filter value would show, given the other filters chosen.</summary>
public sealed record StoreFacetCounts(
    IReadOnlyList<FacetCount> Grades, IReadOnlyList<SubjectFacetCount> Subjects, IReadOnlyList<ExamKindFacetCount> ExamKinds,
    IReadOnlyList<FacetCount> Years, IReadOnlyList<FacetCount> Terms);

public sealed record GetStoreFacets(StoreQuery Query) : IQuery<StoreFacetCounts>;

internal sealed class GetStoreFacetsHandler(IStoreProductRepository products, StoreCatalogue catalogue) : IQueryHandler<GetStoreFacets, StoreFacetCounts>
{
    public async Task<Result<StoreFacetCounts>> Handle(GetStoreFacets query, CancellationToken cancellationToken)
    {
        var q = query.Query.Normalised();
        var all = await products.ListedFacetsAsync(q.Text, cancellationToken);

        static IReadOnlyList<FacetCount> Count(IEnumerable<StoreFacets> facets, Func<StoreFacets, IEnumerable<int>> values, bool descending) =>
            facets.SelectMany(values).GroupBy(v => v)
                .Select(g => new FacetCount(g.Key, g.Count()))
                .OrderBy(c => descending ? -c.Value : c.Value).ToList();

        var subjects = all.Where(f => q.Matches(f, "subject")).SelectMany(f => f.SubjectCodes).GroupBy(c => c, StringComparer.Ordinal).ToList();
        var names = await catalogue.SubjectsAsync(subjects.Select(g => g.Key), cancellationToken);
        return new StoreFacetCounts(
            Count(all.Where(f => q.Matches(f, "grade")), f => f.Grades, descending: false),
            subjects.Select(g => new SubjectFacetCount(g.Key, names.First(n => n.Code == g.Key).Name, g.Count()))
                .OrderBy(c => c.Name, StringComparer.CurrentCulture).ToList(),
            all.Where(f => q.Matches(f, "examKind")).SelectMany(f => f.ExamKinds).GroupBy(k => k, StringComparer.Ordinal)
                .Select(g => new ExamKindFacetCount(Enum.Parse<ExamKind>(g.Key), g.Count())).OrderBy(c => c.Value).ToList(),
            Count(all.Where(f => q.Matches(f, "year")), f => f.Years, descending: true),
            Count(all.Where(f => q.Matches(f, "term")), f => f.Terms, descending: false));
    }
}

/// <summary>Listed products' addresses, for the public sitemap.</summary>
public sealed record GetStoreSitemap : IQuery<IReadOnlyList<StoreSitemapEntry>>;

internal sealed class GetStoreSitemapHandler(IStoreProductRepository products) : IQueryHandler<GetStoreSitemap, IReadOnlyList<StoreSitemapEntry>>
{
    public async Task<Result<IReadOnlyList<StoreSitemapEntry>>> Handle(GetStoreSitemap query, CancellationToken cancellationToken) =>
        Result.Success(await products.SitemapAsync(cancellationToken));
}

internal static class StoreListings
{
    public static async Task<StoreListing> OfAsync(StoreProduct p, StoreCatalogue catalogue, DateTimeOffset now, CancellationToken cancellationToken) => new(
        p.Id, p.Slug, p.Title, p.Kind, p.Price, p.PriceAt(now), StoreProduct.Currency, p.IsSaleOnAt(now), p.IsSaleOnAt(now) ? p.SaleEndsAt : null,
        p.IsFeatured, p.IsNewAt(now), p.PaperIds.Count, p.Facets.Grades, await catalogue.SubjectsAsync(p.Facets.SubjectCodes, cancellationToken),
        p.Facets.ExamKinds.Select(Enum.Parse<ExamKind>).ToList(), p.Facets.Years);
}

/// <summary>A product page, for a product on sale (listed, or unlisted and reached by its link). Papers no longer published are left out.</summary>
public sealed record GetStoreProductPage(string Slug) : IQuery<StoreProductPage>;

internal sealed class GetStoreProductPageHandler(IStoreProductRepository products, IStorePapers papers, StoreCatalogue catalogue, IClock clock)
    : IQueryHandler<GetStoreProductPage, StoreProductPage>
{
    public async Task<Result<StoreProductPage>> Handle(GetStoreProductPage query, CancellationToken cancellationToken)
    {
        if (await products.FindBySlugAsync(query.Slug.Trim().ToLowerInvariant(), cancellationToken) is not { IsSold: true } product)
        {
            return StoreErrors.NotFound;
        }

        var found = (await papers.FindAsync(product.PaperIds, cancellationToken)).ToDictionary(r => r.Id);
        var shown = new List<StorePaperView>();
        foreach (var id in product.PaperIds)
        {
            if (found.GetValueOrDefault(id) is not { } paper || paper.Status == ResourceStatus.Archived || StoreCatalogue.Live(paper) is not { File: { } file } live)
            {
                continue;
            }

            shown.Add(new StorePaperView(
                paper.Id, paper.Reference, live.Title, paper.Type, paper.Exam, live.Grades, await catalogue.SubjectsAsync(live.SubjectCodes, cancellationToken),
                file.Pages, paper.MarkingSchemeId is not null));
        }

        return new StoreProductPage(
            await StoreListings.OfAsync(product, catalogue, clock.UtcNow, cancellationToken), product.Description, product.PreviewPages, shown,
            product.MarkingSchemesIncluded, product.MarkingSchemePrice);
    }
}

/// <summary>
/// A short-lived link to the free preview of a paper in a product on sale: its opening pages only (the cover and
/// instructions), watermarked as a preview. Every opening is logged.
/// </summary>
public sealed record IssueStorePreviewLink(string Slug, Guid PaperId) : ICommand<FileLink>;

internal sealed class IssueStorePreviewLinkHandler(
    IStoreProductRepository products, IStorePapers papers, FileLinks links, ICurrentUser user, IRequestContext request, IClock clock)
    : ICommandHandler<IssueStorePreviewLink, FileLink>
{
    public async Task<Result<FileLink>> Handle(IssueStorePreviewLink command, CancellationToken cancellationToken)
    {
        if (await products.FindBySlugAsync(command.Slug.Trim().ToLowerInvariant(), cancellationToken) is not { IsSold: true } product)
        {
            return StoreErrors.NotFound;
        }

        if (!product.PaperIds.Contains(command.PaperId))
        {
            return StoreErrors.PaperNotInProduct;
        }

        var paper = (await papers.FindAsync([command.PaperId], cancellationToken)).SingleOrDefault();
        if (paper is null || paper.Status == ResourceStatus.Archived || paper.PublishedVersion is not { } version || StoreCatalogue.Live(paper).File is not { } file)
        {
            return ResourceFileErrors.NoFile;
        }

        // One open per viewer and paper a day counts towards "popular".
        var now = clock.UtcNow;
        var open = StorePreviewOpen.Record(product.Id, paper.Id, user.UserId, request.IpAddress, now);
        if (!await products.PreviewedSinceAsync(product.Id, paper.Id, open.Viewer, now.AddDays(-1), cancellationToken))
        {
            products.Add(open);
        }

        return links.Issue(paper.Id, version, user.UserId, FileAccessMode.Preview, Math.Min(product.PreviewPages, file.Pages));
    }
}
