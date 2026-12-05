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
