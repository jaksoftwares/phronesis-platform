using Phronesis.Api.Authorization;
using Phronesis.Api.Errors;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Commerce;
using Phronesis.Application.Features;
using Phronesis.Domain.Commerce;

namespace Phronesis.Api.Endpoints.Commerce;

/// <param name="Code">2 to 40 lowercase letters, digits and hyphens. Never changes.</param>
/// <param name="Price">Whole Kenyan shillings.</param>
/// <param name="Duration">ISO-8601, one unit: PT1H to PT72H, P1D to P90D, P1W to P52W, P1M to P24M, P1Y to P3Y.</param>
public sealed record CreatePlanRequest(
    string Code, PlanAudience Audience, string Name, string? Description, decimal Price, string Duration, IReadOnlyList<PlanEntitlement> Entitlements, int SortOrder);

public sealed record UpdatePlanRequest(string Name, string? Description, decimal Price, string Duration, IReadOnlyList<PlanEntitlement> Entitlements, int SortOrder);

/// <summary>
/// Plans as data (P7.1): staff set up what people buy (price, length, what it grants) and put it on sale; anyone
/// may compare the plans on sale once plans are released. Buying arrives with orders and payments (P7.3–P7.5).
/// </summary>
internal sealed class PlanEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        api.MapGet("/plans", async (PlanAudience? audience, IQueryHandler<ListOfferedPlans, IReadOnlyList<OfferedPlan>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListOfferedPlans(audience), ct)).ToOk())
            .AllowAnonymous()
            .RequireFeature(Features.Plans)
            .WithTags("Plans")
            .WithName("ListOfferedPlans")
            .WithSummary("The plans on sale, in comparison order, with what each grants")
            .Produces<IReadOnlyList<OfferedPlan>>();

        var admin = api.MapGroup("/admin/plans")
            .WithTags("Staff Console: plans")
            .RequirePermission(Permissions.Plans.Manage);

        admin.MapGet("/", async (PlanAudience? audience, PlanStatus? status, IQueryHandler<ListPlans, IReadOnlyList<PlanView>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListPlans(audience, status), ct)).ToOk())
            .WithName("ListPlans")
            .WithSummary("Every plan, drafts and withdrawn ones included")
            .Produces<IReadOnlyList<PlanView>>();

        admin.MapPost("/", async (CreatePlanRequest body, ICommandHandler<CreatePlan, PlanView> handler, CancellationToken ct) =>
                (await handler.Handle(new CreatePlan(body.Code, body.Audience, body.Name, body.Description, body.Price, body.Duration, body.Entitlements, body.SortOrder), ct)).ToOk())
            .WithName("CreatePlan")
            .WithSummary("Set up a plan as a draft")
            .Produces<PlanView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict);

        admin.MapGet("/{id:guid}", async (Guid id, IQueryHandler<GetPlan, PlanView> handler, CancellationToken ct) =>
                (await handler.Handle(new GetPlan(id), ct)).ToOk())
            .WithName("GetPlan")
            .WithSummary("One plan")
            .Produces<PlanView>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        admin.MapPut("/{id:guid}", async (Guid id, UpdatePlanRequest body, ICommandHandler<UpdatePlan, PlanView> handler, CancellationToken ct) =>
                (await handler.Handle(new UpdatePlan(id, body.Name, body.Description, body.Price, body.Duration, body.Entitlements, body.SortOrder), ct)).ToOk())
            .WithName("UpdatePlan")
            .WithSummary("Change a plan's terms. People who already bought keep theirs")
            .Produces<PlanView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        admin.MapPost("/{id:guid}/offer", async (Guid id, ICommandHandler<OfferPlan, PlanView> handler, CancellationToken ct) =>
                (await handler.Handle(new OfferPlan(id), ct)).ToOk())
            .WithName("OfferPlan")
            .WithSummary("Put a draft plan on sale")
            .Produces<PlanView>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        admin.MapPost("/{id:guid}/withdraw", async (Guid id, ICommandHandler<WithdrawPlan, PlanView> handler, CancellationToken ct) =>
                (await handler.Handle(new WithdrawPlan(id), ct)).ToOk())
            .WithName("WithdrawPlan")
            .WithSummary("Stop selling a plan. Subscriptions already bought run to their end")
            .Produces<PlanView>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
    }
}
