using Phronesis.Domain.Common;

namespace Phronesis.Domain.Identity;

/// <summary>Sign-in lockout rules (decisions: brute-force protection on top of per-IP rate limits).</summary>
public static class LockoutPolicy
{
    /// <summary>Consecutive wrong passwords that lock the account.</summary>
    public const int MaxFailedAttempts = 5;

    public static readonly TimeSpan Duration = TimeSpan.FromMinutes(15);
}

/// <summary>Length rules for new passwords. The breached-password check is added with password reset.</summary>
public static class PasswordRules
{
    public const int MinLength = 12;

    /// <summary>Upper bound so hashing cost cannot be abused; long passphrases still fit.</summary>
    public const int MaxLength = 128;

    public static Error? Check(string? password) =>
        password is null || password.Length < MinLength || password.Length > MaxLength
            ? new ValidationError(new Dictionary<string, string[]>
            {
                ["password"] = [$"Use {MinLength} to {MaxLength} characters. A short sentence you will remember works well."],
            })
            : null;
}

/// <summary>
/// A user's password, stored only as a salted slow hash, with its failed-attempt counter.
/// One per user; users invited by staff have none until they set one.
/// </summary>
public sealed class PasswordCredential : AggregateRoot
{
    private PasswordCredential()
    {
    }

    private PasswordCredential(Guid userId, string hash, DateTimeOffset at)
    {
        UserId = userId;
        Hash = hash;
        ChangedAt = at;
    }

    public Guid UserId { get; private set; }

    /// <summary>Self-describing hash (algorithm, iterations and salt included), never the password.</summary>
    public string Hash { get; private set; } = string.Empty;

    public DateTimeOffset ChangedAt { get; private set; }

    public int FailedAttempts { get; private set; }

    public DateTimeOffset? LockedUntil { get; private set; }

    public DateTimeOffset? LastUsedAt { get; private set; }

    public static PasswordCredential Create(Guid userId, string hash, DateTimeOffset at)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hash);
        if (userId == Guid.Empty)
        {
            throw new ArgumentException("A credential belongs to a user.", nameof(userId));
        }

        return new PasswordCredential(userId, hash, at);
    }

    public bool IsLocked(DateTimeOffset at) => LockedUntil is { } until && until > at;

    /// <summary>Counts a wrong password. Returns true when this attempt locked the account.</summary>
    public bool RecordFailure(DateTimeOffset at)
    {
        if (IsLocked(at))
        {
            return false;
        }

        FailedAttempts++;
        if (FailedAttempts < LockoutPolicy.MaxFailedAttempts)
        {
            return false;
        }

        FailedAttempts = 0;
        LockedUntil = at + LockoutPolicy.Duration;
        return true;
    }

    public void RecordSuccess(DateTimeOffset at)
    {
        FailedAttempts = 0;
        LockedUntil = null;
        LastUsedAt = at;
    }

    /// <summary>
    /// Sets a new password. Clears any lockout (the person proved control of the account by email or by
    /// the current password) and raises <see cref="PasswordChanged"/> so the holder is told by email.
    /// </summary>
    public void Replace(string hash, bool viaReset, DateTimeOffset at)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hash);
        Hash = hash;
        ChangedAt = at;
        FailedAttempts = 0;
        LockedUntil = null;
        Raise(new PasswordChanged(UserId, viaReset, at));
    }

    /// <summary>Stores a stronger hash of the same password (the hasher's parameters were raised).</summary>
    public void Rehash(string hash)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hash);
        Hash = hash;
    }
}

public sealed record PasswordChanged(Guid UserId, bool ViaReset, DateTimeOffset At) : DomainEvent(At);
