using Phronesis.Domain.Common;

namespace Phronesis.Domain.Identity;

/// <summary>Two-step verification rules.</summary>
public static class MfaPolicy
{
    public const int RecoveryCodeCount = 10;

    /// <summary>A sign-in challenge (enter your code) lasts this long.</summary>
    public static readonly TimeSpan ChallengeLifetime = TimeSpan.FromMinutes(10);

    /// <summary>Wrong codes allowed on one challenge before it is withdrawn (each also counts towards lockout).</summary>
    public const int MaxChallengeAttempts = 5;
}

/// <summary>
/// A person's authenticator app (TOTP). The shared secret is stored encrypted, never in plain text.
/// It is pending until the person proves the app works by entering a code, and only then protects sign-in.
/// </summary>
public sealed class Authenticator : AggregateRoot
{
    private readonly List<RecoveryCode> _recoveryCodes = [];

    private Authenticator()
    {
    }

    private Authenticator(Guid userId, string protectedSecret, DateTimeOffset at)
    {
        UserId = userId;
        ProtectedSecret = protectedSecret;
        StartedAt = at;
    }

    public Guid UserId { get; private set; }

    /// <summary>The TOTP secret, encrypted with the platform's MFA key.</summary>
    public string ProtectedSecret { get; private set; } = string.Empty;

    public DateTimeOffset StartedAt { get; private set; }

    public DateTimeOffset? ConfirmedAt { get; private set; }

    public bool IsConfirmed => ConfirmedAt is not null;

    /// <summary>The 30-second time step of the last accepted code; a code is never accepted twice.</summary>
    public long? LastUsedStep { get; private set; }

    public IReadOnlyCollection<RecoveryCode> RecoveryCodes => _recoveryCodes.AsReadOnly();

    public int RecoveryCodesLeft => _recoveryCodes.Count(c => c.UsedAt is null);

    public static Authenticator Start(Guid userId, string protectedSecret, DateTimeOffset at)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(protectedSecret);
        return new Authenticator(userId, protectedSecret, at);
    }

    /// <summary>The person entered a correct code from the new app: two-step verification is now on.</summary>
    public void Confirm(long step, IEnumerable<string> recoveryCodeHashes, DateTimeOffset at)
    {
        if (IsConfirmed)
        {
            throw new InvalidOperationException("Already confirmed.");
        }

        ConfirmedAt = at;
        LastUsedStep = step;
        ReplaceRecoveryCodes(recoveryCodeHashes);
        Raise(new MfaEnabled(UserId, at));
    }

    /// <summary>Accepts a code's time step only if it is newer than the last one used (no replay).</summary>
    public bool TryUseStep(long step)
    {
        if (LastUsedStep is { } last && step <= last)
        {
            return false;
        }

        LastUsedStep = step;
        return true;
    }

    public bool TryUseRecoveryCode(string codeHash, DateTimeOffset at)
    {
        var code = _recoveryCodes.Find(c => c.UsedAt is null && c.CodeHash == codeHash);
        if (code is null)
        {
            return false;
        }

        code.MarkUsed(at);
        Raise(new RecoveryCodeUsed(UserId, RecoveryCodesLeft, at));
        return true;
    }

    /// <summary>Raised just before the authenticator is removed, so the holder is told.</summary>
    /// <summary>
    /// Staff clear the authenticator (lost phone, no recovery codes). The caller deletes it; the person
    /// sets two-step verification up again at their next sign-in (staff) or when they choose (members).
    /// </summary>
    public void ResetByStaff(Guid by, DateTimeOffset at) => Raise(new MfaResetByStaff(UserId, by, at));

    public void Disable(DateTimeOffset at)
    {
        if (!IsConfirmed)
        {
            throw new InvalidOperationException("Not enabled.");
        }

        Raise(new MfaDisabled(UserId, at));
    }

    public void ReplaceRecoveryCodes(IEnumerable<string> codeHashes)
    {
        ArgumentNullException.ThrowIfNull(codeHashes);
        _recoveryCodes.Clear();
        _recoveryCodes.AddRange(codeHashes.Select(h => new RecoveryCode(h)));
    }
}

/// <summary>One single-use recovery code, stored as a hash (owned by <see cref="Authenticator"/>).</summary>
public sealed class RecoveryCode
{
    private RecoveryCode()
    {
    }

    public RecoveryCode(string codeHash)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(codeHash);
        CodeHash = codeHash;
    }

    public string CodeHash { get; private set; } = string.Empty;

    public DateTimeOffset? UsedAt { get; private set; }

    internal void MarkUsed(DateTimeOffset at) => UsedAt = at;
}

public enum MfaChallengePurpose
{
    /// <summary>Enter a code from the authenticator app (or a recovery code).</summary>
    Verify,

    /// <summary>Staff without two-step verification must set it up before they get a session.</summary>
    Enrol,
}

/// <summary>
/// Issued when the password was right but a second step is still needed. Only its hash is stored; it
/// expires after ten minutes and is withdrawn after five wrong codes.
/// </summary>
public sealed class MfaChallenge : AggregateRoot
{
    private MfaChallenge()
    {
    }

    private MfaChallenge(Guid userId, MfaChallengePurpose purpose, string tokenHash, DateTimeOffset at)
    {
        UserId = userId;
        Purpose = purpose;
        TokenHash = tokenHash;
        ExpiresAt = at + MfaPolicy.ChallengeLifetime;
    }

    public Guid UserId { get; private set; }

    public MfaChallengePurpose Purpose { get; private set; }

    public string TokenHash { get; private set; } = string.Empty;

    public DateTimeOffset ExpiresAt { get; private set; }

    public int FailedAttempts { get; private set; }

    public DateTimeOffset? CompletedAt { get; private set; }

    public static MfaChallenge Issue(Guid userId, MfaChallengePurpose purpose, string tokenHash, DateTimeOffset at)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tokenHash);
        return new MfaChallenge(userId, purpose, tokenHash, at);
    }

    public bool IsUsable(DateTimeOffset at) =>
        CompletedAt is null && at < ExpiresAt && FailedAttempts < MfaPolicy.MaxChallengeAttempts;

    public void RecordFailure() => FailedAttempts++;

    public void Complete(DateTimeOffset at) => CompletedAt = at;
}

public sealed record MfaEnabled(Guid UserId, DateTimeOffset At) : DomainEvent(At);

public sealed record MfaDisabled(Guid UserId, DateTimeOffset At) : DomainEvent(At);

public sealed record MfaResetByStaff(Guid UserId, Guid ResetBy, DateTimeOffset At) : DomainEvent(At);

public sealed record RecoveryCodeUsed(Guid UserId, int CodesLeft, DateTimeOffset At) : DomainEvent(At);
