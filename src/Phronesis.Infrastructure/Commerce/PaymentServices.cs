using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.Options;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Commerce;
using Phronesis.Domain.Access;
using Phronesis.Domain.Commerce;
using Phronesis.Domain.Identity;
using Phronesis.Infrastructure.Email.Templates;
using Phronesis.Infrastructure.Identity;
using Phronesis.Infrastructure.Persistence;
using EmailAddress = Phronesis.Application.Abstractions.EmailAddress;

namespace Phronesis.Infrastructure.Commerce;

internal sealed class EfPaymentSubmissionRepository(PhronesisDbContext db) : IPaymentSubmissionRepository
{
    public void Add(PaymentSubmission submission) => db.Add(submission);

    public Task<PaymentSubmission?> FindAsync(Guid id, CancellationToken cancellationToken) =>
        db.Set<PaymentSubmission>().SingleOrDefaultAsync(s => s.Id == id, cancellationToken);

    public Task<PaymentSubmission?> HoldingCodeAsync(string code, CancellationToken cancellationToken) =>
        db.Set<PaymentSubmission>().SingleOrDefaultAsync(s => s.Code == code && s.Status != PaymentSubmissionStatus.Rejected, cancellationToken);

    public async Task<IReadOnlyList<PaymentSubmission>> ForOrderAsync(Guid orderId, CancellationToken cancellationToken) =>
        await db.Set<PaymentSubmission>().AsNoTracking().Where(s => s.OrderId == orderId).OrderByDescending(s => s.SubmittedAt).ToListAsync(cancellationToken);

    public Task<bool> OthersPendingAsync(Guid orderId, Guid except, CancellationToken cancellationToken) =>
        db.Set<PaymentSubmission>().AnyAsync(s => s.OrderId == orderId && s.Id != except && s.Status == PaymentSubmissionStatus.Submitted, cancellationToken);

    public async Task<IReadOnlyList<PaymentSubmission>> WaitingSinceAsync(DateTimeOffset before, int limit, CancellationToken cancellationToken) =>
        await db.Set<PaymentSubmission>()
            .Where(s => s.Status == PaymentSubmissionStatus.Submitted && s.RemindedAt == null && s.SubmittedAt <= before)
            .OrderBy(s => s.SubmittedAt).Take(limit).ToListAsync(cancellationToken);
}

internal sealed class EfSubscriptionRepository(PhronesisDbContext db) : ISubscriptionRepository
{
    public void Add(Subscription subscription) => db.Add(subscription);

    public async Task<DateTimeOffset?> RunsUntilAsync(Guid userId, Guid planId, DateTimeOffset at, CancellationToken cancellationToken) =>
        await db.Set<Subscription>()
            .Where(s => s.UserId == userId && s.PlanId == planId
                        && (s.Status == SubscriptionStatus.Active || s.Status == SubscriptionStatus.Suspended) && s.EndsAt > at)
            .MaxAsync(s => (DateTimeOffset?)s.EndsAt, cancellationToken);

    public Task<Subscription?> FindAsync(Guid id, CancellationToken cancellationToken) =>
        db.Set<Subscription>().FirstOrDefaultAsync(s => s.Id == id, cancellationToken);

    public async Task<IReadOnlyList<Subscription>> ForOrderAsync(Guid orderId, CancellationToken cancellationToken) =>
        await db.Set<Subscription>().Where(s => s.OrderId == orderId).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<Subscription>> ForUserAsync(Guid userId, CancellationToken cancellationToken) =>
        await db.Set<Subscription>().Where(s => s.UserId == userId).OrderByDescending(s => s.StartsAt).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<(Subscription Subscription, string HolderName)>> HeldOrPaidForAsync(Guid userId, CancellationToken cancellationToken) =>
        (await (from s in db.Set<Subscription>().AsNoTracking()
                join o in db.Set<Order>().AsNoTracking() on s.OrderId equals o.Id
                join u in db.Set<User>().AsNoTracking() on s.UserId equals u.Id
                where s.UserId == userId || o.PayerId == userId
                orderby s.StartsAt descending
                select new { Subscription = s, u.DisplayName })
            .Take(200).ToListAsync(cancellationToken))
        .Select(r => (r.Subscription, r.DisplayName)).ToList();

