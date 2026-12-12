using Microsoft.AspNetCore.Mvc;
using Phronesis.Application.Features;
using Phronesis.Shared;

namespace Phronesis.Api.Endpoints;

/// <summary>Endpoint metadata: the route belongs to a releasable module, or (with several keys) is shared by modules and open while any is.</summary>
public sealed record RequiresFeature(params string[] Keys);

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

    /// <summary>
    /// Like <see cref="RequireFeature{TBuilder}"/> for routes several modules share (an invoice and its payment serve
    /// plans and the exam papers store alike): open while any of <paramref name="features"/> is released.
    /// </summary>
    public static TBuilder RequireAnyFeature<TBuilder>(this TBuilder builder, params Feature[] features)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentOutOfRangeException.ThrowIfZero(features.Length);
        return builder.WithMetadata(new RequiresFeature([.. features.Select(f => f.Key)]));
    }

    private static async Task<bool> AnyEnabledAsync(IFeatureFlags flags, RequiresFeature gate, CancellationToken cancellationToken)
    {
        foreach (var key in gate.Keys)
        {
            if (await flags.IsEnabledAsync(key, cancellationToken))
            {
                return true;
            }
        }

        return false;
    }

    public static IApplicationBuilder UseFeatureGate(this IApplicationBuilder app) =>
        app.Use(async (ctx, next) =>
        {
            var gate = ctx.GetEndpoint()?.Metadata.GetMetadata<RequiresFeature>();
            if (gate is not null
                && !await AnyEnabledAsync(ctx.RequestServices.GetRequiredService<IFeatureFlags>(), gate, ctx.RequestAborted))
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
