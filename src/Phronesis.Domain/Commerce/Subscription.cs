using Phronesis.Domain.Common;

namespace Phronesis.Domain.Commerce;

public enum SubscriptionStatus
{
    /// <summary>Running, or paid for and waiting to start (renewed early).</summary>
    Active,

    /// <summary>Paused by staff, with a reason; access stops while the clock keeps running.</summary>
    Suspended,

    /// <summary>Reached its end.</summary>
    Ended,

    /// <summary>Ended early by staff, with a reason; access stops at once.</summary>
    Cancelled,
}

public sealed record SubscriptionEnding(Guid SubscriptionId, DateTimeOffset At) : DomainEvent(At);

public sealed record SubscriptionEnded(Guid SubscriptionId, DateTimeOffset At) : DomainEvent(At);

/// <summary>Staff cancelled, suspended or resumed a subscription; the reason is kept with the event, as later changes replace it.</summary>
public sealed record SubscriptionChanged(Guid SubscriptionId, SubscriptionStatus Status, string Reason, DateTimeOffset At) : DomainEvent(At);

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

    /// <summary>Why staff cancelled or suspended it.</summary>
    public string? Reason { get; private set; }

    public DateTimeOffset? ChangedAt { get; private set; }

    public Guid? ChangedBy { get; private set; }

    /// <summary>When the holder was reminded that it is ending (once).</summary>
    public DateTimeOffset? RenewalRemindedAt { get; private set; }

    /// <summary>
    /// When to remind about renewing: 3 days before the end, or a quarter of the length for shorter plans.
    /// Plans shorter than a day get no reminder.
    /// </summary>
    public DateTimeOffset? RemindFrom
    {
        get
        {
            var length = EndsAt - StartsAt;
            return length < TimeSpan.FromDays(1) ? null : EndsAt - TimeSpan.FromTicks(Math.Min(TimeSpan.FromDays(3).Ticks, length.Ticks / 4));
        }
    }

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

    /// <summary>Holds access now: active and inside its period.</summary>
    public bool IsRunningAt(DateTimeOffset at) => Status == SubscriptionStatus.Active && StartsAt <= at && at < EndsAt;

    /// <summary>Records the end of a subscription past its time. Returns false when there is nothing to do.</summary>
    public bool EndIfDue(DateTimeOffset at)
    {
        if (Status is not (SubscriptionStatus.Active or SubscriptionStatus.Suspended) || at < EndsAt)
        {
            return false;
        }

        Status = SubscriptionStatus.Ended;
        ChangedAt = EndsAt;
        Raise(new SubscriptionEnded(Id, at));
        return true;
    }

    /// <summary>Raises the renewal reminder once, when it is close to its end and still running.</summary>
    public bool RemindIfEnding(DateTimeOffset at)
    {
        if (Status != SubscriptionStatus.Active || RenewalRemindedAt is not null || RemindFrom is not { } from || at < from || at >= EndsAt)
        {
            return false;
        }

        RenewalRemindedAt = at;
        Raise(new SubscriptionEnding(Id, at));
        return true;
    }

    public Result Cancel(string? reason, Guid by, DateTimeOffset at) =>
        Change(SubscriptionStatus.Cancelled, reason, by, at, Status is SubscriptionStatus.Active or SubscriptionStatus.Suspended);

    public Result Suspend(string? reason, Guid by, DateTimeOffset at) =>
        Change(SubscriptionStatus.Suspended, reason, by, at, Status == SubscriptionStatus.Active);

    public Result Resume(string? reason, Guid by, DateTimeOffset at) =>
        Change(SubscriptionStatus.Active, reason, by, at, Status == SubscriptionStatus.Suspended);

    private Result Change(SubscriptionStatus to, string? reason, Guid by, DateTimeOffset at, bool allowed)
    {
        if (!allowed || at >= EndsAt)
        {
            return Result.Failure(Error.Conflict("commerce.subscription_state", Status switch
            {
                SubscriptionStatus.Ended => "This subscription has already ended.",
                SubscriptionStatus.Cancelled => "This subscription was cancelled.",
                SubscriptionStatus.Suspended => "This subscription is suspended; resume or cancel it.",
                _ => at >= EndsAt ? "This subscription has already ended." : "This subscription is running; there is nothing to resume.",
            }));
        }

        var text = reason?.Trim() ?? string.Empty;
        if (text.Length is 0 or > 500)
        {
            return Result.Failure(new ValidationError(new Dictionary<string, string[]> { ["reason"] = ["Say why, in up to 500 characters. The holder sees it."] }));
        }

        Status = to;
        Reason = text;
        ChangedAt = at;
        ChangedBy = by;
        Raise(new SubscriptionChanged(Id, to, text, at));
        return Result.Success();
    }
}
