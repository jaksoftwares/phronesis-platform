using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Commerce;
using Phronesis.Domain.Commerce;
using Phronesis.Domain.Content;
using Phronesis.Domain.Identity;
using Phronesis.Infrastructure.Assessments;
using Phronesis.Infrastructure.Persistence;

namespace Phronesis.Infrastructure.Commerce;

internal sealed class EfStoreProductRepository(PhronesisDbContext db) : IStoreProductRepository
{
    public void Add(StoreProduct product) => db.Add(product);

    public Task<StoreProduct?> FindAsync(Guid id, CancellationToken cancellationToken) =>
        db.Set<StoreProduct>().SingleOrDefaultAsync(p => p.Id == id, cancellationToken);

    public Task<StoreProduct?> FindBySlugAsync(string slug, CancellationToken cancellationToken) =>
        db.Set<StoreProduct>().SingleOrDefaultAsync(p => p.Slug == slug, cancellationToken);

    public async Task<IReadOnlyList<StoreProduct>> FindManyAsync(IEnumerable<Guid> ids, CancellationToken cancellationToken)
    {
        var wanted = ids.Distinct().ToList();
        return wanted.Count == 0 ? [] : await db.Set<StoreProduct>().Where(p => wanted.Contains(p.Id)).ToListAsync(cancellationToken);
    }

    public Task<bool> SlugTakenAsync(string slug, CancellationToken cancellationToken) =>
        db.Set<StoreProduct>().AnyAsync(p => p.Slug == slug, cancellationToken);

    public async Task<IReadOnlyList<StoreProduct>> ListAsync(StoreProductStatus? status, string? search, CancellationToken cancellationToken)
    {
        var query = db.Set<StoreProduct>().AsNoTracking();
        if (status is { } s)
        {
            query = query.Where(p => p.Status == s);
        }

        if (search is not null)
        {
            var pattern = $"%{StoreSearch.Escape(search)}%";
            query = query.Where(p => EF.Functions.ILike(p.Title, pattern, "\\") || EF.Functions.ILike(p.Slug, pattern, "\\"));
        }

        return await query.OrderByDescending(p => p.CreatedAt).Take(500).ToListAsync(cancellationToken);
    }

    public async Task<PagedResult<StoreProduct>> CatalogueAsync(
        StoreQuery q, StoreSort sort, bool featuredOnly, DateTimeOffset popularSince, PageRequest page, CancellationToken cancellationToken)
    {
        var query = Listed(q.Text);
        if (featuredOnly)
        {
            query = query.Where(p => p.IsFeatured);
        }

        if (q.Grade is { } grade)
        {
            query = query.Where(p => p.Grades.Contains(grade));
        }

        if (q.Subject is { } subject)
        {
            query = query.Where(p => p.SubjectCodes.Contains(subject));
        }

        if (q.ExamKind is { } kind)
        {
            var name = kind.ToString();
            query = query.Where(p => p.ExamKinds.Contains(name));
        }

        if (q.Year is { } year)
        {
            query = query.Where(p => p.Years.Contains(year));
        }

        if (q.Term is { } term)
        {
            query = query.Where(p => p.Terms.Contains(term));
        }

        var total = await query.LongCountAsync(cancellationToken);
        var opens = db.Set<StorePreviewOpen>().Where(o => o.At >= popularSince);
        var ordered = sort switch
        {
            StoreSort.Newest => query.OrderByDescending(p => p.ListedAt).ThenBy(p => p.Slug),
            StoreSort.Popular => query
                .OrderByDescending(p => opens.Where(o => o.ProductId == p.Id).Select(o => o.Viewer).Distinct().Count())
                .ThenByDescending(p => p.ListedAt).ThenBy(p => p.Slug),
            _ => query.OrderByDescending(p => p.IsFeatured).ThenByDescending(p => p.ListedAt).ThenBy(p => p.Slug),
        };
        var items = await ordered.Skip(page.Skip).Take(page.Size).ToListAsync(cancellationToken);
        return new PagedResult<StoreProduct>(items, page.Page, page.Size, total);
    }

