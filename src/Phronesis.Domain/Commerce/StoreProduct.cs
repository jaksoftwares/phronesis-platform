using System.Text.RegularExpressions;
using Phronesis.Domain.Common;

namespace Phronesis.Domain.Commerce;

/// <summary>What a store product sells: one paper, or a bundle of papers.</summary>
public enum StoreProductKind
{
    /// <summary>One exam paper.</summary>
    Paper,

    /// <summary>Papers in one subject, e.g. "Mathematics Grade 7–9 set".</summary>
    SubjectBundle,

    /// <summary>Papers for one grade and term, e.g. "Grade 8 Term 2, all subjects".</summary>
    GradeTermBundle,

    /// <summary>Any set of papers, e.g. a whole year's papers.</summary>
    FullSet,
}

/// <summary>
/// Drafts are being set up; listed products are in the catalogue and on sale; unlisted ones are on sale only to
/// people with the link; retired ones are no longer sold but kept for orders that name them.
/// </summary>
/// <summary>How the catalogue is ordered: featured first then newest, newest listed, or most previewed lately.</summary>
public enum StoreSort
{
    Recommended,
    Newest,
    Popular,
}

public enum StoreProductStatus
{
    Draft,
    Listed,
    Unlisted,
    Retired,
}

/// <summary>The catalogue facts of a product's papers, kept with it for listing and filtering (refreshed when it is saved).</summary>
public sealed record StoreFacets(IReadOnlyList<int> Grades, IReadOnlyList<string> SubjectCodes, IReadOnlyList<string> ExamKinds, IReadOnlyList<int> Years, IReadOnlyList<int> Terms)
{
    public static readonly StoreFacets None = new([], [], [], [], []);
}

/// <summary>
/// Something sold in the exam papers store (P7.11, decisions §6): one paper or a bundle, at a price in whole
/// Kenyan shillings, optionally on sale for a while. Which papers may be sold (published, rights on file, O-18)
/// is checked when the product is listed and whenever a listed product changes. Orders copy the terms when they
/// are made (P7.13), so changing a product never changes what someone bought.
/// </summary>
public sealed partial class StoreProduct : AggregateRoot
{
    public const int MaxSlugLength = 80;
    public const int MaxTitleLength = 120;
    public const int MaxDescriptionLength = 2000;
    public const int MaxPapers = 60;
    public const decimal MaxPrice = 100_000m;
    public const int MaxPreviewPages = 3;
    public const int DefaultPreviewPages = 2;
    public const string Currency = "KES";

    /// <summary>Downloads of each paper a buyer gets by default (decisions §6.9).</summary>
    public const int DefaultDownloadLimit = 5;
    public const int MaxDownloadLimit = 20;

    /// <summary>How long a buyer's file link lasts by default, in minutes.</summary>
    public const int DefaultLinkMinutes = 15;
    public const int MinLinkMinutes = 5;
    public const int MaxLinkMinutes = 60;

    /// <summary>How long a newly listed product shows as new.</summary>
    public static readonly TimeSpan NewFor = TimeSpan.FromDays(30);

    private readonly List<int> _grades = [];
    private readonly List<string> _subjectCodes = [];
    private readonly List<string> _examKinds = [];
    private readonly List<int> _years = [];
    private readonly List<int> _terms = [];

    private StoreProduct()
    {
    }

    /// <summary>Its address in the store, e.g. <c>grade-8-mathematics-end-of-term-2-2026</c>. Never changes once listed.</summary>
    public string Slug { get; private set; } = string.Empty;

    public string Title { get; private set; } = string.Empty;

    public string? Description { get; private set; }

    public StoreProductKind Kind { get; private set; }

    /// <summary>The exam-paper resources sold, in the order shown.</summary>
    public IReadOnlyList<Guid> PaperIds { get; private set; } = [];

    /// <summary>Whole shillings.</summary>
    public decimal Price { get; private set; }

    /// <summary>A lower price while the sale runs; whole shillings.</summary>
    public decimal? SalePrice { get; private set; }

    /// <summary>When the sale starts; open-ended into the past when not set.</summary>
    public DateTimeOffset? SaleStartsAt { get; private set; }

