using Phronesis.Domain.Common;

namespace Phronesis.Domain.Identity;

/// <summary>
/// Whether a person may use the platform at all. Kept separate from profile statuses
/// (teacher verification, subscription) by design (decisions §8).
/// </summary>
public enum AccountStatus
{
    /// <summary>Created but the email address is not yet confirmed (self sign-up or staff invitation).</summary>
    PendingVerification,

    Active,

    /// <summary>Temporarily blocked by staff, with a reason. Can be reactivated.</summary>
    Suspended,

    /// <summary>Closed. Terminal: the email stays reserved and the record is kept for audit.</summary>
    Deactivated,
}

/// <summary>A person's account: who they are for sign-in purposes. Credentials and sessions hang off it.</summary>
public sealed class User : AggregateRoot
{
    public const int MaxDisplayNameLength = 100;
    public const int MaxReasonLength = 500;

    private User()
    {
    }

    private User(EmailAddress email, string displayName)
    {
        Email = email.Value;
        NormalizedEmail = email.Normalized;
        DisplayName = displayName;
        Status = AccountStatus.PendingVerification;
    }

    /// <summary>As the person typed it (trimmed), for display and sending.</summary>
    public string Email { get; private set; } = string.Empty;

    /// <summary>Lower-cased; unique. All look-ups use this.</summary>
    public string NormalizedEmail { get; private set; } = string.Empty;

    public string DisplayName { get; private set; } = string.Empty;

    public AccountStatus Status { get; private set; }

    public DateTimeOffset? EmailVerifiedAt { get; private set; }

    /// <summary>Why the account was last suspended or deactivated. Shown to staff only.</summary>
    public string? StatusReason { get; private set; }

    public DateTimeOffset? StatusChangedAt { get; private set; }

    /// <summary>Staff member who last changed the status; null when the person did it themselves.</summary>
    public Guid? StatusChangedBy { get; private set; }

    public DateTimeOffset? LastSignInAt { get; private set; }

    /// <summary>Only an active account may sign in or hold a session.</summary>
    public bool CanSignIn => Status == AccountStatus.Active;

    /// <summary>
    /// Someone tried to sign up with this account's address. Nothing changes; the account holder is told by
    /// email, and the person signing up sees the same answer as for a new address (no account enumeration).
    /// </summary>
    public void NoteSignUpAttempt(DateTimeOffset at) => Raise(new SignUpAttemptedForExistingAccount(Id, at));

    /// <summary>Asks for a (new) verification link to be emailed. Only pending accounts have one.</summary>
    public bool RequestVerificationEmail(DateTimeOffset at)
    {
        if (Status != AccountStatus.PendingVerification)
        {
            return false;
        }

        Raise(new VerificationEmailRequested(Id, at));
        return true;
    }

    /// <summary>Asks for a password-reset link to be emailed. Only active accounts can reset.</summary>
    public bool RequestPasswordReset(DateTimeOffset at)
    {
        if (Status != AccountStatus.Active)
        {
            return false;
        }

        Raise(new PasswordResetRequested(Id, at));
        return true;
    }

    /// <summary>Changes the name shown on the account.</summary>
    public Result Rename(string displayName)
    {
        var name = displayName?.Trim() ?? string.Empty;
        if (name.Length == 0 || name.Length > MaxDisplayNameLength)
        {
            return Result.Failure(UserErrors.InvalidDisplayName);
        }

        DisplayName = name;
        return Result.Success();
    }

    /// <summary>
    /// Asks for a confirmation link to be emailed to <paramref name="to"/>. Nothing changes until it is used,
    /// so a mistyped address never locks the person out.
    /// </summary>
    public Result RequestEmailChange(EmailAddress to, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(to);
        if (!CanSignIn)
        {
            return Result.Failure(UserErrors.InvalidTransition(Status, AccountStatus.Active));
        }

        if (to.Normalized == NormalizedEmail)
        {
            return Result.Failure(UserErrors.SameEmail);
        }

        Raise(new EmailChangeRequested(Id, to.Value, at));
        return Result.Success();
    }

    /// <summary>Switches to a confirmed new address (or back to the previous one when a change is undone).</summary>
    /// <param name="undo">The previous holder of the address reversed a change they did not make.</param>
    public Result ChangeEmail(EmailAddress to, DateTimeOffset at, bool undo = false)
    {
        ArgumentNullException.ThrowIfNull(to);
        if (!CanSignIn)
        {
            return Result.Failure(UserErrors.InvalidTransition(Status, AccountStatus.Active));
        }

        if (to.Normalized == NormalizedEmail)
        {
            return Result.Failure(UserErrors.SameEmail);
        }

        var previous = Email;
        Email = to.Value;
        NormalizedEmail = to.Normalized;
        EmailVerifiedAt = at;
        Raise(new EmailChanged(Id, previous, to.Value, undo, at));
        return Result.Success();
    }

    public void RecordSignIn(DateTimeOffset at)
    {
        if (!CanSignIn)
        {
            throw new InvalidOperationException("Only an active account can sign in.");
        }

        LastSignInAt = at;
    }

    public static Result<User> Create(string email, string displayName, DateTimeOffset at)
    {
        var address = EmailAddress.Create(email);
        if (address.IsFailure)
        {
            return address.Error;
        }

        var name = displayName?.Trim() ?? string.Empty;
        if (name.Length == 0 || name.Length > MaxDisplayNameLength)
        {
            return UserErrors.InvalidDisplayName;
        }

        var user = new User(address.Value, name);
        user.Raise(new UserCreated(user.Id, at));
        return user;
    }

