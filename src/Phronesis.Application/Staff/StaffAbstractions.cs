using Phronesis.Application.Abstractions;
using Phronesis.Domain.Access;
using Phronesis.Domain.Identity;
using Phronesis.Domain.Staff;
using EmailRecipient = Phronesis.Application.Abstractions.EmailAddress;

namespace Phronesis.Application.Staff;

public interface IStaffRepository
{
    Task<Department?> FindDepartmentAsync(Guid id, CancellationToken cancellationToken);

    Task<bool> DepartmentNameTakenAsync(string normalizedName, Guid? except, CancellationToken cancellationToken);

    Task<StaffProfile?> FindProfileAsync(Guid userId, CancellationToken cancellationToken);

    Task<StaffInvitation?> FindInvitationAsync(Guid id, CancellationToken cancellationToken);

    Task<StaffInvitation?> FindInvitationByTokenAsync(string tokenHash, CancellationToken cancellationToken);

    /// <summary>A pending (unexpired, not withdrawn, not accepted) invitation for the address, other than <paramref name="except"/>.</summary>
    Task<bool> HasPendingInvitationAsync(string normalizedEmail, DateTimeOffset at, Guid? except, CancellationToken cancellationToken);

    void Add(Department department);

    void Add(StaffProfile profile);

    void Add(StaffInvitation invitation);
}

/// <summary>A role assignment with its role's key.</summary>
public sealed record HeldRole(RoleAssignment Assignment, string RoleKey);

public interface IRoleAssignmentRepository
{
    Task<IReadOnlyList<HeldRole>> ForUserAsync(Guid userId, CancellationToken cancellationToken);

    Task<Role?> FindRoleAsync(string key, CancellationToken cancellationToken);

    Task<int> CountHoldersAsync(string roleKey, CancellationToken cancellationToken);

    void Add(RoleAssignment assignment);

    void Remove(RoleAssignment assignment);
}

/// <summary>Staff invitation emails (Razor template in Infrastructure). Sent from an outbox handler only.</summary>
public interface IStaffEmails
{
    Task SendInvitationAsync(
        EmailRecipient to, string invitedBy, IReadOnlyList<string> roleNames, Uri link, DateTimeOffset expiresAt, CancellationToken cancellationToken);
}

public interface IStaffLinks
{
    Uri AcceptInvitation(string token);
}

// ---------------------------------------------------------------- read models (Staff Console)

/// <param name="Staff">Only staff (people with a staff profile); false for members only; null for everyone.</param>
public sealed record UserFilter(string? Search, AccountStatus? Status, bool? Staff, PageRequest Page);

public sealed record UserListItem(
    Guid Id, string DisplayName, string Email, AccountStatus Status, IReadOnlyList<string> Roles, bool IsStaff, DateTimeOffset? LastSignInAt);

public sealed record StaffDetails(Guid? DepartmentId, string? DepartmentName, string? JobTitle, DateTimeOffset JoinedAt);

/// <summary>Everything the user detail page shows, before working out what the viewer may do.</summary>
public sealed record UserRecord(
    User User, IReadOnlyList<string> Roles, StaffDetails? Staff, bool TwoStepEnabled, int ActiveSessions);

public sealed record StaffMemberItem(
    Guid UserId,
    string DisplayName,
    string Email,
    AccountStatus Status,
    Guid? DepartmentId,
    string? DepartmentName,
    string? JobTitle,
    IReadOnlyList<string> Roles,
    bool TwoStepEnabled,
    DateTimeOffset? LastSignInAt);

public sealed record InvitationRecord(StaffInvitation Invitation, string? DepartmentName, string InvitedByName);

public sealed record DepartmentItem(Guid Id, string Name, int StaffCount);

public sealed record SecurityEventFilter(Guid? UserId, string? Type, PageRequest Page);

/// <param name="Device">A readable browser description, e.g. "Chrome on Android".</param>
public sealed record SecurityEventItem(
    Guid Id, string Type, DateTimeOffset OccurredAt, Guid? UserId, string? UserName, string? UserEmail, string? IpAddress, string Device, string? Detail);

public interface IStaffDirectory
{
    /// <summary>Newest first.</summary>
    Task<PagedResult<SecurityEventItem>> ListSecurityEventsAsync(SecurityEventFilter filter, CancellationToken cancellationToken);

    Task<PagedResult<UserListItem>> ListUsersAsync(UserFilter filter, CancellationToken cancellationToken);

    Task<UserRecord?> GetUserAsync(Guid id, DateTimeOffset at, CancellationToken cancellationToken);

    Task<IReadOnlyList<StaffMemberItem>> ListStaffAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<InvitationRecord>> ListInvitationsAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<DepartmentItem>> ListDepartmentsAsync(CancellationToken cancellationToken);
}
