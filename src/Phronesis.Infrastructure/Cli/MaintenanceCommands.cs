using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Phronesis.Infrastructure.Identity;
using Phronesis.Infrastructure.Persistence;
using Phronesis.Infrastructure.Persistence.Seeding;

namespace Phronesis.Infrastructure.Cli;

/// <summary>
/// One-off commands run from the API image instead of serving HTTP:
/// <c>migrate</c> (a separate deploy step; the app never migrates itself on start) and <c>seed</c>.
/// </summary>
public static partial class MaintenanceCommands
{
    public static readonly IReadOnlySet<string> Names = new HashSet<string>(StringComparer.Ordinal) { "migrate", "seed", "create-super-admin" };

    public static bool IsCommand(string[] args) => args is [var first, ..] && Names.Contains(first);

    public static async Task<int> RunAsync(IHost host, string[] args, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(args);

        await using var scope = host.Services.CreateAsyncScope();
        var logger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("Phronesis.Cli");

        switch (args[0])
        {
            case "migrate":
                var db = scope.ServiceProvider.GetRequiredService<PhronesisDbContext>();
                var pending = (await db.Database.GetPendingMigrationsAsync(cancellationToken)).ToList();
                LogPending(logger, pending.Count);
                await db.Database.MigrateAsync(cancellationToken);
                LogDone(logger, "migrate");
                return 0;

            case "seed":
                var count = await scope.ServiceProvider.GetRequiredService<SeedRunner>().RunAsync(cancellationToken);
                LogSeeded(logger, count);
                return 0;

            case "create-super-admin" when args.Length == 3:
                // Password from standard input only: never an argument (visible in `ps` and shell history).
                var password = await Console.In.ReadLineAsync(cancellationToken);
                return await scope.ServiceProvider.GetRequiredService<SuperAdminBootstrap>()
                    .RunAsync(args[1], args[2], password, cancellationToken);

            case "create-super-admin":
                LogUsage(logger);
                return 2;

            default:
                LogUnknown(logger, args[0]);
                return 2;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Applying {Count} pending migration(s)")]
    private static partial void LogPending(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "Command {Command} completed")]
    private static partial void LogDone(ILogger logger, string command);

    [LoggerMessage(Level = LogLevel.Information, Message = "Ran {Count} seeder(s)")]
    private static partial void LogSeeded(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Error, Message = "Usage: create-super-admin <email> \"<display name>\" (password on standard input)")]
    private static partial void LogUsage(ILogger logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "Unknown command {Command}")]
    private static partial void LogUnknown(ILogger logger, string command);
}
