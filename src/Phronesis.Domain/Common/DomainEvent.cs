namespace Phronesis.Domain.Common;

/// <summary>
/// Something that happened in the domain. Events are written to the outbox in the same transaction
/// as the state change and dispatched after commit, so side effects (emails, projections) run exactly once.
/// Keep events small and serialisable: IDs and the facts needed by handlers, never whole aggregates.
/// </summary>
public interface IDomainEvent
{
    Guid EventId { get; }

    DateTimeOffset OccurredAt { get; }
}

public abstract record DomainEvent(DateTimeOffset OccurredAt) : IDomainEvent
{
    public Guid EventId { get; init; } = Guid.CreateVersion7();
}
