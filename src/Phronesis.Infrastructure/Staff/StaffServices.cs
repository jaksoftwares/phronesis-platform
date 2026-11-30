using Microsoft.EntityFrameworkCore;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Staff;
using Phronesis.Domain.Access;
using Phronesis.Domain.Identity;
using Phronesis.Domain.Staff;
using Phronesis.Infrastructure.Email.Templates;
using Phronesis.Infrastructure.Identity;
using Phronesis.Infrastructure.Persistence;
using EmailRecipient = Phronesis.Application.Abstractions.EmailAddress;

namespace Phronesis.Infrastructure.Staff;

internal sealed class EfStaffRepository(PhronesisDbContext db) : IStaffRepository
{
    public Task<Department?> FindDepartmentAsync(Guid id, CancellationToken cancellationToken) =>
        db.Set<Department>().SingleOrDefaultAsync(d => d.Id == id, cancellationToken);

    public Task<bool> DepartmentNameTakenAsync(string normalizedName, Guid? except, CancellationToken cancellationToken) =>
        db.Set<Department>().AnyAsync(d => d.NormalizedName == normalizedName && d.Id != except, cancellationToken);

    public Task<StaffProfile?> FindProfileAsync(Guid userId, CancellationToken cancellationToken) =>
        db.Set<StaffProfile>().SingleOrDefaultAsync(p => p.UserId == userId, cancellationToken);

    public Task<StaffInvitation?> FindInvitationAsync(Guid id, CancellationToken cancellationToken) =>
        db.Set<StaffInvitation>().SingleOrDefaultAsync(i => i.Id == id, cancellationToken);

    public Task<StaffInvitation?> FindInvitationByTokenAsync(string tokenHash, CancellationToken cancellationToken) =>
        db.Set<StaffInvitation>().SingleOrDefaultAsync(i => i.TokenHash == tokenHash, cancellationToken);

    public Task<bool> HasPendingInvitationAsync(string normalizedEmail, DateTimeOffset at, Guid? except, CancellationToken cancellationToken) =>
        db.Set<StaffInvitation>().AnyAsync(
            i => i.NormalizedEmail == normalizedEmail && i.Id != except && i.AcceptedAt == null && i.RevokedAt == null && i.ExpiresAt > at,
            cancellationToken);

    public void Add(Department department) => db.Add(department);

    public void Add(StaffProfile profile) => db.Add(profile);

    public void Add(StaffInvitation invitation) => db.Add(invitation);
}

internal sealed class EfRoleAssignmentRepository(PhronesisDbContext db) : IRoleAssignmentRepository
{
    public async Task<IReadOnlyList<HeldRole>> ForUserAsync(Guid userId, CancellationToken cancellationToken) =>
        await db.Set<RoleAssignment>()
            .Where(a => a.UserId == userId)
            .Join(db.Set<Role>(), a => a.RoleId, r => r.Id, (a, r) => new HeldRole(a, r.Key))
            .ToListAsync(cancellationToken);

    public Task<Role?> FindRoleAsync(string key, CancellationToken cancellationToken) =>
        db.Set<Role>().SingleOrDefaultAsync(r => r.Key == key, cancellationToken);

    public Task<int> CountHoldersAsync(string roleKey, CancellationToken cancellationToken) =>
        db.Set<RoleAssignment>().Join(db.Set<Role>(), a => a.RoleId, r => r.Id, (_, r) => r.Key).CountAsync(k => k == roleKey, cancellationToken);

    public void Add(RoleAssignment assignment) => db.Add(assignment);

    public void Remove(RoleAssignment assignment) => db.Remove(assignment);
}

/// <summary>Read-only queries for the Staff Console. Nothing here is tracked.</summary>
internal sealed class EfStaffDirectory(PhronesisDbContext db) : IStaffDirectory
{
    public async Task<PagedResult<UserListItem>> ListUsersAsync(UserFilter filter, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var users = db.Set<User>().AsNoTracking();
        if (filter.Search is { } search)
        {
            var pattern = "%" + search.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal) + "%";
            users = users.Where(u => EF.Functions.ILike(u.DisplayName, pattern, "\\") || EF.Functions.ILike(u.Email, pattern, "\\"));
        }

