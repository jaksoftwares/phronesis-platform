using Phronesis.Domain.Common;

namespace Phronesis.Domain.Identity;

public enum TokenPurpose
{
    EmailVerification,
    PasswordReset,

    /// <summary>Sent to a new address to confirm a change of email. Carries the new address.</summary>
    EmailChange,

    /// <summary>Sent to the previous address after a change, to reverse it. Carries the previous address.</summary>
    EmailChangeUndo,
}

/// <summary>Lifetimes and throttling for emailed links.</summary>
public static class VerificationPolicy
{
    public static readonly TimeSpan EmailVerificationLifetime = TimeSpan.FromHours(24);

    /// <summary>Short: a reset link grants control of the account.</summary>
    public static readonly TimeSpan PasswordResetLifetime = TimeSpan.FromHours(1);

    /// <summary>The person asked for the change while signed in and gave their password.</summary>
    public static readonly TimeSpan EmailChangeLifetime = TimeSpan.FromHours(24);

    /// <summary>Long enough to notice an unexpected email after a few days away.</summary>
    public static readonly TimeSpan EmailChangeUndoLifetime = TimeSpan.FromDays(7);

    /// <summary>A new link of the same kind is not sent if one went out this recently (stops inbox flooding).</summary>
    public static readonly TimeSpan ResendInterval = TimeSpan.FromMinutes(1);
}

/// <summary>
/// A single-use token emailed to a person (ADR 0007): only its SHA-256 hash is stored, it expires,
/// and issuing a new one for the same purpose withdraws the old ones.
/// </summary>
public sealed class VerificationToken : AggregateRoot
{
    private VerificationToken()
    {
    }

    private VerificationToken(Guid userId, TokenPurpose purpose, string tokenHash, DateTimeOffset issuedAt, DateTimeOffset expiresAt, string? email)
    {
        UserId = userId;
        Email = email;
        Purpose = purpose;
        TokenHash = tokenHash;
        IssuedAt = issuedAt;
        ExpiresAt = expiresAt;
    }

    public Guid UserId { get; private set; }

    public TokenPurpose Purpose { get; private set; }

    public string TokenHash { get; private set; } = string.Empty;

    /// <summary>The address an email-change link is about (the new one, or the previous one for an undo).</summary>
    public string? Email { get; private set; }

    public DateTimeOffset IssuedAt { get; private set; }

    public DateTimeOffset ExpiresAt { get; private set; }

    /// <summary>When it was used, or withdrawn because a newer one was issued.</summary>
    public DateTimeOffset? ConsumedAt { get; private set; }

    public static VerificationToken Issue(Guid userId, TokenPurpose purpose, string tokenHash, DateTimeOffset at, TimeSpan lifetime, string? email = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tokenHash);
        if ((purpose is TokenPurpose.EmailChange or TokenPurpose.EmailChangeUndo) != (email is not null))
        {
            throw new ArgumentException("Email-change links, and only they, carry an address.", nameof(email));
        }

        return new VerificationToken(userId, purpose, tokenHash, at, at + lifetime, email);
    }

    public bool IsUsable(DateTimeOffset at) => ConsumedAt is null && at < ExpiresAt;

    /// <summary>Marks the token used (or withdrawn). Returns false when it could no longer be used.</summary>
    public bool Consume(DateTimeOffset at)
    {
        if (!IsUsable(at))
        {
            return false;
        }

        ConsumedAt = at;
        return true;
    }
}
