using Microsoft.EntityFrameworkCore;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Auditing;
using Phronesis.Domain.Commerce;
using Phronesis.Domain.Content;
using Phronesis.Domain.Identity;
using Phronesis.Domain.People;
using Phronesis.Infrastructure.Persistence;
using Phronesis.Infrastructure.Persistence.Auditing;

namespace Phronesis.Infrastructure.Auditing;

internal sealed class EfAuditReader(PhronesisDbContext db) : IAuditReader
{
    /// <summary>Kinds of record identified by a person's account id.</summary>
    private static readonly string[] People = [nameof(User), "Teacher", "StaffProfile"];

    public Task<PagedResult<AuditRecord>> SearchAsync(AuditFilter filter, CancellationToken cancellationToken)
    {
        var entries = db.AuditEntries.AsNoTracking();
        if (filter.ActorId is { } actor)
        {
            entries = entries.Where(e => e.ActorUserId == actor);
        }

        if (filter.Area is { } area)
        {
            var prefix = area + ".";
            entries = entries.Where(e => e.Action.StartsWith(prefix));
        }

        if (filter.Action is { } action)
        {
            entries = entries.Where(e => e.Action == action);
        }

        if (filter.TargetType is { } type)
        {
            entries = entries.Where(e => e.TargetType == type);
        }

        if (filter.TargetId is { } id)
        {
            entries = entries.Where(e => e.TargetId == id);
        }

        if (filter.From is { } from)
        {
            entries = entries.Where(e => e.OccurredAt >= from);
        }

        if (filter.Before is { } before)
        {
            entries = entries.Where(e => e.OccurredAt < before);
        }

        return PageAsync(entries, filter.Page, cancellationToken);
    }

    public async Task<AuditRecord?> FindAsync(Guid id, CancellationToken cancellationToken) =>
        (await RecordsAsync(await db.AuditEntries.AsNoTracking().Where(e => e.Id == id).ToListAsync(cancellationToken), cancellationToken)).SingleOrDefault();

    public async Task<(IReadOnlyList<string> Actions, IReadOnlyList<string> TargetTypes)> OptionsAsync(CancellationToken cancellationToken) => (
        await db.AuditEntries.Select(e => e.Action).Distinct().ToListAsync(cancellationToken),
        await db.AuditEntries.Where(e => e.TargetType != null).Select(e => e.TargetType!).Distinct().ToListAsync(cancellationToken));

    public Task<PagedResult<AuditRecord>> HistoryAsync(IReadOnlyList<AuditSubject> subjects, PageRequest page, CancellationToken cancellationToken)
    {
        var types = subjects.Select(s => s.Type).ToArray();
        var ids = subjects.Select(s => s.Id).ToArray();
        var entries = db.AuditEntries
            .FromSql($"SELECT e.* FROM audit.entries e JOIN unnest({types}, {ids}) AS s(type, id) ON e.target_type = s.type AND e.target_id = s.id")
            .AsNoTracking();
        return PageAsync(entries, page, cancellationToken);
    }

    public async Task<IReadOnlyList<AuditSubject>?> TeacherAsync(Guid teacherUserId, CancellationToken cancellationToken)
    {
        if (!await db.Set<TeacherProfile>().AnyAsync(t => t.UserId == teacherUserId, cancellationToken))
        {
            return null;
        }

        var applications = await db.Set<TeacherApplication>().Where(a => a.TeacherUserId == teacherUserId).Select(a => a.Id).ToListAsync(cancellationToken);
        var documents = await db.Set<TeacherDocument>().Where(d => d.TeacherUserId == teacherUserId).Select(d => d.Id).ToListAsync(cancellationToken);

        // A teacher may delete a document that was turned down; what was decided about it still belongs to their history.
        var applicationIds = applications.Select(a => a.ToString()).ToArray();
        var deleted = await db.Database.SqlQuery<string>(
            $"SELECT DISTINCT target_id AS \"Value\" FROM audit.entries WHERE target_type = 'TeacherDocument' AND after->>'applicationId' = ANY({applicationIds})")
            .ToListAsync(cancellationToken);
        return
        [
            new("Teacher", teacherUserId.ToString()), .. Subjects(nameof(TeacherApplication), applications),
            .. documents.Select(d => d.ToString()).Union(deleted).Select(d => new AuditSubject(nameof(TeacherDocument), d)),
        ];
    }

