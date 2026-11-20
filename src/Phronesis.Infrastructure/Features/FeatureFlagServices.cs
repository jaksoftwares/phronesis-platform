using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Phronesis.Application.Features;
using Phronesis.Domain.Admin;
using Phronesis.Infrastructure.Persistence;
using Phronesis.Infrastructure.Persistence.Seeding;
using FeatureCatalogue = Phronesis.Application.Features.Features;

namespace Phronesis.Infrastructure.Features;

internal sealed class EfFeatureFlagRepository(PhronesisDbContext db) : IFeatureFlagRepository
{
    public Task<FeatureFlag?> FindAsync(string key, CancellationToken cancellationToken) =>
        db.Set<FeatureFlag>().SingleOrDefaultAsync(f => f.Key == key, cancellationToken);

    public async Task<IReadOnlyList<FeatureFlag>> ListAsync(CancellationToken cancellationToken) =>
        await db.Set<FeatureFlag>().AsNoTracking().OrderBy(f => f.Key).ToListAsync(cancellationToken);
}

/// <summary>
/// Enabled-module set cached for 30 seconds (one small query, shared by every request).
/// Invalidated immediately on change; the TTL bounds staleness if several instances ever run.
/// </summary>
internal sealed class CachedFeatureFlags(IMemoryCache cache, IServiceScopeFactory scopes) : IFeatureFlags
{
    private const string CacheKey = "features:enabled";
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(30);

    public async Task<bool> IsEnabledAsync(string key, CancellationToken cancellationToken) =>
        (await EnabledAsync(cancellationToken)).Contains(key);

    public async Task<IReadOnlySet<string>> EnabledAsync(CancellationToken cancellationToken) =>
        (await cache.GetOrCreateAsync(CacheKey, async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = Ttl;
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<PhronesisDbContext>();
            var keys = await db.Set<FeatureFlag>().AsNoTracking().Where(f => f.Enabled).Select(f => f.Key).ToListAsync(cancellationToken);
            return (IReadOnlySet<string>)keys.ToHashSet(StringComparer.Ordinal);
        }))!;

    public void Invalidate() => cache.Remove(CacheKey);
}

/// <summary>Ensures every catalogued feature has a row (new ones start disabled). Never changes existing state.</summary>
internal sealed class FeatureFlagSeeder(PhronesisDbContext db) : ReferenceDataSeeder
{
    public override int Order => 100;

    public override async Task SeedAsync(CancellationToken cancellationToken)
    {
        var existing = await db.Set<FeatureFlag>().Select(f => f.Key).ToListAsync(cancellationToken);
        foreach (var feature in FeatureCatalogue.All.Where(f => !existing.Contains(f.Key)))
        {
            db.Add(FeatureFlag.Create(feature.Key));
        }

        await db.SaveChangesAsync(cancellationToken);
    }
}
