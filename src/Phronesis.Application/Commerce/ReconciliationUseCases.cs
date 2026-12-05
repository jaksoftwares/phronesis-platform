using System.Globalization;
using Phronesis.Application.Abstractions;
using Phronesis.Domain.Commerce;
using Phronesis.Domain.Common;

namespace Phronesis.Application.Commerce;

/// <summary>One completed line of an M-PESA Paybill statement (times are EAT on the statement).</summary>
public sealed record StatementLine(string Code, DateTimeOffset CompletedAt, decimal PaidIn, decimal Withdrawn, string Details, string? Account, string? OtherParty);

/// <summary>Reads the CSV statement exported from the M-PESA organisation portal.</summary>
public static class PaybillStatement
{
    public const int MaxBytes = 5 * 1024 * 1024;

    private static readonly TimeSpan Eat = TimeSpan.FromHours(3);

    private static readonly string[] TimeFormats =
    [
        "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm", "dd-MM-yyyy HH:mm:ss", "dd-MM-yyyy HH:mm", "dd/MM/yyyy HH:mm:ss", "dd/MM/yyyy HH:mm",
        "yyyy-MM-ddTHH:mm:ss", "d/M/yyyy H:mm:ss", "d/M/yyyy H:mm",
    ];

    public static readonly ValidationError NotAStatement = new(new Dictionary<string, string[]>
    {
        ["file"] = ["This doesn't look like an M-PESA Paybill statement. Export the statement as CSV from the M-PESA organisation portal; it needs the columns Receipt No., Completion Time, Paid In and Withdrawn."],
    });

    public static Result<IReadOnlyList<StatementLine>> Parse(string text)
    {
        var rows = Csv.Read(text.TrimStart('﻿'));
        var headerAt = -1;
        for (var i = 0; i < rows.Count && headerAt < 0; i++)
        {
            if (rows[i].Any(c => Normal(c) == "receiptno"))
            {
                headerAt = i;
            }
        }

        if (headerAt < 0)
        {
            return Result.Failure<IReadOnlyList<StatementLine>>(NotAStatement);
        }

        var header = rows[headerAt].Select(Normal).ToList();
        int Column(params string[] names) => header.FindIndex(h => names.Contains(h));
        var (code, time, paidIn, withdrawn) = (Column("receiptno"), Column("completiontime"), Column("paidin"), Column("withdrawn"));
        var (status, details, account, other) = (Column("transactionstatus"), Column("details"), Column("acno", "accountno", "accountnumber"), Column("otherpartyinfo"));
        if (time < 0 || paidIn < 0 || withdrawn < 0)
        {
            return Result.Failure<IReadOnlyList<StatementLine>>(NotAStatement);
        }

        var lines = new List<StatementLine>();
        foreach (var row in rows.Skip(headerAt + 1))
        {
            string Get(int index) => index >= 0 && index < row.Count ? row[index].Trim() : string.Empty;
            if (PaymentSubmission.NormalizeCode(Get(code)) is not { } receipt
                || (status >= 0 && !Get(status).Equals("Completed", StringComparison.OrdinalIgnoreCase))
                || !DateTime.TryParseExact(Get(time), TimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at))
            {
                continue;
            }

            lines.Add(new StatementLine(
                receipt, new DateTimeOffset(at, Eat), Amount(Get(paidIn)), Amount(Get(withdrawn)), Get(details),
                Get(account) is { Length: > 0 } a ? a : null, Get(other) is { Length: > 0 } o ? o : null));
        }

        return lines.Count == 0 ? Result.Failure<IReadOnlyList<StatementLine>>(NotAStatement) : lines;
    }

    private static decimal Amount(string text) =>
        decimal.TryParse(text.Replace(",", string.Empty, StringComparison.Ordinal), NumberStyles.Number, CultureInfo.InvariantCulture, out var v) ? Math.Abs(v) : 0;

    private static string Normal(string cell) => new(cell.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
}

public enum ReconciliationOutcome
{
    /// <summary>On the statement and confirmed for the same amount.</summary>
    Matched,

    /// <summary>On the statement and confirmed, but for a different amount.</summary>
    AmountDiffers,

    /// <summary>On the statement; the payer reported it and it is waiting to be checked.</summary>
    AwaitingCheck,

