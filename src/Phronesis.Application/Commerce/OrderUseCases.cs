using Phronesis.Application.Abstractions;
using Phronesis.Application.Administration;
using Phronesis.Application.Authorization;
using Phronesis.Application.People;
using Phronesis.Application.Staff;
using Phronesis.Domain.Admin;
using Phronesis.Domain.Commerce;
using Phronesis.Domain.Common;

namespace Phronesis.Application.Commerce;

public interface IOrderRepository
{
    void Add(Order order);

    Task<Order?> FindAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The next invoice number, from a database sequence: unique, never reused.</summary>
    Task<long> NextInvoiceNumberAsync(CancellationToken cancellationToken);

    /// <summary>Orders the payer placed for this person that are open (unpaid, in time) or awaiting confirmation.</summary>
    Task<IReadOnlyList<Order>> OpenAsync(Guid payerId, Guid forUserId, DateTimeOffset at, CancellationToken cancellationToken);

    /// <summary>Unpaid orders past their due time, oldest first.</summary>
    Task<IReadOnlyList<Order>> DueForExpiryAsync(DateTimeOffset at, int limit, CancellationToken cancellationToken);
}

public sealed record OrderPerson(Guid Id, string Name, string Email);

/// <summary>An order with the people on it.</summary>
public sealed record OrderWithPeople(Order Order, OrderPerson Payer, OrderPerson For);

public interface IOrderReader
{
    Task<OrderWithPeople?> FindAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Orders someone placed or that were placed for them, newest first.</summary>
    Task<IReadOnlyList<OrderWithPeople>> ForPersonAsync(Guid userId, CancellationToken cancellationToken);

    /// <summary>
    /// Staff search by reference, payer or recipient name or email; the status filter reads unpaid invoices past
    /// their time as expired. <paramref name="storeOnly"/> keeps to store orders (papers, bundles, marking schemes).
    /// </summary>
    Task<PagedResult<OrderWithPeople>> SearchAsync(
        string? search, OrderStatus? status, DateTimeOffset at, PageRequest page, CancellationToken cancellationToken, bool storeOnly = false);
}

/// <summary>
/// How invoices are paid (O-09): the business's M-PESA Paybill. Set on the server, never in the Staff Console: whoever
/// could change it could send the platform's income elsewhere.
/// </summary>
public interface IPaybillSettings
{
    /// <summary>The Paybill number, or null while it isn't set up (nothing can be sold then).</summary>
    string? PaybillNumber { get; }
}

/// <summary>What an invoice PDF shows.</summary>
/// <summary>What an invoice or receipt PDF shows. A receipt lists the confirmed payments.</summary>
public sealed record InvoiceDocument(OrganisationDetails From, OrderView Order, string PayerEmail, DateTimeOffset At, bool Receipt = false, IReadOnlyList<PaymentSubmissionView>? Payments = null);

public interface IInvoicePdf
{
    byte[] Render(InvoiceDocument invoice);
}

public sealed record InvoicePdf(byte[] Content, string FileName);

public sealed record OrderItemView(OrderItemType Type, string Code, string Description, int Quantity, decimal UnitPrice, decimal Total, string? Duration);

/// <summary>How to pay an open invoice: Paybill number, and the invoice reference as the account.</summary>
public sealed record PaybillInstructions(string PaybillNumber, string Account, decimal Amount);

public sealed record OrderView(
    Guid Id, string Reference, OrderStatus Status, IReadOnlyList<OrderItemView> Items, decimal Total, string Currency,
    Guid PayerId, string PayerName, Guid ForUserId, string ForName, DateTimeOffset IssuedAt, DateTimeOffset DueAt,
    DateTimeOffset? PaidAt, DateTimeOffset? ClosedAt, PaybillInstructions? Pay, decimal AmountPaid, decimal Balance, string? SettlementNote, decimal AmountRefunded)
{
    public static OrderView Of(OrderWithPeople o, DateTimeOffset now, IPaymentProvider provider)
    {
        var order = o.Order;
        return new OrderView(
            order.Id, order.Reference, order.StatusAt(now),
            order.Items.Select(i => new OrderItemView(i.Type, i.Code, i.Description, i.Quantity, i.UnitPrice, i.Total, i.Duration)).ToList(),
            order.Total, order.Currency, o.Payer.Id, o.Payer.Name, o.For.Id, o.For.Name, order.IssuedAt, order.DueAt, order.PaidAt,
            order.ClosedAt ?? (order.StatusAt(now) == OrderStatus.Expired ? order.DueAt : null),
            provider.InstructionsFor(order, now),
            order.AmountPaid, order.Balance, order.SettlementNote, order.AmountRefunded);
    }
}

public static class OrderErrors
{
    public static readonly Error NotFound = Error.NotFound("commerce.order_not_found", "There is no such order.");

    public static readonly Error PlanNotFound = Error.NotFound("commerce.plan_not_found", "There is no such plan.");

