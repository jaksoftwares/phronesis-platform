using Phronesis.Application.Abstractions;
using Phronesis.Domain.Commerce;
using Phronesis.Domain.Common;

namespace Phronesis.Application.Commerce;

public interface IPlanRepository
{
    void Add(Plan plan);

    Task<Plan?> FindAsync(Guid id, CancellationToken cancellationToken);

    Task<bool> CodeTakenAsync(string code, CancellationToken cancellationToken);

    /// <summary>In comparison order: audience, position, price.</summary>
    Task<IReadOnlyList<Plan>> ListAsync(PlanAudience? audience, PlanStatus? status, CancellationToken cancellationToken);
}

/// <summary>A plan as staff see it.</summary>
public sealed record PlanView(
    Guid Id, string Code, PlanAudience Audience, string Name, string? Description, decimal Price, string Currency, string Duration,
    IReadOnlyList<PlanEntitlement> Entitlements, int SortOrder, PlanStatus Status, DateTimeOffset? OfferedAt, DateTimeOffset? WithdrawnAt)
{
    public static PlanView Of(Plan p) => new(
        p.Id, p.Code, p.Audience, p.Name, p.Description, p.Price, Plan.Currency, p.Duration, p.Entitlements, p.SortOrder, p.Status, p.OfferedAt, p.WithdrawnAt);
}

/// <summary>A plan on sale, as the plan comparison shows it.</summary>
public sealed record OfferedPlan(
    Guid Id, string Code, PlanAudience Audience, string Name, string? Description, decimal Price, string Currency, string Duration,
    IReadOnlyList<PlanEntitlement> Entitlements);

public static class PlanErrors
{
    public static readonly Error NotFound = Error.NotFound("commerce.plan_not_found", "There is no such plan.");

    public static Error CodeTaken(string code) => Error.Conflict("commerce.plan_code_taken", $"Another plan already uses the code \"{code}\".");
}

public sealed record ListPlans(PlanAudience? Audience, PlanStatus? Status) : IQuery<IReadOnlyList<PlanView>>;

internal sealed class ListPlansHandler(IPlanRepository plans) : IQueryHandler<ListPlans, IReadOnlyList<PlanView>>
{
    public async Task<Result<IReadOnlyList<PlanView>>> Handle(ListPlans query, CancellationToken cancellationToken) =>
        Result.Success<IReadOnlyList<PlanView>>((await plans.ListAsync(query.Audience, query.Status, cancellationToken)).Select(PlanView.Of).ToList());
}

public sealed record GetPlan(Guid Id) : IQuery<PlanView>;

internal sealed class GetPlanHandler(IPlanRepository plans) : IQueryHandler<GetPlan, PlanView>
{
    public async Task<Result<PlanView>> Handle(GetPlan query, CancellationToken cancellationToken) =>
        await plans.FindAsync(query.Id, cancellationToken) is { } plan ? PlanView.Of(plan) : PlanErrors.NotFound;
}

/// <summary>The plans on sale, for the comparison page: anyone may see them once plans are released.</summary>
public sealed record ListOfferedPlans(PlanAudience? Audience) : IQuery<IReadOnlyList<OfferedPlan>>;

internal sealed class ListOfferedPlansHandler(IPlanRepository plans) : IQueryHandler<ListOfferedPlans, IReadOnlyList<OfferedPlan>>
{
    public async Task<Result<IReadOnlyList<OfferedPlan>>> Handle(ListOfferedPlans query, CancellationToken cancellationToken) =>
        Result.Success<IReadOnlyList<OfferedPlan>>((await plans.ListAsync(query.Audience, PlanStatus.OnSale, cancellationToken))
            .Select(p => new OfferedPlan(p.Id, p.Code, p.Audience, p.Name, p.Description, p.Price, Plan.Currency, p.Duration, p.Entitlements))
            .ToList());
}