    /// <summary>On the statement, but finance rejected the report: check the rejection.</summary>
    ReportedButRejected,

    /// <summary>Money arrived that nobody reported: the account number may name the invoice.</summary>
    NotReported,

    /// <summary>Confirmed in Phronesis but not on the statement for its period: check before anything else.</summary>
    MissingFromStatement,

    RefundMatched,

    /// <summary>A reversal or payment out on the statement that no recorded refund carries.</summary>
    RefundNotRecorded,

    /// <summary>A refund recorded in Phronesis that the statement doesn't show.</summary>
    RefundMissingFromStatement,
}

public sealed record ReconciliationLine(
    ReconciliationOutcome Outcome, string Code, DateTimeOffset? At, decimal? StatementAmount, decimal? RecordedAmount, string? Account,
    string? Reference, Guid? OrderId, string? OtherParty);

/// <summary>The statement against what Phronesis recorded, problems first.</summary>
public sealed record ReconciliationReport(
    DateTimeOffset From, DateTimeOffset To, int StatementLines, decimal PaidIn, decimal Withdrawn, int Problems, IReadOnlyList<ReconciliationLine> Lines);

public sealed record RecordedPayment(string Code, PaymentSubmissionStatus Status, decimal Amount, decimal? ConfirmedAmount, DateTimeOffset PaidAt, Guid OrderId, string Reference);

public sealed record RecordedRefund(string Code, decimal Amount, DateTimeOffset RefundedAt, Guid OrderId, string Reference);

/// <summary>What finance reconciles and exports.</summary>
public interface IFinanceRecords
{
    /// <summary>Payments carrying any of <paramref name="codes"/>, and those confirmed as paid between the times.</summary>
    Task<IReadOnlyList<RecordedPayment>> PaymentsAsync(IReadOnlyCollection<string> codes, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken);

    Task<IReadOnlyList<RecordedRefund>> RefundsAsync(IReadOnlyCollection<string> codes, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken);

    /// <summary>Order ids by invoice number, for money that arrived without a report.</summary>
    Task<IReadOnlyDictionary<long, Guid>> OrdersAsync(IReadOnlyCollection<long> invoiceNumbers, CancellationToken cancellationToken);

    Task<IReadOnlyList<OrderWithPeople>> OrdersIssuedAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken);

    Task<IReadOnlyList<PaymentQueueItem>> PaymentsSubmittedAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken);

    Task<IReadOnlyList<(Refund Refund, string Reference)>> RefundsRecordedAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken);
}

/// <summary>
/// Reconciles an M-PESA Paybill statement with Phronesis (P7.8): every payment in is matched by its M-PESA code to a
/// confirmed payment, and every refund out to a recorded refund. Nothing is changed; finance acts on what it shows.
/// </summary>
public sealed record ReconcileStatement(string Text) : IQuery<ReconciliationReport>;

internal sealed class ReconcileStatementHandler(IFinanceRecords records) : IQueryHandler<ReconcileStatement, ReconciliationReport>
{
    private static readonly string[] RefundDetails = ["reversal", "business payment to", "customer payment", "b2c"];