        if (filter.Status is { } status)
        {
            users = users.Where(u => u.Status == status);
        }

        var staffIds = db.Set<StaffProfile>().Select(p => p.UserId);
        if (filter.Staff is { } staff)
        {
            users = staff ? users.Where(u => staffIds.Contains(u.Id)) : users.Where(u => !staffIds.Contains(u.Id));
        }

        var total = await users.LongCountAsync(cancellationToken);
        var page = await users.OrderBy(u => u.DisplayName).ThenBy(u => u.Id)
            .Skip(filter.Page.Skip).Take(filter.Page.Size)
            .Select(u => new { u.Id, u.DisplayName, u.Email, u.Status, u.LastSignInAt })
            .ToListAsync(cancellationToken);

        var ids = page.Select(u => u.Id).ToList();
        var roles = await RolesForAsync(ids, cancellationToken);
        var isStaff = (await db.Set<StaffProfile>().AsNoTracking().Where(p => ids.Contains(p.UserId)).Select(p => p.UserId).ToListAsync(cancellationToken)).ToHashSet();

        return new PagedResult<UserListItem>(
            page.Select(u => new UserListItem(u.Id, u.DisplayName, u.Email, u.Status, roles.GetValueOrDefault(u.Id, []), isStaff.Contains(u.Id), u.LastSignInAt)).ToList(),
            filter.Page.Page,
            filter.Page.Size,
            total);
    }

    public async Task<PagedResult<SecurityEventItem>> ListSecurityEventsAsync(SecurityEventFilter filter, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var events = db.Set<SecurityEvent>().AsNoTracking();
        if (filter.UserId is { } userId)
        {
            events = events.Where(e => e.UserId == userId);
        }

        if (filter.Type is { } type)
        {
            events = events.Where(e => e.Type == type);
        }

        var total = await events.LongCountAsync(cancellationToken);
        var page = await events.OrderByDescending(e => e.OccurredAt).ThenByDescending(e => e.Id)
            .Skip(filter.Page.Skip).Take(filter.Page.Size)
            .Select(e => new
            {
                Event = e,
                Name = db.Set<User>().Where(u => u.Id == e.UserId).Select(u => u.DisplayName).FirstOrDefault(),
                Email = db.Set<User>().Where(u => u.Id == e.UserId).Select(u => u.Email).FirstOrDefault(),
            })
            .ToListAsync(cancellationToken);

        return new PagedResult<SecurityEventItem>(
            page.Select(x => new SecurityEventItem(
                x.Event.Id, x.Event.Type, x.Event.OccurredAt, x.Event.UserId, x.Name, x.Email,
                x.Event.IpAddress, Application.Identity.DeviceNames.Describe(x.Event.UserAgent), x.Event.Detail)).ToList(),
            filter.Page.Page,
            filter.Page.Size,
            total);
    }

    public async Task<UserRecord?> GetUserAsync(Guid id, DateTimeOffset at, CancellationToken cancellationToken)
    {
        var user = await db.Set<User>().AsNoTracking().SingleOrDefaultAsync(u => u.Id == id, cancellationToken);
        if (user is null)
        {
            return null;
        }

        var roles = (await RolesForAsync([id], cancellationToken)).GetValueOrDefault(id, []);
        var staff = await db.Set<StaffProfile>().AsNoTracking()
            .Where(p => p.UserId == id)
            .Select(p => new StaffDetails(
                p.DepartmentId,
                db.Set<Department>().Where(d => d.Id == p.DepartmentId).Select(d => d.Name).FirstOrDefault(),
                p.JobTitle,
                p.JoinedAt))
            .SingleOrDefaultAsync(cancellationToken);
        var twoStep = await db.Set<Authenticator>().AnyAsync(a => a.UserId == id && a.ConfirmedAt != null, cancellationToken);
        var idleSince = at - SessionPolicy.IdleLifetime;
        var sessions = await db.Set<Session>().CountAsync(
            s => s.UserId == id && s.EndedAt == null && s.ExpiresAt > at && s.LastUsedAt > idleSince, cancellationToken);
        return new UserRecord(user, roles, staff, twoStep, sessions);
    }

    public async Task<IReadOnlyList<StaffMemberItem>> ListStaffAsync(CancellationToken cancellationToken)
    {
        var members = await db.Set<StaffProfile>().AsNoTracking()
            .Join(db.Set<User>(), p => p.UserId, u => u.Id, (p, u) => new { Profile = p, User = u })
            .Select(x => new
            {
                x.User.Id,
                x.User.DisplayName,
                x.User.Email,
                x.User.Status,
                x.User.LastSignInAt,
                x.Profile.DepartmentId,
                DepartmentName = db.Set<Department>().Where(d => d.Id == x.Profile.DepartmentId).Select(d => d.Name).FirstOrDefault(),
                x.Profile.JobTitle,
            })
            .OrderBy(x => x.DisplayName)
            .ToListAsync(cancellationToken);

        var ids = members.Select(m => m.Id).ToList();
        var roles = await RolesForAsync(ids, cancellationToken);
        var twoStep = (await db.Set<Authenticator>().AsNoTracking()
            .Where(a => ids.Contains(a.UserId) && a.ConfirmedAt != null).Select(a => a.UserId).ToListAsync(cancellationToken)).ToHashSet();

        return members.Select(m => new StaffMemberItem(
            m.Id, m.DisplayName, m.Email, m.Status, m.DepartmentId, m.DepartmentName, m.JobTitle, roles.GetValueOrDefault(m.Id, []), twoStep.Contains(m.Id), m.LastSignInAt)).ToList();
    }

    public async Task<IReadOnlyList<InvitationRecord>> ListInvitationsAsync(CancellationToken cancellationToken) =>
        await db.Set<StaffInvitation>().AsNoTracking()
            .Where(i => i.AcceptedAt == null)
            .Select(i => new InvitationRecord(
                i,
                db.Set<Department>().Where(d => d.Id == i.DepartmentId).Select(d => d.Name).FirstOrDefault(),
                db.Set<User>().Where(u => u.Id == i.InvitedBy).Select(u => u.DisplayName).First()))
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<DepartmentItem>> ListDepartmentsAsync(CancellationToken cancellationToken) =>
        await db.Set<Department>().AsNoTracking()
            .OrderBy(d => d.Name)
            .Select(d => new DepartmentItem(d.Id, d.Name, db.Set<StaffProfile>().Count(p => p.DepartmentId == d.Id)))
            .ToListAsync(cancellationToken);

    private async Task<Dictionary<Guid, IReadOnlyList<string>>> RolesForAsync(List<Guid> userIds, CancellationToken cancellationToken)
    {
        var pairs = await db.Set<RoleAssignment>().AsNoTracking()
            .Where(a => userIds.Contains(a.UserId))
            .Join(db.Set<Role>(), a => a.RoleId, r => r.Id, (a, r) => new { a.UserId, r.Key })
            .ToListAsync(cancellationToken);
        return pairs.GroupBy(p => p.UserId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.Select(p => p.Key).Order(StringComparer.Ordinal).ToList());
    }
}

internal sealed class RazorStaffEmails(IEmailRenderer renderer, IEmailSender sender) : IStaffEmails
{
    public async Task SendInvitationAsync(
        EmailRecipient to, string invitedBy, IReadOnlyList<string> roleNames, Uri link, DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(to);
        ArgumentNullException.ThrowIfNull(link);
        await sender.SendAsync(await renderer.RenderAsync<StaffInvitationTemplate>(to, "You're invited to join Phronesis Homeschool staff", new Dictionary<string, object?>
        {
            [nameof(StaffInvitationTemplate.Name)] = to.DisplayName,
            [nameof(StaffInvitationTemplate.InvitedBy)] = invitedBy,
            [nameof(StaffInvitationTemplate.Roles)] = string.Join(", ", roleNames),
            [nameof(StaffInvitationTemplate.Until)] = PasswordEmails.InNairobi(expiresAt),
            [nameof(StaffInvitationTemplate.Link)] = link.ToString(),
        }), cancellationToken);
    }
}
