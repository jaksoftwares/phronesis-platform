using FluentValidation;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Identity;
using Phronesis.Domain.Access;
using Phronesis.Domain.Common;
using Phronesis.Domain.Identity;

namespace Phronesis.Application.Staff;

public static class UserAdminErrors
{
    public static readonly Error NotFound = Error.NotFound("users.not_found", "There is no such account.");

    public static readonly Error NoTwoStep = Error.Conflict(
        "users.no_two_step", "Two-step verification isn't set up for this account, so there is nothing to reset.");
}

// ---------------------------------------------------------------- list and detail

/// <summary>Staff Console → Users: search by name or email, filter by status and staff/member.</summary>
public sealed record ListUsers(string? Search, AccountStatus? Status, bool? Staff, int Page = 1, int Size = PageRequest.DefaultSize)
    : IQuery<PagedResult<UserListItem>>;

internal sealed class ListUsersHandler(IStaffDirectory directory) : IQueryHandler<ListUsers, PagedResult<UserListItem>>
{
    public async Task<Result<PagedResult<UserListItem>>> Handle(ListUsers query, CancellationToken cancellationToken)
    {
        var search = string.IsNullOrWhiteSpace(query.Search) ? null : query.Search.Trim();
        if (search is { Length: > 100 })
        {
            search = search[..100];
        }

        return await directory.ListUsersAsync(new UserFilter(search, query.Status, query.Staff, new PageRequest(query.Page, query.Size)), cancellationToken);
    }
}

/// <summary>What the viewer may do to this account, so the console only offers actions that will work.</summary>
public sealed record UserActions(
    bool CanSuspend, bool CanReactivate, bool CanResetTwoStep, IReadOnlyList<string> RolesCanGrant, IReadOnlyList<string> RolesCanRemove);

public sealed record UserDetailResponse(
    Guid Id,
    string DisplayName,
    string Email,
    AccountStatus Status,
    string? StatusReason,
    DateTimeOffset? StatusChangedAt,
    DateTimeOffset? EmailVerifiedAt,
    DateTimeOffset? LastSignInAt,
    IReadOnlyList<string> Roles,
    StaffDetails? Staff,
    bool TwoStepEnabled,
    int ActiveSessions,
    UserActions Actions);

public sealed record GetUser(Guid Id) : IQuery<UserDetailResponse>;

internal sealed class GetUserHandler(IStaffDirectory directory, IRoleAssignmentRepository assignments, ICurrentUser current, IClock clock)
    : IQueryHandler<GetUser, UserDetailResponse>
{
    public async Task<Result<UserDetailResponse>> Handle(GetUser query, CancellationToken cancellationToken)
    {
        if (await directory.GetUserAsync(query.Id, clock.UtcNow, cancellationToken) is not { } record)
        {
            return UserAdminErrors.NotFound;
        }

        var actor = StaffActor.From(current);
        var user = record.User;
        var onAccount = StaffAccessPolicy.CanActOnAccount(actor, user.Id, record.Roles) is null;
        var grantable = new List<string>();
        var removable = new List<string>();
        if (actor.Can(Permissions.Roles.Assign))
        {
            foreach (var role in Roles.All.Where(r => r.Kind == RoleKind.Staff))
            {
                var holders = role.MaxHolders is null ? 0 : await assignments.CountHoldersAsync(role.Key, cancellationToken);
                if (StaffAccessPolicy.CanGrant(actor, user.Id, record.Staff is not null, record.Roles, role, holders) is null)
                {
                    grantable.Add(role.Key);
                }

                if (StaffAccessPolicy.CanRemove(actor, user.Id, record.Roles, role) is null)
                {
                    removable.Add(role.Key);
                }
            }
        }

        var actions = new UserActions(
            CanSuspend: onAccount && actor.Can(Permissions.Users.Suspend) && user.Status == AccountStatus.Active,
            CanReactivate: onAccount && actor.Can(Permissions.Users.Suspend) && user.Status == AccountStatus.Suspended,
            CanResetTwoStep: onAccount && actor.Can(Permissions.Security.ResetMfa) && record.TwoStepEnabled,
            grantable,
            removable);

        return new UserDetailResponse(
            user.Id, user.DisplayName, user.Email, user.Status, user.StatusReason, user.StatusChangedAt, user.EmailVerifiedAt, user.LastSignInAt,
            record.Roles, record.Staff, record.TwoStepEnabled, record.ActiveSessions, actions);
    }
}

// ---------------------------------------------------------------- status

[Audited("users.suspend")]
public sealed record SuspendUser(Guid UserId, string Reason) : ICommand<Unit>;

