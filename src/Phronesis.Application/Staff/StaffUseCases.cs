using FluentValidation;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Identity;
using Phronesis.Domain.Common;
using Phronesis.Domain.Identity;
using Phronesis.Domain.Staff;
using EmailAddress = Phronesis.Domain.Identity.EmailAddress;
using EmailRecipient = Phronesis.Application.Abstractions.EmailAddress;

namespace Phronesis.Application.Staff;

public static class StaffUseCaseErrors
{
    public static readonly Error DepartmentNotFound = new ValidationError(new Dictionary<string, string[]>
    {
        ["departmentId"] = ["That department no longer exists. Choose another."],
    });

    public static readonly Error DepartmentMissing = Error.NotFound("staff.department_not_found", "There is no such department.");

    public static Error DepartmentNameTaken(string name) => new ValidationError(new Dictionary<string, string[]>
    {
        ["name"] = [$"There is already a department called {name}."],
    });

    public static readonly Error NotStaff = Error.NotFound("staff.not_found", "This person isn't a member of staff.");

    public static readonly Error InvitationNotFound = Error.NotFound("staff.invitation_not_found", "There is no such invitation.");

    /// <summary>Only staff with <c>staff.manage</c> see this, so naming the reason is safe.</summary>
    public static readonly Error EmailHasAccount = Error.Conflict(
        "staff.email_has_account",
        "This address already has a Phronesis account. Invite the person with a different address, such as their work email.");

    public static readonly Error PendingInvitationExists = Error.Conflict(
        "staff.invitation_pending",
        "There is already an open invitation for this address. Send that one again instead.");
}

// ---------------------------------------------------------------- departments

public sealed record ListDepartments : IQuery<IReadOnlyList<DepartmentItem>>;

internal sealed class ListDepartmentsHandler(IStaffDirectory directory) : IQueryHandler<ListDepartments, IReadOnlyList<DepartmentItem>>
{
    public async Task<Result<IReadOnlyList<DepartmentItem>>> Handle(ListDepartments query, CancellationToken cancellationToken) =>
        Result.Success(await directory.ListDepartmentsAsync(cancellationToken));
}

[Audited("staff.department_create")]
public sealed record CreateDepartment(string Name) : ICommand<DepartmentItem>;

internal sealed class CreateDepartmentHandler(IStaffRepository staff, IAuditTrail audit) : ICommandHandler<CreateDepartment, DepartmentItem>
{
    public async Task<Result<DepartmentItem>> Handle(CreateDepartment command, CancellationToken cancellationToken)
    {
        var created = Department.Create(command.Name);
        if (created.IsFailure)
        {
            return created.Error;
        }

        var department = created.Value;
        if (await staff.DepartmentNameTakenAsync(department.NormalizedName, null, cancellationToken))
        {
            return StaffUseCaseErrors.DepartmentNameTaken(department.Name);
        }

        staff.Add(department);
        audit.Record("staff.department_create", nameof(Department), department.Id.ToString(), after: new { department.Name });
        return new DepartmentItem(department.Id, department.Name, 0);
    }
}

[Audited("staff.department_rename")]
public sealed record RenameDepartment(Guid Id, string Name) : ICommand<Unit>;

internal sealed class RenameDepartmentHandler(IStaffRepository staff, IAuditTrail audit) : ICommandHandler<RenameDepartment, Unit>
{
    public async Task<Result<Unit>> Handle(RenameDepartment command, CancellationToken cancellationToken)
    {
        if (await staff.FindDepartmentAsync(command.Id, cancellationToken) is not { } department)
        {
            return StaffUseCaseErrors.DepartmentMissing;
        }

        var before = department.Name;
        var renamed = department.Rename(command.Name);
        if (renamed.IsFailure)
        {
            return renamed.Error;
        }

        if (await staff.DepartmentNameTakenAsync(department.NormalizedName, department.Id, cancellationToken))
        {
            return StaffUseCaseErrors.DepartmentNameTaken(department.Name);
        }

        audit.Record("staff.department_rename", nameof(Department), department.Id.ToString(), new { Name = before }, new { department.Name });
        return Unit.Value;
    }
}

// ---------------------------------------------------------------- staff members

public sealed record ListStaff : IQuery<IReadOnlyList<StaffMemberItem>>;

internal sealed class ListStaffHandler(IStaffDirectory directory) : IQueryHandler<ListStaff, IReadOnlyList<StaffMemberItem>>
{
    public async Task<Result<IReadOnlyList<StaffMemberItem>>> Handle(ListStaff query, CancellationToken cancellationToken) =>
        Result.Success(await directory.ListStaffAsync(cancellationToken));
}

