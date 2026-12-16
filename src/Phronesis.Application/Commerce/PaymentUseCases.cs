using Phronesis.Application.Abstractions;
using Phronesis.Application.Administration;
using Phronesis.Application.Authorization;
using Phronesis.Application.Notifications;
using Phronesis.Domain.Commerce;
using Phronesis.Domain.Common;
using Phronesis.Domain.Notifications;

namespace Phronesis.Application.Commerce;

public interface IPaymentSubmissionRepository
{
    void Add(PaymentSubmission submission);

    Task<PaymentSubmission?> FindAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The submission holding this code: any not rejected.</summary>
    Task<PaymentSubmission?> HoldingCodeAsync(string code, CancellationToken cancellationToken);

    /// <summary>An order's submissions, newest first.</summary>
    Task<IReadOnlyList<PaymentSubmission>> ForOrderAsync(Guid orderId, CancellationToken cancellationToken);

    /// <summary>Whether the order has another submission still waiting to be checked.</summary>
    Task<bool> OthersPendingAsync(Guid orderId, Guid except, CancellationToken cancellationToken);

    /// <summary>Submissions still waiting, not yet reminded about, reported before <paramref name="before"/>, oldest first.</summary>
    Task<IReadOnlyList<PaymentSubmission>> WaitingSinceAsync(DateTimeOffset before, int limit, CancellationToken cancellationToken);
}

/// <summary>Who checks reported payments: the finance admins, or the super admins while there are none.</summary>
public interface IFinanceContacts
{
    Task<IReadOnlyList<(Guid UserId, EmailAddress Email)>> PaymentCheckersAsync(CancellationToken cancellationToken);
}

/// <summary>Short text for commerce notices.</summary>
public static class CommerceText
{
    public static string Kes(decimal amount) => "KES " + amount.ToString("#,##0", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>"16 Dec 2026, 4:00 pm EAT".</summary>
    public static string When(DateTimeOffset at) =>
        at.ToOffset(TimeSpan.FromHours(3)).ToString("d MMM yyyy, h:mm tt", System.Globalization.CultureInfo.InvariantCulture)
            .Replace("AM", "am", StringComparison.Ordinal).Replace("PM", "pm", StringComparison.Ordinal) + " EAT";
}

public interface ICommerceEmails
{
    Task SendPaymentToCheckAsync(EmailAddress to, NoticeText text, Guid orderId, CancellationToken cancellationToken);

    Task SendPaymentOverdueAsync(EmailAddress to, NoticeText text, Guid orderId, CancellationToken cancellationToken);

    /// <param name="paidInFull">False after a part payment.</param>
    Task SendPaymentConfirmedAsync(EmailAddress to, NoticeText text, bool paidInFull, Guid orderId, CancellationToken cancellationToken);

    Task SendPaymentRejectedAsync(EmailAddress to, NoticeText text, string reason, Guid orderId, CancellationToken cancellationToken);

    /// <summary>Store papers bought on an order are ready in the buyer's purchases (P7.14).</summary>
    Task SendPapersReadyAsync(EmailAddress to, NoticeText text, IReadOnlyList<string> products, CancellationToken cancellationToken);

    Task SendRefundAsync(EmailAddress to, NoticeText text, string reason, Guid orderId, CancellationToken cancellationToken);

    /// <summary>A subscription notice to its holder or payer; the button opens <paramref name="path"/> in the web app.</summary>
    Task SendSubscriptionNoticeAsync(EmailAddress to, string subject, string message, string? note, string button, string path, CancellationToken cancellationToken);
}

public sealed record PaymentSubmissionView(
    Guid Id, Guid OrderId, string Code, decimal Amount, string Phone, DateTimeOffset PaidAt, DateTimeOffset SubmittedAt,
    PaymentSubmissionStatus Status, string? ProofName, DateTimeOffset CheckBy, decimal? ConfirmedAmount, DateTimeOffset? DecidedAt,
    string? RejectionReason)
{
    public static PaymentSubmissionView Of(PaymentSubmission s) =>
        new(s.Id, s.OrderId, s.Code, s.Amount, s.Phone, s.PaidAt, s.SubmittedAt, s.Status, s.Proof?.FileName, s.CheckBy,
            s.ConfirmedAmount, s.DecidedAt, s.RejectionReason);
}

public static class PaymentErrors
{
    public static readonly Error CodeUsed = Error.Conflict(
        "commerce.code_already_used", "This M-PESA code has already been reported for a payment. Check the code on your M-PESA message.");

