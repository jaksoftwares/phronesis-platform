using Microsoft.AspNetCore.Mvc;
using Phronesis.Application.Features;
using Phronesis.Shared;

namespace Phronesis.Api.Endpoints;

/// <summary>Endpoint metadata: the route belongs to a releasable module.</summary>
public sealed record RequiresFeature(string Key);

public static class FeatureGate
{
    /// <summary>
    /// Hides every endpoint in the group while <paramref name="feature"/> is disabled: callers get the same
    /// 404 as for a route that does not exist, before authentication runs, so nothing reveals the module.
    /// </summary>
    public static TBuilder RequireFeature<TBuilder>(this TBuilder builder, Feature feature)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(feature);
        return builder.WithMetadata(new RequiresFeature(feature.Key));
    }

    public static IApplicationBuilder UseFeatureGate(this IApplicationBuilder app) =>
        app.Use(async (ctx, next) =>
        {
            var gate = ctx.GetEndpoint()?.Metadata.GetMetadata<RequiresFeature>();
            if (gate is not null
                && !await ctx.RequestServices.GetRequiredService<IFeatureFlags>().IsEnabledAsync(gate.Key, ctx.RequestAborted))
            {
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                await ctx.RequestServices.GetRequiredService<IProblemDetailsService>().WriteAsync(new ProblemDetailsContext
                {
                    HttpContext = ctx,
                    ProblemDetails = new ProblemDetails
                    {
                        Status = StatusCodes.Status404NotFound,
                        Title = "Not Found",
                        Extensions = { ["code"] = ErrorCodes.NotFound },
                    },
                });
                return;
            }

            await next();
        });
}