    public async Task<IReadOnlyList<StoreFacets>> ListedFacetsAsync(string? text, CancellationToken cancellationToken) =>
        (await Listed(text).Select(p => new { p.Grades, p.SubjectCodes, p.ExamKinds, p.Years, p.Terms }).Take(5000).ToListAsync(cancellationToken))
        .Select(f => new StoreFacets(f.Grades, f.SubjectCodes, f.ExamKinds, f.Years, f.Terms)).ToList();

    public async Task<IReadOnlyList<StoreSitemapEntry>> SitemapAsync(CancellationToken cancellationToken) =>
        (await db.Set<StoreProduct>().AsNoTracking().Where(p => p.Status == StoreProductStatus.Listed)
            .OrderBy(p => p.Slug).Select(p => new { p.Slug, p.UpdatedAt }).Take(50_000).ToListAsync(cancellationToken))
        .Select(p => new StoreSitemapEntry(p.Slug, p.UpdatedAt)).ToList();

    public void Add(StorePreviewOpen open) => db.Add(open);

    public Task<bool> PreviewedSinceAsync(Guid productId, Guid paperId, string viewer, DateTimeOffset since, CancellationToken cancellationToken) =>
        db.Set<StorePreviewOpen>().AnyAsync(o => o.ProductId == productId && o.PaperId == paperId && o.Viewer == viewer && o.At >= since, cancellationToken);

    private IQueryable<StoreProduct> Listed(string? text)
    {
        var query = db.Set<StoreProduct>().AsNoTracking().Where(p => p.Status == StoreProductStatus.Listed);
        if (text is null)
        {
            return query;
        }

        var pattern = $"%{StoreSearch.Escape(text)}%";
        return query.Where(p => EF.Functions.ILike(p.Title, pattern, "\\") || EF.Functions.ILike(p.Description ?? string.Empty, pattern, "\\"));
    }
}

/// <summary>Reads exam papers from the content tables (with their versions) for the store's checks.</summary>
internal sealed class EfStorePapers(PhronesisDbContext db) : IStorePapers
{
    public async Task<IReadOnlyList<Resource>> FindAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken) =>
        ids.Count == 0
            ? []
            : await db.Set<Resource>().AsNoTracking().Include(r => r.Versions).AsSplitQuery()
                .Where(r => ids.Contains(r.Id)).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<Resource>> SearchAsync(string? search, int limit, CancellationToken cancellationToken)
    {
        ResourceType[] types = [ResourceType.PastPaper, ResourceType.Exam];
        var query = db.Set<Resource>().AsNoTracking().Include(r => r.Versions).AsSplitQuery()
            .Where(r => types.Contains(r.Type) && r.Status != ResourceStatus.Archived);
        if (search is not null)
        {
            var pattern = $"%{StoreSearch.Escape(search)}%";
            var number = search.TrimStart('R', 'r') is var digits && int.TryParse(digits, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : (int?)null;
            query = query.Where(r => EF.Functions.ILike(r.Title, pattern, "\\") || r.Number == number);
        }

        return await query.OrderByDescending(r => r.Number).Take(limit).ToListAsync(cancellationToken);
    }
}

internal static class StoreSearch
{
    public static string Escape(string text) => text.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
}

internal sealed class StoreProductConfiguration : IEntityTypeConfiguration<StoreProduct>
{
    public void Configure(EntityTypeBuilder<StoreProduct> builder)
    {
        builder.ToTable("products", Schemas.Store);
        builder.HasKey(p => p.Id);
        builder.Property(p => p.Slug).HasMaxLength(StoreProduct.MaxSlugLength);
        builder.HasIndex(p => p.Slug).IsUnique();
        builder.Property(p => p.Title).HasMaxLength(StoreProduct.MaxTitleLength);
        builder.Property(p => p.Description).HasMaxLength(StoreProduct.MaxDescriptionLength);
        builder.Property(p => p.Kind).HasConversion<string>().HasMaxLength(20);
        builder.Property(p => p.Status).HasConversion<string>().HasMaxLength(20);
        builder.Property(p => p.Price).HasPrecision(19, 4);
        builder.Property(p => p.SalePrice).HasPrecision(19, 4);
        builder.Property(p => p.MarkingSchemePrice).HasPrecision(19, 4);
        builder.Property(p => p.PaperIds).AsJson<IReadOnlyList<Guid>>("paper_ids", []);
        builder.PrimitiveCollection(p => p.Grades).HasField("_grades").UsePropertyAccessMode(PropertyAccessMode.Field).HasColumnName("grades");
        builder.PrimitiveCollection(p => p.SubjectCodes).HasField("_subjectCodes").UsePropertyAccessMode(PropertyAccessMode.Field).HasColumnName("subject_codes");
        builder.PrimitiveCollection(p => p.ExamKinds).HasField("_examKinds").UsePropertyAccessMode(PropertyAccessMode.Field).HasColumnName("exam_kinds");
        builder.PrimitiveCollection(p => p.Years).HasField("_years").UsePropertyAccessMode(PropertyAccessMode.Field).HasColumnName("years");
        builder.PrimitiveCollection(p => p.Terms).HasField("_terms").UsePropertyAccessMode(PropertyAccessMode.Field).HasColumnName("terms");
        builder.Ignore(p => p.Facets);
        builder.HasIndex(p => new { p.Status, p.IsFeatured, p.ListedAt });
        builder.Ignore(p => p.IsSold);
    }
}

