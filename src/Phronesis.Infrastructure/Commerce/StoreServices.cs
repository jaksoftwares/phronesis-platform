using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Commerce;
using Phronesis.Domain.Commerce;
using Phronesis.Domain.Content;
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

    public async Task<PagedResult<StoreProduct>> CatalogueAsync(bool featuredOnly, PageRequest page, CancellationToken cancellationToken)
    {
        var query = db.Set<StoreProduct>().AsNoTracking().Where(p => p.Status == StoreProductStatus.Listed);
        if (featuredOnly)
        {
            query = query.Where(p => p.IsFeatured);
        }

        var total = await query.LongCountAsync(cancellationToken);
        var items = await query
            .OrderByDescending(p => p.IsFeatured).ThenByDescending(p => p.ListedAt).ThenBy(p => p.Slug)
            .Skip(page.Skip).Take(page.Size)
            .ToListAsync(cancellationToken);
        return new PagedResult<StoreProduct>(items, page.Page, page.Size, total);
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
        builder.Property(p => p.PaperIds).AsJson<IReadOnlyList<Guid>>("paper_ids", []);
        builder.Property(p => p.Facets).AsJson("facets", StoreFacets.None);
        builder.HasIndex(p => new { p.Status, p.IsFeatured, p.ListedAt });
        builder.Ignore(p => p.IsSold);
    }
}
