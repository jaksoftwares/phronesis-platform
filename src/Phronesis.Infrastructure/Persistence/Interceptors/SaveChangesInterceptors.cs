using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Phronesis.Application.Abstractions;
using Phronesis.Domain.Common;
using Phronesis.Infrastructure.Persistence.Outbox;

namespace Phronesis.Infrastructure.Persistence.Interceptors;

/// <summary>Sets <c>CreatedAt</c>/<c>UpdatedAt</c> from <see cref="IClock"/>; handlers never set them.</summary>
internal sealed class TimestampsInterceptor(IClock clock) : SaveChangesInterceptor
{
    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(eventData);
        if (eventData.Context is not null)
        {
            var now = clock.UtcNow;
            foreach (var entry in eventData.Context.ChangeTracker.Entries<IHasTimestamps>())
            {
                if (entry.State == EntityState.Added)
                {
                    entry.Property(nameof(IHasTimestamps.CreatedAt)).CurrentValue = now;
                    entry.Property(nameof(IHasTimestamps.UpdatedAt)).CurrentValue = now;
                }
                else if (entry.State == EntityState.Modified)
                {
                    entry.Property(nameof(IHasTimestamps.CreatedAt)).IsModified = false;
                    entry.Property(nameof(IHasTimestamps.UpdatedAt)).CurrentValue = now;
                }
            }
        }

        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result) =>
        throw new NotSupportedException("Use SaveChangesAsync.");
}

/// <summary>
/// Moves domain events raised by tracked aggregates into <c>outbox.messages</c> as part of the same save,
/// so an event exists if and only if its state change committed.
/// </summary>
internal sealed class OutboxInterceptor(IRequestContext request) : SaveChangesInterceptor
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(eventData);
        if (eventData.Context is { } context)
        {
            var aggregates = context.ChangeTracker.Entries<AggregateRoot>()
                .Select(e => e.Entity)
                .Where(a => a.DomainEvents.Count > 0)
                .ToList();

            var messages = aggregates.SelectMany(a => a.DomainEvents).Select(e => new OutboxMessage
            {
                Id = e.EventId,
                Type = e.GetType().FullName!,
                Payload = JsonSerializer.Serialize(e, e.GetType(), Json),
                OccurredAt = e.OccurredAt,
                CorrelationId = request.CorrelationId,
            }).ToList();

            aggregates.ForEach(a => a.ClearDomainEvents());
            context.Set<OutboxMessage>().AddRange(messages);
        }

        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result) =>
        throw new NotSupportedException("Use SaveChangesAsync.");
}