internal sealed class StorePreviewOpenConfiguration : IEntityTypeConfiguration<StorePreviewOpen>
{
    public void Configure(EntityTypeBuilder<StorePreviewOpen> builder)
    {
        builder.ToTable("preview_opens", Schemas.Store);
        builder.HasKey(o => o.Id);
        builder.Property(o => o.Viewer).HasMaxLength(StorePreviewOpen.MaxViewerLength);
        builder.HasIndex(o => new { o.ProductId, o.At });
        builder.HasIndex(o => new { o.ProductId, o.PaperId, o.Viewer, o.At });
    }
}

internal sealed class EfStoreCartRepository(PhronesisDbContext db) : IStoreCartRepository
{
    public Task<StoreCart?> FindAsync(Guid userId, CancellationToken cancellationToken) =>
        db.Set<StoreCart>().SingleOrDefaultAsync(c => c.UserId == userId, cancellationToken);

    public void Add(StoreCart cart) => db.Add(cart);
}

internal sealed class EfBuyerDetailsRepository(PhronesisDbContext db) : IBuyerDetailsRepository
{
    public Task<BuyerDetails?> FindAsync(Guid userId, CancellationToken cancellationToken) =>
        db.Set<BuyerDetails>().SingleOrDefaultAsync(b => b.UserId == userId, cancellationToken);

    public void Add(BuyerDetails details) => db.Add(details);
}

internal sealed class StoreCartConfiguration : IEntityTypeConfiguration<StoreCart>
{
    public void Configure(EntityTypeBuilder<StoreCart> builder)
    {
        builder.ToTable("carts", Schemas.Store);
        builder.HasKey(c => c.Id);
        builder.HasIndex(c => c.UserId).IsUnique();
        builder.HasOne<User>().WithMany().HasForeignKey(c => c.UserId).OnDelete(DeleteBehavior.Cascade);
        builder.Property<List<StoreCartLine>>("_lines").AsJson("lines", []);
        builder.Ignore(c => c.Lines);
    }
}

internal sealed class BuyerDetailsConfiguration : IEntityTypeConfiguration<BuyerDetails>
{
    public void Configure(EntityTypeBuilder<BuyerDetails> builder)
    {
        builder.ToTable("buyers", Schemas.Store);
        builder.HasKey(b => b.Id);
        builder.HasIndex(b => b.UserId).IsUnique();
        builder.HasOne<User>().WithMany().HasForeignKey(b => b.UserId).OnDelete(DeleteBehavior.Restrict);
        builder.Property(b => b.PhoneNumber).HasMaxLength(16);
        builder.HasIndex(b => b.CountyCode);
    }
}

internal sealed class EfStoreDownloadRepository(PhronesisDbContext db) : IStoreDownloadRepository
{
    public void Add(StoreDownload download) => db.Add(download);

    public async Task<IReadOnlyDictionary<Guid, int>> DownloadsAsync(IReadOnlyCollection<Guid> purchaseIds, CancellationToken cancellationToken) =>
        purchaseIds.Count == 0
            ? new Dictionary<Guid, int>()
            : await db.Set<StoreDownload>()
                .Where(d => purchaseIds.Contains(d.PurchaseId) && d.Mode == StoreFileMode.Download)
                .GroupBy(d => d.PurchaseId)
                .ToDictionaryAsync(g => g.Key, g => g.Count(), cancellationToken);