    public async Task<IReadOnlyList<Subscription>> DueToEndAsync(DateTimeOffset at, int limit, CancellationToken cancellationToken) =>
        await db.Set<Subscription>()
            .Where(s => (s.Status == SubscriptionStatus.Active || s.Status == SubscriptionStatus.Suspended) && s.EndsAt <= at)
            .OrderBy(s => s.EndsAt).Take(limit).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<Subscription>> EndingWithinAsync(DateTimeOffset at, TimeSpan within, int limit, CancellationToken cancellationToken)
    {
        var until = at + within;
        return await db.Set<Subscription>()
            .Where(s => s.Status == SubscriptionStatus.Active && s.RenewalRemindedAt == null && s.EndsAt > at && s.EndsAt <= until)
            .OrderBy(s => s.EndsAt).Take(limit).ToListAsync(cancellationToken);
    }
}

internal sealed class EfPaymentsToCheck(PhronesisDbContext db) : IPaymentsToCheck
{
    private sealed class Row
    {
        public PaymentSubmission Payment { get; init; } = null!;

        public long InvoiceNumber { get; init; }

        public Guid PayerId { get; init; }

        public string PayerName { get; init; } = string.Empty;

        public string PayerEmail { get; init; } = string.Empty;

        public Guid ForUserId { get; init; }

        public string ForName { get; init; } = string.Empty;

        public decimal Total { get; init; }

        public decimal AmountPaid { get; init; }
    }

    public async Task<PagedResult<PaymentQueueItem>> SearchAsync(
        PaymentSubmissionStatus? status, string? search, DateTimeOffset at, PageRequest page, CancellationToken cancellationToken)
    {
        var rows = from s in db.Set<PaymentSubmission>().AsNoTracking()
                   join o in db.Set<Order>().AsNoTracking() on s.OrderId equals o.Id
                   join p in db.Set<User>().AsNoTracking() on o.PayerId equals p.Id
                   join f in db.Set<User>().AsNoTracking() on o.ForUserId equals f.Id
                   select new Row
                   {
                       Payment = s, InvoiceNumber = o.InvoiceNumber, PayerId = o.PayerId, PayerName = p.DisplayName, PayerEmail = p.Email,
                       ForUserId = o.ForUserId, ForName = f.DisplayName, Total = o.Total, AmountPaid = o.AmountPaid,
                   };
        if (status is { } st)
        {
            rows = rows.Where(r => r.Payment.Status == st);
        }

        if (search is not null)
        {
            var code = PaymentSubmission.NormalizeCode(search);
            if (Order.ParseReference(search) is { } number)
            {
                rows = rows.Where(r => r.InvoiceNumber == number);
            }
            else
            {
                var pattern = "%" + search.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal) + "%";
                rows = rows.Where(r => r.Payment.Code == code || EF.Functions.ILike(r.PayerName, pattern, "\\") || EF.Functions.ILike(r.PayerEmail, pattern, "\\")
                    || EF.Functions.ILike(r.ForName, pattern, "\\") || r.Payment.Phone.Contains(search));
            }
        }

        var total = await rows.LongCountAsync(cancellationToken);
        var ordered = status == PaymentSubmissionStatus.Submitted
            ? rows.OrderBy(r => r.Payment.SubmittedAt)
            : rows.OrderByDescending(r => r.Payment.SubmittedAt);
        var items = await ordered.Skip(page.Skip).Take(page.Size).ToListAsync(cancellationToken);
        return new PagedResult<PaymentQueueItem>(
            items.Select(r => new PaymentQueueItem(
                PaymentSubmissionView.Of(r.Payment), Order.FormatReference(r.InvoiceNumber), r.PayerId, r.PayerName, r.ForUserId, r.ForName, r.Total,
                Math.Max(0, r.Total - r.AmountPaid), r.Payment.Status == PaymentSubmissionStatus.Submitted && at >= r.Payment.CheckBy)).ToList(),
            page.Page, page.Size, total);
    }
}

internal sealed class EfFinanceContacts(PhronesisDbContext db) : IFinanceContacts
{
    public async Task<IReadOnlyList<(Guid UserId, EmailAddress Email)>> PaymentCheckersAsync(CancellationToken cancellationToken)
    {
        var finance = await HoldersAsync(Roles.FinanceAdmin.Key, cancellationToken);
        return finance.Count > 0 ? finance : await HoldersAsync(Roles.SuperAdmin.Key, cancellationToken);
    }

    private async Task<IReadOnlyList<(Guid UserId, EmailAddress Email)>> HoldersAsync(string roleKey, CancellationToken cancellationToken) =>
        (await (from a in db.Set<RoleAssignment>().AsNoTracking()
                join r in db.Set<Role>().AsNoTracking() on a.RoleId equals r.Id
                join u in db.Set<User>().AsNoTracking() on a.UserId equals u.Id
                where r.Key == roleKey && u.Status == AccountStatus.Active
                select new { u.Id, u.Email, u.DisplayName })
            .Distinct().ToListAsync(cancellationToken))
        .Select(u => (u.Id, new EmailAddress(u.Email, u.DisplayName))).ToList();
}

