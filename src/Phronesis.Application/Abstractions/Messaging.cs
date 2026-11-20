using Phronesis.Domain.Common;

namespace Phronesis.Application.Abstractions;

/// <summary>A request that changes state. Runs inside a transaction.</summary>
public interface ICommand<TResponse>;

/// <summary>A request that only reads. Never opens a write transaction.</summary>
public interface IQuery<TResponse>;

public interface ICommandHandler<in TCommand, TResponse>
    where TCommand : ICommand<TResponse>
{
    Task<Result<TResponse>> Handle(TCommand command, CancellationToken cancellationToken);
}

public interface IQueryHandler<in TQuery, TResponse>
    where TQuery : IQuery<TResponse>
{
    Task<Result<TResponse>> Handle(TQuery query, CancellationToken cancellationToken);
}

/// <summary>
/// Marks a command whose execution must be recorded in the audit trail
/// (actor, action, target, redacted before/after, IP, correlation ID) in the same transaction.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class AuditedAttribute(string action) : Attribute
{
    /// <summary>Stable action code, e.g. <c>payments.confirm</c>.</summary>
    public string Action { get; } = action;
}