    /// <summary>Confirms the email address and activates a pending account.</summary>
    public Result VerifyEmail(DateTimeOffset at)
    {
        if (Status != AccountStatus.PendingVerification)
        {
            return Result.Failure(UserErrors.NotPending);
        }

        EmailVerifiedAt = at;
        return ChangeStatus(AccountStatus.Active, reason: null, by: null, at);
    }

    public Result Suspend(string reason, Guid by, DateTimeOffset at)
    {
        if (Status != AccountStatus.Active)
        {
            return Result.Failure(UserErrors.InvalidTransition(Status, AccountStatus.Suspended));
        }

        return RequireReason(reason) is { } error
            ? Result.Failure(error)
            : ChangeStatus(AccountStatus.Suspended, reason.Trim(), by, at);
    }

    public Result Reactivate(Guid by, DateTimeOffset at) =>
        Status == AccountStatus.Suspended
            ? ChangeStatus(AccountStatus.Active, reason: null, by, at)
            : Result.Failure(UserErrors.InvalidTransition(Status, AccountStatus.Active));

    /// <param name="by">Staff member, or null when the person closes their own account.</param>
    public Result Deactivate(string reason, Guid? by, DateTimeOffset at)
    {
        if (Status == AccountStatus.Deactivated)
        {
            return Result.Failure(UserErrors.InvalidTransition(Status, AccountStatus.Deactivated));
        }

        return RequireReason(reason) is { } error
            ? Result.Failure(error)
            : ChangeStatus(AccountStatus.Deactivated, reason.Trim(), by, at);
    }

    /// <summary>The name shown wherever a deleted account is still mentioned.</summary>
    public const string ErasedName = "Deleted user";

    private const string ErasedDomain = "@deleted.invalid";

    /// <summary>An address made up for a deleted account: it must never be written to.</summary>
    public static bool IsErasedAddress(string email) => email?.EndsWith(ErasedDomain, StringComparison.OrdinalIgnoreCase) ?? false;

    /// <summary>
    /// Deletes the person from the account (P10.4). The row stays, as payments, classes and the audit trail point at it,
    /// but holds nothing about them, and it can never be used again.
    /// </summary>
    public void Erase(DateTimeOffset at)
    {
        Email = NormalizedEmail = $"deleted-{Id}{ErasedDomain}";
        (DisplayName, Status, StatusReason, StatusChangedAt, StatusChangedBy) = (ErasedName, AccountStatus.Deactivated, "Deleted at the person's request.", at, null);
        (EmailVerifiedAt, LastSignInAt) = (null, null);
    }

    private static Error? RequireReason(string? reason) =>
        string.IsNullOrWhiteSpace(reason) || reason.Trim().Length > MaxReasonLength ? UserErrors.ReasonRequired : null;

    private Result ChangeStatus(AccountStatus to, string? reason, Guid? by, DateTimeOffset at)
    {
        var from = Status;
        Status = to;
        StatusReason = reason;
        StatusChangedAt = at;
        StatusChangedBy = by;
        Raise(new UserStatusChanged(Id, from, to, by, at));
        return Result.Success();
    }
}

public sealed record UserCreated(Guid UserId, DateTimeOffset At) : DomainEvent(At);

public sealed record VerificationEmailRequested(Guid UserId, DateTimeOffset At) : DomainEvent(At);

public sealed record SignUpAttemptedForExistingAccount(Guid UserId, DateTimeOffset At) : DomainEvent(At);

public sealed record PasswordResetRequested(Guid UserId, DateTimeOffset At) : DomainEvent(At);

/// <summary>A confirmation link should go to <paramref name="NewEmail"/> (or, if it belongs to another account, a warning).</summary>
public sealed record EmailChangeRequested(Guid UserId, string NewEmail, DateTimeOffset At) : DomainEvent(At);

/// <summary>The account's address changed. Unless this was an undo, the previous address is told and offered a way back.</summary>
public sealed record EmailChanged(Guid UserId, string PreviousEmail, string NewEmail, bool Undone, DateTimeOffset At) : DomainEvent(At);

/// <summary>Leaving <see cref="AccountStatus.Active"/> must end every session (handled by the identity module).</summary>
public sealed record UserStatusChanged(Guid UserId, AccountStatus From, AccountStatus To, Guid? ChangedBy, DateTimeOffset At) : DomainEvent(At);

public static class UserErrors
{
    public static readonly Error InvalidEmail = new ValidationError(new Dictionary<string, string[]>
    {
        ["email"] = ["Enter a valid email address."],
    });

    public static readonly Error InvalidDisplayName = new ValidationError(new Dictionary<string, string[]>
    {
        ["displayName"] = [$"Enter a name of 1 to {User.MaxDisplayNameLength} characters."],
    });

    public static readonly Error SameEmail = new ValidationError(new Dictionary<string, string[]>
    {
        ["newEmail"] = ["This is already your email address."],
    });

    public static readonly Error ReasonRequired = new ValidationError(new Dictionary<string, string[]>
    {
        ["reason"] = [$"Give a reason of at most {User.MaxReasonLength} characters."],
    });

    public static readonly Error NotPending = Error.Conflict("identity.account_not_pending", "This account is already verified.");

    public static Error InvalidTransition(AccountStatus from, AccountStatus to) =>
        Error.Conflict("identity.invalid_status_change", $"An account that is {Describe(from)} cannot become {Describe(to)}.");

    private static string Describe(AccountStatus status) => status switch
    {
        AccountStatus.PendingVerification => "awaiting verification",
        AccountStatus.Active => "active",
        AccountStatus.Suspended => "suspended",
        AccountStatus.Deactivated => "deactivated",
        _ => status.ToString(),
    };
}
