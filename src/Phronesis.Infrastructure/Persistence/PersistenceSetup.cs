using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Phronesis.Application.Abstractions;
using Phronesis.Infrastructure.Persistence.Auditing;
using Phronesis.Infrastructure.Persistence.Interceptors;
using Phronesis.Infrastructure.Persistence.Seeding;

namespace Phronesis.Infrastructure.Persistence;

public sealed class DatabaseOptions
{
    public const string Section = "Database";

    /// <summary>Npgsql connection string. Supplied by the environment; never committed.</summary>
    [Required]
    public string ConnectionString { get; init; } = string.Empty;

    /// <summary>Log SQL parameter values (Development only; never in Staging/Production).</summary>
    public bool LogSensitiveData { get; init; }
}

internal static class PersistenceSetup
{
    public const string MigrationsHistoryTable = "__ef_migrations_history";

    public static void Configure(DbContextOptionsBuilder options, string connectionString) =>
        options
            .UseNpgsql(connectionString, npgsql => npgsql
                .MigrationsHistoryTable(MigrationsHistoryTable, "public")
                .MigrationsAssembly(typeof(PhronesisDbContext).Assembly.FullName))
            .UseSnakeCaseNamingConvention();

    public static IServiceCollection AddPersistence(this IServiceCollection services)
    {
        services.AddOptions<DatabaseOptions>()
            .BindConfiguration(DatabaseOptions.Section)
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddScoped<TimestampsInterceptor>();
        services.AddScoped<OutboxInterceptor>();

        services.AddDbContext<PhronesisDbContext>((sp, options) =>
        {
            var db = sp.GetRequiredService<IOptions<DatabaseOptions>>().Value;
            Configure(options, db.ConnectionString);
            options.AddInterceptors(sp.GetRequiredService<TimestampsInterceptor>(), sp.GetRequiredService<OutboxInterceptor>());
            if (db.LogSensitiveData)
            {
                options.EnableSensitiveDataLogging();
            }
        });

        services.AddScoped<IUnitOfWork, EfUnitOfWork>();
        services.AddScoped<IAuditTrail, EfAuditTrail>();
        services.AddScoped<SeedRunner>();
        return services;
    }
}
