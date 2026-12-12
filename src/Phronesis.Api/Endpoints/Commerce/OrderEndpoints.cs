using Microsoft.AspNetCore.Mvc;
using Phronesis.Api.Authorization;
using Phronesis.Api.Errors;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Commerce;
using Phronesis.Application.Features;
using Phronesis.Domain.Commerce;
using Phronesis.Domain.Common;

namespace Phronesis.Api.Endpoints.Commerce;

/// <param name="PlanId">A plan on sale.</param>
/// <param name="ForLearnerId">A learner linked to you (their learner id); leave out to buy for yourself.</param>
public sealed record PlaceOrderRequest(Guid PlanId, Guid? ForLearnerId);

/// <param name="Amount">What the Paybill statement shows was received; defaults to what the payer reported.</param>
/// <param name="DifferenceReason">Needed to settle the order for a different total (an approved difference).</param>
public sealed record ConfirmPaymentRequest(decimal? Amount, string? DifferenceReason);

/// <param name="Reason">Shown to the payer.</param>
public sealed record RejectPaymentRequest(string Reason);

/// <summary>
/// Orders and invoices (P7.3). Buying opens an invoice numbered <c>PHX-…</c>, paid on M-PESA with that number as
/// the account (O-09); unpaid invoices expire. Finance sees every order.
/// </summary>
internal sealed class OrderEndpoints : IEndpointModule
{
    private const string Pdf = "application/pdf";

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        // Invoices and paying them serve plans and the exam papers store alike.
        var mine = api.MapGroup("/me/orders")
            .WithTags("Account: orders")
            .RequireAuthorization(Policies.Authenticated)
            .RequireAnyFeature(Features.Plans, Features.ExamStore);

