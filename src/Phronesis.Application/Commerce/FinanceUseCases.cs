using Phronesis.Application.Abstractions;
using Phronesis.Application.Administration;
using Phronesis.Application.Authorization;
using Phronesis.Application.Identity;
using Phronesis.Application.Notifications;
using Phronesis.Domain.Commerce;
using Phronesis.Domain.Common;
using Phronesis.Domain.Notifications;

namespace Phronesis.Application.Commerce;

public interface ISubscriptionRepository
{
    void Add(Subscription subscription);

    Task<Subscription?> FindAsync(Guid id, CancellationToken cancellationToken);

    Task<IReadOnlyList<Subscription>> ForOrderAsync(Guid orderId, CancellationToken cancellationToken);

    /// <summary>Every subscription the person held, newest first.</summary>
    Task<IReadOnlyList<Subscription>> ForUserAsync(Guid userId, CancellationToken cancellationToken);

    /// <summary>Subscriptions the person holds or paid for, with the holder's name, newest first.</summary>
    Task<IReadOnlyList<(Subscription Subscription, string HolderName)>> HeldOrPaidForAsync(Guid userId, CancellationToken cancellationToken);

    /// <summary>Active or suspended subscriptions past their end, oldest first.</summary>
    Task<IReadOnlyList<Subscription>> DueToEndAsync(DateTimeOffset at, int limit, CancellationToken cancellationToken);

    /// <summary>Active subscriptions ending within <paramref name="within"/> that haven't been reminded about.</summary>
    Task<IReadOnlyList<Subscription>> EndingWithinAsync(DateTimeOffset at, TimeSpan within, int limit, CancellationToken cancellationToken);

    /// <summary>When the person's latest active subscription to this plan ends, if it ends after <paramref name="at"/>.</summary>
    Task<DateTimeOffset?> RunsUntilAsync(Guid userId, Guid planId, DateTimeOffset at, CancellationToken cancellationToken);
}

/// <summary>One line of the finance queue: a reported payment with its order.</summary>
public sealed record PaymentQueueItem(
    PaymentSubmissionView Payment, string Reference, Guid PayerId, string PayerName, Guid ForUserId, string ForName, decimal OrderTotal,
    decimal Balance, bool Overdue);

public interface IPaymentsToCheck
{
    /// <summary>Reported payments, oldest first while waiting (most urgent on top), newest first once decided.</summary>
    Task<PagedResult<PaymentQueueItem>> SearchAsync(PaymentSubmissionStatus? status, string? search, DateTimeOffset at, PageRequest page, CancellationToken cancellationToken);
}

public static class FinanceErrors
{
    public static readonly Error OwnPayment = Error.Forbidden(
        "commerce.own_payment", "You can't confirm or reject a payment for an order you or someone you paid for is on. Ask another finance admin.");
}

// ---------------------------------------------------------------- the queue

public sealed record ListPayments(PaymentSubmissionStatus? Status, string? Search, int Page = 1, int Size = PageRequest.DefaultSize) : IQuery<PagedResult<PaymentQueueItem>>;

internal sealed class ListPaymentsHandler(IPaymentsToCheck queue, IClock clock) : IQueryHandler<ListPayments, PagedResult<PaymentQueueItem>>
{
    public async Task<Result<PagedResult<PaymentQueueItem>>> Handle(ListPayments query, CancellationToken cancellationToken) =>
        await queue.SearchAsync(
            query.Status, string.IsNullOrWhiteSpace(query.Search) ? null : query.Search.Trim(), clock.UtcNow, new PageRequest(query.Page, query.Size), cancellationToken);
}

// ---------------------------------------------------------------- deciding

/// <summary>
/// Finance confirms a reported payment against the Paybill statement (P7.5), giving the amount received. When
/// the order is paid in full, the plan bought starts as a subscription and its entitlements are granted, all in
/// this one transaction. Never for an order you are on (separation of duties).
/// </summary>
[Audited("payments.confirm")]
public sealed record ConfirmPayment(Guid Id, decimal? Amount, string? DifferenceReason) : ICommand<OrderView>;

