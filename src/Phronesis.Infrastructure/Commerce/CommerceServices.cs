using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Phronesis.Application.Commerce;
using Phronesis.Domain.Commerce;
using Phronesis.Infrastructure.Assessments;
using Phronesis.Infrastructure.Persistence;

namespace Phronesis.Infrastructure.Commerce;

internal sealed class EfPlanRepository(PhronesisDbContext db) : IPlanRepository
{
    public void Add(Plan plan) => db.Add(plan);

    public Task<Plan?> FindAsync(Guid id, CancellationToken cancellationToken) =>
        db.Set<Plan>().SingleOrDefaultAsync(p => p.Id == id, cancellationToken);

    public Task<bool> CodeTakenAsync(string code, CancellationToken cancellationToken) =>
        db.Set<Plan>().AnyAsync(p => p.Code == code, cancellationToken);

    public async Task<IReadOnlyList<Plan>> ListAsync(PlanAudience? audience, PlanStatus? status, CancellationToken cancellationToken)
    {
        var query = db.Set<Plan>().AsNoTracking();
        if (audience is { } a)
        {
            query = query.Where(p => p.Audience == a);
        }

        if (status is { } s)
        {
            query = query.Where(p => p.Status == s);
        }

        return await query.OrderBy(p => p.Audience).ThenBy(p => p.SortOrder).ThenBy(p => p.Price).ThenBy(p => p.Code).ToListAsync(cancellationToken);
    }
}

internal sealed class EfEntitlementRepository(PhronesisDbContext db) : IEntitlementRepository
{
    public void Add(Entitlement entitlement) => db.Add(entitlement);

    public Task<Entitlement?> FindAsync(Guid id, CancellationToken cancellationToken) =>
        db.Set<Entitlement>().SingleOrDefaultAsync(e => e.Id == id, cancellationToken);

    public async Task<IReadOnlyList<Entitlement>> ForUserAsync(Guid userId, CancellationToken cancellationToken) =>
        await db.Set<Entitlement>().Where(e => e.UserId == userId).OrderByDescending(e => e.StartsAt).ThenBy(e => e.Key).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<Entitlement>> CurrentAsync(Guid userId, string? key, DateTimeOffset at, CancellationToken cancellationToken)
    {
        var query = db.Set<Entitlement>().Where(e => e.UserId == userId && e.RevokedAt == null && e.StartsAt <= at && (e.EndsAt == null || e.EndsAt > at));
        if (key is not null)
        {
            query = query.Where(e => e.Key == key);
        }

        return await query.ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<Entitlement>> FromSourceAsync(Guid sourceId, CancellationToken cancellationToken) =>
        await db.Set<Entitlement>().Where(e => e.SourceId == sourceId).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<Guid>> HoldersAsync(string key, DateTimeOffset at, CancellationToken cancellationToken) =>
        await db.Set<Entitlement>()
            .Where(e => e.Key == key && e.RevokedAt == null && e.StartsAt <= at && (e.EndsAt == null || e.EndsAt > at))
            .Select(e => e.UserId).Distinct().ToListAsync(cancellationToken);
}

internal sealed class EntitlementConfiguration : IEntityTypeConfiguration<Entitlement>
{
    public void Configure(EntityTypeBuilder<Entitlement> builder)
    {
        builder.ToTable("entitlements", Schemas.Commerce);
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Key).HasMaxLength(60);
        builder.Property(e => e.Source).HasConversion<string>().HasMaxLength(20);
        builder.Property(e => e.Reason).HasMaxLength(Entitlement.MaxReasonLength);
        builder.Property(e => e.RevokedReason).HasMaxLength(Entitlement.MaxReasonLength);
        builder.Property(e => e.Grades).HasColumnName("grades");
        builder.Property<List<EntitlementUse>>("_uses").AsJson("uses", []);
        builder.Ignore(e => e.Uses);
        builder.Ignore(e => e.Used);
        builder.Ignore(e => e.Remaining);
        builder.HasIndex(e => new { e.UserId, e.Key });
        builder.HasIndex(e => e.SourceId);

        // Two bookings using the last credit at once must not both succeed: the second save fails and is retried.
        builder.Property<uint>("xmin").HasColumnName("xmin").HasColumnType("xid").ValueGeneratedOnAddOrUpdate().IsConcurrencyToken();
    }
}

internal sealed class PlanConfiguration : IEntityTypeConfiguration<Plan>
{
    public void Configure(EntityTypeBuilder<Plan> builder)
    {
        builder.ToTable("plans", Schemas.Commerce);
        builder.HasKey(p => p.Id);
        builder.Property(p => p.Code).HasMaxLength(40);
        builder.HasIndex(p => p.Code).IsUnique();
        builder.Property(p => p.Audience).HasConversion<string>().HasMaxLength(20);
        builder.Property(p => p.Status).HasConversion<string>().HasMaxLength(20);
        builder.Property(p => p.Name).HasMaxLength(Plan.MaxNameLength);
        builder.Property(p => p.Description).HasMaxLength(Plan.MaxDescriptionLength);
        builder.Property(p => p.Price).HasPrecision(19, 4);
        builder.Property(p => p.Duration).HasMaxLength(10);
        builder.Property(p => p.Entitlements).AsJson<IReadOnlyList<PlanEntitlement>>("entitlements", []);
    }
}

internal sealed class EfFeeRepository(PhronesisDbContext db) : IFeeRepository
{
    public void Add(Fee fee) => db.Add(fee);

    public Task<Fee?> FindAsync(FeeKind kind, CancellationToken cancellationToken) =>
        db.Set<Fee>().FirstOrDefaultAsync(f => f.Kind == kind, cancellationToken);
}

internal sealed class FeeConfiguration : IEntityTypeConfiguration<Fee>
{
    public void Configure(EntityTypeBuilder<Fee> builder)
    {
        builder.ToTable("fees", Schemas.Commerce);
        builder.HasKey(f => f.Id);
        builder.Property(f => f.Kind).HasConversion<string>().HasMaxLength(40);
        builder.HasIndex(f => f.Kind).IsUnique();
        builder.Property(f => f.Price).HasPrecision(19, 4);
        builder.Property(f => f.Currency).HasMaxLength(3);
        builder.Ignore(f => f.Name);
    }
}
