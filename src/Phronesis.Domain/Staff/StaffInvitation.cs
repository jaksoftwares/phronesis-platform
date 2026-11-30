using Phronesis.Domain.Common;

namespace Phronesis.Domain.Staff;

public enum InvitationStatus
{
    /// <summary>Sent and not yet used; the link works.</summary>
    Pending,

    Accepted,

    /// <summary>Withdrawn by staff. Can be sent again.</summary>
    Revoked,

    /// <summary>Not used in time. Can be sent again.</summary>
    Expired,
}

/// <summary>
/// An invitation to join as staff. The person sets their own password from the emailed link (no
/// temporary passwords anywhere), then sets up two-step verification at their first sign-in. Only the
/// link's SHA-256 hash is stored; sending it again replaces the link, so an older email stops working.
/// </summary>
public sealed class StaffInvitation : AggregateRoot
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(7);

    /// <summary>The same limit as an account's display name, which this becomes.</summary>
    public const int MaxDisplayNameLength = 100;

    private readonly List<string> _roleKeys = [];

    private StaffInvitation()
    {
    }

    private StaffInvitation(string email, string normalizedEmail, string displayName, Guid? departmentId, string? jobTitle, Guid invitedBy, DateTimeOffset at)
    {
        Email = email;
        NormalizedEmail = normalizedEmail;
        DisplayName = displayName;
        DepartmentId = departmentId;
        JobTitle = jobTitle;
        InvitedBy = invitedBy;
        InvitedAt = at;
        ExpiresAt = at + Lifetime;
    }

    public string Email { get; private set; } = string.Empty;

    public string NormalizedEmail { get; private set; } = string.Empty;

    public string DisplayName { get; private set; } = string.Empty;

    public Guid? DepartmentId { get; private set; }

    public string? JobTitle { get; private set; }

    /// <summary>Staff roles granted when the invitation is accepted.</summary>
    public IReadOnlyList<string> RoleKeys => _roleKeys.AsReadOnly();

    /// <summary>Hash of the current link; null until the first email has gone out.</summary>
    public string? TokenHash { get; private set; }

    public Guid InvitedBy { get; private set; }

    public DateTimeOffset InvitedAt { get; private set; }

    public DateTimeOffset ExpiresAt { get; private set; }

    public DateTimeOffset? LastSentAt { get; private set; }

    public DateTimeOffset? AcceptedAt { get; private set; }

    /// <summary>The account created on acceptance.</summary>
    public Guid? UserId { get; private set; }

    public DateTimeOffset? RevokedAt { get; private set; }

    public Guid? RevokedBy { get; private set; }

    public InvitationStatus StatusAt(DateTimeOffset at) =>
        AcceptedAt is not null ? InvitationStatus.Accepted
        : RevokedAt is not null ? InvitationStatus.Revoked
        : at >= ExpiresAt ? InvitationStatus.Expired
        : InvitationStatus.Pending;

    /// <param name="email">An address already checked by the identity module, as typed.</param>
    /// <param name="normalizedEmail">Its normalised form, used to find invitations for the same address.</param>
    public static Result<StaffInvitation> Create(
        string email, string normalizedEmail, string displayName, Guid? departmentId, string? jobTitle, IEnumerable<string> roleKeys, Guid invitedBy, DateTimeOffset at)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(email);
        ArgumentException.ThrowIfNullOrWhiteSpace(normalizedEmail);
        ArgumentNullException.ThrowIfNull(roleKeys);
        var name = displayName?.Trim() ?? string.Empty;
        if (name.Length == 0 || name.Length > MaxDisplayNameLength)
        {
            return InvitationErrors.InvalidDisplayName;
        }

        if (StaffErrors.CheckJobTitle(jobTitle) is { } badTitle)
        {
            return badTitle;
        }

        var roles = roleKeys.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        if (roles.Count == 0)
        {
            return InvitationErrors.RoleRequired;
        }

        var invitation = new StaffInvitation(email, normalizedEmail, name, departmentId, string.IsNullOrWhiteSpace(jobTitle) ? null : jobTitle.Trim(), invitedBy, at);
        invitation._roleKeys.AddRange(roles);
        invitation.Raise(new StaffInvitationSent(invitation.Id, at));
        return invitation;
    }

    /// <summary>Called when the email goes out: the new link replaces any earlier one.</summary>
    public void UseLink(string tokenHash, DateTimeOffset at)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tokenHash);
        TokenHash = tokenHash;
        LastSentAt = at;
    }

    /// <summary>Sends a fresh link with a new seven-day window. Not for accepted invitations.</summary>
    public Result Resend(DateTimeOffset at)
    {
        if (AcceptedAt is not null)
        {
            return Result.Failure(InvitationErrors.AlreadyAccepted);
        }

        RevokedAt = null;
        RevokedBy = null;
        TokenHash = null;
        ExpiresAt = at + Lifetime;
        Raise(new StaffInvitationSent(Id, at));
        return Result.Success();
    }

    public Result Revoke(Guid by, DateTimeOffset at)
    {
        if (StatusAt(at) is not (InvitationStatus.Pending or InvitationStatus.Expired))
        {
            return Result.Failure(InvitationErrors.NotOpen);
        }

        RevokedAt = at;
        RevokedBy = by;
        TokenHash = null;
        return Result.Success();
    }

    public Result Accept(Guid userId, DateTimeOffset at)
    {
        if (StatusAt(at) != InvitationStatus.Pending)
        {
            return Result.Failure(InvitationErrors.LinkInvalid);
        }

        AcceptedAt = at;
        UserId = userId;
        TokenHash = null;
        return Result.Success();
    }
}

/// <summary>An invitation link should be (re)issued and emailed.</summary>
public sealed record StaffInvitationSent(Guid InvitationId, DateTimeOffset At) : DomainEvent(At);

public static class InvitationErrors
{
    public static readonly Error InvalidDisplayName = new ValidationError(new Dictionary<string, string[]>
    {
        ["displayName"] = [$"Enter a name of 1 to {StaffInvitation.MaxDisplayNameLength} characters."],
    });

    public static readonly Error RoleRequired = new ValidationError(new Dictionary<string, string[]>
    {
        ["roles"] = ["Choose at least one role."],
    });

    public static readonly Error AlreadyAccepted =
        Error.Conflict("staff.invitation_accepted", "This invitation has already been accepted.");

    public static readonly Error NotOpen =
        Error.Conflict("staff.invitation_closed", "This invitation has already been accepted or withdrawn.");

    public static readonly Error LinkInvalid = Error.Failure(
        "staff.invitation_link_invalid",
        "This invitation has expired, been withdrawn or already been used. Ask the person who invited you to send a new one.");
}
