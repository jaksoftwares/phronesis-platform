using Phronesis.Domain.Common;

namespace Phronesis.Application.Abstractions;

/// <summary>
/// Reacts to a committed domain event (send an email, update a projection, notify finance…).
/// Dispatched from the outbox <b>at least once</b>: handlers must be idempotent, keyed on
/// <see cref="IDomainEvent.EventId"/> where a repeat would be visible to people.
/// </summary>
#pragma warning disable CA1711 // "EventHandler" here means a domain-event handler, not a .NET event delegate.
public interface IDomainEventHandler<in TEvent>
#pragma warning restore CA1711
    where TEvent : IDomainEvent
{
    Task Handle(TEvent domainEvent, CancellationToken cancellationToken);
}