    public async Task<Result<ReconciliationReport>> Handle(ReconcileStatement query, CancellationToken cancellationToken)
    {
        var parsed = PaybillStatement.Parse(query.Text);
        if (parsed.IsFailure)
        {
            return parsed.Error;
        }

        var statement = parsed.Value;
        var (from, to) = (statement.Min(l => l.CompletedAt), statement.Max(l => l.CompletedAt));
        var codes = statement.Select(l => l.Code).ToHashSet(StringComparer.Ordinal);
        var payments = (await records.PaymentsAsync(codes, from, to, cancellationToken)).ToLookup(p => p.Code, StringComparer.Ordinal);
        var refunds = (await records.RefundsAsync(codes, from, to, cancellationToken)).ToDictionary(r => r.Code, StringComparer.Ordinal);
        var accounts = statement.Where(l => l.PaidIn > 0 && !payments.Contains(l.Code))
            .Select(l => Order.ParseReference(l.Account)).OfType<long>().ToHashSet();
        var orders = accounts.Count == 0 ? new Dictionary<long, Guid>() : await records.OrdersAsync(accounts, cancellationToken);

        var lines = new List<ReconciliationLine>();
        foreach (var l in statement)
        {
            if (l.PaidIn > 0)
            {
                var reported = payments[l.Code].ToList();
                var confirmed = reported.FirstOrDefault(p => p.Status == PaymentSubmissionStatus.Confirmed);
                var pending = reported.FirstOrDefault(p => p.Status == PaymentSubmissionStatus.Submitted);
                var p = confirmed ?? pending ?? reported.FirstOrDefault();
                var outcome = p switch
                {
                    null => ReconciliationOutcome.NotReported,
                    { Status: PaymentSubmissionStatus.Confirmed } when p.ConfirmedAmount == l.PaidIn => ReconciliationOutcome.Matched,
                    { Status: PaymentSubmissionStatus.Confirmed } => ReconciliationOutcome.AmountDiffers,
                    { Status: PaymentSubmissionStatus.Submitted } => ReconciliationOutcome.AwaitingCheck,
                    _ => ReconciliationOutcome.ReportedButRejected,
                };
                var invoice = p is null ? Order.ParseReference(l.Account) : null;
                lines.Add(new ReconciliationLine(
                    outcome, l.Code, l.CompletedAt, l.PaidIn, p?.ConfirmedAmount ?? p?.Amount, l.Account,
                    p?.Reference ?? (invoice is { } n && orders.ContainsKey(n) ? Order.FormatReference(n) : null),
                    p?.OrderId ?? (invoice is { } m && orders.TryGetValue(m, out var id) ? id : null), l.OtherParty));
            }
            else if (l.Withdrawn > 0)
            {
                if (refunds.TryGetValue(l.Code, out var r))
                {
                    lines.Add(new ReconciliationLine(
                        r.Amount == l.Withdrawn ? ReconciliationOutcome.RefundMatched : ReconciliationOutcome.AmountDiffers,
                        l.Code, l.CompletedAt, l.Withdrawn, r.Amount, l.Account, r.Reference, r.OrderId, l.OtherParty));
                }
                else if (RefundDetails.Any(d => l.Details.Contains(d, StringComparison.OrdinalIgnoreCase)))
                {
                    lines.Add(new ReconciliationLine(
                        ReconciliationOutcome.RefundNotRecorded, l.Code, l.CompletedAt, l.Withdrawn, null, l.Account, null, null, l.OtherParty));
                }
            }
        }

        foreach (var p in payments.SelectMany(g => g).Where(p => p.Status == PaymentSubmissionStatus.Confirmed && !codes.Contains(p.Code)))
        {
            lines.Add(new ReconciliationLine(
                ReconciliationOutcome.MissingFromStatement, p.Code, p.PaidAt, null, p.ConfirmedAmount, null, p.Reference, p.OrderId, null));
        }

        foreach (var r in refunds.Values.Where(r => !codes.Contains(r.Code)))
        {
            lines.Add(new ReconciliationLine(
                ReconciliationOutcome.RefundMissingFromStatement, r.Code, r.RefundedAt, null, r.Amount, null, r.Reference, r.OrderId, null));
        }

        var ordered = lines
            .OrderBy(l => l.Outcome is ReconciliationOutcome.Matched or ReconciliationOutcome.RefundMatched)
            .ThenBy(l => l.At)
            .ToList();
        return new ReconciliationReport(
            from, to, statement.Count, statement.Sum(l => l.PaidIn), statement.Sum(l => l.Withdrawn),
            ordered.Count(l => l.Outcome is not (ReconciliationOutcome.Matched or ReconciliationOutcome.RefundMatched)), ordered);
    }
}

// ---------------------------------------------------------------- exports

public enum FinanceExport
{
    Orders,
    Payments,
    Refunds,
}

/// <summary>A CSV of orders issued, payments reported or refunds recorded in a period of up to a year (P7.8).</summary>
public sealed record ExportFinance(FinanceExport Kind, DateOnly From, DateOnly To) : IQuery<CsvFile>;

internal sealed class ExportFinanceHandler(IFinanceRecords records) : IQueryHandler<ExportFinance, CsvFile>
{
    private static readonly TimeSpan Eat = TimeSpan.FromHours(3);

