using System.Text.RegularExpressions;
using Phronesis.Domain.Common;

namespace Phronesis.Domain.Commerce;

/// <summary>A payer reported a payment: finance is told at once (P7.4).</summary>
public sealed record PaymentSubmitted(Guid SubmissionId, Guid OrderId, DateTimeOffset At) : DomainEvent(At);

/// <summary>Finance confirmed a reported payment.</summary>
public sealed record PaymentConfirmed(Guid SubmissionId, Guid OrderId, DateTimeOffset At) : DomainEvent(At);

/// <summary>Finance rejected a reported payment, with a reason the payer sees.</summary>
public sealed record PaymentRejected(Guid SubmissionId, Guid OrderId, DateTimeOffset At) : DomainEvent(At);

/// <summary>A reported payment passed its time to be checked (O-09) without a decision.</summary>
public sealed record PaymentCheckOverdue(Guid SubmissionId, Guid OrderId, DateTimeOffset At) : DomainEvent(At);

public enum PaymentSubmissionStatus
{
    /// <summary>Waiting for finance to check the code against the Paybill statement.</summary>
    Submitted,

    Confirmed,

    Rejected,
}

/// <summary>A screenshot or statement the payer attached, stored privately.</summary>
public sealed record PaymentProof(string Key, string ContentType, string FileName, long SizeBytes);

/// <summary>
/// The payer's report of an M-PESA payment against an invoice (P7.4): the transaction code, amount, phone and
/// time, with optional proof. A code belongs to one payment across the whole system: only a rejected submission
/// frees it, so a mistyped one can be sent again.
/// </summary>
public sealed partial class PaymentSubmission : AggregateRoot
{
    public const decimal MaxAmount = 1_000_000m;

    private PaymentSubmission()
    {
    }

    public Guid OrderId { get; private set; }

    public Guid SubmittedBy { get; private set; }

    /// <summary>The M-PESA transaction code, upper case, e.g. <c>SKL4ABCD12</c>.</summary>
    public string Code { get; private set; } = string.Empty;

    public decimal Amount { get; private set; }

    /// <summary>The phone the payment came from, as <c>+2547…</c>.</summary>
    public string Phone { get; private set; } = string.Empty;

    public DateTimeOffset PaidAt { get; private set; }

    public PaymentProof? Proof { get; private set; }

    public PaymentSubmissionStatus Status { get; private set; }

    public DateTimeOffset SubmittedAt { get; private set; }

    /// <summary>What finance found on the statement (may differ from what the payer typed).</summary>
    public decimal? ConfirmedAmount { get; private set; }

    public DateTimeOffset? DecidedAt { get; private set; }

    public Guid? DecidedBy { get; private set; }

    public string? RejectionReason { get; private set; }

    /// <summary>When finance was reminded that it is overdue (once).</summary>
    public DateTimeOffset? RemindedAt { get; private set; }

    /// <summary>When it should be checked by (O-09): 4 working hours after it was reported.</summary>
    public DateTimeOffset CheckBy => PaymentSla.CheckBy(SubmittedAt);

    /// <summary>Upper case, spaces removed, e.g. " skl4 abcd12 " → "SKL4ABCD12"; null when it isn't an M-PESA code.</summary>
    public static string? NormalizeCode(string? code)
    {
        var text = (code ?? string.Empty).Replace(" ", string.Empty, StringComparison.Ordinal).Trim().ToUpperInvariant();
        return MpesaCode().IsMatch(text) ? text : null;
    }