[Audited("plans.create")]
public sealed record CreatePlan(
    string Code, PlanAudience Audience, string Name, string? Description, decimal Price, string Duration, IReadOnlyList<PlanEntitlement> Entitlements, int SortOrder)
    : ICommand<PlanView>;

internal sealed class CreatePlanHandler(IPlanRepository plans, IAuditTrail audit) : ICommandHandler<CreatePlan, PlanView>
{
    public async Task<Result<PlanView>> Handle(CreatePlan command, CancellationToken cancellationToken)
    {
        var created = Plan.Create(command.Code, command.Audience, command.Name, command.Description, command.Price, command.Duration, command.Entitlements, command.SortOrder);
        if (created.IsFailure)
        {
            return created.Error;
        }

        var plan = created.Value;
        if (await plans.CodeTakenAsync(plan.Code, cancellationToken))
        {
            return PlanErrors.CodeTaken(plan.Code);
        }

        plans.Add(plan);
        audit.Record("plans.create", nameof(Plan), plan.Id.ToString(), after: Terms(plan));
        return PlanView.Of(plan);
    }

    internal static object Terms(Plan p) => new { p.Code, p.Audience, p.Name, p.Price, p.Duration, p.Entitlements, p.SortOrder };
}

[Audited("plans.update")]
public sealed record UpdatePlan(
    Guid Id, string Name, string? Description, decimal Price, string Duration, IReadOnlyList<PlanEntitlement> Entitlements, int SortOrder) : ICommand<PlanView>;

internal sealed class UpdatePlanHandler(IPlanRepository plans, IAuditTrail audit) : ICommandHandler<UpdatePlan, PlanView>
{
    public async Task<Result<PlanView>> Handle(UpdatePlan command, CancellationToken cancellationToken)
    {
        if (await plans.FindAsync(command.Id, cancellationToken) is not { } plan)
        {
            return PlanErrors.NotFound;
        }

        var before = CreatePlanHandler.Terms(plan);
        var updated = plan.Update(command.Name, command.Description, command.Price, command.Duration, command.Entitlements, command.SortOrder);
        if (updated.IsFailure)
        {
            return updated.Error;
        }

        audit.Record("plans.update", nameof(Plan), plan.Id.ToString(), before, CreatePlanHandler.Terms(plan));
        return PlanView.Of(plan);
    }
}

[Audited("plans.offer")]
public sealed record OfferPlan(Guid Id) : ICommand<PlanView>;

internal sealed class OfferPlanHandler(IPlanRepository plans, IAuditTrail audit, IClock clock) : ICommandHandler<OfferPlan, PlanView>
{
    public async Task<Result<PlanView>> Handle(OfferPlan command, CancellationToken cancellationToken)
    {
        if (await plans.FindAsync(command.Id, cancellationToken) is not { } plan)
        {
            return PlanErrors.NotFound;
        }

        var offered = plan.Offer(clock.UtcNow);
        if (offered.IsFailure)
        {
            return offered.Error;
        }

        audit.Record("plans.offer", nameof(Plan), plan.Id.ToString(), after: new { plan.Code, plan.Price, plan.Duration });
        return PlanView.Of(plan);
    }
}

[Audited("plans.withdraw")]
public sealed record WithdrawPlan(Guid Id) : ICommand<PlanView>;

internal sealed class WithdrawPlanHandler(IPlanRepository plans, IAuditTrail audit, IClock clock) : ICommandHandler<WithdrawPlan, PlanView>
{
    public async Task<Result<PlanView>> Handle(WithdrawPlan command, CancellationToken cancellationToken)
    {
        if (await plans.FindAsync(command.Id, cancellationToken) is not { } plan)
        {
            return PlanErrors.NotFound;
        }

        var withdrawn = plan.Withdraw(clock.UtcNow);
        if (withdrawn.IsFailure)
        {
            return withdrawn.Error;
        }

        audit.Record("plans.withdraw", nameof(Plan), plan.Id.ToString(), after: new { plan.Code });
        return PlanView.Of(plan);
    }
}
