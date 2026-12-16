using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Phronesis.Application.Administration;
using Phronesis.Application.Notifications;
using Phronesis.Domain.Admin;
using Phronesis.Domain.Notifications;
using Phronesis.Infrastructure.Persistence;

namespace Phronesis.Infrastructure.Administration;

internal sealed class SystemSettingConfiguration : IEntityTypeConfiguration<SystemSetting>
{
    public void Configure(EntityTypeBuilder<SystemSetting> builder)
    {
        builder.ToTable("system_settings", Schemas.Admin);
        builder.HasKey(s => s.Id);
        builder.Property(s => s.Key).HasMaxLength(SystemSetting.MaxKeyLength);
        builder.HasIndex(s => s.Key).IsUnique();
    }
}

internal sealed class OrganisationProfileConfiguration : IEntityTypeConfiguration<OrganisationProfile>
{
    public void Configure(EntityTypeBuilder<OrganisationProfile> builder)
    {
        builder.ToTable("organisation_profile", Schemas.Admin);
        builder.HasKey(o => o.Id);
        builder.Property(o => o.Name).HasMaxLength(OrganisationDetails.MaxNameLength);
        builder.Property(o => o.LegalName).HasMaxLength(OrganisationDetails.MaxLegalNameLength);
        builder.Property(o => o.KraPin).HasMaxLength(11);
        builder.Property(o => o.Email).HasMaxLength(OrganisationDetails.MaxEmailLength);
        builder.Property(o => o.Phone).HasMaxLength(20);
        builder.Property(o => o.Address).HasMaxLength(OrganisationDetails.MaxAddressLength);
        builder.Ignore(o => o.Details);
    }
}

internal sealed class MaintenanceModeConfiguration : IEntityTypeConfiguration<MaintenanceMode>
{
    public void Configure(EntityTypeBuilder<MaintenanceMode> builder)
    {
        builder.ToTable("maintenance_mode", Schemas.Admin);
        builder.HasKey(m => m.Id);
        builder.Property(m => m.Message).HasMaxLength(MaintenanceMode.MaxMessageLength);
    }
}

internal sealed class NoticeWordingConfiguration : IEntityTypeConfiguration<NoticeWording>
{
    public void Configure(EntityTypeBuilder<NoticeWording> builder)
    {
        builder.ToTable("notice_wordings", Schemas.Comms);
        builder.HasKey(w => w.Id);
        builder.Property(w => w.Code).HasMaxLength(NoticeWording.MaxCodeLength);
        builder.Property(w => w.Title).HasMaxLength(NoticeWording.MaxTitleLength);
        builder.Property(w => w.Message).HasMaxLength(NoticeWording.MaxMessageLength);
        builder.Property(w => w.Email).HasMaxLength(NoticeWording.MaxMessageLength);
        builder.Ignore(w => w.Words);
        builder.HasIndex(w => w.Code).IsUnique();
    }
}

/// <summary>Reads add nothing: a new row is tracked, and saved only by a command's unit of work.</summary>
internal sealed class EfPlatformConfigurationRepository(PhronesisDbContext db) : IPlatformConfigurationRepository
{
    public async Task<IReadOnlyList<SystemSetting>> SettingsAsync(CancellationToken cancellationToken) =>
        await db.Set<SystemSetting>().AsNoTracking().ToListAsync(cancellationToken);

    public async Task<SystemSetting> SettingAsync(string key, CancellationToken cancellationToken) =>
        await db.Set<SystemSetting>().SingleOrDefaultAsync(s => s.Key == key, cancellationToken) ?? db.Add(SystemSetting.Create(key)).Entity;

    public async Task<OrganisationProfile> OrganisationAsync(CancellationToken cancellationToken) =>
        await db.Set<OrganisationProfile>().SingleOrDefaultAsync(cancellationToken) ?? db.Add(OrganisationProfile.Create()).Entity;

    public async Task<MaintenanceMode> MaintenanceAsync(CancellationToken cancellationToken) =>
        await db.Set<MaintenanceMode>().SingleOrDefaultAsync(cancellationToken) ?? db.Add(MaintenanceMode.Create()).Entity;

    public async Task<IReadOnlyList<NoticeWording>> WordingsAsync(CancellationToken cancellationToken) =>
        await db.Set<NoticeWording>().AsNoTracking().ToListAsync(cancellationToken);

    public async Task<NoticeWording> WordingAsync(string code, CancellationToken cancellationToken) =>
        await db.Set<NoticeWording>().SingleOrDefaultAsync(w => w.Code == code, cancellationToken) ?? db.Add(NoticeWording.Create(code)).Entity;
}

/// <summary>
/// What staff configure, cached for 30 seconds (four tiny queries, shared by every request). Invalidated immediately on
/// change; the TTL bounds staleness if several instances ever run.
/// </summary>
internal sealed class CachedPlatformConfiguration(IMemoryCache cache, IServiceScopeFactory scopes) : IPlatformConfiguration
{
    private const string CacheKey = "platform:configuration";
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(30);

    public async Task<PlatformSnapshot> CurrentAsync(CancellationToken cancellationToken) =>
        (await cache.GetOrCreateAsync(CacheKey, async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = Ttl;
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<PhronesisDbContext>();
            var settings = await db.Set<SystemSetting>().AsNoTracking().Where(s => s.Value != null)
                .ToDictionaryAsync(s => s.Key, s => s.Value!.Value, StringComparer.Ordinal, cancellationToken);
            var organisation = await db.Set<OrganisationProfile>().AsNoTracking().SingleOrDefaultAsync(cancellationToken);
            var maintenance = await db.Set<MaintenanceMode>().AsNoTracking().SingleOrDefaultAsync(cancellationToken);
            var wordings = await db.Set<NoticeWording>().AsNoTracking().Where(w => w.Title != null)
                .ToDictionaryAsync(w => w.Code, w => w.Words!, StringComparer.Ordinal, cancellationToken);
            return new PlatformSnapshot(
                settings,
                organisation?.Details ?? OrganisationDetails.Default,
                maintenance is { Active: true } m ? new MaintenanceState(true, m.Message, m.ExpectedEnd) : MaintenanceState.Off,
                new NoticeWordings(wordings));
        }))!;

    public void Invalidate() => cache.Remove(CacheKey);
}
