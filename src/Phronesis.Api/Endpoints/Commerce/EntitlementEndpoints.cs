using Phronesis.Api.Authorization;
using Phronesis.Api.Errors;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Commerce;
using Phronesis.Application.Features;

namespace Phronesis.Api.Endpoints.Commerce;

/// <param name="Key">From the entitlement catalogue, e.g. content.premium.</param>
/// <param name="StartsAt">Defaults to now.</param>
/// <param name="EndsAt">Null for no end.</param>
public sealed record GrantEntitlementRequest(string Key, int? Quantity, IReadOnlyList<int>? Grades, DateTimeOffset? StartsAt, DateTimeOffset? EndsAt, string Reason);

public sealed record RevokeEntitlementRequest(string Reason);

/// <summary>
/// The entitlement engine (P7.2): what a person holds now. Plans and purchases grant through it (P7.5, P7.14);
/// staff may grant or revoke by hand, with a reason, never for themselves.
/// </summary>
internal sealed class EntitlementEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        api.MapGet("/me/entitlements", async (IQueryHandler<GetMyEntitlements, IReadOnlyList<EntitlementView>> handler, CancellationToken ct) =>
                (await handler.Handle(new GetMyEntitlements(), ct)).ToOk())
            .RequireAuthorization(Policies.Authenticated)
            .RequireFeature(Features.Plans)
            .WithTags("Account")
            .WithName("GetMyEntitlements")
            .WithSummary("What you hold, or held: premium content, credits, licences, with how each stands")
            .Produces<IReadOnlyList<EntitlementView>>();

        var admin = api.MapGroup("/admin")
            .WithTags("Staff Console: entitlements")
            .RequirePermission(Permissions.Entitlements.Manage);

        admin.MapGet("/users/{userId:guid}/entitlements", async (Guid userId, IQueryHandler<ListUserEntitlements, IReadOnlyList<EntitlementView>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListUserEntitlements(userId), ct)).ToOk())
            .WithName("ListUserEntitlements")
            .WithSummary("Everything a person holds or held, newest first")
            .Produces<IReadOnlyList<EntitlementView>>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        admin.MapPost("/users/{userId:guid}/entitlements", async (Guid userId, GrantEntitlementRequest body, ICommandHandler<GrantEntitlement, EntitlementView> handler, CancellationToken ct) =>
                (await handler.Handle(new GrantEntitlement(userId, body.Key, body.Quantity, body.Grades, body.StartsAt, body.EndsAt, body.Reason), ct)).ToOk())
            .WithName("GrantEntitlement")
            .WithSummary("Grant access by hand, with a reason. Not to yourself")
            .Produces<EntitlementView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound);

        admin.MapPost("/entitlements/{id:guid}/revoke", async (Guid id, RevokeEntitlementRequest body, ICommandHandler<RevokeEntitlement, EntitlementView> handler, CancellationToken ct) =>
                (await handler.Handle(new RevokeEntitlement(id, body.Reason), ct)).ToOk())
            .WithName("RevokeEntitlement")
            .WithSummary("Take access away now, with a reason. The record is kept")
            .Produces<EntitlementView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
    }
}