    public static readonly Error NotFound = Error.NotFound("commerce.payment_not_found", "There is no such payment.");

    public static readonly Error NoProof = Error.NotFound("commerce.no_proof", "No proof was attached to this payment.");
}

/// <summary>
/// "I've paid" (P7.4): the payer, or the person the order is for, reports an M-PESA payment against the invoice.
/// Reporting the same code for the same order again returns the first report; a code reported for anything else
/// is refused. Finance is told by email at once.
/// </summary>
[Audited("payments.submit")]
public sealed record SubmitPayment(Guid OrderId, string Code, decimal Amount, string Phone, DateTimeOffset PaidAt, Stream? Proof, string? ProofName)
    : ICommand<PaymentSubmissionView>;

internal sealed class SubmitPaymentHandler(
    IOrderRepository orders, IPaymentSubmissionRepository payments, IPaymentProvider provider, IFileStorage storage, IAuditTrail audit,
    ICurrentUser user, IClock clock)
    : ICommandHandler<SubmitPayment, PaymentSubmissionView>
{
    public async Task<Result<PaymentSubmissionView>> Handle(SubmitPayment command, CancellationToken cancellationToken)
    {
        var me = user.RequiredUserId;
        if (await orders.FindAsync(command.OrderId, cancellationToken) is not { } order || (order.PayerId != me && order.ForUserId != me))
        {
            return OrderErrors.NotFound;
        }

        if (!provider.TakesReportedPayments)
        {
            return PaymentProviderErrors.ReportsNotTaken;
        }

        if (PaymentSubmission.NormalizeCode(command.Code) is { } code && await payments.HoldingCodeAsync(code, cancellationToken) is { } holder)
        {
            return holder.IsSameAs(order.Id, code, me) ? PaymentSubmissionView.Of(holder) : PaymentErrors.CodeUsed;
        }

        var now = clock.UtcNow;
        var submitted = PaymentSubmission.Submit(order.Id, me, command.Code, command.Amount, command.Phone, command.PaidAt, order.IssuedAt, null, now);
        if (submitted.IsFailure)
        {
            return submitted.Error;
        }

        var reported = order.PaymentReported(command.PaidAt);
        if (reported.IsFailure)
        {
            return reported.Error;
        }

        var submission = submitted.Value;
        if (command.Proof is not null)
        {
            var stored = await storage.SaveAsync(command.Proof, command.ProofName ?? "proof", UploadPolicy.PaymentProof, cancellationToken);
            if (stored.IsFailure)
            {
                return new ValidationError(new Dictionary<string, string[]> { ["proof"] = [stored.Error.Message] });
            }

            submission.AttachProof(new PaymentProof(stored.Value.Key, stored.Value.ContentType, stored.Value.OriginalName, stored.Value.SizeBytes));
        }

        payments.Add(submission);
        audit.Record("payments.submit", nameof(PaymentSubmission), submission.Id.ToString(), after: new
        {
            order.Reference, submission.Code, submission.Amount, submission.Phone, submission.PaidAt, Proof = submission.Proof?.FileName,
        });
        return PaymentSubmissionView.Of(submission);
    }
}

/// <summary>The payments reported against one of your orders.</summary>
public sealed record ListMyOrderPayments(Guid OrderId) : IQuery<IReadOnlyList<PaymentSubmissionView>>;

internal sealed class ListMyOrderPaymentsHandler(IOrderRepository orders, IPaymentSubmissionRepository payments, ICurrentUser user)
    : IQueryHandler<ListMyOrderPayments, IReadOnlyList<PaymentSubmissionView>>
{
    public async Task<Result<IReadOnlyList<PaymentSubmissionView>>> Handle(ListMyOrderPayments query, CancellationToken cancellationToken)
    {
        var me = user.RequiredUserId;
        if (await orders.FindAsync(query.OrderId, cancellationToken) is not { } order || (order.PayerId != me && order.ForUserId != me))
        {
            return OrderErrors.NotFound;
        }

        return Result.Success<IReadOnlyList<PaymentSubmissionView>>(
            (await payments.ForOrderAsync(order.Id, cancellationToken)).Select(PaymentSubmissionView.Of).ToList());
    }
}

/// <summary>Staff: the payments reported against any order.</summary>
public sealed record ListOrderPayments(Guid OrderId) : IQuery<IReadOnlyList<PaymentSubmissionView>>;

internal sealed class ListOrderPaymentsHandler(IOrderRepository orders, IPaymentSubmissionRepository payments)
    : IQueryHandler<ListOrderPayments, IReadOnlyList<PaymentSubmissionView>>
{
    public async Task<Result<IReadOnlyList<PaymentSubmissionView>>> Handle(ListOrderPayments query, CancellationToken cancellationToken) =>
        await orders.FindAsync(query.OrderId, cancellationToken) is null
            ? OrderErrors.NotFound
            : Result.Success<IReadOnlyList<PaymentSubmissionView>>((await payments.ForOrderAsync(query.OrderId, cancellationToken)).Select(PaymentSubmissionView.Of).ToList());
}

public sealed record PaymentProofFile(string Key, string ContentType, string FileName);

/// <summary>Staff open the proof a payer attached. Each opening is audited.</summary>
[Audited("payments.open_proof")]
public sealed record OpenPaymentProof(Guid Id) : ICommand<PaymentProofFile>;

internal sealed class OpenPaymentProofHandler(IPaymentSubmissionRepository payments, IAuditTrail audit) : ICommandHandler<OpenPaymentProof, PaymentProofFile>
{
    public async Task<Result<PaymentProofFile>> Handle(OpenPaymentProof command, CancellationToken cancellationToken)
    {
        if (await payments.FindAsync(command.Id, cancellationToken) is not { } submission)
        {
            return PaymentErrors.NotFound;
        }

        if (submission.Proof is not { } proof)
        {
            return PaymentErrors.NoProof;
        }

        audit.Record("payments.open_proof", nameof(PaymentSubmission), submission.Id.ToString());
        return new PaymentProofFile(proof.Key, proof.ContentType, proof.FileName);
    }
}

/// <summary>After commit: every reported payment is emailed to the people who check payments (P7.4), never to the reporter.</summary>
internal sealed class TellFinanceAboutPayment(
    IPaymentSubmissionRepository payments, IOrderReader orders, IFinanceContacts finance, ICommerceEmails emails, INotifier notifier,
    IPlatformConfiguration platform)
    : IDomainEventHandler<PaymentSubmitted>
{
    public async Task Handle(PaymentSubmitted domainEvent, CancellationToken cancellationToken)
    {
        if (await payments.FindAsync(domainEvent.SubmissionId, cancellationToken) is not { } submission
            || await orders.FindAsync(submission.OrderId, cancellationToken) is not { } order)
        {
            return;
        }

        var text = (await platform.WordingsAsync(cancellationToken)).Of(
            NoticeTemplates.PaymentSubmitted, ("reference", order.Order.Reference), ("amount", CommerceText.Kes(submission.Amount)), ("payer", order.Payer.Name),
            ("code", submission.Code));
        foreach (var (userId, email) in await finance.PaymentCheckersAsync(cancellationToken))
        {
            if (userId != submission.SubmittedBy)
            {
                await notifier.TellAsync(
                    domainEvent, "payments.payment_submitted", userId, NotificationTopic.Payments, text.Title, text.Message, $"/staff/orders/{order.Order.Id}",
                    ct => emails.SendPaymentToCheckAsync(email, text, order.Order.Id, ct),
                    cancellationToken);
            }
        }
    }
}
