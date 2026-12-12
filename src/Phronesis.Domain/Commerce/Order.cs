using System.Globalization;
using Phronesis.Domain.Common;

namespace Phronesis.Domain.Commerce;

public enum OrderStatus
{
    /// <summary>The invoice is open: pay it on M-PESA with its reference as the account.</summary>
    AwaitingPayment,

    /// <summary>The payer says they paid; finance is checking the M-PESA code (P7.4). It doesn't expire meanwhile.</summary>
    AwaitingConfirmation,

    /// <summary>Finance confirmed the payment (P7.5).</summary>
    Paid,

    /// <summary>Not paid in time; a new order is needed.</summary>
    Expired,

    /// <summary>The payer cancelled it before paying.</summary>
    Cancelled,
}

/// <summary>What an order line is for.</summary>
public enum OrderItemType
{
    Plan,

    /// <summary>A one-off fee (<see cref="FeeKind"/>); the reference is the fee's id.</summary>
    Fee,

    /// <summary>A paper or bundle from the exam papers store (P7.13); the reference is the store product's id.</summary>
    StoreProduct,

    /// <summary>A priced marking scheme (P7.16); the reference is the request's id, the scheme is the one paper.</summary>
    MarkingScheme,
}

/// <summary>
/// One line of an order, as it was sold: later changes to the plan or product apply to new orders only, so the
/// length, the grants and the papers bought are kept here.
/// </summary>
public sealed record OrderItem(
    OrderItemType Type, Guid ReferenceId, string Code, string Description, int Quantity, decimal UnitPrice,
    string? Duration, IReadOnlyList<PlanEntitlement>? Grants, IReadOnlyList<Guid>? PaperIds = null)
{
    public decimal Total => UnitPrice * Quantity;
}

/// <summary>
/// An order and its invoice (P7.3): one invoice per order, numbered <c>PHX-…</c>. The number is the account
/// reference the payer types on M-PESA (O-09). The payer may buy for someone else (a guardian for a linked
/// learner). Unpaid invoices expire; a new order is placed instead of reviving one, so prices are never stale.
/// </summary>
public sealed class Order : AggregateRoot
{
    public const string ReferencePrefix = "PHX-";

    private List<OrderItem> _items = [];

    private Order()
    {
    }

    /// <summary>The invoice number; the reference is <c>PHX-</c> followed by it.</summary>
    public long InvoiceNumber { get; private set; }

    public string Reference => FormatReference(InvoiceNumber);

    /// <summary>Who placed the order and pays the invoice.</summary>
    public Guid PayerId { get; private set; }

    /// <summary>Who receives what was bought (the payer, or a learner they look after).</summary>
    public Guid ForUserId { get; private set; }

    public OrderStatus Status { get; private set; }

    public IReadOnlyList<OrderItem> Items => _items.AsReadOnly();

    public decimal Total { get; private set; }

    public string Currency { get; private set; } = Plan.Currency;

    public DateTimeOffset IssuedAt { get; private set; }

    /// <summary>When an unpaid invoice expires.</summary>
    public DateTimeOffset DueAt { get; private set; }

    public DateTimeOffset? PaidAt { get; private set; }

    /// <summary>What finance has confirmed so far, across every payment (part payments add up).</summary>
    public decimal AmountPaid { get; private set; }

    public decimal Balance => Math.Max(0, Total - AmountPaid);

    /// <summary>What finance has refunded on M-PESA (P7.8); never more than was paid.</summary>
    public decimal AmountRefunded { get; private set; }

    /// <summary>Why finance settled it for a different amount than the total (an approved difference).</summary>
    public string? SettlementNote { get; private set; }

    /// <summary>When it expired or was cancelled.</summary>
    public DateTimeOffset? ClosedAt { get; private set; }

    public static string FormatReference(long invoiceNumber) =>
        ReferencePrefix + invoiceNumber.ToString(CultureInfo.InvariantCulture);

