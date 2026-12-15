using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Phronesis.Application.Authorization;
using Phronesis.Application.Classes;
using Phronesis.Domain.Access;
using Phronesis.Domain.Classes;
using Phronesis.Domain.Identity;
using Phronesis.Infrastructure.Persistence;
using EmailAddress = Phronesis.Application.Abstractions.EmailAddress;

namespace Phronesis.Infrastructure.Classes;

internal sealed class ClassJoinConfiguration : IEntityTypeConfiguration<ClassJoin>
{
    public void Configure(EntityTypeBuilder<ClassJoin> builder)
    {
        builder.ToTable("session_joins", Schemas.Classes);
        builder.HasKey(j => j.Id);
        builder.Property(j => j.Party).HasConversion<string>().HasMaxLength(20);
        builder.HasIndex(j => new { j.SessionId, j.JoinedAt });
    }
}

internal sealed class ClassIncidentConfiguration : IEntityTypeConfiguration<ClassIncident>
{
    public void Configure(EntityTypeBuilder<ClassIncident> builder)
    {
        builder.ToTable("incidents", Schemas.Classes);
        builder.HasKey(i => i.Id);
        builder.Property(i => i.Kind).HasConversion<string>().HasMaxLength(20);
        builder.Property(i => i.Status).HasConversion<string>().HasMaxLength(20);
        builder.Property(i => i.RaisedBy).HasConversion<string>().HasMaxLength(20);
        builder.Property(i => i.Description).HasMaxLength(ClassIncident.MaxDescriptionLength);
        builder.Property(i => i.ResolutionNote).HasMaxLength(ClassIncident.MaxNoteLength);
        builder.Ignore(i => i.IsOpen);
        builder.HasIndex(i => new { i.Status, i.RaisedAt });
        builder.HasIndex(i => new { i.SessionId, i.Kind });
    }
}

internal sealed class EfClassJoinRepository(PhronesisDbContext db) : IClassJoinRepository
{
    public void Add(ClassJoin join) => db.Add(join);

    public async Task<IReadOnlyList<ClassJoin>> ForSessionAsync(Guid sessionId, CancellationToken cancellationToken) =>
        await db.Set<ClassJoin>().AsNoTracking().Where(j => j.SessionId == sessionId).OrderBy(j => j.JoinedAt).Take(500).ToListAsync(cancellationToken);
}

internal sealed class EfClassIncidentRepository(PhronesisDbContext db) : IClassIncidentRepository
{
    public void Add(ClassIncident incident) => db.Add(incident);

    public Task<ClassIncident?> FindAsync(Guid id, CancellationToken cancellationToken) =>
        db.Set<ClassIncident>().SingleOrDefaultAsync(i => i.Id == id, cancellationToken);

    public async Task<IReadOnlyList<ClassIncident>> ListAsync(ClassIncidentStatus? status, CancellationToken cancellationToken)
    {
        var query = db.Set<ClassIncident>().AsNoTracking().Where(i => status == null || i.Status == status);
        query = status == ClassIncidentStatus.Open ? query.OrderBy(i => i.RaisedAt) : query.OrderByDescending(i => i.RaisedAt);
        return await query.Take(200).ToListAsync(cancellationToken);
    }

    public Task<bool> OpenExistsAsync(Guid sessionId, ClassIncidentKind kind, CancellationToken cancellationToken) =>
        db.Set<ClassIncident>().AnyAsync(i => i.SessionId == sessionId && i.Kind == kind && i.Status == ClassIncidentStatus.Open, cancellationToken);
}

/// <summary>The safeguarding leads, or the super admins while there are none.</summary>
internal sealed class EfSafeguardingContacts(PhronesisDbContext db) : ISafeguardingContacts
{
    public async Task<IReadOnlyList<(Guid UserId, EmailAddress Email)>> IncidentHandlersAsync(CancellationToken cancellationToken)
    {
        var leads = await HoldersAsync(Roles.SafeguardingLead.Key, cancellationToken);
        return leads.Count > 0 ? leads : await HoldersAsync(Roles.SuperAdmin.Key, cancellationToken);
    }

    private async Task<IReadOnlyList<(Guid UserId, EmailAddress Email)>> HoldersAsync(string roleKey, CancellationToken cancellationToken) =>
        (await (from a in db.Set<RoleAssignment>().AsNoTracking()
                join r in db.Set<Role>().AsNoTracking() on a.RoleId equals r.Id
                join u in db.Set<User>().AsNoTracking() on a.UserId equals u.Id
                where r.Key == roleKey && u.Status == AccountStatus.Active
                select new { u.Id, u.Email, u.DisplayName })
            .Distinct().ToListAsync(cancellationToken))
        .Select(u => (u.Id, new EmailAddress(u.Email, u.DisplayName))).ToList();
}