[Audited("staff.profile_update")]
public sealed record UpdateStaffProfile(Guid UserId, Guid? DepartmentId, string? JobTitle) : ICommand<Unit>;

internal sealed class UpdateStaffProfileHandler(IStaffRepository staff, IAuditTrail audit) : ICommandHandler<UpdateStaffProfile, Unit>
{
    public async Task<Result<Unit>> Handle(UpdateStaffProfile command, CancellationToken cancellationToken)
    {
        if (await staff.FindProfileAsync(command.UserId, cancellationToken) is not { } profile)
        {
            return StaffUseCaseErrors.NotStaff;
        }

        if (command.DepartmentId is { } departmentId && await staff.FindDepartmentAsync(departmentId, cancellationToken) is null)
        {
            return StaffUseCaseErrors.DepartmentNotFound;
        }

        var before = new { profile.DepartmentId, profile.JobTitle };
        var updated = profile.Update(command.DepartmentId, command.JobTitle);
        if (updated.IsFailure)
        {
            return updated.Error;
        }

        audit.Record("staff.profile_update", nameof(StaffProfile), profile.UserId.ToString(), before, new { profile.DepartmentId, profile.JobTitle });
        return Unit.Value;
    }
}

// ---------------------------------------------------------------- invitations

public sealed record InvitationItem(
    Guid Id,
    string Email,
    string DisplayName,
    Guid? DepartmentId,
    string? DepartmentName,
    string? JobTitle,
    IReadOnlyList<string> Roles,
    InvitationStatus Status,
    DateTimeOffset InvitedAt,
    DateTimeOffset ExpiresAt,
    string InvitedBy);

/// <summary>Invitations not yet accepted (open, expired or withdrawn), newest first.</summary>
public sealed record ListInvitations : IQuery<IReadOnlyList<InvitationItem>>;

internal sealed class ListInvitationsHandler(IStaffDirectory directory, IClock clock) : IQueryHandler<ListInvitations, IReadOnlyList<InvitationItem>>
{
    public async Task<Result<IReadOnlyList<InvitationItem>>> Handle(ListInvitations query, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        IReadOnlyList<InvitationItem> result = (await directory.ListInvitationsAsync(cancellationToken))
            .Where(r => r.Invitation.AcceptedAt is null)
            .OrderByDescending(r => r.Invitation.InvitedAt)
            .Select(r => new InvitationItem(
                r.Invitation.Id, r.Invitation.Email, r.Invitation.DisplayName, r.Invitation.DepartmentId, r.DepartmentName, r.Invitation.JobTitle,
                r.Invitation.RoleKeys, r.Invitation.StatusAt(now), r.Invitation.InvitedAt, r.Invitation.ExpiresAt, r.InvitedByName))
            .ToList();
        return Result.Success(result);
    }
}

public sealed record InvitationCreated(Guid Id);

/// <summary>Emails a seven-day link with which the person sets their own password. No password is ever made for them.</summary>
[Audited("staff.invite")]
public sealed record InviteStaff(string Email, string DisplayName, Guid? DepartmentId, string? JobTitle, IReadOnlyList<string> Roles)
    : ICommand<InvitationCreated>;

internal sealed class InviteStaffValidator : AbstractValidator<InviteStaff>
{
    public InviteStaffValidator()
    {
        RuleFor(c => c.Email).NotEmpty().WithMessage("Enter their email address.")
            .Must(e => EmailAddress.Create(e).IsSuccess).WithMessage("Enter a valid email address.");
        RuleFor(c => c.DisplayName).Must(n => !string.IsNullOrWhiteSpace(n)).WithMessage("Enter their name.")
            .MaximumLength(User.MaxDisplayNameLength).WithMessage($"Keep the name to {User.MaxDisplayNameLength} characters.");
        RuleFor(c => c.JobTitle).MaximumLength(StaffProfile.MaxJobTitleLength).WithMessage($"Keep the job title to {StaffProfile.MaxJobTitleLength} characters.");
        RuleFor(c => c.Roles).NotEmpty().WithMessage("Choose at least one role.");
    }
}