internal sealed class ConfirmPaymentHandler(
    IPaymentSubmissionRepository payments, IOrderRepository orders, IOrderReader reader, PaymentSettlement settlement, IPaymentProvider provider,
    IUnitOfWork unitOfWork, IAuditTrail audit, ICurrentUser user, IClock clock)
    : ICommandHandler<ConfirmPayment, OrderView>
{
    public async Task<Result<OrderView>> Handle(ConfirmPayment command, CancellationToken cancellationToken)
    {
        if (await payments.FindAsync(command.Id, cancellationToken) is not { } payment
            || await orders.FindAsync(payment.OrderId, cancellationToken) is not { } order)
        {
            return PaymentErrors.NotFound;
        }

        var me = user.RequiredUserId;
        if (me == order.PayerId || me == order.ForUserId || me == payment.SubmittedBy)
        {
            return FinanceErrors.OwnPayment;
        }

        var now = clock.UtcNow;
        var amount = command.Amount ?? payment.Amount;
        var before = new { order.Status, order.AmountPaid };
        var settled = await settlement.ConfirmAsync(payment, order, amount, command.DifferenceReason, me, now, cancellationToken);
        if (settled.IsFailure)
        {
            return settled.Error;
        }

        audit.Record("payments.confirm", nameof(PaymentSubmission), payment.Id.ToString(), before, new
        {
            order.Reference, payment.Code, Amount = amount, order.Status, order.AmountPaid, order.SettlementNote, Activated = settled.Value,
        });
        await unitOfWork.FlushAsync(cancellationToken);
        return OrderView.Of((await reader.FindAsync(order.Id, cancellationToken))!, now, provider);
    }
}

/// <summary>Finance rejects a reported payment with a reason the payer sees (e.g. the code isn't on the statement). The code is freed.</summary>
[Audited("payments.reject")]
public sealed record RejectPayment(Guid Id, string Reason) : ICommand<OrderView>;

internal sealed class RejectPaymentHandler(
    IPaymentSubmissionRepository payments, IOrderRepository orders, IOrderReader reader, IPaymentProvider provider, IUnitOfWork unitOfWork,
    IAuditTrail audit, ICurrentUser user, IClock clock)
    : ICommandHandler<RejectPayment, OrderView>
{
    public async Task<Result<OrderView>> Handle(RejectPayment command, CancellationToken cancellationToken)
    {
        if (await payments.FindAsync(command.Id, cancellationToken) is not { } payment
            || await orders.FindAsync(payment.OrderId, cancellationToken) is not { } order)
        {
            return PaymentErrors.NotFound;
        }

        var me = user.RequiredUserId;
        if (me == order.PayerId || me == order.ForUserId || me == payment.SubmittedBy)
        {
            return FinanceErrors.OwnPayment;
        }

        var now = clock.UtcNow;
        var rejected = payment.Reject(command.Reason, me, now);
        if (rejected.IsFailure)
        {
            return rejected.Error;
        }

        order.PaymentRejected(await payments.OthersPendingAsync(order.Id, payment.Id, cancellationToken), now);
        audit.Record("payments.reject", nameof(PaymentSubmission), payment.Id.ToString(), null, new { order.Reference, payment.Code, payment.RejectionReason, order.Status });
        await unitOfWork.FlushAsync(cancellationToken);
        return OrderView.Of((await reader.FindAsync(order.Id, cancellationToken))!, now, provider);
    }
}

/// <summary>Reminds finance once about each payment still unchecked past its time (run every minute in the background).</summary>
public sealed record RemindOverduePayments : ICommand<int>;

internal sealed class RemindOverduePaymentsHandler(IPaymentSubmissionRepository payments, IClock clock) : ICommandHandler<RemindOverduePayments, int>
{
    public async Task<Result<int>> Handle(RemindOverduePayments command, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var count = 0;

        // Nothing is overdue before 4 hours have passed, working or not.
        foreach (var payment in await payments.WaitingSinceAsync(now - PaymentSla.Target, 200, cancellationToken))
        {
            if (payment.RemindIfOverdue(now))
            {
                count++;
            }
        }

        return count;
    }
}