        mine.MapPost("/", async (PlaceOrderRequest body, ICommandHandler<PlaceOrder, OrderView> handler, CancellationToken ct) =>
                (await handler.Handle(new PlaceOrder(body.PlanId, body.ForLearnerId), ct)).ToOk())
            .RequireFeature(Features.Plans)
            .WithName("PlaceOrder")
            .WithSummary("Buy a plan for yourself or a linked learner; returns the invoice with how to pay. Asking again returns the open one")
            .Produces<OrderView>()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        mine.MapGet("/", async (IQueryHandler<ListMyOrders, IReadOnlyList<OrderView>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListMyOrders(), ct)).ToOk())
            .WithName("ListMyOrders")
            .WithSummary("Orders you placed or that were placed for you, newest first")
            .Produces<IReadOnlyList<OrderView>>();

        mine.MapGet("/{id:guid}", async (Guid id, IQueryHandler<GetMyOrder, OrderView> handler, CancellationToken ct) =>
                (await handler.Handle(new GetMyOrder(id), ct)).ToOk())
            .WithName("GetMyOrder")
            .WithSummary("One of your orders, with how to pay while it is open")
            .Produces<OrderView>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        mine.MapPost("/{id:guid}/cancel", async (Guid id, ICommandHandler<CancelOrder, OrderView> handler, CancellationToken ct) =>
                (await handler.Handle(new CancelOrder(id), ct)).ToOk())
            .WithName("CancelOrder")
            .WithSummary("Cancel an unpaid order you placed")
            .Produces<OrderView>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        mine.MapGet("/{id:guid}/invoice", (Guid id, IQueryHandler<GetInvoicePdf, InvoicePdf> handler, HttpContext http, CancellationToken ct) =>
                InvoiceAsync(id, handler, http, ct))
            .WithName("DownloadMyInvoice")
            .WithSummary("The invoice as a PDF")
            .Produces(StatusCodes.Status200OK, contentType: Pdf)
            .ProducesProblem(StatusCodes.Status404NotFound);

        // Bearer-token API (no cookies), so antiforgery tokens add nothing; the proof's size and contents are checked by storage.
        mine.MapPost("/{id:guid}/payments", async (
                Guid id,
                [FromForm] string code,
                [FromForm] decimal amount,
                [FromForm] string phone,
                [FromForm] DateTimeOffset paidAt,
                IFormFile? proof,
                ICommandHandler<SubmitPayment, PaymentSubmissionView> handler,
                CancellationToken ct) =>
            {
                await using var content = proof?.OpenReadStream();
                return (await handler.Handle(new SubmitPayment(id, code, amount, phone, paidAt, content, proof?.FileName), ct)).ToOk();
            })
            .DisableAntiforgery()
            .WithMetadata(new RequestSizeLimitAttribute(UploadPolicy.PaymentProof.MaxBytes + (64 * 1024)))
            .WithName("SubmitPayment")
            .WithSummary("Report an M-PESA payment for this order: code, amount, phone, time, and optionally a screenshot (PDF, PNG or JPEG, up to 5 MB). Finance is told at once")
            .Produces<PaymentSubmissionView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        mine.MapGet("/{id:guid}/payments", async (Guid id, IQueryHandler<ListMyOrderPayments, IReadOnlyList<PaymentSubmissionView>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListMyOrderPayments(id), ct)).ToOk())
            .WithName("ListMyOrderPayments")
            .WithSummary("Payments you reported for this order and how each stands")
            .Produces<IReadOnlyList<PaymentSubmissionView>>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        mine.MapGet("/{id:guid}/receipt", (Guid id, IQueryHandler<GetReceiptPdf, InvoicePdf> handler, HttpContext http, CancellationToken ct) =>
                FileAsync(handler.Handle(new GetReceiptPdf(id), ct), http))
            .WithName("DownloadMyReceipt")
            .WithSummary("The receipt for a paid order, as a PDF")
            .Produces(StatusCodes.Status200OK, contentType: Pdf)
            .ProducesProblem(StatusCodes.Status404NotFound);

        var payments = api.MapGroup("/admin/payments")
            .WithTags("Staff Console: payments")
            .RequirePermission(Permissions.Payments.Confirm);

        payments.MapGet("/", async (PaymentSubmissionStatus? status, string? search, int? page, int? size, IQueryHandler<ListPayments, PagedResult<PaymentQueueItem>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListPayments(status, search, page ?? 1, size ?? PageRequest.DefaultSize), ct)).ToPage())
            .WithName("ListPayments")
            .WithSummary("Reported payments: those waiting oldest first, with when each should be checked by; or by code, reference, name or phone")
            .Produces<PageEnvelope<PaymentQueueItem>>();

        payments.MapPost("/{id:guid}/confirm", async (Guid id, ConfirmPaymentRequest body, ICommandHandler<ConfirmPayment, OrderView> handler, CancellationToken ct) =>
                (await handler.Handle(new ConfirmPayment(id, body.Amount, body.DifferenceReason), ct)).ToOk())
            .WithName("ConfirmPayment")
            .WithSummary("Confirm a payment against the statement. Paid in full: the plan starts and access is granted at once. Less: a part payment. Never for your own order")
            .Produces<OrderView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        payments.MapPost("/{id:guid}/reject", async (Guid id, RejectPaymentRequest body, ICommandHandler<RejectPayment, OrderView> handler, CancellationToken ct) =>
                (await handler.Handle(new RejectPayment(id, body.Reason), ct)).ToOk())
            .WithName("RejectPayment")
            .WithSummary("Reject a payment with a reason the payer sees; the code can be reported again. Never for your own order")
            .Produces<OrderView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        var admin = api.MapGroup("/admin/orders")
            .WithTags("Staff Console: orders")
            .RequirePermission(Permissions.Orders.View);

        admin.MapGet("/", async (string? search, OrderStatus? status, int? page, int? size, IQueryHandler<ListOrders, PagedResult<OrderView>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListOrders(search, status, page ?? 1, size ?? PageRequest.DefaultSize), ct)).ToPage())
            .WithName("ListOrders")
            .WithSummary("Orders by invoice reference (PHX-…), payer or recipient; unpaid invoices past their time count as expired")
            .Produces<PageEnvelope<OrderView>>();

        admin.MapGet("/{id:guid}", async (Guid id, IQueryHandler<GetOrder, OrderView> handler, CancellationToken ct) =>
                (await handler.Handle(new GetOrder(id), ct)).ToOk())
            .WithName("GetOrder")
            .WithSummary("One order and its invoice")
            .Produces<OrderView>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        admin.MapGet("/{id:guid}/payments", async (Guid id, IQueryHandler<ListOrderPayments, IReadOnlyList<PaymentSubmissionView>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListOrderPayments(id), ct)).ToOk())
            .WithName("ListOrderPayments")
            .WithSummary("Payments reported against the order, newest first")
            .Produces<IReadOnlyList<PaymentSubmissionView>>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        api.MapGet("/admin/payments/{id:guid}/proof", async (Guid id, ICommandHandler<OpenPaymentProof, PaymentProofFile> handler, IFileStorage storage, HttpContext http, CancellationToken ct) =>
            {
                var opened = await handler.Handle(new OpenPaymentProof(id), ct);
                if (opened.IsFailure)
                {
                    return opened.ToProblem();
                }

                if (await storage.OpenReadAsync(opened.Value.Key, ct) is not { } stream)
                {
                    return Result.Failure(PaymentErrors.NoProof).ToProblem();
                }

                http.Response.Headers.CacheControl = "no-store, private";
                http.Response.Headers["X-Content-Type-Options"] = "nosniff";
                return Results.File(stream, opened.Value.ContentType, opened.Value.FileName);
            })
            .WithTags("Staff Console: orders")
            .RequirePermission(Permissions.Orders.View)
            .WithName("OpenPaymentProof")
            .WithSummary("Open the screenshot or statement a payer attached (each opening is audited)")
            .ProducesProblem(StatusCodes.Status404NotFound);

        admin.MapGet("/{id:guid}/receipt", (Guid id, IQueryHandler<GetReceiptPdf, InvoicePdf> handler, HttpContext http, CancellationToken ct) =>
                FileAsync(handler.Handle(new GetReceiptPdf(id), ct), http))
            .WithName("DownloadReceipt")
            .WithSummary("A paid order's receipt as a PDF")
            .Produces(StatusCodes.Status200OK, contentType: Pdf)
            .ProducesProblem(StatusCodes.Status404NotFound);

        admin.MapGet("/{id:guid}/invoice", (Guid id, IQueryHandler<GetInvoicePdf, InvoicePdf> handler, HttpContext http, CancellationToken ct) =>
                InvoiceAsync(id, handler, http, ct))
            .WithName("DownloadInvoice")
            .WithSummary("Any order's invoice as a PDF")
            .Produces(StatusCodes.Status200OK, contentType: Pdf)
            .ProducesProblem(StatusCodes.Status404NotFound);
    }

    private static Task<IResult> InvoiceAsync(Guid id, IQueryHandler<GetInvoicePdf, InvoicePdf> handler, HttpContext http, CancellationToken ct) =>
        FileAsync(handler.Handle(new GetInvoicePdf(id), ct), http);

    private static async Task<IResult> FileAsync(Task<Result<InvoicePdf>> pending, HttpContext http)
    {
        var result = await pending;
        if (result.IsFailure)
        {
            return result.ToProblem();
        }

        http.Response.Headers.CacheControl = "no-store, private";
        http.Response.Headers["X-Content-Type-Options"] = "nosniff";
        return Results.File(result.Value.Content, Pdf, result.Value.FileName);
    }
}