    public static readonly Error NotYourLearner = Error.Forbidden("commerce.not_your_learner", "You can only buy for learners linked to you.");

    public static readonly Error PlanNotForThem = Error.Conflict("commerce.plan_not_for_them", "This plan is for a different kind of account.");

    public static readonly Error TeacherNotActive = Error.Conflict(
        "commerce.teacher_not_active", "Finish your onboarding (the agreement and the onboarding fee) before buying a licence.");

    public static readonly Error PaybillNotSet = Error.Conflict("commerce.paybill_not_set", "Payments aren't set up yet. Please try again later.");
}

// ---------------------------------------------------------------- placing and cancelling

/// <summary>
/// Buy a plan (P7.3), for yourself or for a learner linked to you. Opens an invoice with a <c>PHX-</c> reference.
/// Asking again while that invoice is open returns it rather than opening another.
/// </summary>
[Audited("orders.place")]
public sealed record PlaceOrder(Guid PlanId, Guid? ForLearnerId) : ICommand<OrderView>;

internal sealed class PlaceOrderHandler(
    IOrderRepository orders, IOrderReader reader, IPlanRepository plans, IGuardianLinkRepository links, IRoleAssignmentRepository roles,
    People.ITeacherRepository teachers, IPlatformConfiguration platform, IPaymentProvider provider, IUnitOfWork unitOfWork, IAuditTrail audit, ICurrentUser user, IClock clock)
    : ICommandHandler<PlaceOrder, OrderView>
{
    public async Task<Result<OrderView>> Handle(PlaceOrder command, CancellationToken cancellationToken)
    {
        var me = user.RequiredUserId;
        var now = clock.UtcNow;
        if (!provider.IsAvailable)
        {
            return OrderErrors.PaybillNotSet;
        }

        if (await plans.FindAsync(command.PlanId, cancellationToken) is not { } plan)
        {
            return OrderErrors.PlanNotFound;
        }

        var forUser = me;
        if (command.ForLearnerId is { } learnerId)
        {
            if (await links.FindLearnerAsync(learnerId, cancellationToken) is not { } learner
                || (learner.UserId != me && !await links.ActiveLinkExistsAsync(learnerId, me, cancellationToken)))
            {
                return OrderErrors.NotYourLearner;
            }

            forUser = learner.UserId;
        }

        var needed = plan.Audience == PlanAudience.Teacher ? Roles.Teacher.Key : Roles.Learner.Key;
        if (!(await roles.ForUserAsync(forUser, cancellationToken)).Any(r => r.RoleKey == needed))
        {
            return OrderErrors.PlanNotForThem;
        }

        // A licence is for teachers who have finished onboarding (agreement and fee, P7.7).
        if (plan.Audience == PlanAudience.Teacher && await teachers.FindProfileByUserAsync(forUser, cancellationToken) is not { CanTeach: true })
        {
            return OrderErrors.TeacherNotActive;
        }

        var open = (await orders.OpenAsync(me, forUser, now, cancellationToken))
            .FirstOrDefault(o => o.Items.Any(i => i.Type == OrderItemType.Plan && i.ReferenceId == plan.Id));
        if (open is not null)
        {
            return OrderView.Of((await reader.FindAsync(open.Id, cancellationToken))!, now, provider);
        }

        var placed = Order.ForPlan(plan, me, forUser, await orders.NextInvoiceNumberAsync(cancellationToken), now, await platform.InvoiceValidityAsync(cancellationToken));
        if (placed.IsFailure)
        {
            return placed.Error;
        }

        var order = placed.Value;
        orders.Add(order);
        audit.Record("orders.place", nameof(Order), order.Id.ToString(), after: new { order.Reference, Plan = plan.Code, order.Total, order.ForUserId, order.DueAt });
        await unitOfWork.FlushAsync(cancellationToken);
        return OrderView.Of((await reader.FindAsync(order.Id, cancellationToken))!, now, provider);
    }
}

/// <summary>The payer cancels an order they no longer want, before paying.</summary>
[Audited("orders.cancel")]
public sealed record CancelOrder(Guid Id) : ICommand<OrderView>;

internal sealed class CancelOrderHandler(
    IOrderRepository orders, IOrderReader reader, IPaymentProvider provider, IUnitOfWork unitOfWork, IAuditTrail audit, ICurrentUser user, IClock clock)
    : ICommandHandler<CancelOrder, OrderView>
{
    public async Task<Result<OrderView>> Handle(CancelOrder command, CancellationToken cancellationToken)
    {
        if (await orders.FindAsync(command.Id, cancellationToken) is not { } order || order.PayerId != user.RequiredUserId)
        {
            return OrderErrors.NotFound;
        }

        var now = clock.UtcNow;
        var cancelled = order.Cancel(now);
        if (cancelled.IsFailure)
        {
            return cancelled.Error;
        }

        audit.Record("orders.cancel", nameof(Order), order.Id.ToString(), new { Status = OrderStatus.AwaitingPayment }, new { order.Status });
        await unitOfWork.FlushAsync(cancellationToken);
        return OrderView.Of((await reader.FindAsync(order.Id, cancellationToken))!, now, provider);
    }
}