    /// <summary>
    /// Checks what the payer typed. <paramref name="issuedAt"/> bounds the time: nobody pays an invoice before it
    /// exists (a few minutes allowed for clocks), nor in the future.
    /// </summary>
    public static Result<PaymentSubmission> Submit(
        Guid orderId, Guid submittedBy, string? code, decimal amount, string? phone, DateTimeOffset paidAt,
        DateTimeOffset issuedAt, PaymentProof? proof, DateTimeOffset at)
    {
        var errors = new Dictionary<string, string[]>();
        var normalized = NormalizeCode(code);
        if (normalized is null)
        {
            errors["code"] = ["Enter the 10-character M-PESA code from your confirmation message, e.g. SKL4ABCD12."];
        }

        if (amount is < 1 or > MaxAmount || amount != decimal.Truncate(amount))
        {
            errors["amount"] = ["Enter the amount you paid, in whole shillings."];
        }

        var number = KenyanPhoneNumber.Normalize(phone);
        if (number is null)
        {
            errors["phone"] = ["Enter the Kenyan mobile number you paid from, e.g. 0712 345 678."];
        }

        var slack = TimeSpan.FromMinutes(10);
        if (paidAt > at + slack)
        {
            errors["paidAt"] = ["That time is in the future."];
        }
        else if (paidAt < issuedAt - slack)
        {
            errors["paidAt"] = ["That's before this invoice was issued. Check the time on your M-PESA message."];
        }

        if (errors.Count > 0)
        {
            return Result.Failure<PaymentSubmission>(new ValidationError(errors));
        }

        var submission = new PaymentSubmission
        {
            OrderId = orderId,
            SubmittedBy = submittedBy,
            Code = normalized!,
            Amount = amount,
            Phone = number!,
            PaidAt = paidAt,
            Proof = proof,
            Status = PaymentSubmissionStatus.Submitted,
            SubmittedAt = at,
        };
        submission.Raise(new PaymentSubmitted(submission.Id, orderId, at));
        return submission;
    }

    /// <summary>Attaches the stored proof once the report itself is valid.</summary>
    public void AttachProof(PaymentProof proof)
    {
        if (Status != PaymentSubmissionStatus.Submitted || Proof is not null)
        {
            throw new InvalidOperationException("Proof is attached once, while the payment is being checked.");
        }

        Proof = proof;
    }

    public Result Confirm(decimal amount, Guid by, DateTimeOffset at)
    {
        if (Status != PaymentSubmissionStatus.Submitted)
        {
            return Result.Failure(Decided);
        }

        if (amount is < 1 or > MaxAmount || amount != decimal.Truncate(amount))
        {
            return Result.Failure(new ValidationError(new Dictionary<string, string[]> { ["amount"] = ["Enter the amount received, in whole shillings."] }));
        }

        Status = PaymentSubmissionStatus.Confirmed;
        ConfirmedAmount = amount;
        DecidedAt = at;
        DecidedBy = by;
        Raise(new PaymentConfirmed(Id, OrderId, at));
        return Result.Success();
    }

    public Result Reject(string? reason, Guid by, DateTimeOffset at)
    {
        if (Status != PaymentSubmissionStatus.Submitted)
        {
            return Result.Failure(Decided);
        }

        var text = reason?.Trim() ?? string.Empty;
        if (text.Length is 0 or > 500)
        {
            return Result.Failure(new ValidationError(new Dictionary<string, string[]>
            {
                ["reason"] = ["Say why, in up to 500 characters, e.g. the code isn't on the Paybill statement. The payer sees it."],
            }));
        }

        Status = PaymentSubmissionStatus.Rejected;
        RejectionReason = text;
        DecidedAt = at;
        DecidedBy = by;
        Raise(new PaymentRejected(Id, OrderId, at));
        return Result.Success();
    }

    /// <summary>Raises the overdue reminder once, if it is still waiting past its time.</summary>
    public bool RemindIfOverdue(DateTimeOffset at)
    {
        if (Status != PaymentSubmissionStatus.Submitted || RemindedAt is not null || at < CheckBy)
        {
            return false;
        }

        RemindedAt = at;
        Raise(new PaymentCheckOverdue(Id, OrderId, at));
        return true;
    }

    private static readonly Error Decided = Error.Conflict("commerce.payment_decided", "This payment has already been confirmed or rejected.");

    /// <summary>The same report again (a double tap, a retry after a dropped connection).</summary>
    public bool IsSameAs(Guid orderId, string code, Guid submittedBy) =>
        OrderId == orderId && Code == code && SubmittedBy == submittedBy;

    // M-PESA transaction codes: 10 letters and digits, starting with a letter.
    [GeneratedRegex("^[A-Z][A-Z0-9]{9}$")]
    private static partial Regex MpesaCode();
}