// ---------------------------------------------------------------- receipts

/// <summary>The receipt for a paid order, as a PDF: the payer's, the recipient's, or any for staff with orders.view.</summary>
public sealed record GetReceiptPdf(Guid OrderId) : IQuery<InvoicePdf>;

internal sealed class GetReceiptPdfHandler(
    IOrderReader reader, IPaymentSubmissionRepository payments, IPaymentProvider provider, IInvoicePdf pdf,
    IPlatformConfiguration platform, ICurrentUser user, IClock clock)
    : IQueryHandler<GetReceiptPdf, InvoicePdf>
{
    private static readonly Error NoReceipt = Error.NotFound("commerce.no_receipt", "There is a receipt once the order is paid.");

    public async Task<Result<InvoicePdf>> Handle(GetReceiptPdf query, CancellationToken cancellationToken)
    {
        var me = user.RequiredUserId;
        if (await reader.FindAsync(query.OrderId, cancellationToken) is not { } o
            || (o.Payer.Id != me && o.For.Id != me && !user.Permissions.Contains(Permissions.Orders.View)))
        {
            return OrderErrors.NotFound;
        }

        if (o.Order.Status != OrderStatus.Paid)
        {
            return NoReceipt;
        }

        var now = clock.UtcNow;
        var view = OrderView.Of(o, now, provider);
        var confirmed = (await payments.ForOrderAsync(o.Order.Id, cancellationToken))
            .Where(p => p.Status == PaymentSubmissionStatus.Confirmed).OrderBy(p => p.PaidAt).Select(PaymentSubmissionView.Of).ToList();
        var from = (await platform.CurrentAsync(cancellationToken)).Organisation;
        return new InvoicePdf(pdf.Render(new InvoiceDocument(from, view, o.Payer.Email, now, Receipt: true, confirmed)), $"Phronesis receipt {view.Reference}.pdf");
    }
}

// ---------------------------------------------------------------- after commit: emails

/// <summary>Tells the payer what finance decided about a payment they reported.</summary>
internal sealed class TellPayerAboutPayment(
    IPaymentSubmissionRepository payments, IOrderReader orders, ICommerceEmails emails, INotifier notifier, IPlatformConfiguration platform)
    : IDomainEventHandler<PaymentConfirmed>, IDomainEventHandler<PaymentRejected>
{
    public async Task Handle(PaymentConfirmed domainEvent, CancellationToken cancellationToken)
    {
        if (await LoadAsync(domainEvent.SubmissionId, cancellationToken) is not ({ } payment, { } o))
        {
            return;
        }

        var paid = o.Order.Status == OrderStatus.Paid;
        var amount = payment.ConfirmedAmount ?? payment.Amount;
        var words = await platform.WordingsAsync(cancellationToken);
        var text = paid
            ? words.Of(NoticeTemplates.PaymentConfirmed, ("reference", o.Order.Reference), ("amount", CommerceText.Kes(amount)))
            : words.Of(
                NoticeTemplates.PartPaymentConfirmed, ("reference", o.Order.Reference), ("amount", CommerceText.Kes(amount)), ("balance", CommerceText.Kes(o.Order.Balance)));
        await notifier.TellAsync(
            domainEvent, "payments.payment_confirmed", o.Payer.Id, NotificationTopic.Payments, text.Title, text.Message, $"/account/orders/{o.Order.Id}",
            ct => emails.SendPaymentConfirmedAsync(new EmailAddress(o.Payer.Email, o.Payer.Name), text, paid, o.Order.Id, ct),
            cancellationToken);
    }

    public async Task Handle(PaymentRejected domainEvent, CancellationToken cancellationToken)
    {
        if (await LoadAsync(domainEvent.SubmissionId, cancellationToken) is not ({ } payment, { } o))
        {
            return;
        }

        var text = (await platform.WordingsAsync(cancellationToken)).Of(
            NoticeTemplates.PaymentRejected, ("reference", o.Order.Reference), ("code", payment.Code));
        await notifier.TellAsync(
            domainEvent, "payments.payment_rejected", o.Payer.Id, NotificationTopic.Payments, text.Title,
            $"{text.Message} {payment.RejectionReason}".TrimEnd(), $"/account/orders/{o.Order.Id}",
            ct => emails.SendPaymentRejectedAsync(new EmailAddress(o.Payer.Email, o.Payer.Name), text, payment.RejectionReason ?? string.Empty, o.Order.Id, ct),
            cancellationToken);
    }

    private async Task<(PaymentSubmission Payment, OrderWithPeople Order)?> LoadAsync(Guid id, CancellationToken cancellationToken) =>
        await payments.FindAsync(id, cancellationToken) is { } payment && await orders.FindAsync(payment.OrderId, cancellationToken) is { } o
            ? (payment, o)
            : null;
}

