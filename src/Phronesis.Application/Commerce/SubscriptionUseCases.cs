using Phronesis.Application.Abstractions;
using Phronesis.Application.Notifications;
using Phronesis.Application.Identity;
using Phronesis.Domain.Commerce;
using Phronesis.Domain.Common;
using Phronesis.Domain.Notifications;

namespace Phronesis.Application.Commerce;

/// <summary>How a subscription stands now.</summary>
public enum SubscriptionState
{
    /// <summary>Paid for, starting when the current one ends.</summary>
    Scheduled,
    Running,
    Suspended,
    Ended,
    Cancelled,
}

public sealed record SubscriptionView(
    Guid Id, Guid UserId, Guid PlanId, string PlanCode, string PlanName, Guid OrderId, DateTimeOffset StartsAt, DateTimeOffset EndsAt,
    SubscriptionState State, string? Reason, DateTimeOffset? ChangedAt, string? HolderName = null)
{
    public static SubscriptionView Of(Subscription s, DateTimeOffset now, string? holderName = null) => new(
        s.Id, s.UserId, s.PlanId, s.PlanCode, s.PlanName, s.OrderId, s.StartsAt, s.EndsAt,
        s.Status switch
        {
            SubscriptionStatus.Cancelled => SubscriptionState.Cancelled,
            _ when now >= s.EndsAt || s.Status == SubscriptionStatus.Ended => SubscriptionState.Ended,
            SubscriptionStatus.Suspended => SubscriptionState.Suspended,
            _ when now < s.StartsAt => SubscriptionState.Scheduled,
            _ => SubscriptionState.Running,
        },
        s.Reason, s.ChangedAt, holderName);
}

public static class SubscriptionErrors
{
    public static readonly Error NotFound = Error.NotFound("commerce.subscription_not_found", "There is no such subscription.");

    public static readonly Error NotYourOwn = Error.Forbidden(
        "commerce.own_subscription", "You can't change a subscription you hold or paid for. Ask another member of staff.");
}

// ---------------------------------------------------------------- viewing

/// <summary>Your plans, and those you paid for (a guardian's learners), with who holds each.</summary>
public sealed record GetMySubscriptions : IQuery<IReadOnlyList<SubscriptionView>>;

internal sealed class GetMySubscriptionsHandler(ISubscriptionRepository subscriptions, ICurrentUser user, IClock clock)
    : IQueryHandler<GetMySubscriptions, IReadOnlyList<SubscriptionView>>
{
    public async Task<Result<IReadOnlyList<SubscriptionView>>> Handle(GetMySubscriptions query, CancellationToken cancellationToken) =>
        Result.Success<IReadOnlyList<SubscriptionView>>(
            (await subscriptions.HeldOrPaidForAsync(user.RequiredUserId, cancellationToken))
                .Select(h => SubscriptionView.Of(h.Subscription, clock.UtcNow, h.HolderName)).ToList());
}

public sealed record ListUserSubscriptions(Guid UserId) : IQuery<IReadOnlyList<SubscriptionView>>;

internal sealed class ListUserSubscriptionsHandler(ISubscriptionRepository subscriptions, IIdentityRepository identity, IClock clock)
    : IQueryHandler<ListUserSubscriptions, IReadOnlyList<SubscriptionView>>
{
    public async Task<Result<IReadOnlyList<SubscriptionView>>> Handle(ListUserSubscriptions query, CancellationToken cancellationToken)
    {
        if (await identity.FindUserAsync(query.UserId, cancellationToken) is null)
        {
            return EntitlementErrors.PersonNotFound;
        }

        return Result.Success<IReadOnlyList<SubscriptionView>>(
            (await subscriptions.ForUserAsync(query.UserId, cancellationToken)).Select(s => SubscriptionView.Of(s, clock.UtcNow)).ToList());
    }
}

// ---------------------------------------------------------------- staff changes

public enum SubscriptionAction
{
    /// <summary>Access stops at once; the clock keeps running.</summary>
    Suspend,

    Resume,

    /// <summary>Ends it now; what it granted is revoked. Refunds are recorded separately.</summary>
    Cancel,
}

/// <summary>Staff suspend, resume or cancel a subscription with a reason the holder sees (P7.6). Access follows in the same transaction.</summary>
[Audited("subscriptions.change")]
public sealed record ChangeSubscription(Guid Id, SubscriptionAction Action, string Reason) : ICommand<SubscriptionView>;

internal sealed class ChangeSubscriptionHandler(
    ISubscriptionRepository subscriptions, IOrderRepository orders, EntitlementLedger ledger, IAuditTrail audit, ICurrentUser user, IClock clock)
    : ICommandHandler<ChangeSubscription, SubscriptionView>
{
    public async Task<Result<SubscriptionView>> Handle(ChangeSubscription command, CancellationToken cancellationToken)
    {
        if (await subscriptions.FindAsync(command.Id, cancellationToken) is not { } subscription)
        {
            return SubscriptionErrors.NotFound;
        }

        var me = user.RequiredUserId;
        if (subscription.UserId == me || (await orders.FindAsync(subscription.OrderId, cancellationToken))?.PayerId == me)
        {
            return SubscriptionErrors.NotYourOwn;
        }

        var now = clock.UtcNow;
        var before = subscription.Status;
        var changed = command.Action switch
        {
            SubscriptionAction.Suspend => subscription.Suspend(command.Reason, me, now),
            SubscriptionAction.Resume => subscription.Resume(command.Reason, me, now),
            _ => subscription.Cancel(command.Reason, me, now),
        };
        if (changed.IsFailure)
        {
            return changed.Error;
        }

        switch (command.Action)
        {
            case SubscriptionAction.Suspend:
                await ledger.SuspendFromSourceAsync(subscription.Id, cancellationToken);
                break;
            case SubscriptionAction.Resume:
                await ledger.ResumeFromSourceAsync(subscription.Id, cancellationToken);
                break;
            default:
                await ledger.ResumeFromSourceAsync(subscription.Id, cancellationToken);
                await ledger.RevokeFromSourceAsync(subscription.Id, subscription.Reason!, me, cancellationToken);
                break;
        }

        audit.Record("subscriptions.change", nameof(Subscription), subscription.Id.ToString(), new { Status = before },
            new { subscription.Status, subscription.Reason, subscription.UserId, subscription.PlanCode });
        return SubscriptionView.Of(subscription, now);
    }
}