/// <summary>Commerce emails from the Razor templates; the button opens the order in the Staff Console.</summary>
internal sealed class RazorCommerceEmails(IEmailRenderer renderer, IEmailSender sender, IOptions<WebOptions> web) : ICommerceEmails
{
    private static string Kes(decimal amount) => "KES " + amount.ToString("#,##0", CultureInfo.InvariantCulture);

    private string StaffOrder(Guid orderId) => $"{web.Value.BaseUrl}/staff/orders/{orderId}";

    private string MyOrder(Guid orderId) => $"{web.Value.BaseUrl}/account/orders/{orderId}";

    private async Task NoticeAsync(
        EmailAddress to, string subject, string message, string? noteIntro, string? note, string? after, string button, string link, CancellationToken cancellationToken) =>
        await sender.SendAsync(await renderer.RenderAsync<CommerceNoticeTemplate>(to, subject, new Dictionary<string, object?>
        {
            [nameof(CommerceNoticeTemplate.Name)] = to.DisplayName,
            [nameof(CommerceNoticeTemplate.Title)] = subject,
            [nameof(CommerceNoticeTemplate.Message)] = message,
            [nameof(CommerceNoticeTemplate.NoteIntro)] = noteIntro,
            [nameof(CommerceNoticeTemplate.Note)] = note,
            [nameof(CommerceNoticeTemplate.After)] = after,
            [nameof(CommerceNoticeTemplate.Button)] = button,
            [nameof(CommerceNoticeTemplate.Link)] = link,
        }), cancellationToken);

    public Task SendPaymentOverdueAsync(EmailAddress to, string reference, decimal amount, string code, DateTimeOffset checkBy, Guid orderId, CancellationToken cancellationToken) =>
        NoticeAsync(
            to, $"Overdue: payment to check for {reference}",
            $"The {Kes(amount)} payment reported for invoice {reference} (M-PESA code {code}) was due to be checked by {PdfSharpInvoices.When(checkBy)} and is still waiting.",
            null, null, "Please confirm or reject it now; the payer is waiting for access.", "Open the order", StaffOrder(orderId), cancellationToken);

    public Task SendPaymentConfirmedAsync(EmailAddress to, string reference, decimal amount, decimal? balance, Guid orderId, CancellationToken cancellationToken) =>
        balance is { } left
            ? NoticeAsync(
                to, $"Part payment received for {reference}",
                $"We have confirmed your payment of {Kes(amount)} for invoice {reference}. {Kes(left)} is still to pay, with the same Paybill and account number.",
                null, null, null, "See your order", MyOrder(orderId), cancellationToken)
            : NoticeAsync(
                to, $"Payment confirmed: {reference}",
                $"Thank you. We have confirmed your payment of {Kes(amount)} for invoice {reference}. It is paid in full and what you bought is ready to use now.",
                null, null, "Your receipt is on your order.", "See your order and receipt", MyOrder(orderId), cancellationToken);

    public Task SendPaymentRejectedAsync(EmailAddress to, string reference, string code, string reason, Guid orderId, CancellationToken cancellationToken) =>
        NoticeAsync(
            to, $"We couldn't confirm your payment for {reference}",
            $"We couldn't confirm the payment you reported for invoice {reference} with M-PESA code {code}.",
            "Our finance team wrote:", reason,
            "If you did pay, check the code and amount on your M-PESA message and report it again. Contact support if you need help.",
            "See your order", MyOrder(orderId), cancellationToken);

    public Task SendPapersReadyAsync(EmailAddress to, string reference, IReadOnlyList<string> products, bool boughtForThem, CancellationToken cancellationToken) =>
        NoticeAsync(
            to, "Your papers are ready",
            boughtForThem
                ? $"Exam papers bought for you on invoice {reference} are ready in your purchases."
                : $"Your payment for invoice {reference} is confirmed and your exam papers are ready in your purchases.",
            "Bought:", string.Join('\n', products),
            "Each copy you download carries your name and order number.", "Open your purchases", $"{web.Value.BaseUrl}/account/purchases", cancellationToken);

    public Task SendRefundAsync(EmailAddress to, string reference, decimal amount, string code, string reason, Guid orderId, CancellationToken cancellationToken) =>
        NoticeAsync(
            to, $"Refund for {reference}",
            $"We have refunded {Kes(amount)} for invoice {reference} on M-PESA. The M-PESA code is {code}.",
            "Our finance team wrote:", reason,
            "Contact support if you haven't received it within a day.", "See your order", MyOrder(orderId), cancellationToken);

