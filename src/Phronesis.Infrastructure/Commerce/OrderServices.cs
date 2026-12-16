using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PdfSharp;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Commerce;
using Phronesis.Application.People;
using Phronesis.Domain.Admin;
using Phronesis.Domain.Commerce;
using Phronesis.Domain.Identity;
using Phronesis.Infrastructure.Assessments;
using Phronesis.Infrastructure.Content;
using Phronesis.Infrastructure.Persistence;

namespace Phronesis.Infrastructure.Commerce;

/// <summary>How invoices are paid (O-09). Nothing can be sold until the Paybill number is set.</summary>
public sealed class CommerceOptions : IValidatableObject
{
    public const string Section = "Commerce";

    /// <summary>The business's M-PESA Paybill number (5 to 7 digits).</summary>
    public string? PaybillNumber { get; init; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!string.IsNullOrWhiteSpace(PaybillNumber) && (PaybillNumber.Trim().Length is < 5 or > 7 || !PaybillNumber.Trim().All(char.IsAsciiDigit)))
        {
            yield return new ValidationResult("Commerce:PaybillNumber must be the 5 to 7 digit M-PESA Paybill number.");
        }
    }
}

internal sealed class PaybillSettings(IOptions<CommerceOptions> options) : IPaybillSettings
{
    public string? PaybillNumber => string.IsNullOrWhiteSpace(options.Value.PaybillNumber) ? null : options.Value.PaybillNumber.Trim();
}

internal sealed class EfOrderRepository(PhronesisDbContext db) : IOrderRepository
{
    public const string InvoiceSequence = "invoice_numbers";

    public void Add(Order order) => db.Add(order);

    public Task<Order?> FindAsync(Guid id, CancellationToken cancellationToken) =>
        db.Set<Order>().SingleOrDefaultAsync(o => o.Id == id, cancellationToken);

    public Task<long> NextInvoiceNumberAsync(CancellationToken cancellationToken) =>
        db.Database.SqlQueryRaw<long>($"SELECT nextval('{Schemas.Commerce}.{InvoiceSequence}') AS \"Value\"").SingleAsync(cancellationToken);

    public async Task<IReadOnlyList<Order>> OpenAsync(Guid payerId, Guid forUserId, DateTimeOffset at, CancellationToken cancellationToken) =>
        await db.Set<Order>()
            .Where(o => o.PayerId == payerId && o.ForUserId == forUserId
                && ((o.Status == OrderStatus.AwaitingPayment && o.DueAt > at) || o.Status == OrderStatus.AwaitingConfirmation))
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<Order>> DueForExpiryAsync(DateTimeOffset at, int limit, CancellationToken cancellationToken) =>
        await db.Set<Order>()
            .Where(o => o.Status == OrderStatus.AwaitingPayment && o.DueAt <= at)
            .OrderBy(o => o.DueAt).Take(limit)
            .ToListAsync(cancellationToken);
}

internal sealed class EfOrderReader(PhronesisDbContext db) : IOrderReader
{
    private sealed class Row
    {
        public Order Order { get; init; } = null!;

        public string PayerName { get; init; } = string.Empty;

        public string PayerEmail { get; init; } = string.Empty;

        public string ForName { get; init; } = string.Empty;

        public string ForEmail { get; init; } = string.Empty;
    }

    private IQueryable<Row> Rows(IQueryable<Order>? orders = null) =>
        from o in (orders ?? db.Set<Order>()).AsNoTracking()
        join p in db.Set<User>().AsNoTracking() on o.PayerId equals p.Id
        join f in db.Set<User>().AsNoTracking() on o.ForUserId equals f.Id
        select new Row { Order = o, PayerName = p.DisplayName, PayerEmail = p.Email, ForName = f.DisplayName, ForEmail = f.Email };

