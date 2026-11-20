using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Access;
using Phronesis.Application.Features;
using Phronesis.Infrastructure.Access;
using Phronesis.Infrastructure.Features;
using Phronesis.Infrastructure.Persistence.Seeding;
using Phronesis.Infrastructure.Email;
using Phronesis.Infrastructure.Health;
using Phronesis.Infrastructure.Jobs;
using Phronesis.Infrastructure.Persistence;
using Phronesis.Infrastructure.Storage;
using Phronesis.Infrastructure.Time;

namespace Phronesis.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IClock, SystemClock>();

        services.AddPersistence();
        services.AddJobs(configuration);
        services.AddEmail();

        services.AddOptions<StorageOptions>()
            .BindConfiguration(StorageOptions.Section)
            .ValidateDataAnnotations()
            .ValidateOnStart();
        services.AddSingleton<IFileStorage, LocalDiskFileStorage>();

        services.AddMemoryCache();
        services.AddScoped<IFeatureFlagRepository, EfFeatureFlagRepository>();
        services.AddSingleton<IFeatureFlags, CachedFeatureFlags>();
        services.AddScoped<ISeeder, FeatureFlagSeeder>();

        services.AddScoped<IRoleReadRepository, EfRoleReadRepository>();
        services.AddScoped<ISeeder, AccessCatalogueSeeder>();

        services.AddReadinessChecks();
        return services;
    }
}
