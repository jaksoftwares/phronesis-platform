using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Phronesis.Application.Abstractions;
using Phronesis.Domain.Common;
using Phronesis.Infrastructure.Persistence;
using Phronesis.Infrastructure.Persistence.Interceptors;
using Phronesis.Infrastructure.Persistence.Outbox;

namespace Phronesis.Infrastructure.Jobs;

/// <summary>Maps stored event type names back to CLR types. Only types from registered assemblies are accepted.</summary>
public sealed class EventTypeRegistry
{
    private readonly Dictionary<string, Type> _types;

    public EventTypeRegistry(IEnumerable<Assembly> assemblies) =>
        _types = assemblies
            .SelectMany(a => a.GetTypes())
            .Where(t => t is { IsAbstract: false, IsInterface: false } && typeof(IDomainEvent).IsAssignableFrom(t))
            .ToDictionary(t => t.FullName!, StringComparer.Ordinal);

    public Type? Resolve(string name) => _types.GetValueOrDefault(name);
}

/// <summary>
/// Dispatches one batch of pending outbox messages. Rows are claimed with <c>FOR UPDATE SKIP LOCKED</c> so
/// several API instances can run the dispatcher safely. Each message's handlers run in their own DI scope.
/// Failures are retried with exponential backoff (capped at one hour) and the last error is kept on the row.
/// </summary>
internal sealed partial class OutboxProcessor(
    PhronesisDbContext db,
    IServiceScopeFactory scopes,
    EventTypeRegistry registry,
    IClock clock,
    ILogger<OutboxProcessor> logger)
{
    private static readonly MethodInfo InvokeMethod =
        typeof(OutboxProcessor).GetMethod(nameof(InvokeHandlers), BindingFlags.NonPublic | BindingFlags.Static)!;

    private static readonly ConcurrentDictionary<Type, Func<IServiceProvider, IDomainEvent, CancellationToken, Task>> Invokers = new();

    public async Task<int> DispatchBatchAsync(int batchSize, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var now = clock.UtcNow;

        var messages = await db.OutboxMessages
            .FromSql($"""
                SELECT * FROM outbox.messages
                WHERE processed_at IS NULL AND (next_attempt_at IS NULL OR next_attempt_at <= {now})
                ORDER BY occurred_at
                LIMIT {batchSize}
                FOR UPDATE SKIP LOCKED
                """)
            .ToListAsync(cancellationToken);

        foreach (var message in messages)
        {
            try
            {
                await DispatchAsync(message, cancellationToken);
                message.ProcessedAt = clock.UtcNow;
                message.LastError = null;
                message.NextAttemptAt = null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                message.Attempts++;
                message.LastError = Truncate($"{ex.GetType().Name}: {ex.Message}", 2000);
                message.NextAttemptAt = clock.UtcNow + Backoff(message.Attempts);
                LogFailed(logger, ex, message.Id, message.Type, message.Attempts);
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return messages.Count;
    }

    internal static TimeSpan Backoff(int attempts) =>
        TimeSpan.FromSeconds(Math.Min(3600, Math.Pow(2, Math.Min(attempts, 12))));

    private async Task DispatchAsync(OutboxMessage message, CancellationToken cancellationToken)
    {
        var type = registry.Resolve(message.Type)
            ?? throw new InvalidOperationException($"Unknown event type '{message.Type}'.");
        var domainEvent = (IDomainEvent)(JsonSerializer.Deserialize(message.Payload, type, OutboxInterceptor.Json)
            ?? throw new InvalidOperationException("Event payload deserialised to null."));

        var invoker = Invokers.GetOrAdd(type, t => InvokeMethod.MakeGenericMethod(t)
            .CreateDelegate<Func<IServiceProvider, IDomainEvent, CancellationToken, Task>>());

        await using var scope = scopes.CreateAsyncScope();
        await invoker(scope.ServiceProvider, domainEvent, cancellationToken);
    }

    private static async Task InvokeHandlers<TEvent>(IServiceProvider services, IDomainEvent domainEvent, CancellationToken cancellationToken)
        where TEvent : IDomainEvent
    {
        foreach (var handler in services.GetServices<IDomainEventHandler<TEvent>>())
        {
            await handler.Handle((TEvent)domainEvent, cancellationToken);
        }
    }

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];

    [LoggerMessage(Level = LogLevel.Warning, Message = "Outbox message {MessageId} ({Type}) failed on attempt {Attempts}")]
    private static partial void LogFailed(ILogger logger, Exception exception, Guid messageId, string type, int attempts);
}