/// <summary>
/// Once a store order is paid, tells whoever now holds its papers that they are ready: the buyer, and the learner they
/// were bought for. The payment-confirmed email (with the receipt) goes to the payer separately.
/// </summary>
internal sealed class TellBuyersPapersReady(
    IPaymentSubmissionRepository payments, IOrderReader orders, ICommerceEmails emails, INotifier notifier, IPlatformConfiguration platform)
    : IDomainEventHandler<PaymentConfirmed>
{
    public async Task Handle(PaymentConfirmed domainEvent, CancellationToken cancellationToken)
    {
        if (await payments.FindAsync(domainEvent.SubmissionId, cancellationToken) is not { } payment
            || await orders.FindAsync(payment.OrderId, cancellationToken) is not { Order.Status: OrderStatus.Paid } o)
        {
            return;
        }

        var products = o.Order.Items.Where(i => i.Type == OrderItemType.StoreProduct).Select(i => i.Description).ToList();
        if (products.Count == 0)
        {
            return;
        }

        var words = await platform.WordingsAsync(cancellationToken);
        await TellAsync(o.Payer, NoticeTemplates.PapersReady);
        if (o.For.Id != o.Payer.Id)
        {
            await TellAsync(o.For, NoticeTemplates.PapersReadyForLearner);
        }

        Task TellAsync(OrderPerson person, NoticeTemplate template)
        {
            var text = words.Of(template, ("papers", string.Join("; ", products)), ("reference", o.Order.Reference));
            return notifier.TellAsync(
                domainEvent, "store.papers_ready", person.Id, NotificationTopic.Store, text.Title, text.Message, "/account/purchases",
                ct => emails.SendPapersReadyAsync(new EmailAddress(person.Email, person.Name), text, products, ct),
                cancellationToken);
        }
    }
}

/// <summary>Reminds the people who check payments when one is overdue.</summary>
internal sealed class TellFinancePaymentOverdue(
    IPaymentSubmissionRepository payments, IOrderReader orders, IFinanceContacts finance, ICommerceEmails emails, INotifier notifier,
    IPlatformConfiguration platform)
    : IDomainEventHandler<PaymentCheckOverdue>
{
    public async Task Handle(PaymentCheckOverdue domainEvent, CancellationToken cancellationToken)
    {
        if (await payments.FindAsync(domainEvent.SubmissionId, cancellationToken) is not { Status: PaymentSubmissionStatus.Submitted } payment
            || await orders.FindAsync(payment.OrderId, cancellationToken) is not { } o)
        {
            return;
        }

        var text = (await platform.WordingsAsync(cancellationToken)).Of(
            NoticeTemplates.PaymentCheckOverdue, ("reference", o.Order.Reference), ("amount", CommerceText.Kes(payment.Amount)), ("code", payment.Code),
            ("due", CommerceText.When(payment.CheckBy)));
        foreach (var (userId, email) in await finance.PaymentCheckersAsync(cancellationToken))
        {
            if (userId != payment.SubmittedBy && userId != o.Payer.Id && userId != o.For.Id)
            {
                await notifier.TellAsync(
                    domainEvent, "payments.check_overdue", userId, NotificationTopic.Payments, text.Title, text.Message, $"/staff/orders/{o.Order.Id}",
                    ct => emails.SendPaymentOverdueAsync(email, text, o.Order.Id, ct),
                    cancellationToken);
            }
        }
    }
}
