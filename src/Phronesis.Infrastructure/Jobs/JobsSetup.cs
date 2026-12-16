using Hangfire;
using Hangfire.Dashboard;
using Hangfire.PostgreSql;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Phronesis.Domain.Common;
using Phronesis.Infrastructure.Persistence;

namespace Phronesis.Infrastructure.Jobs;

public sealed class JobsOptions
{
    public const string Section = "Jobs";

    /// <summary>Run the Hangfire server and outbox dispatcher in this process. Off for one-off CLI commands and most tests.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>Hangfire workers. Kept small for the KVM 2 memory budget.</summary>
    public int WorkerCount { get; init; } = 2;

    public TimeSpan OutboxPollInterval { get; init; } = TimeSpan.FromSeconds(2);

    public int OutboxBatchSize { get; init; } = 50;
}

internal static class JobsSetup
{
    public const string DashboardPath = "/admin/jobs";

    public static IServiceCollection AddJobs(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<JobsOptions>().BindConfiguration(JobsOptions.Section);
        services.AddSingleton(new EventTypeRegistry([typeof(Entity).Assembly]));
        services.AddScoped<OutboxProcessor>();

        services.AddHangfire((sp, config) => config
            .SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
            .UseSimpleAssemblyNameTypeSerializer()
            .UseRecommendedSerializerSettings()
            .UsePostgreSqlStorage(
                o => o.UseNpgsqlConnection(sp.GetRequiredService<IOptions<DatabaseOptions>>().Value.ConnectionString),
                new PostgreSqlStorageOptions { SchemaName = Schemas.Jobs, PrepareSchemaIfNecessary = true }));

        if (configuration.GetValue($"{JobsOptions.Section}:{nameof(JobsOptions.Enabled)}", true))
        {
            services.AddHangfireServer((sp, o) =>
            {
                o.WorkerCount = sp.GetRequiredService<IOptions<JobsOptions>>().Value.WorkerCount;
                o.ServerName = $"phronesis-{Environment.MachineName}";
            });
            services.AddHostedService<OutboxDispatcher>();
            services.AddHostedService<Content.ScheduledPublisher>();
            services.AddHostedService<Commerce.OrderExpirer>();
            services.AddHostedService<Classes.ClassTimekeeper>();
            services.AddHostedService<Notifications.DigestSchedule>();
            services.AddHostedService<Notifications.AnnouncementSchedule>();
            services.AddHostedService<Support.SupportSchedule>();
            services.AddHostedService<Safeguarding.SafeguardingSchedule>();
            services.AddHostedService<Reporting.ReportExportSchedule>();
            services.AddHostedService<Administration.RetentionSchedule>();
            services.AddHostedService<Compliance.DataRequestSchedule>();
        }

        return services;
    }
}

/// <summary>Maps the Hangfire dashboard. The caller must attach a permission policy (admin.jobs).</summary>
public static class JobsDashboard
{
    public static IEndpointConventionBuilder MapJobsDashboard(this IEndpointRouteBuilder endpoints) =>
        endpoints.MapHangfireDashboard(JobsSetup.DashboardPath, new DashboardOptions
        {
            // Authorization is the endpoint policy; Hangfire's own local-requests-only filter is replaced.
            Authorization = [],
            DisplayStorageConnectionString = false,
            DashboardTitle = "Phronesis jobs",
        });
}

/// <summary>Polls the outbox every few seconds and drains it in batches.</summary>
internal sealed partial class OutboxDispatcher(
    IServiceScopeFactory scopes,
    IOptions<JobsOptions> options,
    ILogger<OutboxDispatcher> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await RunAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The host is stopping: a normal end, not a failure.
        }
    }

    private async Task RunAsync(CancellationToken stoppingToken)
    {
        var o = options.Value;
        using var timer = new PeriodicTimer(o.OutboxPollInterval);
        do
        {
            try
            {
                int dispatched;
                do
                {
                    await using var scope = scopes.CreateAsyncScope();
                    dispatched = await scope.ServiceProvider.GetRequiredService<OutboxProcessor>()
                        .DispatchBatchAsync(o.OutboxBatchSize, stoppingToken);
                }
                while (dispatched == o.OutboxBatchSize && !stoppingToken.IsCancellationRequested);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                LogLoopFailed(logger, ex);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Outbox dispatch loop failed; retrying on the next tick")]
    private static partial void LogLoopFailed(ILogger logger, Exception exception);
}
