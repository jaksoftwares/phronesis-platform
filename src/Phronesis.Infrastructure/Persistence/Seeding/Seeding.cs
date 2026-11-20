using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Phronesis.Infrastructure.Persistence.Seeding;

/// <summary>
/// An idempotent data seeder. Running it twice must leave the database unchanged the second time.
/// Seeders never contain passwords or personal data: the first Super Admin is created by a one-time CLI command.
/// </summary>
public interface ISeeder
{
    /// <summary>Lower runs first (e.g. roles before role permissions).</summary>
    int Order { get; }

    bool AppliesTo(IHostEnvironment environment);

    Task SeedAsync(CancellationToken cancellationToken);
}

/// <summary>Reference data needed in every environment (roles, permissions, plans, CBC taxonomy).</summary>
public abstract class ReferenceDataSeeder : ISeeder
{
    public abstract int Order { get; }

    public bool AppliesTo(IHostEnvironment environment) => true;

    public abstract Task SeedAsync(CancellationToken cancellationToken);
}

/// <summary>Demonstration data for local and staging only. Refuses to run in Production.</summary>
public abstract class DemoDataSeeder : ISeeder
{
    public abstract int Order { get; }

    public bool AppliesTo(IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        return environment.IsDevelopment() || environment.IsStaging();
    }

    public abstract Task SeedAsync(CancellationToken cancellationToken);
}

internal sealed partial class SeedRunner(IEnumerable<ISeeder> seeders, IHostEnvironment environment, ILogger<SeedRunner> logger)
{
    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        var applicable = seeders.Where(s => s.AppliesTo(environment)).OrderBy(s => s.Order).ToList();
        foreach (var seeder in applicable)
        {
            LogRunning(logger, seeder.GetType().Name, environment.EnvironmentName);
            await seeder.SeedAsync(cancellationToken);
        }

        return applicable.Count;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Running seeder {Seeder} for {Environment}")]
    private static partial void LogRunning(ILogger logger, string seeder, string environment);
}