    public async Task<Result<CsvFile>> Handle(ExportFinance query, CancellationToken cancellationToken)
    {
        if (query.To < query.From || query.To.DayNumber - query.From.DayNumber > 366)
        {
            return new ValidationError(new Dictionary<string, string[]> { ["to"] = ["Choose an end date on or after the start, at most a year later."] });
        }

        // Whole days in Kenyan time, both ends included.
        var from = new DateTimeOffset(query.From.ToDateTime(TimeOnly.MinValue), Eat);
        var to = new DateTimeOffset(query.To.AddDays(1).ToDateTime(TimeOnly.MinValue), Eat);
        var name = $"Phronesis {query.Kind.ToString().ToLowerInvariant()} {query.From:yyyy-MM-dd} to {query.To:yyyy-MM-dd}.csv";
        var content = query.Kind switch
        {
            FinanceExport.Orders => Csv.Write(
                ["Invoice", "Issued (EAT)", "Status", "Items", "Total (KES)", "Paid (KES)", "Refunded (KES)", "Payer", "Payer email", "For", "Paid at (EAT)", "Settlement note"],
                (await records.OrdersIssuedAsync(from, to, cancellationToken)).Select(o => (IReadOnlyList<string?>)
                [
                    o.Order.Reference, When(o.Order.IssuedAt), o.Order.StatusAt(DateTimeOffset.UtcNow).ToString(),
                    string.Join("; ", o.Order.Items.Select(i => i.Description)), Money(o.Order.Total), Money(o.Order.AmountPaid),
                    Money(o.Order.AmountRefunded), o.Payer.Name, o.Payer.Email, o.For.Name, o.Order.PaidAt is { } paid ? When(paid) : null,
                    o.Order.SettlementNote,
                ])),
            FinanceExport.Payments => Csv.Write(
                ["M-PESA code", "Invoice", "Paid at (EAT)", "Reported (EAT)", "Amount reported (KES)", "Phone", "Status", "Amount confirmed (KES)", "Decided (EAT)", "Rejection reason", "Payer"],
                (await records.PaymentsSubmittedAsync(from, to, cancellationToken)).Select(p => (IReadOnlyList<string?>)
                [
                    p.Payment.Code, p.Reference, When(p.Payment.PaidAt), When(p.Payment.SubmittedAt), Money(p.Payment.Amount), p.Payment.Phone,
                    p.Payment.Status.ToString(), p.Payment.ConfirmedAmount is { } c ? Money(c) : null,
                    p.Payment.DecidedAt is { } d ? When(d) : null, p.Payment.RejectionReason, p.PayerName,
                ])),
            _ => Csv.Write(
                ["M-PESA code", "Invoice", "Refunded at (EAT)", "Amount (KES)", "Reason", "Access ended", "Recorded (EAT)"],
                (await records.RefundsRecordedAsync(from, to, cancellationToken)).Select(r => (IReadOnlyList<string?>)
                [
                    r.Refund.Code, r.Reference, When(r.Refund.RefundedAt), Money(r.Refund.Amount), r.Refund.Reason,
                    r.Refund.EndedAccess ? "Yes" : "No", When(r.Refund.RecordedAt),
                ])),
        };
        return new CsvFile(name, content);
    }

    internal static string When(DateTimeOffset at) => at.ToOffset(Eat).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    internal static string Money(decimal amount) => amount.ToString("0.##", CultureInfo.InvariantCulture);
}

/// <summary>The reconciliation as a CSV, to keep with the month's books.</summary>
public static class ReconciliationCsv
{
    public static CsvFile Of(ReconciliationReport report) => new(
        $"Phronesis reconciliation {report.From.ToOffset(TimeSpan.FromHours(3)):yyyy-MM-dd} to {report.To.ToOffset(TimeSpan.FromHours(3)):yyyy-MM-dd}.csv",
        Csv.Write(
            ["Outcome", "M-PESA code", "Time (EAT)", "Statement (KES)", "Phronesis (KES)", "Account", "Invoice", "Other party"],
            report.Lines.Select(l => (IReadOnlyList<string?>)
            [
                l.Outcome.ToString(), l.Code, l.At is { } at ? ExportFinanceHandler.When(at) : null,
                l.StatementAmount is { } s ? ExportFinanceHandler.Money(s) : null, l.RecordedAmount is { } r ? ExportFinanceHandler.Money(r) : null,
                l.Account, l.Reference, l.OtherParty,
            ])));
}