// ---------------------------------------------------------------- background

/// <summary>Records the end of subscriptions past their time and reminds holders of those ending soon (every minute).</summary>
public sealed record SweepSubscriptions : ICommand<int>;

internal sealed class SweepSubscriptionsHandler(ISubscriptionRepository subscriptions, IClock clock) : ICommandHandler<SweepSubscriptions, int>
{
    private const int Batch = 200;

    public async Task<Result<int>> Handle(SweepSubscriptions command, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var count = 0;
        foreach (var s in await subscriptions.DueToEndAsync(now, Batch, cancellationToken))
        {
            count += s.EndIfDue(now) ? 1 : 0;
        }

        foreach (var s in await subscriptions.EndingWithinAsync(now, TimeSpan.FromDays(3), Batch, cancellationToken))
        {
            count += s.RemindIfEnding(now) ? 1 : 0;
        }

        return count;
    }
}

/// <summary>After commit: tells the holder, and the payer when someone else paid, about their subscription.</summary>
internal sealed class TellAboutSubscription(
    ISubscriptionRepository subscriptions, IOrderRepository orders, IIdentityRepository identity, ICommerceEmails emails, INotifier notifier)
    : IDomainEventHandler<SubscriptionEnding>, IDomainEventHandler<SubscriptionEnded>, IDomainEventHandler<SubscriptionChanged>
{
    public Task Handle(SubscriptionEnding domainEvent, CancellationToken cancellationToken) =>
        TellAsync(domainEvent, "subscriptions.ending", domainEvent.SubscriptionId, s => (
            $"{s.PlanName} ends soon",
            $"{{0}} {s.PlanName} plan ends on {When(s.EndsAt)}. Renew it before then to keep access without a break; a renewal starts when the current plan ends.",
            null, "Renew"), cancellationToken);

    public Task Handle(SubscriptionEnded domainEvent, CancellationToken cancellationToken) =>
        TellAsync(domainEvent, "subscriptions.ended", domainEvent.SubscriptionId, s => (
            $"{s.PlanName} has ended",
            $"{{0}} {s.PlanName} plan ended on {When(s.EndsAt)}, so premium access has stopped. You can buy a new plan at any time.",
            null, "See plans"), cancellationToken);

    public Task Handle(SubscriptionChanged domainEvent, CancellationToken cancellationToken) =>
        TellAsync(domainEvent, "subscriptions." + domainEvent.Status.ToString().ToLowerInvariant(), domainEvent.SubscriptionId, s => domainEvent.Status switch
        {
            SubscriptionStatus.Suspended => (
                $"{s.PlanName} is suspended",
                $"{{0}} {s.PlanName} plan has been suspended, so its access is paused. It still ends on {When(s.EndsAt)}.",
                domainEvent.Reason, "See subscriptions"),
            SubscriptionStatus.Active => (
                $"{s.PlanName} is active again",
                $"{{0}} {s.PlanName} plan is active again, until {When(s.EndsAt)}.",
                domainEvent.Reason, "See subscriptions"),
            _ => (
                $"{s.PlanName} has been cancelled",
                $"{{0}} {s.PlanName} plan has been cancelled and its access has stopped. If a refund is due, finance will be in touch.",
                domainEvent.Reason, "See subscriptions"),
        }, cancellationToken);

    private static string When(DateTimeOffset at) =>
        at.ToOffset(TimeSpan.FromHours(3)).ToString("d MMM yyyy, h:mm tt", System.Globalization.CultureInfo.InvariantCulture)
            .Replace("AM", "am", StringComparison.Ordinal).Replace("PM", "pm", StringComparison.Ordinal) + " EAT";

    /// <param name="compose">Subject, message (with {0} for whose plan: "Your" or "Brian's"), note quoted from staff, button text.</param>
    private async Task TellAsync(
        IDomainEvent cause, string eventName, Guid id, Func<Subscription, (string Subject, string Message, string? Note, string Button)> compose, CancellationToken cancellationToken)
    {
        if (await subscriptions.FindAsync(id, cancellationToken) is not { } s || await identity.FindUserAsync(s.UserId, cancellationToken) is not { } holder)
        {
            return;
        }

        var (subject, message, note, button) = compose(s);
        var path = button == "See subscriptions" ? "/account/subscriptions" : "/plans";
        await SendAsync(holder, string.Format(System.Globalization.CultureInfo.InvariantCulture, message, "Your"));

        if (await orders.FindAsync(s.OrderId, cancellationToken) is { } order && order.PayerId != s.UserId
            && await identity.FindUserAsync(order.PayerId, cancellationToken) is { } payer)
        {
            await SendAsync(payer, string.Format(System.Globalization.CultureInfo.InvariantCulture, message, holder.DisplayName + "'s"));
        }

        Task SendAsync(Domain.Identity.User to, string text) =>
            notifier.TellAsync(
                cause, eventName, to.Id, NotificationTopic.Payments, subject, note is null ? text : $"{text} {note}", path,
                ct => emails.SendSubscriptionNoticeAsync(new EmailAddress(to.Email, to.DisplayName), subject, text, note, button, path, ct),
                cancellationToken);
    }
}
