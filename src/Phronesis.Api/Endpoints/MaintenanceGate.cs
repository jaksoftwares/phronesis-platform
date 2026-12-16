using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Phronesis.Api.Authorization;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Administration;
using Phronesis.Application.Authorization;
using Phronesis.Shared;

namespace Phronesis.Api.Endpoints;

/// <summary>Endpoint metadata: answers during maintenance too.</summary>
public sealed record OpenDuringMaintenance;

public static class MaintenanceGate
{
    /// <summary>
    /// Keeps an endpoint answering during maintenance: what the web app needs to say it is closed, and signing in, so
    /// the people running the maintenance can get to work.
    /// </summary>
    public static TBuilder StaysOpenDuringMaintenance<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new OpenDuringMaintenance());

    /// <summary>
    /// While maintenance mode is on, everyone without <c>admin.maintenance</c> gets a 503 with the message staff wrote.
    /// Runs after authentication, because it needs to know who is asking, and covers every endpoint unless it is marked
    /// <see cref="StaysOpenDuringMaintenance{TBuilder}"/>. Background work carries on.
    /// </summary>
    public static IApplicationBuilder UseMaintenanceGate(this IApplicationBuilder app) =>
        app.Use(async (ctx, next) =>
        {
            if (ctx.GetEndpoint() is not { } endpoint
                || endpoint.Metadata.GetMetadata<OpenDuringMaintenance>() is not null
                || (await ctx.RequestServices.GetRequiredService<IPlatformConfiguration>().CurrentAsync(ctx.RequestAborted)).Maintenance is not { Active: true } closed
                || ctx.User.HasClaim(ClaimNames.Permission, Permissions.Admin.Maintenance))
            {
                await next();
                return;
            }

            var now = ctx.RequestServices.GetRequiredService<IClock>().UtcNow;
            var wait = closed.ExpectedEnd is { } end && end > now ? (int)Math.Ceiling((end - now).TotalSeconds) : 300;
            ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            ctx.Response.Headers.RetryAfter = wait.ToString(CultureInfo.InvariantCulture);
            ctx.Response.Headers.CacheControl = "no-store";
            await ctx.RequestServices.GetRequiredService<IProblemDetailsService>().WriteAsync(new ProblemDetailsContext
            {
                HttpContext = ctx,
                ProblemDetails = new ProblemDetails
                {
                    Status = StatusCodes.Status503ServiceUnavailable,
                    Title = "Closed for maintenance",
                    Detail = closed.Message,
                    Extensions = { ["code"] = ErrorCodes.Maintenance, ["expectedEnd"] = closed.ExpectedEnd },
                },
            });
        });
}
