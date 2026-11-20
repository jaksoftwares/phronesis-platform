using System.Diagnostics.CodeAnalysis;

namespace Phronesis.Domain.Common;

/// <summary>
/// Outcome of an operation that can fail for an expected reason.
/// Exceptions are reserved for bugs and infrastructure failures.
/// </summary>
public class Result
{
    protected Result(Error? error) => Error = error;

    public Error? Error { get; }

    [MemberNotNullWhen(false, nameof(Error))]
    public bool IsSuccess => Error is null;

    [MemberNotNullWhen(true, nameof(Error))]
    public bool IsFailure => Error is not null;

    public static Result Success() => new(null);

    public static Result Failure(Error error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return new(error);
    }

    public static Result<T> Success<T>(T value) => Result<T>.Success(value);

#pragma warning disable CA1000 // Static factory on generic type is the intended API.
    public static Result<T> Failure<T>(Error error) => Result<T>.Failure(error);
#pragma warning restore CA1000
}

public sealed class Result<T> : Result
{
    private readonly T? _value;

    private Result(T? value, Error? error)
        : base(error) => _value = value;

    /// <summary>The value. Throws when the result is a failure, which is always a programming error.</summary>
    public T Value => IsSuccess
        ? _value!
        : throw new InvalidOperationException($"Cannot read the value of a failed result ({Error.Code}).");

#pragma warning disable CA1000 // Static factory on generic type is the intended API.
    public static Result<T> Success(T value) => new(value, null);

    public new static Result<T> Failure(Error error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return new(default, error);
    }
#pragma warning restore CA1000

#pragma warning disable CA2225 // Implicit conversions are the ergonomic API; named alternatives exist (Success/Failure).
    public static implicit operator Result<T>(T value) => Success(value);

    public static implicit operator Result<T>(Error error) => Failure(error);
#pragma warning restore CA2225
}

/// <summary>Response type for commands that return nothing.</summary>
public readonly record struct Unit
{
    public static readonly Unit Value;
}