    public Task SendSubscriptionNoticeAsync(
        EmailAddress to, string subject, string message, string? note, string button, string path, CancellationToken cancellationToken) =>
        NoticeAsync(to, subject, message, note is null ? null : "Our team wrote:", note, null, button, web.Value.BaseUrl + path, cancellationToken);

    public async Task SendPaymentToCheckAsync(
        EmailAddress to, string reference, decimal amount, string payerName, string code, Guid orderId, CancellationToken cancellationToken)
    {
        var money = "KES " + amount.ToString("#,##0", CultureInfo.InvariantCulture);
        var subject = $"Payment to check: {reference}, {money}";
        await sender.SendAsync(await renderer.RenderAsync<PaymentToCheckTemplate>(to, subject, new Dictionary<string, object?>
        {
            [nameof(PaymentToCheckTemplate.Name)] = to.DisplayName,
            [nameof(PaymentToCheckTemplate.Title)] = subject,
            [nameof(PaymentToCheckTemplate.Summary)] = $"{payerName} reports paying {money} on M-PESA for invoice {reference}, with code {code}.",
            [nameof(PaymentToCheckTemplate.Link)] = $"{web.Value.BaseUrl}/staff/orders/{orderId}",
        }), cancellationToken);
    }
}

internal sealed class SubscriptionConfiguration : IEntityTypeConfiguration<Subscription>
{
    public void Configure(EntityTypeBuilder<Subscription> builder)
    {
        builder.ToTable("subscriptions", Schemas.Commerce);
        builder.HasKey(s => s.Id);
        builder.Property(s => s.PlanCode).HasMaxLength(40);
        builder.Property(s => s.PlanName).HasMaxLength(Plan.MaxNameLength);
        builder.Property(s => s.Status).HasConversion<string>().HasMaxLength(20);
        builder.Property(s => s.Reason).HasMaxLength(500);
        builder.Ignore(s => s.RemindFrom);
        builder.HasIndex(s => new { s.UserId, s.PlanId, s.EndsAt });
        builder.HasIndex(s => new { s.Status, s.EndsAt });

        // Staff changing it and the sweep ending it may race: the second save fails rather than overwriting the first.
        builder.Property<uint>("xmin").HasColumnName("xmin").HasColumnType("xid").ValueGeneratedOnAddOrUpdate().IsConcurrencyToken();
        builder.HasIndex(s => s.OrderId);
        builder.HasOne<Order>().WithMany().HasForeignKey(s => s.OrderId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class PaymentSubmissionConfiguration : IEntityTypeConfiguration<PaymentSubmission>
{
    public void Configure(EntityTypeBuilder<PaymentSubmission> builder)
    {
        builder.ToTable("payment_submissions", Schemas.Commerce);
        builder.HasKey(s => s.Id);
        builder.Property(s => s.Code).HasMaxLength(10);

        // A code belongs to one payment across the whole system; only a rejected report frees it.
        builder.HasIndex(s => s.Code).IsUnique().HasFilter("status <> 'Rejected'");
        builder.Property(s => s.Amount).HasPrecision(19, 4);
        builder.Property(s => s.Phone).HasMaxLength(13);
        builder.Property(s => s.Status).HasConversion<string>().HasMaxLength(20);
        builder.Property(s => s.ConfirmedAmount).HasPrecision(19, 4);
        builder.Property(s => s.RejectionReason).HasMaxLength(500);
        builder.Ignore(s => s.CheckBy);
        builder.HasIndex(s => new { s.OrderId, s.SubmittedAt });
        builder.HasIndex(s => new { s.Status, s.SubmittedAt });
        builder.OwnsOne(s => s.Proof, p =>
        {
            p.Property(x => x.Key).HasColumnName("proof_key").HasMaxLength(300);
            p.Property(x => x.ContentType).HasColumnName("proof_content_type").HasMaxLength(100);
            p.Property(x => x.FileName).HasColumnName("proof_file_name").HasMaxLength(255);
            p.Property(x => x.SizeBytes).HasColumnName("proof_size_bytes");
        });

        builder.HasOne<Order>().WithMany().HasForeignKey(s => s.OrderId).OnDelete(DeleteBehavior.Restrict);
        builder.Property<uint>("xmin").HasColumnName("xmin").HasColumnType("xid").ValueGeneratedOnAddOrUpdate().IsConcurrencyToken();
    }
}
