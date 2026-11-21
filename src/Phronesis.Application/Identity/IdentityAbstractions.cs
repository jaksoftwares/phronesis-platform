using System.Security.Cryptography;
using System.Text;
using Phronesis.Domain.Identity;

namespace Phronesis.Application.Identity;

public enum PasswordCheck
{
    Failed,
    Succeeded,

    /// <summary>Correct, but hashed with weaker parameters than today's: store a fresh hash.</summary>
    SucceededNeedsRehash,
}

/// <summary>Slow, salted password hashing (PBKDF2 via ASP.NET Core Identity's hasher).</summary>
public interface IPasswordHasher
{
    string Hash(string password);

    PasswordCheck Verify(string hash, string password);

    /// <summary>Spends the same time as a real check, so "no such account" cannot be told apart by timing.</summary>
    void VerifyAgainstDummy(string password);
}

/// <summary>What a signed-in person may do, read fresh from the database at sign-in and refresh.</summary>
public sealed record AccessGrants(IReadOnlyList<string> Roles, IReadOnlyList<string> Permissions)
{
    public static readonly AccessGrants None = new([], []);
}

public interface IAccessGrantsReader
{
    /// <param name="includeStaffRoles">False for sessions that did not pass two-step verification: staff roles and their permissions are left out.</param>
    Task<AccessGrants> ForUserAsync(Guid userId, bool includeStaffRoles, CancellationToken cancellationToken);
}

public sealed record AccessToken(string Value, DateTimeOffset ExpiresAt);

/// <summary>Issues the short-lived access JWT (about 10 minutes) carrying the session ID, roles and permissions.</summary>
public interface IAccessTokenIssuer
{
    AccessToken Issue(Guid userId, Guid sessionId, AccessGrants grants);
}

public interface IIdentityRepository
{
    Task<User?> FindUserAsync(Guid id, CancellationToken cancellationToken);

    Task<User?> FindUserByEmailAsync(string normalizedEmail, CancellationToken cancellationToken);

    Task<PasswordCredential?> FindPasswordAsync(Guid userId, CancellationToken cancellationToken);

    Task<Session?> FindSessionAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The user's sessions that have not ended or run out (idle or absolute) at <paramref name="at"/>.</summary>
    Task<IReadOnlyList<Session>> ActiveSessionsForAsync(Guid userId, DateTimeOffset at, CancellationToken cancellationToken);

    Task<Session?> FindSessionByTokenAsync(string tokenHash, CancellationToken cancellationToken);

    /// <summary>The session that once used <paramref name="tokenHash"/> and has since replaced it.</summary>
    Task<Session?> FindSessionByRetiredTokenAsync(string tokenHash, CancellationToken cancellationToken);

    void Add(User user);

    void Add(PasswordCredential credential);

    void Add(Session session);

    void Add(SecurityEvent securityEvent);
}

/// <summary>Per-request check that the access token's session has not ended (sign-out, suspension, theft).</summary>
public interface ISessionStatusCache
{
    Task<bool> IsActiveAsync(Guid sessionId, CancellationToken cancellationToken);

    /// <summary>Drops the cached answer so an ended session stops working at once on this instance.</summary>
    void Forget(Guid sessionId);
}

public interface ISessionRevoker
{
    /// <summary>
    /// Ends every active session of the user (except <paramref name="keep"/>, the caller's own, when given)
    /// and records a security event. Returns how many ended.
    /// </summary>
    Task<int> EndAllAsync(Guid userId, SessionEndReason reason, CancellationToken cancellationToken, Guid? keep = null);
}

/// <summary>Refresh tokens: 256 random bits, given to the browser once; only their SHA-256 hash is stored.</summary>
public static class RefreshTokens
{
    public static string Generate() => Base64Url(RandomNumberGenerator.GetBytes(32));

    /// <summary>A fast hash is right here: the token is random and long, so it cannot be guessed offline.</summary>
    public static string Hash(string token)
    {
        ArgumentNullException.ThrowIfNull(token);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