internal sealed class SuspendUserValidator : AbstractValidator<SuspendUser>
{
    public SuspendUserValidator() =>
        RuleFor(c => c.Reason).Must(r => !string.IsNullOrWhiteSpace(r)).WithMessage("Give a reason. The account holder doesn't see it; other staff do.")
            .MaximumLength(User.MaxReasonLength).WithMessage($"Keep the reason to {User.MaxReasonLength} characters.");
}

internal sealed class SuspendUserHandler(
    IIdentityRepository identity,
    IRoleAssignmentRepository assignments,
    ISessionRevoker sessions,
    ICurrentUser current,
    IAuditTrail audit,
    IRequestContext request,
    IClock clock) : ICommandHandler<SuspendUser, Unit>
{
    public async Task<Result<Unit>> Handle(SuspendUser command, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var actor = StaffActor.From(current);
        if (await identity.FindUserAsync(command.UserId, cancellationToken) is not { } user)
        {
            return UserAdminErrors.NotFound;
        }

        var roles = (await assignments.ForUserAsync(user.Id, cancellationToken)).Select(r => r.RoleKey).ToList();
        if (StaffAccessPolicy.CanActOnAccount(actor, user.Id, roles) is { } refused)
        {
            return refused;
        }

        var before = user.Status;
        var suspended = user.Suspend(command.Reason, actor.Id, now);
        if (suspended.IsFailure)
        {
            return suspended.Error;
        }

        // Signed out at once, rather than when the status-change event is processed.
        await sessions.EndAllAsync(user.Id, SessionEndReason.RevokedByStaff, cancellationToken);
        identity.Add(SecurityEvent.Create(SecurityEventTypes.AccountSuspended, user.Id, now, request.IpAddress, request.UserAgent));
        audit.Record("users.suspend", nameof(User), user.Id.ToString(), new { Status = before }, new { user.Status, Reason = user.StatusReason });
        return Unit.Value;
    }
}

[Audited("users.reactivate")]
public sealed record ReactivateUser(Guid UserId) : ICommand<Unit>;

internal sealed class ReactivateUserHandler(
    IIdentityRepository identity,
    IRoleAssignmentRepository assignments,
    ICurrentUser current,
    IAuditTrail audit,
    IRequestContext request,
    IClock clock) : ICommandHandler<ReactivateUser, Unit>
{
    public async Task<Result<Unit>> Handle(ReactivateUser command, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var actor = StaffActor.From(current);
        if (await identity.FindUserAsync(command.UserId, cancellationToken) is not { } user)
        {
            return UserAdminErrors.NotFound;
        }

        var roles = (await assignments.ForUserAsync(user.Id, cancellationToken)).Select(r => r.RoleKey).ToList();
        if (StaffAccessPolicy.CanActOnAccount(actor, user.Id, roles) is { } refused)
        {
            return refused;
        }

        var reason = user.StatusReason;
        var reactivated = user.Reactivate(actor.Id, now);
        if (reactivated.IsFailure)
        {
            return reactivated.Error;
        }

        identity.Add(SecurityEvent.Create(SecurityEventTypes.AccountReactivated, user.Id, now, request.IpAddress, request.UserAgent));
        audit.Record("users.reactivate", nameof(User), user.Id.ToString(), new { Status = AccountStatus.Suspended, Reason = reason }, new { user.Status });
        return Unit.Value;
    }
}

// ---------------------------------------------------------------- roles

[Audited("roles.assign")]
public sealed record AssignRole(Guid UserId, string Role) : ICommand<Unit>;

internal sealed class AssignRoleHandler(
    IIdentityRepository identity,
    IStaffRepository staff,
    IRoleAssignmentRepository assignments,
    ICurrentUser current,
    IAuditTrail audit,
    IRequestContext request,
    IClock clock) : ICommandHandler<AssignRole, Unit>
{
    public async Task<Result<Unit>> Handle(AssignRole command, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var actor = StaffActor.From(current);
        if (Roles.Find(command.Role ?? string.Empty) is not { } role)
        {
            return SeparationOfDutiesErrors.UnknownRole;
        }

        if (await identity.FindUserAsync(command.UserId, cancellationToken) is not { } user)
        {
            return UserAdminErrors.NotFound;
        }

        var held = (await assignments.ForUserAsync(user.Id, cancellationToken)).Select(r => r.RoleKey).ToList();
        var isStaff = await staff.FindProfileAsync(user.Id, cancellationToken) is not null;
        var holders = role.MaxHolders is null ? 0 : await assignments.CountHoldersAsync(role.Key, cancellationToken);
        if (StaffAccessPolicy.CanGrant(actor, user.Id, isStaff, held, role, holders) is { } refused)
        {
            return refused;
        }

        var stored = await assignments.FindRoleAsync(role.Key, cancellationToken)
            ?? throw new InvalidOperationException($"Role '{role.Key}' is not seeded. Run the seed command.");
        assignments.Add(RoleAssignment.Create(user.Id, stored, actor.Id, now));
        identity.Add(SecurityEvent.Create(SecurityEventTypes.RoleGranted, user.Id, now, request.IpAddress, request.UserAgent, detail: role.Key));
        audit.Record("roles.assign", nameof(User), user.Id.ToString(), new { Roles = held }, new { Roles = held.Append(role.Key).Order(StringComparer.Ordinal) });
        return Unit.Value;
    }
}

