using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Identity;
using Phronesis.Domain.Access;
using Phronesis.Domain.Identity;
using Phronesis.Infrastructure.Persistence;
using IdentityPasswordHasher = Microsoft.AspNetCore.Identity.PasswordHasher<Phronesis.Domain.Identity.User>;

namespace Phronesis.Infrastructure.Identity;

internal sealed class EfIdentityRepository(PhronesisDbContext db) : IIdentityRepository
{
    public Task<User?> FindUserAsync(Guid id, CancellationToken cancellationToken) =>
        db.Set<User>().SingleOrDefaultAsync(u => u.Id == id, cancellationToken);

    public Task<User?> FindUserByEmailAsync(string normalizedEmail, CancellationToken cancellationToken) =>
        db.Set<User>().SingleOrDefaultAsync(u => u.NormalizedEmail == normalizedEmail, cancellationToken);

    public Task<PasswordCredential?> FindPasswordAsync(Guid userId, CancellationToken cancellationToken) =>
        db.Set<PasswordCredential>().SingleOrDefaultAsync(c => c.UserId == userId, cancellationToken);

    public Task<Session?> FindSessionAsync(Guid id, CancellationToken cancellationToken) =>
        db.Set<Session>().SingleOrDefaultAsync(s => s.Id == id, cancellationToken);

    public async Task<IReadOnlyList<Session>> ActiveSessionsForAsync(Guid userId, DateTimeOffset at, CancellationToken cancellationToken) =>
        (await db.Set<Session>().Where(s => s.UserId == userId && s.EndedAt == null && s.ExpiresAt > at).ToListAsync(cancellationToken))
            .Where(s => s.IsActive(at))
            .ToList();

    public Task<Session?> FindSessionByTokenAsync(string tokenHash, CancellationToken cancellationToken) =>
        db.Set<Session>().SingleOrDefaultAsync(s => s.TokenHash == tokenHash, cancellationToken);

    public Task<Session?> FindSessionByRetiredTokenAsync(string tokenHash, CancellationToken cancellationToken) =>
        db.Set<Session>().SingleOrDefaultAsync(s => s.RetiredTokens.Any(t => t.TokenHash == tokenHash), cancellationToken);

    public void Add(User user) => db.Add(user);

    public void Add(PasswordCredential credential) => db.Add(credential);

    public void Add(Session session) => db.Add(session);

    public void Add(SecurityEvent securityEvent) => db.Add(securityEvent);
}

/// <summary>ASP.NET Core Identity's PBKDF2 hasher (HMAC-SHA512, per-password salt, versioned format).</summary>
internal sealed class AspNetPasswordHasher : Application.Identity.IPasswordHasher
{
    /// <summary>OWASP's minimum for PBKDF2-HMAC-SHA512 (the framework default is 100,000). Older hashes are upgraded at the next sign-in.</summary>
    internal const int Iterations = 210_000;

    private static readonly IdentityPasswordHasher Inner =
        new(Microsoft.Extensions.Options.Options.Create(new Microsoft.AspNetCore.Identity.PasswordHasherOptions { IterationCount = Iterations }));

    // Hashed once per process from random input; only ever compared against, to equalise timing.
    private static readonly Lazy<string> DummyHash = new(() => Inner.HashPassword(null!, Guid.NewGuid().ToString("N")));

    public string Hash(string password) => Inner.HashPassword(null!, password);

    public PasswordCheck Verify(string hash, string password) => Inner.VerifyHashedPassword(null!, hash, password) switch
    {
        PasswordVerificationResult.Success => PasswordCheck.Succeeded,
        PasswordVerificationResult.SuccessRehashNeeded => PasswordCheck.SucceededNeedsRehash,
        _ => PasswordCheck.Failed,
    };

    public void VerifyAgainstDummy(string password) => Inner.VerifyHashedPassword(null!, DummyHash.Value, password);
}

internal sealed class EfAccessGrantsReader(PhronesisDbContext db) : IAccessGrantsReader
{
    public async Task<AccessGrants> ForUserAsync(Guid userId, bool includeStaffRoles, CancellationToken cancellationToken)
    {
        var roles = await db.Set<RoleAssignment>().AsNoTracking()
            .Where(a => a.UserId == userId)
            .Join(db.Set<Role>(), a => a.RoleId, r => r.Id, (_, r) => r)
            .Where(r => includeStaffRoles || r.Kind == RoleKind.Member)
            .ToListAsync(cancellationToken);

        return new AccessGrants(
            roles.Select(r => r.Key).Order(StringComparer.Ordinal).ToList(),
            roles.SelectMany(r => r.Permissions).Select(p => p.PermissionCode).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList());
    }
}

/// <summary>
/// Caches "is this session still active?" for up to 30 seconds per session, so the check costs one small
/// query per session every half-minute rather than one per request. Ending a session on this instance
/// forgets the entry immediately; the TTL bounds staleness for anything else.
/// </summary>
internal sealed class CachedSessionStatus(IMemoryCache cache, IServiceScopeFactory scopes, IClock clock) : ISessionStatusCache
{
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(30);

    public async Task<bool> IsActiveAsync(Guid sessionId, CancellationToken cancellationToken) =>
        await cache.GetOrCreateAsync(Key(sessionId), async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = Ttl;
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<PhronesisDbContext>();
            var session = await db.Set<Session>().AsNoTracking()
                .Where(s => s.Id == sessionId)
                .Select(s => new { s.EndedAt, s.ExpiresAt, s.LastUsedAt })
                .SingleOrDefaultAsync(cancellationToken);
            var now = clock.UtcNow;
            return session is { EndedAt: null }
                && now < session.ExpiresAt
                && now < session.LastUsedAt + SessionPolicy.IdleLifetime;
        });

    public void Forget(Guid sessionId) => cache.Remove(Key(sessionId));

    private static string Key(Guid sessionId) => "session-active:" + sessionId.ToString("N");
}

internal sealed class EfSessionRevoker(PhronesisDbContext db, ISessionStatusCache cache, IRequestContext request, IClock clock) : ISessionRevoker
{
    public async Task<int> EndAllAsync(Guid userId, SessionEndReason reason, CancellationToken cancellationToken, Guid? keep = null)
    {
        var now = clock.UtcNow;
        var active = await db.Set<Session>().Where(s => s.UserId == userId && s.EndedAt == null && s.Id != keep).ToListAsync(cancellationToken);
        var ended = active.Where(s => s.End(reason, now)).ToList();
        if (ended.Count == 0)
        {
            return 0;
        }

        db.Add(SecurityEvent.Create(
            SecurityEventTypes.SessionsRevoked, userId, now, request.IpAddress, request.UserAgent, detail: reason.ToString()));
        await db.SaveChangesAsync(cancellationToken);
        ended.ForEach(s => cache.Forget(s.Id));
        return ended.Count;
    }
}
