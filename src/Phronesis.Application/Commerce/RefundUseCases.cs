using Phronesis.Application.Abstractions;
using Phronesis.Application.Administration;
using Phronesis.Application.Identity;
using Phronesis.Application.Notifications;
using Phronesis.Domain.Commerce;
using Phronesis.Domain.Common;
using Phronesis.Domain.Notifications;

namespace Phronesis.Application.Commerce;

public interface IRefundRepository
{
    void Add(Refund refund);

    Task<IReadOnlyList<Refund>> ForOrderAsync(Guid orderId, CancellationToken cancellationToken);

    /// <summary>Whether a refund already carries this M-PESA code.</summary>
    Task<bool> CodeTakenAsync(string code, CancellationToken cancellationToken);
}

public sealed record RefundView(
    Guid Id, Guid OrderId, decimal Amount, string Reason, string Code, DateTimeOffset RefundedAt, bool EndedAccess, DateTimeOffset RecordedAt)
{
    public static RefundView Of(Refund r) => new(r.Id, r.OrderId, r.Amount, r.Reason, r.Code, r.RefundedAt, r.EndedAccess, r.RecordedAt);
}

public static class RefundErrors
{
    public static readonly Error CodeTaken = Error.Conflict("commerce.refund_code_taken", "A refund with this M-PESA code is already recorded.");

    public static readonly Error OwnOrder = Error.Forbidden(
        "commerce.own_refund", "You can't record a refund on an order you or someone you paid for is on. Ask another finance admin.");

    public static readonly Error NoAccessToEnd = Error.Conflict(
        "commerce.refund_no_access", "This order bought no plan or papers, so there is no access to end. Change a teacher's standing separately if needed.");
}

/// <summary>
/// Finance records a refund made on M-PESA (P7.8), optionally ending what the order bought at once: its subscriptions
/// are cancelled and their grants revoked. The payer is told.
/// </summary>
[Audited("refunds.record")]
public sealed record RecordRefund(Guid OrderId, decimal Amount, string Reason, string Code, DateTimeOffset RefundedAt, bool EndAccess) : ICommand<OrderView>;

internal sealed class RecordRefundHandler(
    IOrderRepository orders, IOrderReader reader, IRefundRepository refunds, ISubscriptionRepository subscriptions, EntitlementLedger ledger,
    IPaymentProvider provider, IUnitOfWork unitOfWork, IAuditTrail audit, ICurrentUser user, IClock clock)
    : ICommandHandler<RecordRefund, OrderView>
{
    public async Task<Result<OrderView>> Handle(RecordRefund command, CancellationToken cancellationToken)
    {
        if (await orders.FindAsync(command.OrderId, cancellationToken) is not { } order)
        {
            return OrderErrors.NotFound;
        }

        var me = user.RequiredUserId;
        if (me == order.PayerId || me == order.ForUserId)
        {
            return RefundErrors.OwnOrder;
        }

        if (command.EndAccess && !order.Items.Any(i => i.Type is OrderItemType.Plan or OrderItemType.StoreProduct or OrderItemType.MarkingScheme))
        {
            return RefundErrors.NoAccessToEnd;
        }

        var now = clock.UtcNow;
        var before = order.AmountRefunded;
        var recorded = Refund.Record(order, command.Amount, command.Reason, command.Code, command.RefundedAt, command.EndAccess, me, now);
        if (recorded.IsFailure)
        {
            return recorded.Error;
        }

        var refund = recorded.Value;
        if (await refunds.CodeTakenAsync(refund.Code, cancellationToken))
        {
            return RefundErrors.CodeTaken;
        }

        refunds.Add(refund);
        var ended = new List<Guid>();
        if (command.EndAccess)
        {
            foreach (var subscription in await subscriptions.ForOrderAsync(order.Id, cancellationToken))
            {
                if (subscription.Cancel($"Refunded: {refund.Reason}", me, now).IsSuccess)
                {
                    await ledger.ResumeFromSourceAsync(subscription.Id, cancellationToken);
                    await ledger.RevokeFromSourceAsync(subscription.Id, subscription.Reason!, me, cancellationToken);
                    ended.Add(subscription.Id);
                }
            }

            // Store papers were granted with the order as their source (P7.14).
            await ledger.RevokeFromSourceAsync(order.Id, $"Refunded: {refund.Reason}", me, cancellationToken);
        }

        audit.Record("refunds.record", nameof(Order), order.Id.ToString(), new { AmountRefunded = before }, new
        {
            order.Reference, refund.Amount, refund.Code, refund.RefundedAt, refund.Reason, order.AmountRefunded, EndedSubscriptions = ended,
        });
        await unitOfWork.FlushAsync(cancellationToken);
        return OrderView.Of((await reader.FindAsync(order.Id, cancellationToken))!, now, provider);
    }
}

public sealed record ListOrderRefunds(Guid OrderId) : IQuery<IReadOnlyList<RefundView>>;

internal sealed class ListOrderRefundsHandler(IOrderRepository orders, IRefundRepository refunds) : IQueryHandler<ListOrderRefunds, IReadOnlyList<RefundView>>
{
    public async Task<Result<IReadOnlyList<RefundView>>> Handle(ListOrderRefunds query, CancellationToken cancellationToken)
    {
        if (await orders.FindAsync(query.OrderId, cancellationToken) is null)
        {
            return OrderErrors.NotFound;
        }

        return Result.Success<IReadOnlyList<RefundView>>((await refunds.ForOrderAsync(query.OrderId, cancellationToken)).Select(RefundView.Of).ToList());
    }
}

/// <summary>After commit: tells the payer about the refund, with the M-PESA code to look for.</summary>
internal sealed class TellPayerAboutRefund(
    IRefundRepository refunds, IOrderRepository orders, IIdentityRepository identity, ICommerceEmails emails, INotifier notifier, IPlatformConfiguration platform)
    : IDomainEventHandler<RefundRecorded>
{
    public async Task Handle(RefundRecorded domainEvent, CancellationToken cancellationToken)
    {
        if (await orders.FindAsync(domainEvent.OrderId, cancellationToken) is not { } order
            || (await refunds.ForOrderAsync(order.Id, cancellationToken)).FirstOrDefault(r => r.Id == domainEvent.RefundId) is not { } refund
            || await identity.FindUserAsync(order.PayerId, cancellationToken) is not { } payer)
        {
            return;
        }

        var text = (await platform.WordingsAsync(cancellationToken)).Of(
            NoticeTemplates.RefundSent, ("reference", order.Reference), ("amount", CommerceText.Kes(refund.Amount)), ("code", refund.Code));
        await notifier.TellAsync(
            domainEvent, "payments.refund_recorded", payer.Id, NotificationTopic.Payments, text.Title, text.Message, $"/account/orders/{order.Id}",
            ct => emails.SendRefundAsync(new EmailAddress(payer.Email, payer.DisplayName), text, refund.Reason, order.Id, ct),
            cancellationToken);
    }
}
