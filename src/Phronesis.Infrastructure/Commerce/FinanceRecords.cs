using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Phronesis.Application.Commerce;
using Phronesis.Domain.Commerce;
using Phronesis.Domain.Identity;
using Phronesis.Infrastructure.Persistence;

namespace Phronesis.Infrastructure.Commerce;

internal sealed class EfRefundRepository(PhronesisDbContext db) : IRefundRepository
{
    public void Add(Refund refund) => db.Add(refund);

    public async Task<IReadOnlyList<Refund>> ForOrderAsync(Guid orderId, CancellationToken cancellationToken) =>
        await db.Set<Refund>().Where(r => r.OrderId == orderId).OrderBy(r => r.RecordedAt).ToListAsync(cancellationToken);

    public Task<bool> CodeTakenAsync(string code, CancellationToken cancellationToken) =>
        db.Set<Refund>().AnyAsync(r => r.Code == code, cancellationToken);
}

internal sealed class RefundConfiguration : IEntityTypeConfiguration<Refund>
{
    public void Configure(EntityTypeBuilder<Refund> builder)
    {
        builder.ToTable("refunds", Schemas.Commerce);
        builder.HasKey(r => r.Id);
        builder.Property(r => r.Amount).HasPrecision(19, 4);
        builder.Property(r => r.Reason).HasMaxLength(Refund.MaxReasonLength);
        builder.Property(r => r.Code).HasMaxLength(10);
        builder.HasIndex(r => r.Code).IsUnique();
        builder.HasIndex(r => r.OrderId);
        builder.HasIndex(r => r.RefundedAt);
        builder.HasOne<Order>().WithMany().HasForeignKey(r => r.OrderId).OnDelete(DeleteBehavior.Restrict);
    }
}

/// <summary>Reads for reconciliation and exports (P7.8). Exports are capped well above a year of Phronesis' volume.</summary>
internal sealed class EfFinanceRecords(PhronesisDbContext db) : IFinanceRecords
{
    private const int ExportCap = 100_000;

    public async Task<IReadOnlyList<RecordedPayment>> PaymentsAsync(
        IReadOnlyCollection<string> codes, DateTimeOffset start, DateTimeOffset end, CancellationToken cancellationToken)
    {
        (start, end) = (start.ToUniversalTime(), end.ToUniversalTime());
        var list = codes.ToList();
        var rows = await (from s in db.Set<PaymentSubmission>().AsNoTracking()
                          join o in db.Set<Order>().AsNoTracking() on s.OrderId equals o.Id
                          where list.Contains(s.Code) || (s.Status == PaymentSubmissionStatus.Confirmed && s.PaidAt >= start && s.PaidAt <= end)
                          select new { s.Code, s.Status, s.Amount, s.ConfirmedAmount, s.PaidAt, OrderId = o.Id, o.InvoiceNumber })
            .ToListAsync(cancellationToken);
        return rows.Select(r => new RecordedPayment(r.Code, r.Status, r.Amount, r.ConfirmedAmount, r.PaidAt, r.OrderId, Order.FormatReference(r.InvoiceNumber))).ToList();
    }

    public async Task<IReadOnlyList<RecordedRefund>> RefundsAsync(
        IReadOnlyCollection<string> codes, DateTimeOffset start, DateTimeOffset end, CancellationToken cancellationToken)
    {
        (start, end) = (start.ToUniversalTime(), end.ToUniversalTime());
        var list = codes.ToList();
        var rows = await (from r in db.Set<Refund>().AsNoTracking()
                          join o in db.Set<Order>().AsNoTracking() on r.OrderId equals o.Id
                          where list.Contains(r.Code) || (r.RefundedAt >= start && r.RefundedAt <= end)
                          select new { r.Code, r.Amount, r.RefundedAt, OrderId = o.Id, o.InvoiceNumber })
            .ToListAsync(cancellationToken);
        return rows.Select(r => new RecordedRefund(r.Code, r.Amount, r.RefundedAt, r.OrderId, Order.FormatReference(r.InvoiceNumber))).ToList();
    }

    public async Task<IReadOnlyDictionary<long, Guid>> OrdersAsync(IReadOnlyCollection<long> invoiceNumbers, CancellationToken cancellationToken)
    {
        var list = invoiceNumbers.ToList();
        return await db.Set<Order>().AsNoTracking().Where(o => list.Contains(o.InvoiceNumber))
            .ToDictionaryAsync(o => o.InvoiceNumber, o => o.Id, cancellationToken);
    }

    public async Task<IReadOnlyList<OrderWithPeople>> OrdersIssuedAsync(DateTimeOffset start, DateTimeOffset end, CancellationToken cancellationToken)
    {
        (start, end) = (start.ToUniversalTime(), end.ToUniversalTime());
        var rows = await (from o in db.Set<Order>().AsNoTracking()
                          join p in db.Set<User>().AsNoTracking() on o.PayerId equals p.Id
                          join f in db.Set<User>().AsNoTracking() on o.ForUserId equals f.Id
                          where o.IssuedAt >= start && o.IssuedAt < end
                          orderby o.InvoiceNumber
                          select new { Order = o, PayerName = p.DisplayName, PayerEmail = p.Email, ForName = f.DisplayName, ForEmail = f.Email })
            .Take(ExportCap).ToListAsync(cancellationToken);
        return rows.Select(r => new OrderWithPeople(
            r.Order, new OrderPerson(r.Order.PayerId, r.PayerName, r.PayerEmail), new OrderPerson(r.Order.ForUserId, r.ForName, r.ForEmail))).ToList();
    }

    public async Task<IReadOnlyList<PaymentQueueItem>> PaymentsSubmittedAsync(DateTimeOffset start, DateTimeOffset end, CancellationToken cancellationToken)
    {
        (start, end) = (start.ToUniversalTime(), end.ToUniversalTime());
        var rows = await (from s in db.Set<PaymentSubmission>().AsNoTracking()
                          join o in db.Set<Order>().AsNoTracking() on s.OrderId equals o.Id
                          join p in db.Set<User>().AsNoTracking() on o.PayerId equals p.Id
                          join f in db.Set<User>().AsNoTracking() on o.ForUserId equals f.Id
                          where s.SubmittedAt >= start && s.SubmittedAt < end
                          orderby s.SubmittedAt
                          select new { Payment = s, o.InvoiceNumber, o.PayerId, PayerName = p.DisplayName, o.ForUserId, ForName = f.DisplayName, o.Total, o.AmountPaid })
            .Take(ExportCap).ToListAsync(cancellationToken);
        return rows.Select(r => new PaymentQueueItem(
            PaymentSubmissionView.Of(r.Payment), Order.FormatReference(r.InvoiceNumber), r.PayerId, r.PayerName, r.ForUserId, r.ForName, r.Total,
            Math.Max(0, r.Total - r.AmountPaid), false)).ToList();
    }

    public async Task<IReadOnlyList<(Refund Refund, string Reference)>> RefundsRecordedAsync(DateTimeOffset start, DateTimeOffset end, CancellationToken cancellationToken)
    {
        (start, end) = (start.ToUniversalTime(), end.ToUniversalTime());
        var rows = await (from r in db.Set<Refund>().AsNoTracking()
                          join o in db.Set<Order>().AsNoTracking() on r.OrderId equals o.Id
                          where r.RefundedAt >= start && r.RefundedAt < end
                          orderby r.RefundedAt
                          select new { Refund = r, o.InvoiceNumber })
            .Take(ExportCap).ToListAsync(cancellationToken);
        return rows.Select(r => (r.Refund, Order.FormatReference(r.InvoiceNumber))).ToList();
    }
}
