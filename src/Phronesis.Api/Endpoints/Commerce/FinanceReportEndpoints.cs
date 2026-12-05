using System.Text;
using Microsoft.AspNetCore.Mvc;
using Phronesis.Api.Authorization;
using Phronesis.Api.Errors;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Commerce;
using Phronesis.Domain.Common;

namespace Phronesis.Api.Endpoints.Commerce;

/// <param name="Amount">Whole shillings, no more than was paid and not yet refunded.</param>
/// <param name="Code">The M-PESA code of the reversal or transfer.</param>
/// <param name="RefundedAt">When the money was sent.</param>
/// <param name="EndAccess">Also cancel what the order bought (its plans) and revoke their access now.</param>
public sealed record RecordRefundRequest(decimal Amount, string Reason, string Code, DateTimeOffset RefundedAt, bool EndAccess);

/// <summary>Refunds, reconciliation and exports (P7.8).</summary>
internal sealed class FinanceReportEndpoints : IEndpointModule
{
    private const string CsvType = "text/csv";

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        api.MapGet("/admin/orders/{id:guid}/refunds", async (Guid id, IQueryHandler<ListOrderRefunds, IReadOnlyList<RefundView>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListOrderRefunds(id), ct)).ToOk())
            .WithTags("Staff Console: orders")
            .RequirePermission(Permissions.Orders.View)
            .WithName("ListOrderRefunds")
            .WithSummary("Refunds recorded on the order, oldest first")
            .Produces<IReadOnlyList<RefundView>>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        api.MapPost("/admin/orders/{id:guid}/refunds", async (Guid id, RecordRefundRequest body, ICommandHandler<RecordRefund, OrderView> handler, CancellationToken ct) =>
                (await handler.Handle(new RecordRefund(id, body.Amount, body.Reason, body.Code, body.RefundedAt, body.EndAccess), ct)).ToOk())
            .WithTags("Staff Console: orders")
            .RequirePermission(Permissions.Refunds.Record)
            .WithName("RecordRefund")
            .WithSummary("Record a refund made on M-PESA, optionally ending what the order bought. The payer is told. Not for your own orders")
            .Produces<OrderView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        var reports = api.MapGroup("/admin")
            .WithTags("Staff Console: finance reports")
            .RequirePermission(Permissions.FinanceReports.View);

        // Bearer-token API (no cookies), so antiforgery tokens add nothing.
        reports.MapPost("/reconciliation", async (
                IFormFile? statement, string? format, IQueryHandler<ReconcileStatement, ReconciliationReport> handler, HttpContext http, CancellationToken ct) =>
            {
                if (statement is null || statement.Length is 0 or > PaybillStatement.MaxBytes)
                {
                    return Result.Failure(new ValidationError(new Dictionary<string, string[]>
                    {
                        ["statement"] = ["Choose the statement CSV exported from the M-PESA organisation portal (up to 5 MB)."],
                    })).ToProblem();
                }

                string text;
                using (var reader = new StreamReader(statement.OpenReadStream(), Encoding.UTF8))
                {
                    text = await reader.ReadToEndAsync(ct);
                }

                var report = await handler.Handle(new ReconcileStatement(text), ct);
                if (report.IsFailure || !string.Equals(format, "csv", StringComparison.OrdinalIgnoreCase))
                {
                    return report.ToOk();
                }

                return CsvResult(ReconciliationCsv.Of(report.Value), http);
            })
            .DisableAntiforgery()
            .WithMetadata(new RequestSizeLimitAttribute(PaybillStatement.MaxBytes + (64 * 1024)))
            .WithName("ReconcileStatement")
            .WithSummary("Match an M-PESA Paybill statement (CSV) against confirmed payments and recorded refunds, problems first. format=csv downloads it")
            .Produces<ReconciliationReport>(StatusCodes.Status200OK, "application/json", CsvType)
            .ProducesValidationProblem();

        reports.MapGet("/finance-exports/{kind}", async (
                FinanceExport kind, DateOnly from, DateOnly to, IQueryHandler<ExportFinance, CsvFile> handler, HttpContext http, CancellationToken ct) =>
            {
                var file = await handler.Handle(new ExportFinance(kind, from, to), ct);
                return file.IsFailure ? file.ToProblem() : CsvResult(file.Value, http);
            })
            .WithName("ExportFinance")
            .WithSummary("Orders issued, payments reported or refunds recorded between two dates (EAT, both included, up to a year) as CSV")
            .Produces(StatusCodes.Status200OK, contentType: CsvType)
            .ProducesValidationProblem();
    }

    private static IResult CsvResult(CsvFile file, HttpContext http)
    {
        http.Response.Headers.CacheControl = "no-store, private";
        http.Response.Headers["X-Content-Type-Options"] = "nosniff";
        return Results.File(file.Content, CsvType + "; charset=utf-8", file.FileName);
    }
}
