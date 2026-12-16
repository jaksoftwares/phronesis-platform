using Phronesis.Api.Authorization;
using Phronesis.Api.Errors;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Features;

namespace Phronesis.Api.Endpoints.Platform;

public sealed record SetFeatureFlagRequest(bool Enabled);

internal sealed class FeatureEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        // Public by design: the web app builds navigation from released modules only.
        api.MapGet("/features", async (HttpContext http, IQueryHandler<GetEnabledFeatures, IReadOnlyList<string>> handler, CancellationToken ct) =>
            {
                http.Response.Headers.CacheControl = "public, max-age=30";
                return (await handler.Handle(new GetEnabledFeatures(), ct)).ToOk();
            })
            .AllowAnonymous()
            .StaysOpenDuringMaintenance()
            .WithTags("Platform")
            .WithName("GetEnabledFeatures")
            .WithSummary("Keys of the modules that are released")
            .Produces<IReadOnlyList<string>>();

        var admin = api.MapGroup("/admin/feature-flags")
            .WithTags("Admin")
            .RequirePermission(Permissions.Admin.FeatureFlags);

        admin.MapGet("/", async (IQueryHandler<ListFeatureFlags, IReadOnlyList<FeatureFlagResponse>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListFeatureFlags(), ct)).ToOk())
            .WithName("ListFeatureFlags")
            .WithSummary("Every module release flag and its state")
            .Produces<IReadOnlyList<FeatureFlagResponse>>();

        admin.MapPut("/{key}", async (string key, SetFeatureFlagRequest body, ICommandHandler<SetFeatureFlag, FeatureFlagResponse> handler, CancellationToken ct) =>
                (await handler.Handle(new SetFeatureFlag(key, body.Enabled), ct)).ToOk())
            .WithName("SetFeatureFlag")
            .WithSummary("Release or withdraw a module (audited)")
            .Produces<FeatureFlagResponse>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound);
    }
}