/// <summary>Takes a staff role away. The person is signed out everywhere so the change applies at once.</summary>
[Audited("roles.remove")]
public sealed record RemoveRole(Guid UserId, string Role) : ICommand<Unit>;

internal sealed class RemoveRoleHandler(
    IIdentityRepository identity,
    IRoleAssignmentRepository assignments,
    ISessionRevoker sessions,
    ICurrentUser current,
    IAuditTrail audit,
    IRequestContext request,
    IClock clock) : ICommandHandler<RemoveRole, Unit>
{
    public async Task<Result<Unit>> Handle(RemoveRole command, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var actor = StaffActor.From(current);
        if (Roles.Find(command.Role ?? string.Empty) is not { } role)
        {
            return SeparationOfDutiesErrors.UnknownRole;
        }

        if (await identity.FindUserAsync(command.UserId, cancellationToken) is not { } user)
        {
            return UserAdminErrors.NotFound;
        }

        var held = await assignments.ForUserAsync(user.Id, cancellationToken);
        var keys = held.Select(r => r.RoleKey).ToList();
        if (StaffAccessPolicy.CanRemove(actor, user.Id, keys, role) is { } refused)
        {
            return refused;
        }

        var assignment = held.Single(r => r.RoleKey == role.Key).Assignment;
        assignment.Remove(role.Key, actor.Id, now);
        assignments.Remove(assignment);

        // Access tokens carry roles for up to ten minutes; ending the sessions makes the removal immediate.
        await sessions.EndAllAsync(user.Id, SessionEndReason.RevokedByStaff, cancellationToken);
        identity.Add(SecurityEvent.Create(SecurityEventTypes.RoleRemoved, user.Id, now, request.IpAddress, request.UserAgent, detail: role.Key));
        audit.Record("roles.remove", nameof(User), user.Id.ToString(), new { Roles = keys }, new { Roles = keys.Where(k => k != role.Key) });
        return Unit.Value;
    }
}

// ---------------------------------------------------------------- two-step reset

/// <summary>
/// Clears someone's authenticator app (lost phone, no recovery codes) and signs them out everywhere.
/// Staff set it up again at their next sign-in; the account holder is told by email.
/// </summary>
[Audited("security.reset_mfa")]
public sealed record ResetTwoStep(Guid UserId) : ICommand<Unit>;

internal sealed class ResetTwoStepHandler(
    IIdentityRepository identity,
    IMfaRepository mfa,
    IRoleAssignmentRepository assignments,
    ISessionRevoker sessions,
    ICurrentUser current,
    IAuditTrail audit,
    IRequestContext request,
    IClock clock) : ICommandHandler<ResetTwoStep, Unit>
{
    public async Task<Result<Unit>> Handle(ResetTwoStep command, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var actor = StaffActor.From(current);
        if (await identity.FindUserAsync(command.UserId, cancellationToken) is not { } user)
        {
            return UserAdminErrors.NotFound;
        }

        var roles = (await assignments.ForUserAsync(user.Id, cancellationToken)).Select(r => r.RoleKey).ToList();
        if (StaffAccessPolicy.CanActOnAccount(actor, user.Id, roles) is { } refused)
        {
            return refused;
        }

        if (await mfa.FindAuthenticatorAsync(user.Id, cancellationToken) is not { IsConfirmed: true } authenticator)
        {
            return UserAdminErrors.NoTwoStep;
        }

        authenticator.ResetByStaff(actor.Id, now);
        mfa.Remove(authenticator);
        await sessions.EndAllAsync(user.Id, SessionEndReason.RevokedByStaff, cancellationToken);
        identity.Add(SecurityEvent.Create(SecurityEventTypes.MfaResetByStaff, user.Id, now, request.IpAddress, request.UserAgent));
        audit.Record("security.reset_mfa", nameof(User), user.Id.ToString(), new { TwoStep = true }, new { TwoStep = false });
        return Unit.Value;
    }
}