    public Task<bool> ResourceExistsAsync(Guid resourceId, CancellationToken cancellationToken) =>
        db.Set<Resource>().AnyAsync(r => r.Id == resourceId, cancellationToken);

    public async Task<IReadOnlyList<AuditSubject>?> PaymentAsync(Guid paymentId, CancellationToken cancellationToken)
    {
        var order = await db.Set<PaymentSubmission>().Where(p => p.Id == paymentId).Select(p => (Guid?)p.OrderId).SingleOrDefaultAsync(cancellationToken);
        if (order is not { } orderId)
        {
            return null;
        }

        var payments = await db.Set<PaymentSubmission>().Where(p => p.OrderId == orderId).Select(p => p.Id).ToListAsync(cancellationToken);
        var schemes = await db.Set<MarkingSchemeRequest>().Where(r => r.OrderId == orderId).Select(r => r.Id).ToListAsync(cancellationToken);
        return
        [
            new(nameof(Order), orderId.ToString()), .. Subjects(nameof(PaymentSubmission), payments), .. Subjects(nameof(MarkingSchemeRequest), schemes),
        ];
    }

    private static IEnumerable<AuditSubject> Subjects(string type, IEnumerable<Guid> ids) => ids.Select(id => new AuditSubject(type, id.ToString()));

    private async Task<PagedResult<AuditRecord>> PageAsync(IQueryable<AuditEntry> entries, PageRequest page, CancellationToken cancellationToken)
    {
        var total = await entries.LongCountAsync(cancellationToken);
        var found = await entries.OrderByDescending(e => e.OccurredAt).ThenByDescending(e => e.Id).Skip(page.Skip).Take(page.Size).ToListAsync(cancellationToken);
        return new PagedResult<AuditRecord>(await RecordsAsync(found, cancellationToken), page.Page, page.Size, total);
    }

    private async Task<IReadOnlyList<AuditRecord>> RecordsAsync(IReadOnlyList<AuditEntry> entries, CancellationToken cancellationToken)
    {
        var userIds = entries.Select(e => e.ActorUserId).Concat(entries.Where(e => People.Contains(e.TargetType)).Select(e => Id(e.TargetId))).OfType<Guid>().Distinct().ToList();
        var resourceIds = entries.Where(e => e.TargetType == "Resource").Select(e => Id(e.TargetId)).OfType<Guid>().Distinct().ToList();
        var users = await db.Set<User>().AsNoTracking().Where(u => userIds.Contains(u.Id)).Select(u => new { u.Id, u.DisplayName, u.Email })
            .ToDictionaryAsync(u => u.Id, u => (Name: u.DisplayName, u.Email), cancellationToken);
        var titles = resourceIds.Count == 0
            ? []
            : await db.Set<Resource>().AsNoTracking().Where(r => resourceIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, r => r.Title, cancellationToken);

        return entries.Select(e =>
            {
                var actor = e.ActorUserId is { } a && users.TryGetValue(a, out var u) ? u : default;
                var target = Id(e.TargetId) is not { } t ? null
                    : e.TargetType == "Resource" ? titles.GetValueOrDefault(t)
                    : People.Contains(e.TargetType) && users.TryGetValue(t, out var person) ? person.Name
                    : null;
                return new AuditRecord(
                    e.Id, e.OccurredAt, e.ActorUserId, actor.Name, actor.Email, e.Action, e.TargetType, e.TargetId, target, e.Before, e.After, e.IpAddress, e.CorrelationId);
            })
            .ToList();
    }

    private static Guid? Id(string? value) => Guid.TryParse(value, out var id) ? id : null;
}
