using Phronesis.Domain.Common;

namespace Phronesis.Domain.Identity;

public enum SessionEndReason
{
    SignedOut,

    /// <summary>A refresh token was used after it had been replaced: treated as theft (ADR 0007).</summary>
    TokenReuse,

    /// <summary>The account stopped being active (suspended, deactivated).</summary>
    AccountStatusChanged,

    PasswordChanged,

    /// <summary>The person ended it from their device list, or ended all other sessions.</summary>
    RevokedByUser,

    /// <summary>Staff suspended the account, removed a role or reset two-step verification.</summary>
    RevokedByStaff,

    /// <summary>The previous holder of the email address reversed a change they did not make.</summary>
    EmailChangeUndone,
}

/// <summary>Session lifetime rules.</summary>
public static class SessionPolicy
{
    /// <summary>A session ends this long after sign-in, however active it is.</summary>
    public static readonly TimeSpan AbsoluteLifetime = TimeSpan.FromDays(30);

    /// <summary>A session not refreshed for this long ends.</summary>
    public static readonly TimeSpan IdleLifetime = TimeSpan.FromDays(7);

    /// <summary>
    /// A just-replaced token presented again within this window is a race between two tabs refreshing at
    /// once, not theft: it is refused (the tab retries with the new cookie) but the session survives.
    /// </summary>
    public static readonly TimeSpan RotationGrace = TimeSpan.FromSeconds(30);

    public const int MaxUserAgentLength = 300;
}

/// <summary>
/// One signed-in device. The refresh token is stored only as a SHA-256 hash and replaced on every use;
/// replaced hashes are kept so that a stolen, already-used token is recognised and ends the session.
/// </summary>
public sealed class Session : AggregateRoot
{
    private readonly List<RetiredRefreshToken> _retiredTokens = [];

    private Session()
    {
    }

    private Session(Guid userId, string tokenHash, DateTimeOffset at, string? userAgent, string? ipAddress, bool mfaVerified)
    {
        UserId = userId;
        MfaVerified = mfaVerified;
        TokenHash = tokenHash;
        StartedAt = at;
        LastUsedAt = at;
        ExpiresAt = at + SessionPolicy.AbsoluteLifetime;
        UserAgent = Truncate(userAgent, SessionPolicy.MaxUserAgentLength);
        IpAddress = Truncate(ipAddress, 45);
    }

    public Guid UserId { get; private set; }

    /// <summary>
    /// Whether this sign-in passed two-step verification. Staff roles and permissions are only ever
    /// granted to sessions where it did.
    /// </summary>
    public bool MfaVerified { get; private set; }

    /// <summary>Hash of the refresh token currently valid for this session.</summary>
    public string TokenHash { get; private set; } = string.Empty;

    public DateTimeOffset StartedAt { get; private set; }

    public DateTimeOffset LastUsedAt { get; private set; }

    /// <summary>Absolute end of the session.</summary>
    public DateTimeOffset ExpiresAt { get; private set; }

    public DateTimeOffset? EndedAt { get; private set; }

    public SessionEndReason? EndReason { get; private set; }

    /// <summary>Browser description shown in the device list.</summary>
    public string? UserAgent { get; private set; }

    /// <summary>Address the session was last used from.</summary>
    public string? IpAddress { get; private set; }

    public IReadOnlyCollection<RetiredRefreshToken> RetiredTokens => _retiredTokens.AsReadOnly();

    /// <summary>When the refresh cookie should expire: the earlier of the idle and absolute limits.</summary>
    public DateTimeOffset RefreshExpiresAt => Min(LastUsedAt + SessionPolicy.IdleLifetime, ExpiresAt);

    public static Session Start(Guid userId, string tokenHash, DateTimeOffset at, string? userAgent, string? ipAddress, bool mfaVerified = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tokenHash);
        return new Session(userId, tokenHash, at, userAgent, ipAddress, mfaVerified);
    }

    /// <summary>The person set up two-step verification from this signed-in session.</summary>
    public void MarkMfaVerified() => MfaVerified = true;

    public bool IsActive(DateTimeOffset at) => EndedAt is null && at < RefreshExpiresAt;

    /// <summary>Replaces the refresh token. Only an active session can rotate.</summary>
    public void Rotate(string newTokenHash, DateTimeOffset at, string? ipAddress)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(newTokenHash);
        if (!IsActive(at))
        {
            throw new InvalidOperationException("An ended session cannot be refreshed.");
        }

        _retiredTokens.Add(new RetiredRefreshToken(TokenHash, at));
        TokenHash = newTokenHash;
        LastUsedAt = at;
        IpAddress = Truncate(ipAddress, 45) ?? IpAddress;
    }

    /// <summary>True when <paramref name="tokenHash"/> was replaced so recently that reuse is a refresh race.</summary>
    public bool WasRetiredWithinGrace(string tokenHash, DateTimeOffset at) =>
        _retiredTokens.Exists(t => t.TokenHash == tokenHash && at - t.RetiredAt <= SessionPolicy.RotationGrace);

    /// <summary>Ends the session. Returns false when it had already ended.</summary>
    public bool End(SessionEndReason reason, DateTimeOffset at)
    {
        if (EndedAt is not null)
        {
            return false;
        }

        EndedAt = at;
        EndReason = reason;
        Raise(new SessionEnded(Id, UserId, reason, at));
        return true;
    }

    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;

    private static string? Truncate(string? value, int max) =>
        string.IsNullOrEmpty(value) ? null : value.Length <= max ? value : value[..max];
}

/// <summary>A refresh token hash that has been replaced (owned by <see cref="Session"/>).</summary>
public sealed record RetiredRefreshToken(string TokenHash, DateTimeOffset RetiredAt);

public sealed record SessionEnded(Guid SessionId, Guid UserId, SessionEndReason Reason, DateTimeOffset At) : DomainEvent(At);
