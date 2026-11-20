using Phronesis.Shared;

namespace Phronesis.Domain.Common;

/// <summary>How an error maps to HTTP. Handlers choose the kind; the API decides the status code.</summary>
public enum ErrorKind
{
    Failure,
    Validation,
    NotFound,
    Conflict,
    Unauthorized,
    Forbidden,
}

/// <summary>An expected business failure with a stable, machine-readable code.</summary>
public record Error(string Code, string Message, ErrorKind Kind)
{
    public static Error Failure(string code, string message) => new(code, message, ErrorKind.Failure);

    public static Error NotFound(string code, string message) => new(code, message, ErrorKind.NotFound);

    public static Error Conflict(string code, string message) => new(code, message, ErrorKind.Conflict);

    public static Error Forbidden(string code, string message) => new(code, message, ErrorKind.Forbidden);

    public static Error Unauthorized(string code, string message) => new(code, message, ErrorKind.Unauthorized);
}

/// <summary>Field-level validation failure. Keys are camelCase property paths.</summary>
public sealed record ValidationError(IReadOnlyDictionary<string, string[]> Errors)
    : Error(ErrorCodes.ValidationFailed, "One or more fields are invalid.", ErrorKind.Validation);