internal sealed class InviteStaffHandler(
    IStaffRepository staff,
    IIdentityRepository identity,
    ICurrentUser current,
    IAuditTrail audit,
    IClock clock) : ICommandHandler<InviteStaff, InvitationCreated>
{
    public async Task<Result<InvitationCreated>> Handle(InviteStaff command, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var actor = StaffActor.From(current);
        foreach (var role in command.Roles)
        {
            if (StaffAccessPolicy.CanInviteWith(actor, role) is { } refused)
            {
                return refused is ValidationError v && v.Errors.ContainsKey("role")
                    ? new ValidationError(new Dictionary<string, string[]> { ["roles"] = v.Errors["role"] })
                    : refused;
            }
        }

        if (command.DepartmentId is { } departmentId && await staff.FindDepartmentAsync(departmentId, cancellationToken) is null)
        {
            return StaffUseCaseErrors.DepartmentNotFound;
        }

        var email = EmailAddress.Create(command.Email).Value;
        if (await identity.FindUserByEmailAsync(email.Normalized, cancellationToken) is not null)
        {
            return StaffUseCaseErrors.EmailHasAccount;
        }

        if (await staff.HasPendingInvitationAsync(email.Normalized, now, null, cancellationToken))
        {
            return StaffUseCaseErrors.PendingInvitationExists;
        }

        var created = StaffInvitation.Create(email.Value, email.Normalized, command.DisplayName, command.DepartmentId, command.JobTitle, command.Roles, actor.Id, now);
        if (created.IsFailure)
        {
            return created.Error;
        }

        var invitation = created.Value;
        staff.Add(invitation);
        audit.Record("staff.invite", nameof(StaffInvitation), invitation.Id.ToString(), after: new
        {
            invitation.Email, invitation.DisplayName, invitation.DepartmentId, invitation.JobTitle, Roles = invitation.RoleKeys,
        });
        return new InvitationCreated(invitation.Id);
    }
}

[Audited("staff.invitation_resend")]
public sealed record ResendInvitation(Guid Id) : ICommand<Unit>;

internal sealed class ResendInvitationHandler(IStaffRepository staff, IIdentityRepository identity, IAuditTrail audit, IClock clock)
    : ICommandHandler<ResendInvitation, Unit>
{
    public async Task<Result<Unit>> Handle(ResendInvitation command, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        if (await staff.FindInvitationAsync(command.Id, cancellationToken) is not { } invitation)
        {
            return StaffUseCaseErrors.InvitationNotFound;
        }

        if (invitation.AcceptedAt is null && await identity.FindUserByEmailAsync(invitation.NormalizedEmail, cancellationToken) is not null)
        {
            return StaffUseCaseErrors.EmailHasAccount;
        }

        if (await staff.HasPendingInvitationAsync(invitation.NormalizedEmail, now, invitation.Id, cancellationToken))
        {
            return StaffUseCaseErrors.PendingInvitationExists;
        }

        var resent = invitation.Resend(now);
        if (resent.IsFailure)
        {
            return resent.Error;
        }

        audit.Record("staff.invitation_resend", nameof(StaffInvitation), invitation.Id.ToString(), after: new { invitation.ExpiresAt });
        return Unit.Value;
    }
}

[Audited("staff.invitation_revoke")]
public sealed record RevokeInvitation(Guid Id) : ICommand<Unit>;

internal sealed class RevokeInvitationHandler(IStaffRepository staff, ICurrentUser current, IAuditTrail audit, IClock clock)
    : ICommandHandler<RevokeInvitation, Unit>
{
    public async Task<Result<Unit>> Handle(RevokeInvitation command, CancellationToken cancellationToken)
    {
        if (await staff.FindInvitationAsync(command.Id, cancellationToken) is not { } invitation)
        {
            return StaffUseCaseErrors.InvitationNotFound;
        }

        var revoked = invitation.Revoke(current.RequiredUserId, clock.UtcNow);
        if (revoked.IsFailure)
        {
            return revoked.Error;
        }

        audit.Record("staff.invitation_revoke", nameof(StaffInvitation), invitation.Id.ToString(), after: new { invitation.Email });
        return Unit.Value;
    }
}

/// <summary>After commit: makes a fresh link (replacing any earlier one) and emails it.</summary>
internal sealed class SendStaffInvitation(
    IStaffRepository staff,
    IIdentityRepository identity,
    IUnitOfWork unitOfWork,
    IStaffEmails emails,
    IStaffLinks links,
    IClock clock) : IDomainEventHandler<StaffInvitationSent>
{
    private sealed record Outgoing(StaffInvitation Invitation, string InvitedBy, string Token);

    public async Task Handle(StaffInvitationSent domainEvent, CancellationToken cancellationToken)
    {
        var outgoing = await unitOfWork.ExecuteInTransaction(async ct =>
        {
            var now = clock.UtcNow;
            var invitation = await staff.FindInvitationAsync(domainEvent.InvitationId, ct);
            if (invitation is null || invitation.StatusAt(now) != InvitationStatus.Pending)
            {
                return Result.Success<Outgoing?>(null);
            }

            var token = RefreshTokens.Generate();
            invitation.UseLink(RefreshTokens.Hash(token), now);
            var inviter = await identity.FindUserAsync(invitation.InvitedBy, ct);
            return Result.Success<Outgoing?>(new Outgoing(invitation, inviter?.DisplayName ?? "Phronesis Homeschool", token));
        }, cancellationToken);

        if (outgoing.Value is { } o)
        {
            var roleNames = o.Invitation.RoleKeys.Select(k => Roles.Find(k)?.Name ?? k).ToList();
            await emails.SendInvitationAsync(
                new EmailRecipient(o.Invitation.Email, o.Invitation.DisplayName), o.InvitedBy, roleNames, links.AcceptInvitation(o.Token), o.Invitation.ExpiresAt, cancellationToken);
        }
    }
}

