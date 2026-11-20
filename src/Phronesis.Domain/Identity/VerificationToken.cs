using Phronesis.Domain.Common;

namespace Phronesis.Domain.Identity;

public enum TokenPurpose
{
    EmailVerification,
    PasswordReset,
}

/// <summary>Lifetimes and throttling for emailed links.</summary>
public static class VerificationPolicy
{
    public static readonly TimeSpan EmailVerificationLifetime = TimeSpan.FromHours(24);

    /// <summary>Short: a reset link grants control of the account.</summary>
    public static readonly TimeSpan PasswordResetLifetime = TimeSpan.FromHours(1);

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

    private VerificationToken(Guid userId, TokenPurpose purpose, string tokenHash, DateTimeOffset issuedAt, DateTimeOffset expiresAt)
    {
        UserId = userId;
        Purpose = purpose;
        TokenHash = tokenHash;
        IssuedAt = issuedAt;
        ExpiresAt = expiresAt;
    }

    public Guid UserId { get; private set; }

    public TokenPurpose Purpose { get; private set; }

    public string TokenHash { get; private set; } = string.Empty;

    public DateTimeOffset IssuedAt { get; private set; }

    public DateTimeOffset ExpiresAt { get; private set; }

    /// <summary>When it was used, or withdrawn because a newer one was issued.</summary>
    public DateTimeOffset? ConsumedAt { get; private set; }

    public static VerificationToken Issue(Guid userId, TokenPurpose purpose, string tokenHash, DateTimeOffset at, TimeSpan lifetime)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tokenHash);
        return new VerificationToken(userId, purpose, tokenHash, at, at + lifetime);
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
