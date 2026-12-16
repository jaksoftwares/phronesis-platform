namespace Phronesis.Shared;

/// <summary>
/// Cross-cutting error codes returned in the <c>code</c> field of ProblemDetails.
/// Module-specific codes follow the same <c>module.reason</c> pattern and live with their module.
/// Codes are a public contract: never rename one once it has shipped.
/// </summary>
public static class ErrorCodes
{
    public const string ValidationFailed = "common.validation_failed";
    public const string NotFound = "common.not_found";
    public const string Conflict = "common.conflict";
    public const string ConcurrencyConflict = "common.concurrency_conflict";
    public const string RateLimited = "common.rate_limited";
    public const string BadRequest = "common.bad_request";

    public const string Unauthenticated = "auth.unauthenticated";
    public const string Forbidden = "auth.forbidden";

    public const string Unexpected = "server.unexpected";

    /// <summary>503 while staff have closed the platform for maintenance.</summary>
    public const string Maintenance = "platform.maintenance";
}
