using Hangfire;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Phronesis.Infrastructure.Jobs;
using Phronesis.Infrastructure.Persistence;
using Phronesis.Infrastructure.Storage;

namespace Phronesis.Infrastructure.Health;

public static class HealthTags
{
    /// <summary>Checks that must pass before the instance receives traffic (<c>/health/ready</c>).</summary>
    public const string Ready = "ready";
}

internal static class HealthSetup
{
    public static IServiceCollection AddReadinessChecks(this IServiceCollection services)
    {
        services.AddHealthChecks()
            .AddNpgSql(
                sp => sp.GetRequiredService<IOptions<DatabaseOptions>>().Value.ConnectionString,
                name: "postgresql", tags: [HealthTags.Ready], timeout: TimeSpan.FromSeconds(3))
            .AddCheck<StorageHealthCheck>("storage", tags: [HealthTags.Ready])
            .AddCheck<JobsHealthCheck>("jobs", tags: [HealthTags.Ready]);
        return services;
    }
}

/// <summary>The storage root exists and is writable.</summary>
internal sealed class StorageHealthCheck(IOptions<StorageOptions> options) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            var probeDir = Path.Combine(options.Value.RootPath, ".incoming");
            Directory.CreateDirectory(probeDir);
            var probe = Path.Combine(probeDir, $"health-{Guid.NewGuid():N}");
            await File.WriteAllBytesAsync(probe, [1], cancellationToken);
            File.Delete(probe);
            return HealthCheckResult.Healthy();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return HealthCheckResult.Unhealthy("Storage root is not writable.");
        }
    }
}

/// <summary>When jobs run in this process, a Hangfire server must be registered and heartbeating.</summary>
internal sealed class JobsHealthCheck(IOptions<JobsOptions> options, JobStorage storage) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        if (!options.Value.Enabled)
        {
            return Task.FromResult(HealthCheckResult.Healthy("Jobs are not run by this instance."));
        }

        var servers = storage.GetMonitoringApi().Servers();
        var alive = servers.Any(s => s.Heartbeat > DateTime.UtcNow.AddMinutes(-2));
        return Task.FromResult(alive ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy("No live Hangfire server."));
    }
}