/// <summary>Records the expiry of unpaid invoices past their time, in batches (run every minute in the background).</summary>
public sealed record ExpireUnpaidOrders : ICommand<int>;

internal sealed class ExpireUnpaidOrdersHandler(IOrderRepository orders, IClock clock) : ICommandHandler<ExpireUnpaidOrders, int>
{
    private const int Batch = 200;

    public async Task<Result<int>> Handle(ExpireUnpaidOrders command, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var count = 0;
        foreach (var order in await orders.DueForExpiryAsync(now, Batch, cancellationToken))
        {
            if (order.Expire(now))
            {
                count++;
            }
        }

        return count;
    }
}

// ---------------------------------------------------------------- the payer's view

public sealed record ListMyOrders : IQuery<IReadOnlyList<OrderView>>;

internal sealed class ListMyOrdersHandler(IOrderReader reader, IPaymentProvider provider, ICurrentUser user, IClock clock)
    : IQueryHandler<ListMyOrders, IReadOnlyList<OrderView>>
{
    public async Task<Result<IReadOnlyList<OrderView>>> Handle(ListMyOrders query, CancellationToken cancellationToken) =>
        Result.Success<IReadOnlyList<OrderView>>(
            (await reader.ForPersonAsync(user.RequiredUserId, cancellationToken)).Select(o => OrderView.Of(o, clock.UtcNow, provider)).ToList());
}

/// <summary>One of your orders: one you placed, or one placed for you.</summary>
public sealed record GetMyOrder(Guid Id) : IQuery<OrderView>;

internal sealed class GetMyOrderHandler(IOrderReader reader, IPaymentProvider provider, ICurrentUser user, IClock clock)
    : IQueryHandler<GetMyOrder, OrderView>
{
    public async Task<Result<OrderView>> Handle(GetMyOrder query, CancellationToken cancellationToken)
    {
        var me = user.RequiredUserId;
        return await reader.FindAsync(query.Id, cancellationToken) is { } o && (o.Payer.Id == me || o.For.Id == me)
            ? OrderView.Of(o, clock.UtcNow, provider)
            : OrderErrors.NotFound;
    }
}

/// <summary>An invoice as a PDF: the payer's own, the recipient's, or any for staff with orders.view.</summary>
public sealed record GetInvoicePdf(Guid Id) : IQuery<InvoicePdf>;

internal sealed class GetInvoicePdfHandler(
    IOrderReader reader, IPaymentProvider provider, IInvoicePdf pdf, IPlatformConfiguration platform, ICurrentUser user, IClock clock)
    : IQueryHandler<GetInvoicePdf, InvoicePdf>
{
    public async Task<Result<InvoicePdf>> Handle(GetInvoicePdf query, CancellationToken cancellationToken)
    {
        var me = user.RequiredUserId;
        if (await reader.FindAsync(query.Id, cancellationToken) is not { } o
            || (o.Payer.Id != me && o.For.Id != me && !user.Permissions.Contains(Permissions.Orders.View)))
        {
            return OrderErrors.NotFound;
        }

        var now = clock.UtcNow;
        var view = OrderView.Of(o, now, provider);
        var from = (await platform.CurrentAsync(cancellationToken)).Organisation;
        return new InvoicePdf(pdf.Render(new InvoiceDocument(from, view, o.Payer.Email, now)), $"Phronesis invoice {view.Reference}.pdf");
    }
}

// ---------------------------------------------------------------- staff

public sealed record ListOrders(string? Search, OrderStatus? Status, int Page = 1, int Size = PageRequest.DefaultSize) : IQuery<PagedResult<OrderView>>;

internal sealed class ListOrdersHandler(IOrderReader reader, IPaymentProvider provider, IClock clock) : IQueryHandler<ListOrders, PagedResult<OrderView>>
{
    public async Task<Result<PagedResult<OrderView>>> Handle(ListOrders query, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var page = await reader.SearchAsync(
            string.IsNullOrWhiteSpace(query.Search) ? null : query.Search.Trim(), query.Status, now, new PageRequest(query.Page, query.Size), cancellationToken);
        return new PagedResult<OrderView>(page.Items.Select(o => OrderView.Of(o, now, provider)).ToList(), page.Page, page.Size, page.TotalItems);
    }
}

public sealed record GetOrder(Guid Id) : IQuery<OrderView>;

internal sealed class GetOrderHandler(IOrderReader reader, IPaymentProvider provider, IClock clock) : IQueryHandler<GetOrder, OrderView>
{
    public async Task<Result<OrderView>> Handle(GetOrder query, CancellationToken cancellationToken) =>
        await reader.FindAsync(query.Id, cancellationToken) is { } o ? OrderView.Of(o, clock.UtcNow, provider) : OrderErrors.NotFound;
}
