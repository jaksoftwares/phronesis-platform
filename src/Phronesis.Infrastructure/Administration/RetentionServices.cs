using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Administration;
using Phronesis.Infrastructure.Persistence;

namespace Phronesis.Infrastructure.Administration;

/// <summary>What each retention rule covers. Constants only; {0} is the cutoff.</summary>
internal static class RetentionTables
{
    internal sealed record Source(string Table, string Old);

    // A session also ends when it goes unused for 7 days or 30 days after sign-in (SessionPolicy); its replaced tokens go with it.
    private static readonly Dictionary<string, Source[]> Sources = new(StringComparer.Ordinal)
    {
        [RetentionRules.SecurityEvents.Key] = [new("identity.security_events", "occurred_at < {0}")],
        [RetentionRules.Notices.Key] = [new("comms.notifications", "created_at < {0}")],
        [RetentionRules.SignIns.Key] =
        [
            new("identity.sessions", "LEAST(ended_at, expires_at, last_used_at + interval '7 days') < {0}"),
            new("identity.verification_tokens", "LEAST(consumed_at, expires_at) < {0}"),
            new("identity.mfa_challenges", "LEAST(completed_at, expires_at) < {0}"),
        ],
        [RetentionRules.Messages.Key] = [new("outbox.messages", "processed_at < {0}")],
    };

    public static IReadOnlyList<Source> Of(RetentionRule rule) => Sources[rule.Key];
}

internal sealed class EfRetentionStore(PhronesisDbContext db) : IRetentionStore
{
    /// <summary>Small enough that nobody waits on the rows being removed.</summary>
    private const int Batch = 5000;

    public async Task<int> CountAsync(RetentionRule rule, DateTimeOffset cutoff, CancellationToken cancellationToken)
    {
        var total = 0;
        foreach (var source in RetentionTables.Of(rule))
        {
            var count = $"SELECT count(*)::int AS \"Value\" FROM {source.Table} WHERE {source.Old}";
            total += await db.Database.SqlQueryRaw<int>(count, cutoff).SingleAsync(cancellationToken);
        }

        return total;
    }

    /// <summary>Removes them a batch at a time, each on its own, so a run cut short keeps what it did.</summary>
    public async Task<int> RemoveAsync(RetentionRule rule, DateTimeOffset cutoff, CancellationToken cancellationToken)
    {
        var total = 0;
        foreach (var source in RetentionTables.Of(rule))
        {
            var delete = $"DELETE FROM {source.Table} WHERE id IN (SELECT id FROM {source.Table} WHERE {source.Old} LIMIT {Batch})";
            int removed;
            do
            {
                removed = await db.Database.ExecuteSqlRawAsync(delete, [cutoff], cancellationToken);
                total += removed;
            }
            while (removed == Batch);
        }

        return total;
    }

    public async Task<RetentionRun?> LastRunAsync(CancellationToken cancellationToken)
    {
        var last = await db.AuditEntries.AsNoTracking().Where(e => e.Action == RetentionRules.RunAction)
            .OrderByDescending(e => e.OccurredAt).Select(e => new { e.OccurredAt, e.After }).FirstOrDefaultAsync(cancellationToken);
        return last is null ? null : new RetentionRun(last.OccurredAt, JsonSerializer.Deserialize<Dictionary<string, int>>(last.After ?? "{}")!);
    }
}

/// <summary>The nightly clean-up. Each run leaves an audit entry with how many records went.</summary>
internal sealed class RetentionCleaner(IServiceScopeFactory scopes)
{
    /// <summary>Runs if it is on, was on when tonight's run was due, and hasn't run since. Null when there was nothing to do.</summary>
    public async Task<IReadOnlyDictionary<string, int>?> RunIfDueAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<PhronesisDbContext>();
        var now = services.GetRequiredService<IClock>().UtcNow;
        var due = RetentionRules.LastStart(now);

        // Read from the database, not the cache: turning it off must hold at once.
        var settings = await services.GetRequiredService<IPlatformConfigurationRepository>().SettingsAsync(cancellationToken);
        var store = services.GetRequiredService<EfRetentionStore>();
        if (settings.SingleOrDefault(s => s.Key == RetentionRules.Switch) is not { Value: 1, ChangedAt: { } since } || since > due
            || (await store.LastRunAsync(cancellationToken))?.At >= due)
        {
            return null;
        }

        var removed = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var rule in RetentionRules.All)
        {
            var days = settings.SingleOrDefault(s => s.Key == rule.Period.Key)?.Value is { } own && rule.Period.Allows(own) ? own : rule.Period.Default;
            removed[rule.Key] = await store.RemoveAsync(rule, now.AddDays(-days), cancellationToken);
        }

        services.GetRequiredService<IAuditTrail>().Record(RetentionRules.RunAction, after: removed);
        await db.SaveChangesAsync(cancellationToken);
        return removed;
    }
}

/// <summary>Looks every quarter of an hour whether the nightly clean-up is due. A run that failed is tried again then.</summary>
internal sealed partial class RetentionSchedule(RetentionCleaner cleaner, ILogger<RetentionSchedule> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var timer = new PeriodicTimer(Interval);
            do
            {
                try
                {
                    if (await cleaner.RunIfDueAsync(stoppingToken) is { } removed)
                    {
                        var count = removed.Values.Sum();
                        LogRan(count);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    LogFailed(ex);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The host is stopping. A run cut short is finished at the next start.
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The nightly clean-up removed {Count} old records")]
    private partial void LogRan(int count);

    [LoggerMessage(Level = LogLevel.Error, Message = "The nightly clean-up failed; trying again shortly")]
    private partial void LogFailed(Exception exception);
}