    public async Task<IReadOnlyList<string?>> AddressesAsync(string linkId, CancellationToken cancellationToken) =>
        await db.Set<StoreDownload>().Where(d => d.LinkId == linkId).Select(d => d.IpAddress).Distinct().ToListAsync(cancellationToken);

    public Task<int> OpenedSinceAsync(Guid userId, DateTimeOffset since, CancellationToken cancellationToken) =>
        db.Set<StoreDownload>().CountAsync(d => d.UserId == userId && d.At >= since, cancellationToken);
}

internal sealed class EfStoreDownloadReader(PhronesisDbContext db) : IStoreDownloadReader
{
    public async Task<PagedResult<StoreDownloadView>> SearchAsync(Guid? paperId, Guid? userId, bool flaggedOnly, PageRequest page, CancellationToken cancellationToken)
    {
        var downloads = db.Set<StoreDownload>().AsNoTracking();
        if (paperId is { } p)
        {
            downloads = downloads.Where(d => d.PaperId == p);
        }

        if (userId is { } u)
        {
            downloads = downloads.Where(d => d.UserId == u);
        }

        if (flaggedOnly)
        {
            downloads = downloads.Where(d => d.Concern != StoreDownloadConcern.None);
        }

        var rows =
            from d in downloads
            join person in db.Set<User>().AsNoTracking() on d.UserId equals person.Id
            join paper in db.Set<Resource>().AsNoTracking() on d.PaperId equals paper.Id
            from order in db.Set<Order>().AsNoTracking().Where(o => o.Id == d.OrderId).DefaultIfEmpty()
            select new { d, person.DisplayName, person.Email, paper.Number, paper.Title, InvoiceNumber = (long?)order.InvoiceNumber };

        var total = await rows.LongCountAsync(cancellationToken);
        var items = await rows.OrderByDescending(r => r.d.At).Skip(page.Skip).Take(page.Size).ToListAsync(cancellationToken);
        return new PagedResult<StoreDownloadView>(
            items.Select(r => new StoreDownloadView(
                r.d.Id, r.d.At, r.d.Mode, r.d.PaperId, $"R{r.Number:D6}", r.Title, r.d.Version, r.d.UserId, r.DisplayName, r.Email,
                r.InvoiceNumber is { } n ? Order.FormatReference(n) : null, r.d.IpAddress, r.d.Concern)).ToList(),
            page.Page, page.Size, total);
    }
}

internal sealed class StoreDownloadConfiguration : IEntityTypeConfiguration<StoreDownload>
{
    public void Configure(EntityTypeBuilder<StoreDownload> builder)
    {
        builder.ToTable("downloads", Schemas.Store);
        builder.HasKey(d => d.Id);
        builder.Property(d => d.Mode).HasConversion<string>().HasMaxLength(20);
        builder.Property(d => d.IpAddress).HasMaxLength(StoreDownload.MaxAddressLength);
        builder.Property(d => d.LinkId).HasMaxLength(StoreDownload.LinkIdLength);
        builder.Property(d => d.Concern).HasConversion<string>().HasMaxLength(20);
        builder.HasIndex(d => d.LinkId);
        builder.HasIndex(d => new { d.Concern, d.At });
        builder.HasIndex(d => new { d.PurchaseId, d.Mode });
        builder.HasIndex(d => new { d.UserId, d.At });
        builder.HasIndex(d => new { d.PaperId, d.At });
    }
}

internal sealed class EfStoreReportData(PhronesisDbContext db) : IStoreReportData
{
    public async Task<IReadOnlyList<Order>> PaidStoreOrdersAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken) =>
        await EfOrderReader.StoreOrders(db).AsNoTracking()
            .Where(o => o.PaidAt != null && o.PaidAt >= from && o.PaidAt < to)
            .OrderBy(o => o.PaidAt)
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyDictionary<Guid, int>> CountiesAsync(IReadOnlyCollection<Guid> userIds, CancellationToken cancellationToken) =>
        userIds.Count == 0
            ? new Dictionary<Guid, int>()
            : await db.Set<BuyerDetails>().AsNoTracking()
                .Where(b => userIds.Contains(b.UserId))
                .ToDictionaryAsync(b => b.UserId, b => b.CountyCode, cancellationToken);

    public async Task<IReadOnlyDictionary<Guid, int>> PreviewsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken) =>
        await db.Set<StorePreviewOpen>().AsNoTracking()
            .Where(p => p.At >= from && p.At < to)
            .GroupBy(p => p.PaperId)
            .ToDictionaryAsync(g => g.Key, g => g.Count(), cancellationToken);

    public async Task<IReadOnlyList<MarkingSchemeRequest>> SchemeRequestsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken) =>
        await db.Set<MarkingSchemeRequest>().AsNoTracking()
            .Where(r => r.RequestedAt >= from && r.RequestedAt < to)
            .ToListAsync(cancellationToken);
}