    /// <summary>When the sale ends; runs until removed when not set.</summary>
    public DateTimeOffset? SaleEndsAt { get; private set; }

    /// <summary>How many opening pages the free preview shows (the cover and instructions).</summary>
    public int PreviewPages { get; private set; }

    /// <summary>How many times a buyer may download each paper they bought in this product. Viewing in the browser isn't counted.</summary>
    public int DownloadLimit { get; private set; } = DefaultDownloadLimit;

    /// <summary>How long a buyer's link to a paper lasts, in minutes.</summary>
    public int LinkMinutes { get; private set; } = DefaultLinkMinutes;

    /// <summary>The papers' marking schemes come with the product: released to buyers on request at once, free (O-16).</summary>
    public bool MarkingSchemesIncluded { get; private set; }

    /// <summary>What each marking scheme costs once a request is approved, in whole shillings; free when not set (O-15).</summary>
    public decimal? MarkingSchemePrice { get; private set; }

    /// <summary>Grades of the papers, for filtering.</summary>
    public IReadOnlyList<int> Grades => _grades.AsReadOnly();

    public IReadOnlyList<string> SubjectCodes => _subjectCodes.AsReadOnly();

    public IReadOnlyList<string> ExamKinds => _examKinds.AsReadOnly();

    public IReadOnlyList<int> Years => _years.AsReadOnly();

    public IReadOnlyList<int> Terms => _terms.AsReadOnly();

    public StoreFacets Facets => new(Grades, SubjectCodes, ExamKinds, Years, Terms);

    public StoreProductStatus Status { get; private set; }

    /// <summary>Shown at the top of the store.</summary>
    public bool IsFeatured { get; private set; }

    /// <summary>When it was first listed: new products are the recently listed ones.</summary>
    public DateTimeOffset? ListedAt { get; private set; }

    public DateTimeOffset? RetiredAt { get; private set; }

    /// <summary>On sale to buyers: listed, or unlisted (link only).</summary>
    public bool IsSold => Status is StoreProductStatus.Listed or StoreProductStatus.Unlisted;

    public bool IsSaleOnAt(DateTimeOffset at) =>
        SalePrice is not null && (SaleStartsAt is null || SaleStartsAt <= at) && (SaleEndsAt is null || at < SaleEndsAt);

    /// <summary>What it costs at <paramref name="at"/>: the sale price while the sale runs.</summary>
    public decimal PriceAt(DateTimeOffset at) => IsSaleOnAt(at) ? SalePrice!.Value : Price;

    public bool IsNewAt(DateTimeOffset at) => Status == StoreProductStatus.Listed && ListedAt is { } listed && at - listed < NewFor;

    public static Result<StoreProduct> Create(
        string slug, string title, string? description, StoreProductKind kind, IReadOnlyList<Guid> paperIds, decimal price,
        decimal? salePrice, DateTimeOffset? saleStartsAt, DateTimeOffset? saleEndsAt, int? previewPages,
        int? downloadLimit = null, int? linkMinutes = null, bool? schemesIncluded = null, decimal? schemePrice = null)
    {
        var errors = new Dictionary<string, string[]>();
        var normalised = slug?.Trim().ToLowerInvariant() ?? string.Empty;
        if (normalised.Length > MaxSlugLength || !SlugPattern().IsMatch(normalised))
        {
            errors["slug"] = [$"Use up to {MaxSlugLength} lowercase letters, digits and single hyphens, e.g. grade-8-mathematics-term-2."];
        }

        var product = new StoreProduct { Slug = normalised, Status = StoreProductStatus.Draft };
        foreach (var (key, messages) in product.Apply(
                     title, description, kind, paperIds, price, salePrice, saleStartsAt, saleEndsAt, previewPages, downloadLimit, linkMinutes,
                     schemesIncluded, schemePrice))
        {
            errors[key] = messages;
        }

        return errors.Count > 0 ? Result.Failure<StoreProduct>(new ValidationError(errors)) : product;
    }

    /// <summary>A slug made from a title: "Grade 8 Maths — Term 2" becomes <c>grade-8-maths-term-2</c>.</summary>
    public static string SlugFrom(string? title)
    {
        var words = NonSlug().Replace((title ?? string.Empty).ToLowerInvariant(), " ").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var slug = string.Join('-', words);
        return slug.Length <= MaxSlugLength ? slug : slug[..MaxSlugLength].TrimEnd('-');
    }

