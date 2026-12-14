using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Classes;
using Phronesis.Domain.Classes;
using Phronesis.Domain.Content;
using Phronesis.Domain.People;
using Phronesis.Infrastructure.Assessments;
using Phronesis.Infrastructure.Commerce;
using Phronesis.Infrastructure.Persistence;

namespace Phronesis.Infrastructure.Classes;

internal sealed class ClassOfferingConfiguration : IEntityTypeConfiguration<ClassOffering>
{
    public void Configure(EntityTypeBuilder<ClassOffering> builder)
    {
        builder.ToTable("offerings", Schemas.Classes);
        builder.HasKey(o => o.Id);
        builder.Property(o => o.Kind).HasConversion<string>().HasMaxLength(20);
        builder.Property(o => o.Status).HasConversion<string>().HasMaxLength(20);
        builder.Property(o => o.Title).HasMaxLength(ClassOffering.MaxTitleLength);
        builder.Property(o => o.Description).HasMaxLength(ClassOffering.MaxDescriptionLength);
        builder.Property(o => o.SubjectCode).HasMaxLength(40);
        builder.Property(o => o.TopicIds).AsJson<IReadOnlyList<Guid>>("topic_ids", []);
        builder.Property(o => o.MaterialIds).AsJson<IReadOnlyList<Guid>>("material_ids", []);
        builder.Ignore(o => o.IsPublished);
        builder.HasIndex(o => new { o.Status, o.Grade, o.SubjectCode });
        builder.HasIndex(o => o.TeacherUserId);
    }
}

internal sealed class EfClassOfferingRepository(PhronesisDbContext db) : IClassOfferingRepository
{
    public void Add(ClassOffering offering) => db.Add(offering);

    public Task<ClassOffering?> FindAsync(Guid id, CancellationToken cancellationToken) =>
        db.Set<ClassOffering>().SingleOrDefaultAsync(o => o.Id == id, cancellationToken);

    public async Task<IReadOnlyList<ClassOffering>> ListAsync(ClassOfferingFilter filter, CancellationToken cancellationToken)
    {
        var query = db.Set<ClassOffering>().AsNoTracking();
        if (filter.Status is { } status)
        {
            query = query.Where(o => o.Status == status);
        }

        if (filter.Kind is { } kind)
        {
            query = query.Where(o => o.Kind == kind);
        }

        if (filter.TeacherUserId is { } teacher)
        {
            query = query.Where(o => o.TeacherUserId == teacher);
        }

        if (filter.Search is { } search)
        {
            var pattern = $"%{StoreSearch.Escape(search)}%";
            query = query.Where(o => EF.Functions.ILike(o.Title, pattern, "\\"));
        }

        return await query.OrderByDescending(o => o.CreatedAt).Take(500).ToListAsync(cancellationToken);
    }

    public async Task<PagedResult<ClassOffering>> BrowseAsync(ClassQuery q, PageRequest page, CancellationToken cancellationToken)
    {
        var query = Offered();
        if (q.Grade is { } grade)
        {
            query = query.Where(o => o.Grade == grade);
        }

        if (q.Subject is { } subject)
        {
            query = query.Where(o => o.SubjectCode == subject);
        }

        if (q.Kind is { } kind)
        {
            query = query.Where(o => o.Kind == kind);
        }

        if (q.TeacherUserId is { } teacher)
        {
            query = query.Where(o => o.TeacherUserId == teacher);
        }

        var total = await query.LongCountAsync(cancellationToken);
        var items = await query.OrderByDescending(o => o.PublishedAt).ThenByDescending(o => o.Id).Skip(page.Skip).Take(page.Size).ToListAsync(cancellationToken);
        return new PagedResult<ClassOffering>(items, page.Page, page.Size, total);
    }

    public Task<ClassOffering?> FindOfferedAsync(Guid id, CancellationToken cancellationToken) =>
        Offered().SingleOrDefaultAsync(o => o.Id == id, cancellationToken);

    /// <summary>Published, with a teacher who may teach now (a suspended teacher's classes drop out until reinstated).</summary>
    private IQueryable<ClassOffering> Offered() =>
        db.Set<ClassOffering>().AsNoTracking().Where(o =>
            o.Status == ClassOfferingStatus.Published
            && db.Set<TeacherProfile>().Any(t => t.UserId == o.TeacherUserId && t.Status == TeacherStatus.Active));
}

internal sealed class EfClassMaterials(PhronesisDbContext db) : IClassMaterials
{
    public async Task<IReadOnlyList<Resource>> FindAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken) =>
        ids.Count == 0
            ? []
            : await db.Set<Resource>().AsNoTracking().Include(r => r.Versions).AsSplitQuery()
                .Where(r => ids.Contains(r.Id)).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<Resource>> SearchAsync(string? search, int limit, CancellationToken cancellationToken)
    {
        var types = ClassMaterialTypes.Linkable.ToArray();
        var query = db.Set<Resource>().AsNoTracking().Include(r => r.Versions).AsSplitQuery()
            .Where(r => types.Contains(r.Type) && r.PublishedVersion != null && r.Status != ResourceStatus.Archived);
        if (search is not null)
        {
            var pattern = $"%{StoreSearch.Escape(search)}%";
            var number = search.TrimStart('R', 'r') is var digits && int.TryParse(digits, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : (int?)null;
            query = query.Where(r => EF.Functions.ILike(r.Title, pattern, "\\") || r.Number == number);
        }

        return await query.OrderByDescending(r => r.Number).Take(limit).ToListAsync(cancellationToken);
    }
}

internal sealed class TeacherAvailabilityConfiguration : IEntityTypeConfiguration<TeacherAvailability>
{
    public void Configure(EntityTypeBuilder<TeacherAvailability> builder)
    {
        builder.ToTable("teacher_availability", Schemas.Classes);
        builder.HasKey(a => a.Id);
        builder.HasIndex(a => a.TeacherUserId).IsUnique();
        builder.Property(a => a.Weekly).AsJson<IReadOnlyList<WeeklyAvailability>>("weekly", []);
        builder.Property(a => a.Overrides).AsJson<IReadOnlyList<DateOverride>>("overrides", []);
        builder.Property(a => a.Blocks).AsJson<IReadOnlyList<BlockedPeriod>>("blocks", []);
    }
}

internal sealed class EfTeacherAvailabilityRepository(PhronesisDbContext db) : ITeacherAvailabilityRepository
{
    public void Add(TeacherAvailability availability) => db.Add(availability);

    public Task<TeacherAvailability?> FindAsync(Guid teacherUserId, CancellationToken cancellationToken) =>
        db.Set<TeacherAvailability>().SingleOrDefaultAsync(a => a.TeacherUserId == teacherUserId, cancellationToken);
}
