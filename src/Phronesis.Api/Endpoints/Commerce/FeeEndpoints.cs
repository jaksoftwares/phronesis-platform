using Phronesis.Api.Authorization;
using Phronesis.Api.Errors;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Commerce;
using Phronesis.Application.Features;
using Phronesis.Domain.Commerce;

namespace Phronesis.Api.Endpoints.Commerce;

/// <param name="Price">Whole shillings.</param>
public sealed record SetFeePriceRequest(decimal Price);

/// <summary>
/// One-off fees (P7.7): finance sets the teacher onboarding fee; an approved teacher gets an invoice for it and pays
/// it like any other. Finance confirming it completes their onboarding.
/// </summary>
internal sealed class FeeEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        api.MapPost("/me/orders/onboarding-fee", async (ICommandHandler<PayOnboardingFee, OrderView> handler, CancellationToken ct) =>
                (await handler.Handle(new PayOnboardingFee(), ct)).ToOk())
            .RequireAuthorization(Policies.Authenticated)
            .RequireFeature(Features.Plans)
            .WithTags("Account: orders")
            .WithName("PayOnboardingFee")
            .WithSummary("Approved teachers: the onboarding fee invoice with how to pay. Asking again returns the open one")
            .Produces<OrderView>()
            .ProducesProblem(StatusCodes.Status409Conflict);

        var admin = api.MapGroup("/admin/fees")
            .WithTags("Staff Console: plans")
            .RequirePermission(Permissions.Plans.Manage);

        admin.MapGet("/", async (IQueryHandler<ListFees, IReadOnlyList<FeeView>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListFees(), ct)).ToOk())
            .WithName("ListFees")
            .WithSummary("One-off fees and their prices; a fee without a price can't be paid yet")
            .Produces<IReadOnlyList<FeeView>>();

        admin.MapPut("/{kind}", async (FeeKind kind, SetFeePriceRequest body, ICommandHandler<SetFeePrice, FeeView> handler, CancellationToken ct) =>
                (await handler.Handle(new SetFeePrice(kind, body.Price), ct)).ToOk())
            .WithName("SetFeePrice")
            .WithSummary("Set a fee's price. Invoices already issued keep theirs")
            .Produces<FeeView>()
            .ProducesValidationProblem();
    }
}