    /// <summary>Changes the terms. Not once retired; people who already bought keep what they bought.</summary>
    public Result Update(
        string title, string? description, StoreProductKind kind, IReadOnlyList<Guid> paperIds, decimal price,
        decimal? salePrice, DateTimeOffset? saleStartsAt, DateTimeOffset? saleEndsAt, int? previewPages,
        int? downloadLimit = null, int? linkMinutes = null, bool? schemesIncluded = null, decimal? schemePrice = null)
    {
        if (Status == StoreProductStatus.Retired)
        {
            return Result.Failure(Retired);
        }

        var errors = Apply(
            title, description, kind, paperIds, price, salePrice, saleStartsAt, saleEndsAt, previewPages, downloadLimit, linkMinutes, schemesIncluded, schemePrice);
        return errors.Count > 0 ? Result.Failure(new ValidationError(errors)) : Result.Success();
    }

    /// <summary>Keeps the papers' catalogue facts with the product.</summary>
    public void Describe(StoreFacets facets)
    {
        Replace(_grades, facets.Grades);
        Replace(_subjectCodes, facets.SubjectCodes);
        Replace(_examKinds, facets.ExamKinds);
        Replace(_years, facets.Years);
        Replace(_terms, facets.Terms);
    }

    private static void Replace<T>(List<T> list, IEnumerable<T> values)
    {
        list.Clear();
        list.AddRange(values);
    }

    /// <summary>Puts it in the catalogue. The caller has checked that every paper may be sold.</summary>
    public Result List(DateTimeOffset at)
    {
        if (Status is not (StoreProductStatus.Draft or StoreProductStatus.Unlisted))
        {
            return Result.Failure(Status == StoreProductStatus.Retired
                ? Retired
                : Error.Conflict("commerce.product_listed", "This product is already listed."));
        }

        Status = StoreProductStatus.Listed;
        ListedAt ??= at;
        return Result.Success();
    }

    /// <summary>Takes it out of the catalogue and search; still sold to people with the link.</summary>
    public Result Unlist()
    {
        if (Status != StoreProductStatus.Listed)
        {
            return Result.Failure(Error.Conflict("commerce.product_not_listed", "Only a listed product can be unlisted."));
        }

        Status = StoreProductStatus.Unlisted;
        IsFeatured = false;
        return Result.Success();
    }

    /// <summary>Stops selling it for good. Orders that name it keep it.</summary>
    public Result Retire(DateTimeOffset at)
    {
        if (Status == StoreProductStatus.Retired)
        {
            return Result.Failure(Retired);
        }

        Status = StoreProductStatus.Retired;
        IsFeatured = false;
        RetiredAt = at;
        return Result.Success();
    }

    public Result Feature(bool featured)
    {
        if (featured && Status != StoreProductStatus.Listed)
        {
            return Result.Failure(Error.Conflict("commerce.product_not_listed", "Only a listed product can be featured."));
        }

        IsFeatured = featured;
        return Result.Success();
    }

    private static readonly Error Retired = Error.Conflict("commerce.product_retired", "This product is retired. Create a new one.");

