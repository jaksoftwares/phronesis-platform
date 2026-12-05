using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Identity;
using Phronesis.Domain.Commerce;
using Phronesis.Domain.Common;

namespace Phronesis.Application.Commerce;

public interface ISubscriptionRepository
{
    void Add(Subscription subscription);

    Task<Subscription?> FindAsync(Guid id, CancellationToken cancellationToken);

    Task<IReadOnlyList<Subscription>> ForOrderAsync(Guid orderId, CancellationToken cancellationToken);

    /// <summary>Every subscription the person held, newest first.</summary>
    Task<IReadOnlyList<Subscription>> ForUserAsync(Guid userId, CancellationToken cancellationToken);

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
    IPaymentSubmissionRepository payments, IOrderRepository orders, IOrderReader reader, ISubscriptionRepository subscriptions, EntitlementLedger ledger,
    People.ITeacherRepository teachers, IPaybillSettings paybill, IUnitOfWork unitOfWork, IAuditTrail audit, ICurrentUser user, IClock clock)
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
        var confirmed = payment.Confirm(amount, me, now);
        if (confirmed.IsFailure)
        {
            return confirmed.Error;
        }

        var before = new { order.Status, order.AmountPaid };
        var recorded = order.RecordPayment(
            amount, command.DifferenceReason, await payments.OthersPendingAsync(order.Id, payment.Id, cancellationToken), now, paybill.InvoiceValidity);
        if (recorded.IsFailure)
        {
            return recorded.Error;
        }

        var started = new List<object>();
        if (recorded.Value)
        {
            foreach (var item in order.Items.Where(i => i.Type == OrderItemType.Plan))
            {
                var startsAt = await subscriptions.RunsUntilAsync(order.ForUserId, item.ReferenceId, now, cancellationToken) ?? now;
                var subscription = Subscription.Start(order.ForUserId, item, order.Id, startsAt);
                subscriptions.Add(subscription);
                foreach (var grant in item.Grants ?? [])
                {
                    var granted = ledger.Grant(
                        order.ForUserId, grant.Key, grant.Quantity, grant.Grades, subscription.StartsAt, subscription.EndsAt,
                        EntitlementSource.Subscription, subscription.Id, null, null);
                    if (granted.IsFailure)
                    {
                        return granted.Error;
                    }
                }

                started.Add(new { subscription.Id, subscription.PlanCode, subscription.StartsAt, subscription.EndsAt });
            }

            // The onboarding fee completes a teacher's onboarding (P7.7): Active at once if the agreement is accepted.
            if (order.Items.Any(i => i.Type == OrderItemType.Fee && i.Code == Fee.CodeOf(FeeKind.TeacherOnboarding))
                && await teachers.FindProfileByUserAsync(order.ForUserId, cancellationToken) is { } teacher)
            {
                teacher.RecordOnboardingFee(now);
                started.Add(new { Teacher = teacher.UserId, teacher.Status });
            }
        }

        audit.Record("payments.confirm", nameof(PaymentSubmission), payment.Id.ToString(), before, new
        {
            order.Reference, payment.Code, Amount = amount, order.Status, order.AmountPaid, order.SettlementNote, Activated = started,
        });
        await unitOfWork.FlushAsync(cancellationToken);
        return OrderView.Of((await reader.FindAsync(order.Id, cancellationToken))!, now, paybill.PaybillNumber);
    }
}

/// <summary>Finance rejects a reported payment with a reason the payer sees (e.g. the code isn't on the statement). The code is freed.</summary>
[Audited("payments.reject")]
public sealed record RejectPayment(Guid Id, string Reason) : ICommand<OrderView>;

internal sealed class RejectPaymentHandler(
    IPaymentSubmissionRepository payments, IOrderRepository orders, IOrderReader reader, IPaybillSettings paybill, IUnitOfWork unitOfWork,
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
        return OrderView.Of((await reader.FindAsync(order.Id, cancellationToken))!, now, paybill.PaybillNumber);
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
    IOrderReader reader, IPaymentSubmissionRepository payments, IPaybillSettings paybill, IInvoicePdf pdf, ICurrentUser user, IClock clock)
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
        var view = OrderView.Of(o, now, paybill.PaybillNumber);
        var confirmed = (await payments.ForOrderAsync(o.Order.Id, cancellationToken))
            .Where(p => p.Status == PaymentSubmissionStatus.Confirmed).OrderBy(p => p.PaidAt).Select(PaymentSubmissionView.Of).ToList();
        return new InvoicePdf(pdf.Render(new InvoiceDocument(view, o.Payer.Email, now, Receipt: true, confirmed)), $"Phronesis receipt {view.Reference}.pdf");
    }
}

// ---------------------------------------------------------------- after commit: emails

/// <summary>Tells the payer what finance decided about a payment they reported.</summary>
internal sealed class TellPayerAboutPayment(
    IPaymentSubmissionRepository payments, IOrderReader orders, ICommerceEmails emails)
    : IDomainEventHandler<PaymentConfirmed>, IDomainEventHandler<PaymentRejected>
{
    public async Task Handle(PaymentConfirmed domainEvent, CancellationToken cancellationToken)
    {
        if (await LoadAsync(domainEvent.SubmissionId, cancellationToken) is not ({ } payment, { } o))
        {
            return;
        }

        var paid = o.Order.Status == OrderStatus.Paid;
        await emails.SendPaymentConfirmedAsync(
            new EmailAddress(o.Payer.Email, o.Payer.Name), o.Order.Reference, payment.ConfirmedAmount ?? payment.Amount,
            paid ? null : o.Order.Balance, o.Order.Id, cancellationToken);
    }

    public async Task Handle(PaymentRejected domainEvent, CancellationToken cancellationToken)
    {
        if (await LoadAsync(domainEvent.SubmissionId, cancellationToken) is not ({ } payment, { } o))
        {
            return;
        }

        await emails.SendPaymentRejectedAsync(
            new EmailAddress(o.Payer.Email, o.Payer.Name), o.Order.Reference, payment.Code, payment.RejectionReason ?? string.Empty, o.Order.Id, cancellationToken);
    }

    private async Task<(PaymentSubmission Payment, OrderWithPeople Order)?> LoadAsync(Guid id, CancellationToken cancellationToken) =>
        await payments.FindAsync(id, cancellationToken) is { } payment && await orders.FindAsync(payment.OrderId, cancellationToken) is { } o
            ? (payment, o)
            : null;
}

/// <summary>Reminds the people who check payments when one is overdue.</summary>
internal sealed class TellFinancePaymentOverdue(
    IPaymentSubmissionRepository payments, IOrderReader orders, IFinanceContacts finance, ICommerceEmails emails)
    : IDomainEventHandler<PaymentCheckOverdue>
{
    public async Task Handle(PaymentCheckOverdue domainEvent, CancellationToken cancellationToken)
    {
        if (await payments.FindAsync(domainEvent.SubmissionId, cancellationToken) is not { Status: PaymentSubmissionStatus.Submitted } payment
            || await orders.FindAsync(payment.OrderId, cancellationToken) is not { } o)
        {
            return;
        }

        foreach (var (userId, email) in await finance.PaymentCheckersAsync(cancellationToken))
        {
            if (userId != payment.SubmittedBy && userId != o.Payer.Id && userId != o.For.Id)
            {
                await emails.SendPaymentOverdueAsync(email, o.Order.Reference, payment.Amount, payment.Code, payment.CheckBy, o.Order.Id, cancellationToken);
            }
        }
    }
}