    /// <summary>Reads <c>PHX-10001</c> (any case, spaces ignored) back to its invoice number.</summary>
    public static long? ParseReference(string? reference)
    {
        var text = reference?.Replace(" ", string.Empty, StringComparison.Ordinal).Trim().ToUpperInvariant() ?? string.Empty;
        return text.StartsWith(ReferencePrefix, StringComparison.Ordinal)
               && long.TryParse(text.AsSpan(ReferencePrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var n)
            ? n
            : null;
    }

    /// <summary>An order for one plan, open for <paramref name="validFor"/>.</summary>
    public static Result<Order> ForPlan(Plan plan, Guid payerId, Guid forUserId, long invoiceNumber, DateTimeOffset at, TimeSpan validFor)
    {
        if (plan.Status != PlanStatus.OnSale)
        {
            return Result.Failure<Order>(Error.Conflict("commerce.plan_not_on_sale", "This plan isn't on sale."));
        }

        if (validFor <= TimeSpan.Zero || invoiceNumber < 1)
        {
            throw new ArgumentException("An invoice needs a number and time to pay.");
        }

        var item = new OrderItem(OrderItemType.Plan, plan.Id, plan.Code, plan.Name, 1, plan.Price, plan.Duration, plan.Entitlements.ToList());
        return new Order
        {
            InvoiceNumber = invoiceNumber,
            PayerId = payerId,
            ForUserId = forUserId,
            Status = OrderStatus.AwaitingPayment,
            _items = [item],
            Total = item.Total,
            Currency = Plan.Currency,
            IssuedAt = at,
            DueAt = at + validFor,
        };
    }

    /// <summary>An order for a one-off fee, paid by the person it is for, open for <paramref name="validFor"/>.</summary>
    public static Order ForFee(Fee fee, Guid payerId, long invoiceNumber, DateTimeOffset at, TimeSpan validFor)
    {
        if (validFor <= TimeSpan.Zero || invoiceNumber < 1)
        {
            throw new ArgumentException("An invoice needs a number and time to pay.");
        }

        var item = new OrderItem(OrderItemType.Fee, fee.Id, Fee.CodeOf(fee.Kind), fee.Name, 1, fee.Price, null, null);
        return new Order
        {
            InvoiceNumber = invoiceNumber,
            PayerId = payerId,
            ForUserId = payerId,
            Status = OrderStatus.AwaitingPayment,
            _items = [item],
            Total = item.Total,
            Currency = fee.Currency,
            IssuedAt = at,
            DueAt = at + validFor,
        };
    }

    /// <summary>
    /// An order for store products (P7.13), at each product's price at <paramref name="at"/>, for the payer or a
    /// learner they look after. The papers each product holds are kept on the line, so what was bought never changes.
    /// </summary>
    public static Order ForStoreProducts(
        IReadOnlyList<StoreProduct> products, Guid payerId, Guid forUserId, long invoiceNumber, DateTimeOffset at, TimeSpan validFor)
    {
        if (validFor <= TimeSpan.Zero || invoiceNumber < 1)
        {
            throw new ArgumentException("An invoice needs a number and time to pay.");
        }

        if (products.Count == 0 || products.Any(p => !p.IsSold) || products.DistinctBy(p => p.Id).Count() != products.Count)
        {
            throw new ArgumentException("An order needs products on sale, each once.", nameof(products));
        }

        var items = products
            .Select(p => new OrderItem(OrderItemType.StoreProduct, p.Id, p.Slug, p.Title, 1, p.PriceAt(at), null, null, p.PaperIds.ToList()))
            .ToList();
        return new Order
        {
            InvoiceNumber = invoiceNumber,
            PayerId = payerId,
            ForUserId = forUserId,
            Status = OrderStatus.AwaitingPayment,
            _items = items,
            Total = items.Sum(i => i.Total),
            Currency = StoreProduct.Currency,
            IssuedAt = at,
            DueAt = at + validFor,
        };
    }

    /// <summary>An invoice for an approved, priced marking-scheme request (P7.16), paid by the requester.</summary>
    public static Order ForMarkingScheme(
        Guid requestId, Guid markingSchemeId, string description, decimal price, Guid payerId, long invoiceNumber, DateTimeOffset at, TimeSpan validFor)
    {
        if (validFor <= TimeSpan.Zero || invoiceNumber < 1 || price <= 0)
        {
            throw new ArgumentException("An invoice needs a number, a price and time to pay.");
        }

        var item = new OrderItem(OrderItemType.MarkingScheme, requestId, "marking-scheme", description, 1, price, null, null, [markingSchemeId]);
        return new Order
        {
            InvoiceNumber = invoiceNumber,
            PayerId = payerId,
            ForUserId = payerId,
            Status = OrderStatus.AwaitingPayment,
            _items = [item],
            Total = price,
            Currency = StoreProduct.Currency,
            IssuedAt = at,
            DueAt = at + validFor,
        };
    }

    /// <summary>Open for payment: awaiting it and not past its due time.</summary>
    public bool IsOpenAt(DateTimeOffset at) => Status == OrderStatus.AwaitingPayment && at < DueAt;

    /// <summary>The status as it stands at <paramref name="at"/>: an unpaid invoice past its time reads as expired before the sweep records it.</summary>
    public OrderStatus StatusAt(DateTimeOffset at) =>
        Status == OrderStatus.AwaitingPayment && at >= DueAt ? OrderStatus.Expired : Status;

    public Result Cancel(DateTimeOffset at)
    {
        if (!IsOpenAt(at))
        {
            return Result.Failure(Error.Conflict("commerce.order_not_open", "Only an unpaid, open order can be cancelled."));
        }

        Status = OrderStatus.Cancelled;
        ClosedAt = at;
        return Result.Success();
    }

    /// <summary>
    /// The payer reports a payment made at <paramref name="paidAt"/>. Accepted while the invoice is open or awaiting
    /// confirmation, and after it expired if they paid in time (submitting late is not paying late).
    /// </summary>
    public Result PaymentReported(DateTimeOffset paidAt)
    {
        var accepts = Status switch
        {
            OrderStatus.AwaitingConfirmation => true,
            OrderStatus.AwaitingPayment or OrderStatus.Expired => paidAt < DueAt,
            _ => false,
        };
        if (!accepts)
        {
            return Result.Failure(Status is OrderStatus.Paid or OrderStatus.Cancelled
                ? Error.Conflict("commerce.order_not_payable", "This order was already paid or cancelled.")
                : Error.Conflict("commerce.order_expired_when_paid", "This invoice had expired when you paid. Place a new order; finance can refund the payment."));
        }

        Status = OrderStatus.AwaitingConfirmation;
        ClosedAt = null;
        return Result.Success();
    }

    /// <summary>After a rejection the payer has at least this long to report the payment correctly.</summary>
    public static readonly TimeSpan GraceAfterRejection = TimeSpan.FromDays(1);

    /// <summary>
    /// Finance confirmed <paramref name="amount"/> (P7.5). Paid in full once the total is reached. Less is a part
    /// payment: the invoice stays open for the balance, for at least <paramref name="validFor"/> more. A different
    /// total is accepted only with <paramref name="differenceReason"/> (an approved difference).
    /// Returns whether the order is now paid.
    /// </summary>
    public Result<bool> RecordPayment(decimal amount, string? differenceReason, bool othersPending, DateTimeOffset at, TimeSpan validFor)
    {
        if (Status is OrderStatus.Paid or OrderStatus.Cancelled)
        {
            return Result.Failure<bool>(Error.Conflict("commerce.order_not_payable", "This order was already paid or cancelled."));
        }

        var note = string.IsNullOrWhiteSpace(differenceReason) ? null : differenceReason.Trim();
        var paid = AmountPaid + amount;
        if (paid > Total && note is null)
        {
            return Result.Failure<bool>(new ValidationError(new Dictionary<string, string[]>
            {
                ["differenceReason"] = [$"That makes {Currency} {paid:#,##0} against a total of {Currency} {Total:#,##0}. Say why the difference is accepted."],
            }));
        }

        if (note is { Length: > 500 })
        {
            return Result.Failure<bool>(new ValidationError(new Dictionary<string, string[]> { ["differenceReason"] = ["Keep the reason to 500 characters."] }));
        }

        AmountPaid = paid;
        if (paid >= Total || note is not null)
        {
            Status = OrderStatus.Paid;
            PaidAt = at;
            ClosedAt = null;
            SettlementNote = paid == Total ? null : note;
            return true;
        }

        Status = othersPending ? OrderStatus.AwaitingConfirmation : OrderStatus.AwaitingPayment;
        ClosedAt = null;
        if (DueAt < at + validFor)
        {
            DueAt = at + validFor;
        }

        return false;
    }

    /// <summary>Finance rejected a reported payment: with nothing else to check, the invoice is open again for a while.</summary>
    public void PaymentRejected(bool othersPending, DateTimeOffset at)
    {
        if (Status != OrderStatus.AwaitingConfirmation || othersPending)
        {
            return;
        }

        Status = OrderStatus.AwaitingPayment;
        if (DueAt < at + GraceAfterRejection)
        {
            DueAt = at + GraceAfterRejection;
        }
    }

    /// <summary>Adds a refund to the refunded total. <see cref="Refund.Record"/> checks the amount first.</summary>
    internal void RecordRefund(decimal amount)
    {
        if (amount <= 0 || AmountRefunded + amount > AmountPaid)
        {
            throw new InvalidOperationException("A refund can't exceed what was paid.");
        }

        AmountRefunded += amount;
    }

    /// <summary>Records the expiry of an unpaid invoice past its time. Returns false when there is nothing to do.</summary>
    public bool Expire(DateTimeOffset at)
    {
        if (Status != OrderStatus.AwaitingPayment || at < DueAt)
        {
            return false;
        }

        Status = OrderStatus.Expired;
        ClosedAt = DueAt;
        return true;
    }
}