    private Dictionary<string, string[]> Apply(
        string title, string? description, StoreProductKind kind, IReadOnlyList<Guid> paperIds, decimal price,
        decimal? salePrice, DateTimeOffset? saleStartsAt, DateTimeOffset? saleEndsAt, int? previewPages, int? downloadLimit, int? linkMinutes,
        bool? schemesIncluded, decimal? schemePrice)
    {
        var errors = new Dictionary<string, string[]>();
        if (schemePrice is { } sp && !IsWholeShillings(sp))
        {
            errors["markingSchemePrice"] = [$"Give the marking-scheme price in whole shillings, from 1 to {MaxPrice:N0}, or leave it out for free."];
        }

        if (downloadLimit is < 1 or > MaxDownloadLimit)
        {
            errors["downloadLimit"] = [$"Allow from 1 to {MaxDownloadLimit} downloads."];
        }

        if (linkMinutes is < MinLinkMinutes or > MaxLinkMinutes)
        {
            errors["linkMinutes"] = [$"Links last from {MinLinkMinutes} to {MaxLinkMinutes} minutes."];
        }

        var trimmedTitle = title?.Trim() ?? string.Empty;
        if (trimmedTitle.Length is 0 or > MaxTitleLength)
        {
            errors["title"] = [$"Give the product a title of up to {MaxTitleLength} characters."];
        }

        var text = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
        if (text is { Length: > MaxDescriptionLength })
        {
            errors["description"] = [$"Keep the description to {MaxDescriptionLength} characters."];
        }

        if (!Enum.IsDefined(kind))
        {
            errors["kind"] = ["Choose a single paper or a kind of bundle."];
        }

        var papers = (paperIds ?? []).ToList();
        if (papers.Distinct().Count() != papers.Count)
        {
            errors["paperIds"] = ["A paper is listed twice."];
        }
        else if (kind == StoreProductKind.Paper && papers.Count != 1)
        {
            errors["paperIds"] = ["A single-paper product sells exactly one paper."];
        }
        else if (kind != StoreProductKind.Paper && papers.Count is < 2 or > MaxPapers)
        {
            errors["paperIds"] = [$"A bundle has from 2 to {MaxPapers} papers."];
        }

        if (!IsWholeShillings(price))
        {
            errors["price"] = [$"Give a price in whole shillings, from 1 to {MaxPrice:N0}."];
        }

        if (salePrice is { } sale)
        {
            if (!IsWholeShillings(sale) || sale >= price)
            {
                errors["salePrice"] = ["Give a sale price in whole shillings, below the price."];
            }

            if (saleStartsAt is { } start && saleEndsAt is { } end && end <= start)
            {
                errors["saleEndsAt"] = ["The sale ends after it starts."];
            }
        }

        var preview = previewPages ?? DefaultPreviewPages;
        if (preview is < 1 or > MaxPreviewPages)
        {
            errors["previewPages"] = [$"The free preview shows from 1 to {MaxPreviewPages} pages: the cover and instructions only."];
        }

        if (errors.Count == 0)
        {
            Title = trimmedTitle;
            Description = text;
            Kind = kind;
            PaperIds = papers.AsReadOnly();
            Price = price;
            SalePrice = salePrice;
            SaleStartsAt = salePrice is null ? null : saleStartsAt;
            SaleEndsAt = salePrice is null ? null : saleEndsAt;
            PreviewPages = preview;
            DownloadLimit = downloadLimit ?? DownloadLimit;
            LinkMinutes = linkMinutes ?? LinkMinutes;
            MarkingSchemesIncluded = schemesIncluded ?? MarkingSchemesIncluded;
            MarkingSchemePrice = MarkingSchemesIncluded ? null : schemePrice;
        }

        return errors;
    }

    private static bool IsWholeShillings(decimal amount) => amount >= 1 && amount <= MaxPrice && amount == decimal.Truncate(amount);

    [GeneratedRegex("^[a-z0-9]+(?:-[a-z0-9]+)*$")]
    private static partial Regex SlugPattern();

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex NonSlug();
}

/// <summary>
/// Someone opened a paper's free preview in a product (P7.12): what "popular" counts, one per viewer (a signed-in
/// person, or an address) per day, and later the start of preview-to-purchase conversion (P7.19).
/// </summary>
public sealed class StorePreviewOpen : Entity
{
    public const int MaxViewerLength = 80;

    private StorePreviewOpen()
    {
    }

    public Guid ProductId { get; private set; }

    public Guid PaperId { get; private set; }

    /// <summary><c>user:{id}</c> or <c>ip:{address}</c>.</summary>
    public string Viewer { get; private set; } = string.Empty;

    public DateTimeOffset At { get; private set; }

    public static StorePreviewOpen Record(Guid productId, Guid paperId, Guid? userId, string? ipAddress, DateTimeOffset at)
    {
        var viewer = userId is { } id ? $"user:{id}" : $"ip:{ipAddress ?? "unknown"}";
        return new StorePreviewOpen
        {
            ProductId = productId,
            PaperId = paperId,
            Viewer = viewer.Length > MaxViewerLength ? viewer[..MaxViewerLength] : viewer,
            At = at,
        };
    }
}
