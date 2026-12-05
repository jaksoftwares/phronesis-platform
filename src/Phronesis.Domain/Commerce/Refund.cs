using Phronesis.Domain.Common;

namespace Phronesis.Domain.Commerce;

public sealed record RefundRecorded(Guid RefundId, Guid OrderId, DateTimeOffset At) : DomainEvent(At);

/// <summary>
/// Money finance sent back on M-PESA for an order (P7.8). Refunds are made outside the platform (O-03) and recorded
/// here with the M-PESA code of the reversal or transfer, so the statement reconciles. Recording one may also end
/// what the order bought.
/// </summary>
public sealed class Refund : AggregateRoot
{
    public const int MaxReasonLength = 500;

    private Refund()
    {
    }

    public Guid OrderId { get; private set; }

    public decimal Amount { get; private set; }

    public string Reason { get; private set; } = string.Empty;

    /// <summary>The M-PESA code of the reversal or transfer, as it appears on the Paybill statement.</summary>
    public string Code { get; private set; } = string.Empty;

    /// <summary>When the money was sent.</summary>
    public DateTimeOffset RefundedAt { get; private set; }

    /// <summary>Whether what the order bought was ended with it.</summary>
    public bool EndedAccess { get; private set; }

    public Guid RecordedBy { get; private set; }

    public DateTimeOffset RecordedAt { get; private set; }

    /// <summary>
    /// Records a refund against <paramref name="order"/> and adds it to the order's refunded total. No more than was
    /// paid and not yet refunded can be refunded.
    /// </summary>
    public static Result<Refund> Record(
        Order order, decimal amount, string? reason, string? code, DateTimeOffset refundedAt, bool endAccess, Guid by, DateTimeOffset at)
    {
        var errors = new Dictionary<string, string[]>();
        var refundable = order.AmountPaid - order.AmountRefunded;
        if (refundable <= 0)
        {
            return Result.Failure<Refund>(Error.Conflict("commerce.nothing_to_refund", "Nothing has been paid on this order that isn't already refunded."));
        }

        if (amount < 1 || amount != decimal.Truncate(amount))
        {
            errors["amount"] = ["Enter the amount refunded, in whole shillings."];
        }
        else if (amount > refundable)
        {
            errors["amount"] = [$"At most {order.Currency} {refundable:#,##0} can be refunded on this order."];
        }

        var text = reason?.Trim() ?? string.Empty;
        if (text.Length is 0 or > MaxReasonLength)
        {
            errors["reason"] = [$"Say why, in up to {MaxReasonLength} characters. The payer sees it."];
        }

        if (PaymentSubmission.NormalizeCode(code) is not { } normalized)
        {
            errors["code"] = ["Enter the 10-character M-PESA code of the refund, e.g. SKL4ABCD12."];
            normalized = string.Empty;
        }

        if (refundedAt > at + TimeSpan.FromMinutes(10))
        {
            errors["refundedAt"] = ["That time is in the future."];
        }
        else if (refundedAt < order.IssuedAt)
        {
            errors["refundedAt"] = ["That's before the invoice was issued. Check the time on the M-PESA message."];
        }

        if (errors.Count > 0)
        {
            return Result.Failure<Refund>(new ValidationError(errors));
        }

        order.RecordRefund(amount);
        var refund = new Refund
        {
            OrderId = order.Id,
            Amount = amount,
            Reason = text,
            Code = normalized,
            RefundedAt = refundedAt,
            EndedAccess = endAccess,
            RecordedBy = by,
            RecordedAt = at,
        };
        refund.Raise(new RefundRecorded(refund.Id, order.Id, at));
        return refund;
    }
}