internal sealed class EfMarkingSchemeRequestRepository(PhronesisDbContext db) : IMarkingSchemeRequestRepository
{
    private static readonly MarkingSchemeRequestStatus[] Open = [MarkingSchemeRequestStatus.UnderReview, MarkingSchemeRequestStatus.AwaitingPayment];

    public void Add(MarkingSchemeRequest request) => db.Add(request);

    public Task<MarkingSchemeRequest?> FindAsync(Guid id, CancellationToken cancellationToken) =>
        db.Set<MarkingSchemeRequest>().SingleOrDefaultAsync(r => r.Id == id, cancellationToken);

    public Task<MarkingSchemeRequest?> FindByOrderAsync(Guid orderId, CancellationToken cancellationToken) =>
        db.Set<MarkingSchemeRequest>().SingleOrDefaultAsync(r => r.OrderId == orderId, cancellationToken);

    public Task<MarkingSchemeRequest?> OpenAsync(Guid requesterId, Guid paperId, CancellationToken cancellationToken) =>
        db.Set<MarkingSchemeRequest>().Where(r => r.RequesterId == requesterId && r.PaperId == paperId && Open.Contains(r.Status))
            .OrderByDescending(r => r.RequestedAt).FirstOrDefaultAsync(cancellationToken);

    public async Task<IReadOnlyList<MarkingSchemeRequest>> ForRequesterAsync(Guid requesterId, CancellationToken cancellationToken) =>
        await db.Set<MarkingSchemeRequest>().AsNoTracking().Where(r => r.RequesterId == requesterId)
            .OrderByDescending(r => r.RequestedAt).Take(200).ToListAsync(cancellationToken);

    public async Task<PagedResult<MarkingSchemeRequest>> QueueAsync(MarkingSchemeRequestStatus? status, PageRequest page, CancellationToken cancellationToken)
    {
        var query = db.Set<MarkingSchemeRequest>().AsNoTracking();
        if (status is { } s)
        {
            query = query.Where(r => r.Status == s);
        }

        var total = await query.CountAsync(cancellationToken);
        var items = await query.OrderBy(r => r.ReviewableFrom ?? r.RequestedAt).ThenBy(r => r.RequestedAt)
            .Skip((page.Page - 1) * page.Size).Take(page.Size).ToListAsync(cancellationToken);
        return new PagedResult<MarkingSchemeRequest>(items, page.Page, page.Size, total);
    }
}

internal sealed class MarkingSchemeRequestConfiguration : IEntityTypeConfiguration<MarkingSchemeRequest>
{
    public void Configure(EntityTypeBuilder<MarkingSchemeRequest> builder)
    {
        builder.ToTable("marking_scheme_requests", Schemas.Store);
        builder.HasKey(r => r.Id);
        builder.Property(r => r.Role).HasMaxLength(40);
        builder.Property(r => r.Reason).HasMaxLength(MarkingSchemeRequest.MaxReasonLength);
        builder.Property(r => r.DeclineReason).HasMaxLength(MarkingSchemeRequest.MaxReasonLength);
        builder.Property(r => r.Status).HasConversion<string>().HasMaxLength(20);
        builder.Property(r => r.Approval).HasConversion<string>().HasMaxLength(20);
        builder.Property(r => r.Price).HasPrecision(19, 4);
        builder.Ignore(r => r.IsOpen);
        builder.HasOne<User>().WithMany().HasForeignKey(r => r.RequesterId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(r => new { r.RequesterId, r.PaperId, r.Status });
        builder.HasIndex(r => new { r.Status, r.ReviewableFrom });
        builder.HasIndex(r => r.OrderId);
    }
}
