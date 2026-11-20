using System.Diagnostics;
using System.Reflection;
using FluentValidation;
using Microsoft.Extensions.Logging;
using Phronesis.Application.Abstractions;
using Phronesis.Domain.Common;

namespace Phronesis.Application.Behaviours;

// Pipeline (outermost first): logging → validation → transaction → audit → handler.
// Queries get logging → validation only.

internal static class Validation
{
    public static async Task<ValidationError?> Validate<T>(IEnumerable<IValidator<T>> validators, T request, CancellationToken ct)
    {
        var failures = new List<FluentValidation.Results.ValidationFailure>();
        foreach (var validator in validators)
        {
            var result = await validator.ValidateAsync(request, ct);
            failures.AddRange(result.Errors);
        }

        if (failures.Count == 0)
        {
            return null;
        }

        var errors = failures
            .GroupBy(f => ToCamelPath(f.PropertyName), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(f => f.ErrorMessage).Distinct(StringComparer.Ordinal).ToArray(), StringComparer.Ordinal);
        return new ValidationError(errors);
    }

    private static string ToCamelPath(string path) =>
        string.Join('.', path.Split('.').Select(part => part.Length == 0 ? part : char.ToLowerInvariant(part[0]) + part[1..]));
}

internal sealed class ValidationCommandDecorator<TCommand, TResponse>(
    ICommandHandler<TCommand, TResponse> inner,
    IEnumerable<IValidator<TCommand>> validators) : ICommandHandler<TCommand, TResponse>
    where TCommand : ICommand<TResponse>
{
    public async Task<Result<TResponse>> Handle(TCommand command, CancellationToken cancellationToken)
    {
        var error = await Validation.Validate(validators, command, cancellationToken);
        return error is null ? await inner.Handle(command, cancellationToken) : Result<TResponse>.Failure(error);
    }
}

internal sealed class ValidationQueryDecorator<TQuery, TResponse>(
    IQueryHandler<TQuery, TResponse> inner,
    IEnumerable<IValidator<TQuery>> validators) : IQueryHandler<TQuery, TResponse>
    where TQuery : IQuery<TResponse>
{
    public async Task<Result<TResponse>> Handle(TQuery query, CancellationToken cancellationToken)
    {
        var error = await Validation.Validate(validators, query, cancellationToken);
        return error is null ? await inner.Handle(query, cancellationToken) : Result<TResponse>.Failure(error);
    }
}

/// <summary>
/// Runs the command in one transaction. A failed <see cref="Result"/> rolls back,
/// so a handler can never half-apply a change.
/// </summary>
internal sealed class TransactionCommandDecorator<TCommand, TResponse>(
    ICommandHandler<TCommand, TResponse> inner,
    IUnitOfWork unitOfWork) : ICommandHandler<TCommand, TResponse>
    where TCommand : ICommand<TResponse>
{
    public Task<Result<TResponse>> Handle(TCommand command, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteInTransaction(ct => inner.Handle(command, ct), cancellationToken);
}

/// <summary>Writes an audit entry for successful <see cref="AuditedAttribute"/> commands.</summary>
internal sealed class AuditCommandDecorator<TCommand, TResponse>(
    ICommandHandler<TCommand, TResponse> inner,
    IAuditTrail auditTrail) : ICommandHandler<TCommand, TResponse>
    where TCommand : ICommand<TResponse>
{
    private static readonly AuditedAttribute? Audited = typeof(TCommand).GetCustomAttribute<AuditedAttribute>();

    public async Task<Result<TResponse>> Handle(TCommand command, CancellationToken cancellationToken)
    {
        var result = await inner.Handle(command, cancellationToken);
        if (Audited is not null && result.IsSuccess && !auditTrail.HasEntries)
        {
            // Handlers that know the target (and before/after) record richer entries themselves;
            // this guarantees every audited command leaves at least one entry.
            auditTrail.Record(Audited.Action);
        }

        return result;
    }
}

internal sealed partial class LoggingCommandDecorator<TCommand, TResponse>(
    ICommandHandler<TCommand, TResponse> inner,
    ILogger<TCommand> logger) : ICommandHandler<TCommand, TResponse>
    where TCommand : ICommand<TResponse>
{
    public async Task<Result<TResponse>> Handle(TCommand command, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        var result = await inner.Handle(command, cancellationToken);
        var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        if (result.IsSuccess)
        {
            LogSucceeded(logger, typeof(TCommand).Name, elapsed);
        }
        else
        {
            LogFailed(logger, typeof(TCommand).Name, result.Error.Code, elapsed);
        }

        return result;
    }

    // Request contents are never logged: commands can carry personal data.
    [LoggerMessage(Level = LogLevel.Information, Message = "Command {Command} succeeded in {ElapsedMs:0.0} ms")]
    private static partial void LogSucceeded(ILogger logger, string command, double elapsedMs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Command {Command} failed with {ErrorCode} in {ElapsedMs:0.0} ms")]
    private static partial void LogFailed(ILogger logger, string command, string errorCode, double elapsedMs);
}

internal sealed partial class LoggingQueryDecorator<TQuery, TResponse>(
    IQueryHandler<TQuery, TResponse> inner,
    ILogger<TQuery> logger) : IQueryHandler<TQuery, TResponse>
    where TQuery : IQuery<TResponse>
{
    public async Task<Result<TResponse>> Handle(TQuery query, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        var result = await inner.Handle(query, cancellationToken);
        if (logger.IsEnabled(LogLevel.Debug))
        {
            var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            LogCompleted(logger, typeof(TQuery).Name, result.IsSuccess ? "ok" : result.Error.Code, elapsed);
        }

        return result;
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Query {Query} completed ({Outcome}) in {ElapsedMs:0.0} ms")]
    private static partial void LogCompleted(ILogger logger, string query, string outcome, double elapsedMs);
}
