using Phronesis.Domain.Common;

namespace Phronesis.Application.Abstractions;

/// <summary>The only source of "now" in application code, so time is testable.</summary>
public interface IClock
{
    DateTimeOffset UtcNow { get; }
}

/// <summary>
/// Who is calling. The only way application code learns the caller's identity
/// (never read claims directly). Unauthenticated callers have <see cref="UserId"/> = null.
/// </summary>
public interface ICurrentUser
{
    Guid? UserId { get; }

    /// <summary>The session behind the caller's access token (null when unauthenticated).</summary>
    Guid? SessionId { get; }

    bool IsAuthenticated { get; }

    IReadOnlySet<string> Roles { get; }

    IReadOnlySet<string> Permissions { get; }

    bool HasPermission(string permission);

    /// <summary>The user ID, or throws if unauthenticated. Use only behind an authenticated policy.</summary>
    Guid RequiredUserId => UserId ?? throw new InvalidOperationException("No authenticated user in this context.");
}

/// <summary>
/// Commits the work of one command atomically (EF changes + outbox + audit).
/// A failed result rolls everything back.
/// </summary>
public interface IUnitOfWork
{
    Task<Result<T>> ExecuteInTransaction<T>(Func<CancellationToken, Task<Result<T>>> work, CancellationToken cancellationToken);

    /// <summary>
    /// Writes pending changes inside the current transaction without committing, so a handler can read
    /// back what it just changed. A failed result still rolls everything back.
    /// </summary>
    Task FlushAsync(CancellationToken cancellationToken);
}

/// <summary>Records an audit entry for the current command. Written in the command's transaction.</summary>
public interface IAuditTrail
{
    /// <summary>True once anything has been recorded in the current scope.</summary>
    bool HasEntries { get; }

    void Record(string action, string? targetType = null, string? targetId = null, object? before = null, object? after = null);
}

/// <summary>Information about the current request for logging and audit (never personal data beyond IP).</summary>
public interface IRequestContext
{
    string CorrelationId { get; }

    string? IpAddress { get; }

    /// <summary>The caller's browser description (User-Agent), for the device list and security events.</summary>
    string? UserAgent { get; }
}
