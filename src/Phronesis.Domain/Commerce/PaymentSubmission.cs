using System.Text.RegularExpressions;
using Phronesis.Domain.Common;

namespace Phronesis.Domain.Commerce;

/// <summary>A payer reported a payment: finance is told at once (P7.4).</summary>
public sealed record PaymentSubmitted(Guid SubmissionId, Guid OrderId, DateTimeOffset At) : DomainEvent(At);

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

    /// <summary>The same report again (a double tap, a retry after a dropped connection).</summary>
    public bool IsSameAs(Guid orderId, string code, Guid submittedBy) =>
        OrderId == orderId && Code == code && SubmittedBy == submittedBy;

    // M-PESA transaction codes: 10 letters and digits, starting with a letter.
    [GeneratedRegex("^[A-Z][A-Z0-9]{9}$")]
    private static partial Regex MpesaCode();
}
