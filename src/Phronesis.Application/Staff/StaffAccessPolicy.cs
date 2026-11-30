using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Domain.Access;
using Phronesis.Domain.Common;

namespace Phronesis.Application.Staff;

/// <summary>The member of staff acting, as their access token describes them.</summary>
public sealed record StaffActor(Guid Id, IReadOnlySet<string> Roles, IReadOnlySet<string> Permissions)
{
    public bool IsSuperAdmin => Roles.Contains(Authorization.Roles.SuperAdmin.Key);

    public bool Can(string permission) => Permissions.Contains(permission);

    public static StaffActor From(ICurrentUser user)
    {
        ArgumentNullException.ThrowIfNull(user);
        return new StaffActor(user.RequiredUserId, user.Roles, user.Permissions);
    }
}

public static class SeparationOfDutiesErrors
{
    public static readonly Error SelfChange = Error.Forbidden(
        "staff.self_change",
        "You can't change your own roles, status or two-step verification here. Ask another administrator.");

    public static readonly Error ProtectedAccount = Error.Forbidden(
        "staff.super_admin_only",
        "Only a Super Admin can do this to a Super Admin's or Admin's account.");

    public static Error ProtectedRole(RoleDefinition role) => Error.Forbidden(
        "staff.super_admin_only",
        $"Only a Super Admin can give or take away the {role.Name} role.");

    public static readonly Error NotStaffRole = new ValidationError(new Dictionary<string, string[]>
    {
        ["role"] = ["Only staff roles can be given here. Learner, guardian and teacher roles come from sign-up and teacher verification."],
    });

    public static readonly Error NotStaffMember = Error.Conflict(
        "staff.not_staff_member",
        "Staff roles can only be given to staff members. Invite this person as staff first.");

    public static Error LimitReached(RoleDefinition role) => Error.Conflict(
        "staff.role_limit_reached",
        $"There can be at most {role.MaxHolders} people with the {role.Name} role. Take it away from someone first.");

    public static Error AlreadyHeld(RoleDefinition role) =>
        Error.Conflict("staff.role_already_held", $"This person already has the {role.Name} role.");

    public static Error NotHeld(RoleDefinition role) =>
        Error.Conflict("staff.role_not_held", $"This person doesn't have the {role.Name} role.");

    public static readonly Error SuperAdminByInvitation = new ValidationError(new Dictionary<string, string[]>
    {
        ["roles"] = ["Invite them with another role. Once they have joined, a Super Admin can make them a Super Admin."],
    });

    public static readonly Error UnknownRole = new ValidationError(new Dictionary<string, string[]>
    {
        ["role"] = ["There is no such role."],
    });
}

/// <summary>
/// Separation of duties for the Staff Console (decisions §9). The endpoint's permission decides whether
/// someone may use a feature at all; these rules decide whether they may use it on this person or role:
/// <list type="bullet">
/// <item>nobody changes their own roles, status or two-step verification;</item>
/// <item>only a Super Admin gives or takes away the Super Admin and Admin roles, or acts on those accounts;</item>
/// <item>staff roles go to staff members only, and role limits (at most two Super Admins) hold;</item>
/// <item>nobody becomes a Super Admin by invitation.</item>
/// </list>
/// The bootstrap Super Admin is protected by the first two rules: only another Super Admin can act on them.
/// </summary>
public static class StaffAccessPolicy
{
    public static bool IsPrivileged(string roleKey) => Roles.Privileged.Any(r => r.Key == roleKey);

    /// <summary>Suspending, reactivating or resetting two-step verification for an account.</summary>
    public static Error? CanActOnAccount(StaffActor actor, Guid targetId, IReadOnlyCollection<string> targetRoles)
    {
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(targetRoles);
        if (actor.Id == targetId)
        {
            return SeparationOfDutiesErrors.SelfChange;
        }

        return targetRoles.Any(IsPrivileged) && !actor.IsSuperAdmin ? SeparationOfDutiesErrors.ProtectedAccount : null;
    }

    public static Error? CanGrant(
        StaffActor actor, Guid targetId, bool targetIsStaff, IReadOnlyCollection<string> targetRoles, RoleDefinition role, int currentHolders)
    {
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(targetRoles);
        ArgumentNullException.ThrowIfNull(role);
        if (role.Kind != RoleKind.Staff)
        {
            return SeparationOfDutiesErrors.NotStaffRole;
        }

        if (CanActOnAccount(actor, targetId, targetRoles) is { } error)
        {
            return error;
        }

        if (IsPrivileged(role.Key) && !actor.IsSuperAdmin)
        {
            return SeparationOfDutiesErrors.ProtectedRole(role);
        }

        if (!targetIsStaff)
        {
            return SeparationOfDutiesErrors.NotStaffMember;
        }

        if (targetRoles.Contains(role.Key))
        {
            return SeparationOfDutiesErrors.AlreadyHeld(role);
        }

        return role.MaxHolders is { } max && currentHolders >= max ? SeparationOfDutiesErrors.LimitReached(role) : null;
    }

    public static Error? CanRemove(StaffActor actor, Guid targetId, IReadOnlyCollection<string> targetRoles, RoleDefinition role)
    {
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(targetRoles);
        ArgumentNullException.ThrowIfNull(role);
        if (role.Kind != RoleKind.Staff)
        {
            return SeparationOfDutiesErrors.NotStaffRole;
        }

        if (CanActOnAccount(actor, targetId, targetRoles) is { } error)
        {
            return error;
        }

        if (IsPrivileged(role.Key) && !actor.IsSuperAdmin)
        {
            return SeparationOfDutiesErrors.ProtectedRole(role);
        }

        return targetRoles.Contains(role.Key) ? null : SeparationOfDutiesErrors.NotHeld(role);
    }

    /// <summary>Roles an invitation may carry: staff roles the inviter could give, never Super Admin.</summary>
    public static Error? CanInviteWith(StaffActor actor, string roleKey)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var role = Roles.Find(roleKey);
        if (role is null)
        {
            return SeparationOfDutiesErrors.UnknownRole;
        }

        if (role.Kind != RoleKind.Staff)
        {
            return SeparationOfDutiesErrors.NotStaffRole;
        }

        if (role == Roles.SuperAdmin)
        {
            return SeparationOfDutiesErrors.SuperAdminByInvitation;
        }

        return IsPrivileged(role.Key) && !actor.IsSuperAdmin ? SeparationOfDutiesErrors.ProtectedRole(role) : null;
    }
}
