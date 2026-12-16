using Phronesis.Application.Abstractions;
using Phronesis.Application.Administration;
using Phronesis.Domain.Commerce;
using Phronesis.Domain.Common;

namespace Phronesis.Application.Commerce;

/// <summary>
/// The way invoices are paid, behind one contract (D-004, P7.9). At launch it is <c>ManualPaybillProvider</c>: the
/// payer pays the Paybill with the invoice reference as the account, reports it, and finance checks it against the
/// statement. Later a Daraja STK Push provider asks the payer's phone to pay and confirms from M-PESA's callback;
/// both end in the same <see cref="PaymentSettlement"/>. Every provider passes the same contract tests.
/// </summary>
public interface IPaymentProvider
{
    /// <summary>A stable name for the provider, e.g. <c>manual-paybill</c>.</summary>
    string Name { get; }

    /// <summary>Whether payments can be taken now. Nothing can be sold while this is false.</summary>
    bool IsAvailable { get; }

    /// <summary>
    /// Whether payers report payments themselves ("I've paid") for finance to check. Payments a provider confirms
    /// itself (<see cref="ReadNotice"/>) need no report.
    /// </summary>
    bool TakesReportedPayments { get; }

    /// <summary>
    /// How to pay what is still owed on an order: the Paybill, with the invoice reference as the account. Null when
    /// the order isn't open for payment at <paramref name="at"/> or payments aren't set up.
    /// </summary>
    PaybillInstructions? InstructionsFor(Order order, DateTimeOffset at);

    /// <summary>
    /// Asks the payer's phone to pay the balance (an STK Push). The payment is confirmed later by its notice.
    /// Fails with <c>commerce.payment_request_not_offered</c> where the provider can't ask.
    /// </summary>
    Task<Result<PaymentRequested>> RequestAsync(Order order, string phone, DateTimeOffset at, CancellationToken cancellationToken);

    /// <summary>
    /// Reads, and checks the authenticity of, a provider's notice that a payment happened (Daraja's callback).
    /// Anything not proven to come from the provider is refused with <c>commerce.notice_not_accepted</c>, never
    /// read as a payment.
    /// </summary>
    Result<ProviderPayment> ReadNotice(ProviderNotice notice);
}

/// <summary>A request sent to the payer's phone: the provider's id for it, to match its notice.</summary>
public sealed record PaymentRequested(string RequestId, string Account, decimal Amount);

/// <summary>A notice as the provider sent it: its raw body and headers, unread.</summary>
public sealed record ProviderNotice(string Body, IReadOnlyDictionary<string, string> Headers);

/// <summary>A payment a provider vouches for: M-PESA code, the account (invoice reference), the amount and phone, and when.</summary>
public sealed record ProviderPayment(string Code, string Account, decimal Amount, string Phone, DateTimeOffset PaidAt);

public static class PaymentProviderErrors
{
    public static readonly Error RequestNotOffered = Error.Conflict(
        "commerce.payment_request_not_offered", "Paying from a prompt on your phone isn't available yet. Pay the Paybill and tell us the M-PESA code.");

    public static readonly Error NoticeNotAccepted = Error.Forbidden("commerce.notice_not_accepted", "This payment notice isn't accepted.");

    public static readonly Error ReportsNotTaken = Error.Conflict(
        "commerce.reports_not_taken", "Payments are confirmed by M-PESA directly; there is nothing to report.");

    public static readonly Error NotOpen = Error.Conflict("commerce.order_not_payable", "This order was already paid or cancelled.");
}

/// <summary>
/// What happens when a payment is confirmed, whoever confirms it: finance after checking the statement (P7.5), or
/// later a provider's verified notice. Records it on the order and, once the order is paid, starts the plans bought
/// as subscriptions with their entitlements, grants each store paper bought (P7.14) and completes a teacher's
/// onboarding fee, all in the caller's transaction. Returns what was activated, for the audit trail.
/// </summary>
public sealed class PaymentSettlement(
    IPaymentSubmissionRepository payments, ISubscriptionRepository subscriptions, EntitlementLedger ledger, People.ITeacherRepository teachers,
    IPlatformConfiguration platform, IMarkingSchemeRequestRepository schemeRequests)
{
    public async Task<Result<IReadOnlyList<object>>> ConfirmAsync(
        PaymentSubmission payment, Order order, decimal amount, string? differenceReason, Guid confirmedBy, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (payment.OrderId != order.Id)
        {
            throw new ArgumentException("The payment is for a different order.", nameof(payment));
        }

        var confirmed = payment.Confirm(amount, confirmedBy, now);
        if (confirmed.IsFailure)
        {
            return confirmed.Error;
        }

        var recorded = order.RecordPayment(
            amount, differenceReason, await payments.OthersPendingAsync(order.Id, payment.Id, cancellationToken), now,
            await platform.InvoiceValidityAsync(cancellationToken));
        if (recorded.IsFailure)
        {
            return recorded.Error;
        }

        var started = new List<object>();
        if (!recorded.Value)
        {
            return Result.Success<IReadOnlyList<object>>(started);
        }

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

        // Store papers are held for good (unless refunded) by the learner they were bought for and, when a guardian
        // paid, by the guardian too: the papers appear in both libraries (decisions §6.7).
        var holders = order.PayerId == order.ForUserId ? [order.ForUserId] : new[] { order.ForUserId, order.PayerId };
        var papers = order.Items.Where(i => i.Type == OrderItemType.StoreProduct).SelectMany(i => i.PaperIds ?? []).Distinct().ToList();
        foreach (var holder in holders)
        {
            foreach (var paper in papers)
            {
                var granted = ledger.Grant(
                    holder, EntitlementCatalogue.StorePaper(paper), null, null, now, null, EntitlementSource.Purchase, order.Id, null, null);
                if (granted.IsFailure)
                {
                    return granted.Error;
                }
            }
        }

        if (papers.Count > 0)
        {
            started.Add(new { Papers = papers, Holders = holders });
        }

        // A paid marking-scheme invoice releases the scheme to the requester (P7.16).
        foreach (var item in order.Items.Where(i => i.Type == OrderItemType.MarkingScheme))
        {
            foreach (var scheme in item.PaperIds ?? [])
            {
                var granted = ledger.Grant(
                    order.ForUserId, EntitlementCatalogue.StorePaper(scheme), null, null, now, null, EntitlementSource.Purchase, order.Id, null, null);
                if (granted.IsFailure)
                {
                    return granted.Error;
                }
            }

            if (await schemeRequests.FindAsync(item.ReferenceId, cancellationToken) is { } request)
            {
                request.Paid(now);
                started.Add(new { MarkingSchemeRequest = request.Id, request.Status });
            }
        }

        // The onboarding fee completes a teacher's onboarding (P7.7): Active at once if the agreement is accepted.
        if (order.Items.Any(i => i.Type == OrderItemType.Fee && i.Code == Fee.CodeOf(FeeKind.TeacherOnboarding))
            && await teachers.FindProfileByUserAsync(order.ForUserId, cancellationToken) is { } teacher)
        {
            teacher.RecordOnboardingFee(now);
            started.Add(new { Teacher = teacher.UserId, teacher.Status });
        }

        return Result.Success<IReadOnlyList<object>>(started);
    }
}
