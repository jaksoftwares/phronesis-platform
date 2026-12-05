using Phronesis.Domain.Common;

namespace Phronesis.Domain.Commerce;

public enum SubscriptionStatus
{
    Active,
}

/// <summary>
/// A plan someone holds for a time (P7.5), started when finance confirms the order is paid. What it grants is
/// held as entitlements with this subscription as their source. Renewing early starts the new period when the
/// current one ends. Expiry, reminders, cancellation and suspension follow in P7.6.
/// </summary>
public sealed class Subscription : AggregateRoot
{
    private Subscription()
    {
    }

    public Guid UserId { get; private set; }

    public Guid PlanId { get; private set; }

    public string PlanCode { get; private set; } = string.Empty;

    public string PlanName { get; private set; } = string.Empty;

    public Guid OrderId { get; private set; }

    public DateTimeOffset StartsAt { get; private set; }

    public DateTimeOffset EndsAt { get; private set; }

    public SubscriptionStatus Status { get; private set; }

    /// <summary>A subscription for a plan bought on <paramref name="orderId"/>, from <paramref name="startsAt"/> for the plan's length as sold.</summary>
    public static Subscription Start(Guid userId, OrderItem plan, Guid orderId, DateTimeOffset startsAt)
    {
        if (plan.Type != OrderItemType.Plan || PlanDuration.Parse(plan.Duration) is not { } duration)
        {
            throw new ArgumentException("A subscription starts from a plan with a length.", nameof(plan));
        }

        return new Subscription
        {
            UserId = userId,
            PlanId = plan.ReferenceId,
            PlanCode = plan.Code,
            PlanName = plan.Description,
            OrderId = orderId,
            StartsAt = startsAt,
            EndsAt = duration.EndFrom(startsAt),
            Status = SubscriptionStatus.Active,
        };
    }
}
