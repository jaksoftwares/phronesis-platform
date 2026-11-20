using System.Collections.Frozen;
using System.Security.Claims;
using Phronesis.Api.Authorization;
using Phronesis.Application.Abstractions;

namespace Phronesis.Api.Http;

/// <summary>
/// Reads the caller from the validated token. Inbound claim mapping is disabled, so claim names are
/// exactly as issued: <c>sub</c>, <c>role</c>, <c>perm</c>. This is the single place claims are read.
/// </summary>
internal sealed class HttpCurrentUser(IHttpContextAccessor accessor) : ICurrentUser
{
    private ClaimsPrincipal? Principal => accessor.HttpContext?.User;

    public bool IsAuthenticated => Principal?.Identity?.IsAuthenticated == true;

    public Guid? UserId =>
        IsAuthenticated && Guid.TryParse(Principal!.FindFirstValue(ClaimNames.Subject), out var id) ? id : null;

    public Guid? SessionId =>
        IsAuthenticated && Guid.TryParse(Principal!.FindFirstValue(ClaimNames.Session), out var id) ? id : null;

    public IReadOnlySet<string> Roles => ValuesOf(ClaimNames.Role);

    public IReadOnlySet<string> Permissions => ValuesOf(ClaimNames.Permission);

    public bool HasPermission(string permission) =>
        IsAuthenticated && Principal!.HasClaim(ClaimNames.Permission, permission);

    private FrozenSet<string> ValuesOf(string claimType) =>
        IsAuthenticated
            ? Principal!.FindAll(claimType).Select(c => c.Value).ToFrozenSet(StringComparer.Ordinal)
            : FrozenSet<string>.Empty;
}

internal sealed class HttpRequestContext(IHttpContextAccessor accessor) : IRequestContext
{
    public string CorrelationId => accessor.HttpContext?.TraceIdentifier ?? "none";

    public string? IpAddress => accessor.HttpContext?.Connection.RemoteIpAddress?.ToString();

    public string? UserAgent => accessor.HttpContext?.Request.Headers.UserAgent.ToString() is { Length: > 0 } ua ? ua : null;
}
