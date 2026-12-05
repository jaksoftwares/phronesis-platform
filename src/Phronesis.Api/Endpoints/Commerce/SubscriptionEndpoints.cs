using Phronesis.Api.Authorization;
using Phronesis.Api.Errors;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Commerce;
using Phronesis.Application.Features;

namespace Phronesis.Api.Endpoints.Commerce;

/// <param name="Reason">Shown to the holder, and to the payer when someone else paid.</param>
public sealed record ChangeSubscriptionRequest(string Reason);

/// <summary>
/// Subscriptions (P7.6): what plans a person holds and until when. They end on their own; staff may suspend,
/// resume or cancel one with a reason, never one they hold or paid for. Access follows at once.
/// </summary>
internal sealed class SubscriptionEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        api.MapGet("/me/subscriptions", async (IQueryHandler<GetMySubscriptions, IReadOnlyList<SubscriptionView>> handler, CancellationToken ct) =>
                (await handler.Handle(new GetMySubscriptions(), ct)).ToOk())
            .RequireAuthorization(Policies.Authenticated)
            .RequireFeature(Features.Plans)
            .WithTags("Account")
            .WithName("GetMySubscriptions")
            .WithSummary("Your plans, newest first, with how each stands and until when")
            .Produces<IReadOnlyList<SubscriptionView>>();

        var admin = api.MapGroup("/admin")
            .WithTags("Staff Console: subscriptions")
            .RequirePermission(Permissions.Subscriptions.Manage);

        admin.MapGet("/users/{userId:guid}/subscriptions", async (Guid userId, IQueryHandler<ListUserSubscriptions, IReadOnlyList<SubscriptionView>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListUserSubscriptions(userId), ct)).ToOk())
            .WithName("ListUserSubscriptions")
            .WithSummary("Every plan a person held, newest first")
            .Produces<IReadOnlyList<SubscriptionView>>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        Change(admin, "suspend", SubscriptionAction.Suspend, "SuspendSubscription", "Pause its access, with a reason. The end date doesn't move");
        Change(admin, "resume", SubscriptionAction.Resume, "ResumeSubscription", "Give a suspended subscription its access back, with a reason");
        Change(admin, "cancel", SubscriptionAction.Cancel, "CancelSubscription", "End it now and revoke what it granted, with a reason. Refunds are recorded separately");
    }

    private static void Change(RouteGroupBuilder admin, string verb, SubscriptionAction action, string name, string summary) =>
        admin.MapPost($"/subscriptions/{{id:guid}}/{verb}", async (Guid id, ChangeSubscriptionRequest body, ICommandHandler<ChangeSubscription, SubscriptionView> handler, CancellationToken ct) =>
                (await handler.Handle(new ChangeSubscription(id, action, body.Reason), ct)).ToOk())
            .WithName(name)
            .WithSummary(summary)
            .Produces<SubscriptionView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
}