// ---------------------------------------------------------------- accepting (the invited person, not signed in)

public sealed record InvitationPreview(string Email, string DisplayName, IReadOnlyList<string> Roles, DateTimeOffset ExpiresAt);

/// <summary>What the accept page shows: who the invitation is for and the roles it brings.</summary>
public sealed record PreviewInvitation(string Token) : IQuery<InvitationPreview>;

internal sealed class PreviewInvitationHandler(IStaffRepository staff, IClock clock) : IQueryHandler<PreviewInvitation, InvitationPreview>
{
    public async Task<Result<InvitationPreview>> Handle(PreviewInvitation query, CancellationToken cancellationToken) =>
        await InvitationLinks.FindPendingAsync(staff, query.Token, clock.UtcNow, cancellationToken) is { } i
            ? new InvitationPreview(i.Email, i.DisplayName, i.RoleKeys.Select(k => Roles.Find(k)?.Name ?? k).ToList(), i.ExpiresAt)
            : InvitationErrors.LinkInvalid;
}

public sealed record InvitationAccepted(string Email);

/// <summary>
/// The invited person sets their password. Their account is created already confirmed (the link proves
/// the address), with the invitation's roles; they set up two-step verification when they first sign in.
/// </summary>
public sealed record AcceptInvitation(string Token, string Password) : ICommand<InvitationAccepted>;

internal sealed class AcceptInvitationValidator : AbstractValidator<AcceptInvitation>
{
    public AcceptInvitationValidator() =>
        RuleFor(c => c.Password).Must(p => PasswordRules.Check(p) is null)
            .WithMessage($"Use {PasswordRules.MinLength} to {PasswordRules.MaxLength} characters. A short sentence you will remember works well.");
}

internal sealed class AcceptInvitationHandler(
    IStaffRepository staff,
    IIdentityRepository identity,
    IPasswordHasher hasher,
    PasswordPolicy policy,
    IRoleGranter roles,
    IAuditTrail audit,
    IRequestContext request,
    IClock clock) : ICommandHandler<AcceptInvitation, InvitationAccepted>
{
    public async Task<Result<InvitationAccepted>> Handle(AcceptInvitation command, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        if (await InvitationLinks.FindPendingAsync(staff, command.Token, now, cancellationToken) is not { } invitation)
        {
            return InvitationErrors.LinkInvalid;
        }

        if (await identity.FindUserByEmailAsync(invitation.NormalizedEmail, cancellationToken) is not null)
        {
            return StaffUseCaseErrors.EmailHasAccount;
        }

        if (await policy.CheckAsync(command.Password, "password", invitation.Email, invitation.DisplayName, cancellationToken) is { } weak)
        {
            return weak;
        }

        var user = User.Create(invitation.Email, invitation.DisplayName, now).Value;
        user.VerifyEmail(now);
        identity.Add(user);
        identity.Add(PasswordCredential.Create(user.Id, hasher.Hash(command.Password), now));

        var department = invitation.DepartmentId is { } d && await staff.FindDepartmentAsync(d, cancellationToken) is not null ? d : (Guid?)null;
        staff.Add(StaffProfile.Create(user.Id, department, invitation.JobTitle, invitation.InvitedBy, now).Value);
        foreach (var role in invitation.RoleKeys.Select(Roles.Find).OfType<RoleDefinition>())
        {
            await roles.GrantAsync(user.Id, role, invitation.InvitedBy, now, cancellationToken);
        }

        invitation.Accept(user.Id, now);
        identity.Add(SecurityEvent.Create(SecurityEventTypes.StaffInvitationAccepted, user.Id, now, request.IpAddress, request.UserAgent));
        audit.Record("staff.invitation_accepted", nameof(User), user.Id.ToString(), after: new { invitation.Email, Roles = invitation.RoleKeys, InvitationId = invitation.Id });
        return new InvitationAccepted(user.Email);
    }
}

internal static class InvitationLinks
{
    public static async Task<StaffInvitation?> FindPendingAsync(IStaffRepository staff, string? token, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 200)
        {
            return null;
        }

        var invitation = await staff.FindInvitationByTokenAsync(RefreshTokens.Hash(token), cancellationToken);
        return invitation?.StatusAt(now) == InvitationStatus.Pending ? invitation : null;
    }
}
