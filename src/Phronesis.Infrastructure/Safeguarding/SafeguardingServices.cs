using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Content;
using Phronesis.Application.Safeguarding;
using Phronesis.Domain.Classes;
using Phronesis.Domain.Content;
using Phronesis.Domain.Identity;
using Phronesis.Domain.People;
using Phronesis.Domain.Safeguarding;
using Phronesis.Infrastructure.Persistence;

namespace Phronesis.Infrastructure.Safeguarding;

internal sealed class ConcernConfiguration : IEntityTypeConfiguration<Concern>
{
    public void Configure(EntityTypeBuilder<Concern> builder)
    {
        builder.ToTable("concerns", Schemas.Safeguarding);
        builder.HasKey(c => c.Id);
        builder.HasIndex(c => c.Number).IsUnique();
        builder.Property(c => c.Subject).HasConversion<string>().HasMaxLength(20);
        builder.Property(c => c.Severity).HasConversion<string>().HasMaxLength(20);
        builder.Property(c => c.Status).HasConversion<string>().HasMaxLength(20);
        builder.Property(c => c.Outcome).HasConversion<string>().HasMaxLength(20);
        builder.Property(c => c.Excerpt).HasMaxLength(Concern.MaxExcerptLength);
        builder.Property(c => c.Description).HasMaxLength(Concern.MaxDescriptionLength);
        builder.Ignore(c => c.Reference);
        builder.HasOne<User>().WithMany().HasForeignKey(c => c.RaisedByUserId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<User>().WithMany().HasForeignKey(c => c.SubjectUserId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<User>().WithMany().HasForeignKey(c => c.AssigneeUserId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<User>().WithMany().HasForeignKey(c => c.ClosedByUserId).OnDelete(DeleteBehavior.Restrict);
        builder.HasMany(c => c.Records).WithOne().HasForeignKey(r => r.ConcernId).OnDelete(DeleteBehavior.Cascade);
        builder.Navigation(c => c.Records).HasField("_records").UsePropertyAccessMode(PropertyAccessMode.Field);
        builder.HasIndex(c => new { c.Status, c.PickUpDue });

        // One concern for each class incident.
        builder.HasIndex(c => c.SubjectId).IsUnique().HasFilter("subject = 'Class'");
    }
}

internal sealed class ConcernRecordConfiguration : IEntityTypeConfiguration<ConcernRecord>
{
    public void Configure(EntityTypeBuilder<ConcernRecord> builder)
    {
        builder.ToTable("concern_records", Schemas.Safeguarding);
        builder.HasKey(r => r.Id);
        builder.Property(r => r.Kind).HasConversion<string>().HasMaxLength(20);
        builder.Property(r => r.Text).HasMaxLength(ConcernRecord.MaxTextLength);
        builder.HasOne<User>().WithMany().HasForeignKey(r => r.ByUserId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(r => new { r.ConcernId, r.At });
    }
}

internal sealed class RestrictionConfiguration : IEntityTypeConfiguration<Restriction>
{
    public void Configure(EntityTypeBuilder<Restriction> builder)
    {
        builder.ToTable("restrictions", Schemas.Safeguarding);
        builder.HasKey(r => r.Id);
        builder.Property(r => r.Kind).HasConversion<string>().HasMaxLength(20);
        builder.Property(r => r.Reason).HasMaxLength(Restriction.MaxReasonLength);
        builder.HasOne<User>().WithMany().HasForeignKey(r => r.UserId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<User>().WithMany().HasForeignKey(r => r.ImposedByUserId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<User>().WithMany().HasForeignKey(r => r.LiftedByUserId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Concern>().WithMany().HasForeignKey(r => r.ConcernId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(r => new { r.UserId, r.Kind });
    }
}

internal sealed class TeacherBlockConfiguration : IEntityTypeConfiguration<TeacherBlock>
{
    public void Configure(EntityTypeBuilder<TeacherBlock> builder)
    {
        builder.ToTable("teacher_blocks", Schemas.Safeguarding);
        builder.HasKey(b => b.Id);
        builder.HasOne<User>().WithMany().HasForeignKey(b => b.LearnerUserId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<User>().WithMany().HasForeignKey(b => b.TeacherUserId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<User>().WithMany().HasForeignKey(b => b.BlockedByUserId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(b => new { b.LearnerUserId, b.TeacherUserId }).IsUnique();
    }
}

internal sealed class EfSafeguardingRepository(PhronesisDbContext db) : ISafeguardingRepository
{
    public const string NumberSequence = "concern_numbers";

    public void Add(Concern concern) => db.Add(concern);

    public void Add(Restriction restriction) => db.Add(restriction);

    public void Add(TeacherBlock block) => db.Add(block);

    public void Remove(TeacherBlock block) => db.Remove(block);

    public Task<long> NextNumberAsync(CancellationToken cancellationToken) =>
        db.Database.SqlQueryRaw<long>($"SELECT nextval('{Schemas.Safeguarding}.{NumberSequence}') AS \"Value\"").SingleAsync(cancellationToken);

    public Task<Concern?> FindConcernAsync(Guid id, CancellationToken cancellationToken) =>
        db.Set<Concern>().Include(c => c.Records).SingleOrDefaultAsync(c => c.Id == id, cancellationToken);

    public Task<Concern?> FindByIncidentAsync(Guid incidentId, CancellationToken cancellationToken) =>
        db.Set<Concern>().Include(c => c.Records).SingleOrDefaultAsync(c => c.Subject == ConcernSubject.Class && c.SubjectId == incidentId, cancellationToken);

    public async Task<PagedResult<Concern>> ConcernsAsync(ConcernFilter filter, Guid viewer, DateTimeOffset now, PageRequest page, CancellationToken cancellationToken)
    {
        var query = db.Set<Concern>().AsNoTracking().Where(c => c.SubjectUserId == null || c.SubjectUserId != viewer);
        if (filter.Status is { } status)
        {
            query = query.Where(c => c.Status == status);
        }

        if (filter.Severity is { } severity)
        {
            query = query.Where(c => c.Severity == severity);
        }

        if (filter.Subject is { } subject)
        {
            query = query.Where(c => c.Subject == subject);
        }

        if (filter.Unassigned)
        {
            query = query.Where(c => c.AssigneeUserId == null);
        }
        else if (filter.AssigneeUserId is { } assignee)
        {
            query = query.Where(c => c.AssigneeUserId == assignee);
        }

        if (filter.EscalatedOnly)
        {
            query = query.Where(c => c.EscalatedAt != null && c.Status != ConcernStatus.Closed);
        }

        if (filter.OverdueOnly)
        {
            query = query.Where(c => c.Status == ConcernStatus.New && c.PickUpDue <= now);
        }

        if (filter.AboutUserId is { } about)
        {
            query = query.Where(c => c.SubjectUserId == about);
        }

        if (filter.Search is { } search)
        {
            var digits = search.StartsWith("C-", StringComparison.OrdinalIgnoreCase) ? search[2..] : search;
            if (long.TryParse(digits, out var number))
            {
                query = query.Where(c => c.Number == number);
            }
            else
            {
                var pattern = $"%{search.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal)}%";
                var people = db.Set<User>().Where(u => EF.Functions.ILike(u.DisplayName, pattern) || EF.Functions.ILike(u.Email, pattern)).Select(u => u.Id);
                query = query.Where(c => EF.Functions.ILike(c.Description, pattern) || EF.Functions.ILike(c.Excerpt!, pattern) || people.Contains(c.RaisedByUserId)
                    || (c.SubjectUserId != null && people.Contains(c.SubjectUserId.Value)));
            }
        }

        var total = await query.LongCountAsync(cancellationToken);
        var items = await query
            .OrderBy(c => c.Status == ConcernStatus.Closed)
            .ThenByDescending(c => c.Severity == ConcernSeverity.Urgent)
            .ThenByDescending(c => c.EscalatedAt != null)
            .ThenByDescending(c => c.Severity == ConcernSeverity.High)
            .ThenBy(c => c.PickUpDue)
            .ThenBy(c => c.Number)
            .Skip(page.Skip).Take(page.Size).ToListAsync(cancellationToken);
        return new PagedResult<Concern>(items, page.Page, page.Size, total);
    }

    public async Task<PagedResult<Concern>> RaisedByAsync(Guid userId, PageRequest page, CancellationToken cancellationToken)
    {
        var query = db.Set<Concern>().AsNoTracking().Where(c => c.RaisedByUserId == userId);
        var total = await query.LongCountAsync(cancellationToken);
        var items = await query.OrderByDescending(c => c.Number).Skip(page.Skip).Take(page.Size).ToListAsync(cancellationToken);
        return new PagedResult<Concern>(items, page.Page, page.Size, total);
    }

    public async Task<IReadOnlyList<Concern>> NotTakenOnAsync(DateTimeOffset now, CancellationToken cancellationToken) =>
        await db.Set<Concern>().Include(c => c.Records)
            .Where(c => c.Status == ConcernStatus.New && c.EscalatedAt == null && c.PickUpDue <= now)
            .OrderBy(c => c.PickUpDue).Take(200).ToListAsync(cancellationToken);

    public Task<Restriction?> FindRestrictionAsync(Guid id, CancellationToken cancellationToken) =>
        db.Set<Restriction>().SingleOrDefaultAsync(r => r.Id == id, cancellationToken);

    public async Task<IReadOnlyList<Restriction>> ActiveRestrictionsAsync(Guid userId, DateTimeOffset now, CancellationToken cancellationToken) =>
        await db.Set<Restriction>().AsNoTracking()
            .Where(r => r.UserId == userId && r.LiftedAt == null && (r.EndsAt == null || r.EndsAt > now))
            .OrderBy(r => r.StartsAt).ToListAsync(cancellationToken);

    public async Task<PagedResult<Restriction>> RestrictionsAsync(
        Guid? userId, bool activeOnly, Guid viewer, DateTimeOffset now, PageRequest page, CancellationToken cancellationToken)
    {
        var query = db.Set<Restriction>().AsNoTracking().Where(r => r.UserId != viewer && (userId == null || r.UserId == userId));
        if (activeOnly)
        {
            query = query.Where(r => r.LiftedAt == null && (r.EndsAt == null || r.EndsAt > now));
        }

        var total = await query.LongCountAsync(cancellationToken);
        var items = await query.OrderByDescending(r => r.StartsAt).ThenByDescending(r => r.Id).Skip(page.Skip).Take(page.Size).ToListAsync(cancellationToken);
        return new PagedResult<Restriction>(items, page.Page, page.Size, total);
    }

    public Task<TeacherBlock?> FindBlockAsync(Guid id, CancellationToken cancellationToken) =>
        db.Set<TeacherBlock>().SingleOrDefaultAsync(b => b.Id == id, cancellationToken);

    public Task<TeacherBlock?> FindBlockAsync(Guid learnerUserId, Guid teacherUserId, CancellationToken cancellationToken) =>
        db.Set<TeacherBlock>().SingleOrDefaultAsync(b => b.LearnerUserId == learnerUserId && b.TeacherUserId == teacherUserId, cancellationToken);

    public async Task<IReadOnlyList<TeacherBlock>> BlocksSeenByAsync(Guid userId, CancellationToken cancellationToken)
    {
        var linked = from g in db.Set<GuardianLink>()
                     join l in db.Set<LearnerProfile>() on g.LearnerId equals l.Id
                     where g.GuardianUserId == userId && g.Status == LinkStatus.Active
                     select l.UserId;
        return await db.Set<TeacherBlock>().AsNoTracking()
            .Where(b => b.LearnerUserId == userId || linked.Contains(b.LearnerUserId))
            .OrderByDescending(b => b.BlockedAt).ToListAsync(cancellationToken);
    }
}

internal sealed class EfConcernTargets(PhronesisDbContext db) : IConcernTargets
{
    public async Task<ConcernTarget?> FindAsync(ConcernSubject subject, Guid id, CancellationToken cancellationToken)
    {
        switch (subject)
        {
            case ConcernSubject.Person:
                return await db.Set<User>().AsNoTracking().Where(u => u.Id == id && u.Status != AccountStatus.Deactivated)
                    .Select(u => new ConcernTarget(u.Id, null, null)).SingleOrDefaultAsync(cancellationToken);
            case ConcernSubject.Resource:
                return await db.Set<Resource>().AsNoTracking().Where(r => r.Id == id && r.PublishedVersion != null)
                    .Select(r => new ConcernTarget(r.AuthorUserId, r.Title, null)).SingleOrDefaultAsync(cancellationToken);
            case ConcernSubject.ClassQuestion:
                return await db.Set<ClassQuestion>().AsNoTracking().Where(q => q.Id == id)
                    .Select(q => new ConcernTarget(q.AskedByUserId, q.Body, q.OfferingId)).SingleOrDefaultAsync(cancellationToken);
            case ConcernSubject.ClassAnswer:
                return await (from q in db.Set<ClassQuestion>().AsNoTracking()
                              from a in q.Answers
                              where a.Id == id
                              select new ConcernTarget(a.AuthorUserId, a.Body, q.OfferingId)).SingleOrDefaultAsync(cancellationToken);
            default:
                return null;
        }
    }
}

internal sealed class EfTakedownReader(PhronesisDbContext db) : ITakedownReader
{
    public async Task<PagedResult<Resource>> ListAsync(bool pendingOnly, PageRequest page, CancellationToken cancellationToken)
    {
        var query = db.Set<Resource>().AsNoTracking().Where(r => r.TakenDownAt != null && (!pendingOnly || !r.TakedownIsFinal));
        var total = await query.LongCountAsync(cancellationToken);
        var items = await query.OrderByDescending(r => r.TakenDownAt).ThenBy(r => r.Id).Skip(page.Skip).Take(page.Size).ToListAsync(cancellationToken);
        return new PagedResult<Resource>(items, page.Page, page.Size, total);
    }
}

/// <summary>Escalates, every five minutes, the concerns nobody took on in time.</summary>
internal sealed partial class SafeguardingSchedule(IServiceScopeFactory scopes, ILogger<SafeguardingSchedule> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var timer = new PeriodicTimer(Interval);
            do
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var result = await scope.ServiceProvider.GetRequiredService<ICommandHandler<RunConcernTimers, int>>().Handle(new RunConcernTimers(), stoppingToken);
                    if (result is { IsSuccess: true, Value: > 0 })
                    {
                        LogEscalated(result.Value);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    LogFailed(ex);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The host is stopping: a normal end, not a failure.
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Escalated {Count} safeguarding concerns nobody took on in time")]
    private partial void LogEscalated(int count);

    [LoggerMessage(Level = LogLevel.Error, Message = "Escalating late safeguarding concerns failed; trying again next run")]
    private partial void LogFailed(Exception exception);
}