    /// <summary>Orders with a store line (items are JSON with the type as a number); store orders hold nothing else.</summary>
    internal static IQueryable<Order> StoreOrders(PhronesisDbContext db)
    {
        var product = $"[{{\"type\":{(int)OrderItemType.StoreProduct}}}]";
        var scheme = $"[{{\"type\":{(int)OrderItemType.MarkingScheme}}}]";
        return db.Set<Order>().FromSql($"SELECT o.*, o.xmin FROM commerce.orders o WHERE o.items @> {product}::jsonb OR o.items @> {scheme}::jsonb");
    }

    private static OrderWithPeople Of(Row r) => new(
        r.Order, new OrderPerson(r.Order.PayerId, r.PayerName, r.PayerEmail), new OrderPerson(r.Order.ForUserId, r.ForName, r.ForEmail));

    public async Task<OrderWithPeople?> FindAsync(Guid id, CancellationToken cancellationToken) =>
        await Rows().Where(r => r.Order.Id == id).SingleOrDefaultAsync(cancellationToken) is { } row ? Of(row) : null;

    public async Task<IReadOnlyList<OrderWithPeople>> ForPersonAsync(Guid userId, CancellationToken cancellationToken) =>
        (await Rows().Where(r => r.Order.PayerId == userId || r.Order.ForUserId == userId)
            .OrderByDescending(r => r.Order.IssuedAt).Take(200).ToListAsync(cancellationToken))
        .Select(Of).ToList();

    public async Task<PagedResult<OrderWithPeople>> SearchAsync(
        string? search, OrderStatus? status, DateTimeOffset at, PageRequest page, CancellationToken cancellationToken, bool storeOnly = false)
    {
        var rows = storeOnly ? Rows(StoreOrders(db)) : Rows();
        if (search is not null)
        {
            if (Order.ParseReference(search) is { } number)
            {
                rows = rows.Where(r => r.Order.InvoiceNumber == number);
            }
            else
            {
                var pattern = "%" + search.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal) + "%";
                rows = rows.Where(r => EF.Functions.ILike(r.PayerName, pattern, "\\") || EF.Functions.ILike(r.PayerEmail, pattern, "\\")
                    || EF.Functions.ILike(r.ForName, pattern, "\\") || EF.Functions.ILike(r.ForEmail, pattern, "\\"));
            }
        }

        rows = status switch
        {
            OrderStatus.AwaitingPayment => rows.Where(r => r.Order.Status == OrderStatus.AwaitingPayment && r.Order.DueAt > at),
            OrderStatus.Expired => rows.Where(r => r.Order.Status == OrderStatus.Expired || (r.Order.Status == OrderStatus.AwaitingPayment && r.Order.DueAt <= at)),
            { } s => rows.Where(r => r.Order.Status == s),
            null => rows,
        };

        var total = await rows.LongCountAsync(cancellationToken);
        var items = await rows.OrderByDescending(r => r.Order.IssuedAt).ThenByDescending(r => r.Order.InvoiceNumber)
            .Skip(page.Skip).Take(page.Size).ToListAsync(cancellationToken);
        return new PagedResult<OrderWithPeople>(items.Select(Of).ToList(), page.Page, page.Size, total);
    }
}

internal sealed class OrderConfiguration : IEntityTypeConfiguration<Order>
{
    public void Configure(EntityTypeBuilder<Order> builder)
    {
        builder.ToTable("orders", Schemas.Commerce);
        builder.HasIndex(o => o.PaidAt);
        builder.HasKey(o => o.Id);
        builder.HasIndex(o => o.InvoiceNumber).IsUnique();
        builder.Ignore(o => o.Reference);
        builder.Property(o => o.Status).HasConversion<string>().HasMaxLength(20);
        builder.Property(o => o.Total).HasPrecision(19, 4);
        builder.Property(o => o.AmountPaid).HasPrecision(19, 4);
        builder.Property(o => o.AmountRefunded).HasPrecision(19, 4);
        builder.Ignore(o => o.Balance);
        builder.Property(o => o.SettlementNote).HasMaxLength(500);
        builder.Property(o => o.Currency).HasMaxLength(3);
        builder.Property<List<OrderItem>>("_items").AsJson("items", []);
        builder.Ignore(o => o.Items);
        builder.HasIndex(o => new { o.PayerId, o.IssuedAt });
        builder.HasIndex(o => new { o.ForUserId, o.IssuedAt });
        builder.HasIndex(o => new { o.Status, o.DueAt });

        // Paying and expiring may race (P7.5): the second save fails rather than overwriting the first.
        builder.Property<uint>("xmin").HasColumnName("xmin").HasColumnType("xid").ValueGeneratedOnAddOrUpdate().IsConcurrencyToken();
    }
}

