using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Phronesis.Api.Authorization;
using Phronesis.Api.Endpoints;
using Phronesis.Api.Errors;
using Phronesis.Api.Security;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Domain.Common;

namespace Phronesis.Api.Tests.Infrastructure;

/// <summary>Endpoints that exist only in tests, to drive the error and authorization pipeline.</summary>
internal sealed class TestEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        var g = api.MapGroup("/_test");

        g.MapGet("/me", (ICurrentUser user) => Result.Success(user.RequiredUserId).ToOk())
            .RequireAuthorization(Policies.Authenticated);

        g.MapGet("/jobs", () => TypedResults.Ok("ok")).RequirePermission(Permissions.Admin.Jobs);

        g.MapGet("/unknown-permission", () => TypedResults.Ok()).RequirePermission("does.not_exist");

        g.MapGet("/boom", string () => throw new InvalidOperationException("secret internal detail"))
            .AllowAnonymous();

        g.MapGet("/invalid", () => Result.Failure<int>(new ValidationError(
                new Dictionary<string, string[]> { ["email"] = ["Email is required."] })).ToOk())
            .AllowAnonymous();

        g.MapGet("/conflict", () => Result.Failure<int>(Error.Conflict("samples.taken", "Already taken.")).ToOk())
            .AllowAnonymous();

        g.MapGet("/page", () => Result.Success(new PagedResult<string>(["a", "b"], 1, 2, 5)).ToPage())
            .AllowAnonymous();

        g.MapGet("/no-policy", () => TypedResults.Ok());

        g.MapPost("/login-like", () => TypedResults.NoContent()).AllowAnonymous().RequireRateLimiting(RateLimits.Auth);
    }
}