/// <summary>
/// Every minute: records the expiry of unpaid invoices, so lists agree with what payers see; reminds finance of overdue
/// payment checks; ends subscriptions past their time and reminds holders of those ending soon.
/// </summary>
internal sealed partial class OrderExpirer(IServiceScopeFactory scopes, ILogger<OrderExpirer> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var timer = new PeriodicTimer(Interval);
            do
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var result = await scope.ServiceProvider.GetRequiredService<ICommandHandler<ExpireUnpaidOrders, int>>()
                        .Handle(new ExpireUnpaidOrders(), stoppingToken);
                    if (result is { IsSuccess: true, Value: > 0 })
                    {
                        LogExpired(result.Value);
                    }

                    // A fresh scope: each piece of work commits on its own.
                    await using var reminders = scopes.CreateAsyncScope();
                    await reminders.ServiceProvider.GetRequiredService<ICommandHandler<RemindOverduePayments, int>>()
                        .Handle(new RemindOverduePayments(), stoppingToken);

                    await using var subscriptions = scopes.CreateAsyncScope();
                    await subscriptions.ServiceProvider.GetRequiredService<ICommandHandler<SweepSubscriptions, int>>()
                        .Handle(new SweepSubscriptions(), stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    LogFailed(ex);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The host is stopping: a normal end, not a failure.
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Expired {Count} unpaid invoices")]
    private partial void LogExpired(int count);

    [LoggerMessage(Level = LogLevel.Error, Message = "Expiring unpaid invoices failed; retrying on the next tick")]
    private partial void LogFailed(Exception exception);
}

/// <summary>
/// The invoice as a one-page A4 PDF, written with the standard Helvetica fonts every PDF reader has built in, so
/// nothing depends on fonts installed on the server. Times are East Africa Time.
/// </summary>
internal sealed class PdfSharpInvoices : IInvoicePdf
{
    private const double Left = 56;
    private const double Width = 595;
    private const double Height = 842;

    public byte[] Render(InvoiceDocument invoice)
    {
        var o = invoice.Order;
        using var document = new PdfDocument();
        var kind = invoice.Receipt ? "Receipt" : "Invoice";
        document.Info.Title = $"Phronesis {kind.ToLowerInvariant()} {o.Reference}";
        var page = document.AddPage();
        page.Width = PdfSharp.Drawing.XUnit.FromPoint(Width);
        page.Height = PdfSharp.Drawing.XUnit.FromPoint(Height);

        var fonts = new PdfDictionary(document);
        fonts.Elements["/R"] = Font(document, "/Helvetica");
        fonts.Elements["/B"] = Font(document, "/Helvetica-Bold");
        var resources = new PdfDictionary(document);
        resources.Elements["/Font"] = fonts;
        page.Elements["/Resources"] = resources;

        var c = new Content();
        var y = Height - 72;
        var from = invoice.From;
        // The right-hand column starts at 360, so a long name is set smaller to fit beside it.
        c.Text("B", from.Name.Length <= 20 ? 20 : from.Name.Length <= 28 ? 15 : 11, Left, y, from.Name);
        var business = y - 4;
        foreach (var line in BusinessLines(from))
        {
            business -= 11;
            c.Text("R", 9, Left, business, line);
        }

        c.Text("B", 16, 360, y, kind + " " + o.Reference);
        y -= 20;
        c.Text("R", 10, 360, y, "Issued: " + When(o.IssuedAt));
        y -= 14;
        c.Text("R", 10, 360, y, (o.Status == OrderStatus.AwaitingPayment ? "Pay by: " : "Was due: ") + When(o.DueAt));
        y -= 14;
        c.Text("B", 10, 360, y, "Status: " + StatusText(o));

        y = Math.Min(y - 40, business - 26);
        c.Text("B", 11, Left, y, "Billed to");
        y -= 15;
        c.Text("R", 10, Left, y, o.PayerName);
        y -= 13;
        c.Text("R", 10, Left, y, invoice.PayerEmail);
        if (o.ForUserId != o.PayerId)
        {
            y -= 20;
            c.Text("B", 11, Left, y, "For");
            y -= 15;
            c.Text("R", 10, Left, y, o.ForName);
        }

        y -= 36;
        c.Text("B", 10, Left, y, "Item");
        c.Text("B", 10, 300, y, "Length");
        c.Text("B", 10, 390, y, "Qty");
        c.Text("B", 10, 440, y, "Amount");
        y -= 6;
        c.Line(Left, y, Width - Left, y);
        foreach (var item in o.Items)
        {
            y -= 16;
            c.Text("R", 10, Left, y, item.Description);
            c.Text("R", 10, 300, y, item.Duration is null ? string.Empty : DurationText(item.Duration));
            c.Text("R", 10, 390, y, item.Quantity.ToString(CultureInfo.InvariantCulture));
            c.Text("R", 10, 440, y, Money(o.Currency, item.Total));
        }

        y -= 8;
        c.Line(Left, y, Width - Left, y);
        y -= 18;
        c.Text("B", 11, 390, y, "Total");
        c.Text("B", 11, 440, y, Money(o.Currency, o.Total));
        if (o.AmountPaid > 0 && !invoice.Receipt)
        {
            y -= 16;
            c.Text("R", 10, 390, y, "Paid");
            c.Text("R", 10, 440, y, Money(o.Currency, o.AmountPaid));
            y -= 16;
            c.Text("B", 11, 390, y, "Balance");
            c.Text("B", 11, 440, y, Money(o.Currency, o.Balance));
        }

        if (invoice.Receipt)
        {
            y -= 40;
            c.Text("B", 12, Left, y, "Payments received");
            y -= 18;
            c.Text("B", 10, Left, y, "M-PESA code");
            c.Text("B", 10, 170, y, "Paid");
            c.Text("B", 10, 330, y, "From");
            c.Text("B", 10, 440, y, "Amount");
            foreach (var p in invoice.Payments ?? [])
            {
                y -= 16;
                c.Text("R", 10, Left, y, p.Code);
                c.Text("R", 10, 170, y, When(p.PaidAt));
                c.Text("R", 10, 330, y, p.Phone);
                c.Text("R", 10, 440, y, Money(o.Currency, p.ConfirmedAmount ?? p.Amount));
            }

            y -= 18;
            c.Text("B", 11, 390, y, "Received");
            c.Text("B", 11, 440, y, Money(o.Currency, o.AmountPaid));
            if (o.SettlementNote is { } note)
            {
                y -= 8;
                foreach (var line in Wrap("Settled by finance: " + note, 100))
                {
                    y -= 12;
                    c.Text("R", 9, Left, y, line);
                }
            }
        }

        if (o.Pay is { } pay)
        {
            y -= 48;
            c.Text("B", 12, Left, y, "How to pay with M-PESA");
            string[] steps =
            [
                "1. On M-PESA, choose Lipa na M-PESA, then Pay Bill.",
                "2. Business number: " + pay.PaybillNumber,
                "3. Account number: " + pay.Account,
                "4. Amount: " + Money(o.Currency, pay.Amount),
                "5. Then give us the M-PESA confirmation code on Phronesis, on this order's page.",
            ];
            foreach (var step in steps)
            {
                y -= 16;
                c.Text("R", 10, Left, y, step);
            }
        }

        c.Text("R", 8, Left, 40, $"Prepared {When(invoice.At)}. Amounts in Kenyan shillings. Keep this invoice for your records.");

        page.Contents.AppendContent().CreateStream(Encoding.ASCII.GetBytes(c.ToString()));
        using var result = new MemoryStream();
        document.Save(result, false);
        return result.ToArray();
    }

    /// <summary>Who is billing: registered name, address, how to reach them and the tax number, as far as staff filled them in.</summary>
    private static IEnumerable<string> BusinessLines(OrganisationDetails from)
    {
        string?[] details =
        [
            from.LegalName == from.Name ? null : from.LegalName,
            from.Address,
            string.Join(", ", new[] { from.Phone, from.Email }.Where(d => d is not null)),
            from.KraPin is null ? null : "KRA PIN: " + from.KraPin,
        ];
        return details.Where(d => !string.IsNullOrEmpty(d)).SelectMany(d => Wrap(d!, 55));
    }

    private static PdfReference Font(PdfDocument document, string name)
    {
        var font = new PdfDictionary(document);
        font.Elements["/Type"] = new PdfName("/Font");
        font.Elements["/Subtype"] = new PdfName("/Type1");
        font.Elements["/BaseFont"] = new PdfName(name);
        font.Elements["/Encoding"] = new PdfName("/WinAnsiEncoding");
        document.Internals.AddObject(font);
        return font.Reference!;
    }

    private static string StatusText(OrderView o) => o.Status switch
    {
        OrderStatus.AwaitingPayment => "Awaiting payment",
        OrderStatus.Paid => "Paid" + (o.PaidAt is { } paid ? " " + When(paid) : string.Empty),
        OrderStatus.Expired => "Expired (not paid in time)",
        _ => "Cancelled",
    };

    private static IEnumerable<string> Wrap(string text, int width)
    {
        var line = new StringBuilder();
        foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.Length > 0 && line.Length + 1 + word.Length > width)
            {
                yield return line.ToString();
                line.Clear();
            }

            line.Append(line.Length > 0 ? " " : string.Empty).Append(word);
        }

        if (line.Length > 0)
        {
            yield return line.ToString();
        }
    }

    internal static string Money(string currency, decimal amount) =>
        currency + " " + amount.ToString("#,##0.00", CultureInfo.InvariantCulture);

    internal static string When(DateTimeOffset at) =>
        at.ToOffset(KenyaTime.Offset).ToString("d MMM yyyy, h:mm tt", CultureInfo.InvariantCulture)
            .Replace("AM", "am", StringComparison.Ordinal).Replace("PM", "pm", StringComparison.Ordinal) + " EAT";

    internal static string DurationText(string iso) => PlanDuration.Parse(iso) is { } d
        ? $"{d.Amount} {d.Unit switch { 'H' => "hour", 'D' => "day", 'W' => "week", 'M' => "month", _ => "year" }}{(d.Amount == 1 ? string.Empty : "s")}"
        : iso;

    private sealed class Content
    {
        private readonly StringBuilder _ops = new();

        private static string N(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);

        public void Text(string font, double size, double x, double y, string text) =>
            _ops.Append("BT /").Append(font).Append(' ').Append(N(size)).Append(" Tf 0.1 0.1 0.1 rg ")
                .Append(N(x)).Append(' ').Append(N(y)).Append(" Td (")
                .Append(PdfSharpDocuments.Escape(PdfSharpDocuments.ToWinAnsi(text))).Append(") Tj ET\n");

        public void Line(double x1, double y1, double x2, double y2) =>
            _ops.Append("0.6 0.6 0.6 RG 0.5 w ").Append(N(x1)).Append(' ').Append(N(y1)).Append(" m ")
                .Append(N(x2)).Append(' ').Append(N(y2)).Append(" l S\n");

        public override string ToString() => _ops.ToString();
    }
}
