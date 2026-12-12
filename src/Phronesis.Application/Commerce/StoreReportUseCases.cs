using System.Globalization;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Content;
using Phronesis.Application.People;
using Phronesis.Domain.Commerce;
using Phronesis.Domain.Common;
using Phronesis.Domain.Content;

namespace Phronesis.Application.Commerce;

/// <summary>What the store reports read (P7.19).</summary>
public interface IStoreReportData
{
    /// <summary>Store orders (papers, bundles, marking schemes) paid between the times, with who paid.</summary>
    Task<IReadOnlyList<Order>> PaidStoreOrdersAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken);

    /// <summary>The county each of these buyers gave at checkout, where they gave one.</summary>
    Task<IReadOnlyDictionary<Guid, int>> CountiesAsync(IReadOnlyCollection<Guid> userIds, CancellationToken cancellationToken);

    /// <summary>Preview openings per paper between the times (one per viewer, paper and day).</summary>
    Task<IReadOnlyDictionary<Guid, int>> PreviewsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken);

    /// <summary>Marking-scheme requests made between the times.</summary>
    Task<IReadOnlyList<MarkingSchemeRequest>> SchemeRequestsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken);
}

public enum StoreReportGrouping
{
    Day,
    Week,
    Month,
}

/// <summary>
/// The store over a period (P7.19). Copies are papers sold (a bundle of three is three copies); revenue is what paid
/// orders charged, a bundle's price shared evenly between its papers. Conversion is copies sold per 100 previews.
/// </summary>
public sealed record StoreReport(
    DateOnly From, DateOnly To, StoreReportGrouping GroupBy, StoreReportTotals Totals, IReadOnlyList<StoreSalesPeriod> Periods,
    IReadOnlyList<StorePaperSales> Papers, IReadOnlyList<StoreGroupSales> Subjects, IReadOnlyList<StoreGroupSales> Grades,
    IReadOnlyList<StoreGroupSales> Counties, StoreSchemeReport MarkingSchemes);

public sealed record StoreReportTotals(int Orders, int Buyers, int Copies, decimal Revenue, decimal Refunded, int Previews, decimal? ConversionPercent);

/// <summary>Sales in a day, week (from Monday) or month, in Kenyan time.</summary>
public sealed record StoreSalesPeriod(DateOnly Start, int Orders, int Copies, decimal Revenue);

public sealed record StorePaperSales(Guid PaperId, string Reference, string Title, int Copies, decimal Revenue, int Previews, decimal? ConversionPercent);

/// <summary>Sales under a subject, grade or county. A paper in two subjects counts under both.</summary>
public sealed record StoreGroupSales(string Key, string Name, int Orders, int Copies, decimal Revenue);

/// <summary>
/// Marking-scheme requests made in the period: how they were released, what they earned, and how long they took.
/// Review time runs from when a request could first be reviewed to the decision; fulfilment from request to release.
/// </summary>
public sealed record StoreSchemeReport(
    int Requested, int Fulfilled, int Declined, int Cancelled, int Open, int Bundled, int RoleApproved, int Reviewed, decimal Revenue,
    double? MedianReviewHours, double? MedianFulfilmentHours);

/// <summary>Store reports over a period of up to a year, in whole days of Kenyan time, both ends included (P7.19).</summary>
public sealed record GetStoreReport(DateOnly From, DateOnly To, StoreReportGrouping GroupBy = StoreReportGrouping.Month) : IQuery<StoreReport>;

/// <summary>Each paper sold in a period as a CSV row: the order, the paper, its subjects and grades, the buyer's county and its share of the price.</summary>
public sealed record ExportStoreSales(DateOnly From, DateOnly To) : IQuery<CsvFile>;

/// <summary>Store sales broken down to papers, shared by the report and its export.</summary>
internal sealed class StoreSales(IStoreReportData data, IStorePapers papers, StoreCatalogue catalogue)
{
    internal static readonly TimeSpan Eat = TimeSpan.FromHours(3);

    /// <summary>One paper on one paid order, with its share of the line's price.</summary>
    internal sealed record Line(Order Order, OrderItem Item, Guid PaperId, decimal Amount, int? County);

    internal sealed record Paper(string Reference, string Title, IReadOnlyList<int> Grades, IReadOnlyList<ClassifiedSubject> Subjects);

    internal sealed record Sales(IReadOnlyList<Order> Orders, IReadOnlyList<Line> Lines, IReadOnlyDictionary<Guid, Paper> Papers, IReadOnlyDictionary<Guid, int> Counties);

    public static ValidationError? Check(DateOnly from, DateOnly to) =>
        to < from || to.DayNumber - from.DayNumber > 366
            ? new ValidationError(new Dictionary<string, string[]> { ["to"] = ["Choose an end date on or after the start, at most a year later."] })
            : null;

    public static (DateTimeOffset From, DateTimeOffset To) Range(DateOnly from, DateOnly to) =>
        (new DateTimeOffset(from.ToDateTime(TimeOnly.MinValue), Eat).ToUniversalTime(),
            new DateTimeOffset(to.AddDays(1).ToDateTime(TimeOnly.MinValue), Eat).ToUniversalTime());

    public async Task<Sales> ReadAsync(DateTimeOffset from, DateTimeOffset to, IEnumerable<Guid> morePapers, CancellationToken cancellationToken)
    {
        var orders = await data.PaidStoreOrdersAsync(from, to, cancellationToken);
        var counties = await data.CountiesAsync(orders.Select(o => o.PayerId).Distinct().ToList(), cancellationToken);
        var lines = new List<Line>();
        foreach (var order in orders)
        {
            foreach (var item in order.Items.Where(i => i.Type == OrderItemType.StoreProduct && i.PaperIds is { Count: > 0 }))
            {
                var shares = Split(item.Total, item.PaperIds!.Count);
                lines.AddRange(item.PaperIds.Select((paper, i) => new Line(order, item, paper, shares[i], counties.TryGetValue(order.PayerId, out var c) ? c : null)));
            }
        }

        var ids = lines.Select(l => l.PaperId).Concat(morePapers).Distinct().ToList();
        var found = new Dictionary<Guid, Paper>();
        foreach (var resource in await papers.FindAsync(ids, cancellationToken))
        {
            var (grades, subjects, title, _) = StoreCatalogue.Live(resource);
            found[resource.Id] = new Paper(resource.Reference, title, grades, await catalogue.SubjectsAsync(subjects, cancellationToken));
        }

        return new Sales(orders, lines, found, counties);
    }

    /// <summary>A price shared evenly to the cent; the last share takes what rounding leaves.</summary>
    public static IReadOnlyList<decimal> Split(decimal total, int parts)
    {
        var each = Math.Round(total / parts, 2, MidpointRounding.ToZero);
        return Enumerable.Range(0, parts).Select(i => i < parts - 1 ? each : total - (each * (parts - 1))).ToList();
    }

    public static DateOnly Local(DateTimeOffset at) => DateOnly.FromDateTime(at.ToOffset(Eat).DateTime);
}

internal sealed class GetStoreReportHandler(StoreSales sales, IStoreReportData data) : IQueryHandler<GetStoreReport, StoreReport>
{
    public async Task<Result<StoreReport>> Handle(GetStoreReport query, CancellationToken cancellationToken)
    {
        if (StoreSales.Check(query.From, query.To) is { } invalid)
        {
            return invalid;
        }

        var (from, to) = StoreSales.Range(query.From, query.To);
        var previews = await data.PreviewsAsync(from, to, cancellationToken);
        var s = await sales.ReadAsync(from, to, previews.Keys, cancellationToken);
        var lines = s.Lines;

        var copies = lines.Count;
        var totalPreviews = previews.Values.Sum();
        var totals = new StoreReportTotals(
            s.Orders.Count, s.Orders.Select(o => o.PayerId).Distinct().Count(), copies, s.Orders.Sum(o => o.Total), s.Orders.Sum(o => o.AmountRefunded),
            totalPreviews, Conversion(copies, totalPreviews));

        var periods = s.Orders
            .GroupBy(o => Start(StoreSales.Local(o.PaidAt!.Value), query.GroupBy))
            .OrderBy(g => g.Key)
            .Select(g => new StoreSalesPeriod(g.Key, g.Count(), lines.Count(l => g.Contains(l.Order)), g.Sum(o => o.Total)))
            .ToList();

        var paperIds = lines.Select(l => l.PaperId).Concat(previews.Keys).Distinct().Where(s.Papers.ContainsKey);
        var byPaper = paperIds
            .Select(id =>
            {
                var sold = lines.Where(l => l.PaperId == id).ToList();
                var seen = previews.GetValueOrDefault(id);
                var paper = s.Papers[id];
                return new StorePaperSales(id, paper.Reference, paper.Title, sold.Count, sold.Sum(l => l.Amount), seen, Conversion(sold.Count, seen));
            })
            .OrderByDescending(p => p.Revenue).ThenByDescending(p => p.Previews).ThenBy(p => p.Reference, StringComparer.Ordinal)
            .ToList();

        var known = lines.Where(l => s.Papers.ContainsKey(l.PaperId)).ToList();
        var subjects = Group(
            known.SelectMany(l => s.Papers[l.PaperId].Subjects.Select(x => (Key: x.Code, x.Name, Line: l))).ToList());
        var grades = Group(
            known.SelectMany(l => s.Papers[l.PaperId].Grades.Select(g => (Key: g.ToString(CultureInfo.InvariantCulture), Name: $"Grade {g}", Line: l))).ToList(),
            byKey: true);
        var counties = Group(
            lines.Select(l => l.County is { } c
                ? (Key: c.ToString(CultureInfo.InvariantCulture), Name: Counties.Find(c)?.Name ?? c.ToString(CultureInfo.InvariantCulture), Line: l)
                : (Key: "none", Name: "Not given", Line: l)).ToList());

        return new StoreReport(query.From, query.To, query.GroupBy, totals, periods, byPaper, subjects, grades, counties,
            Schemes(await data.SchemeRequestsAsync(from, to, cancellationToken)));
    }

    private static List<StoreGroupSales> Group(IReadOnlyList<(string Key, string Name, StoreSales.Line Line)> rows, bool byKey = false)
    {
        var groups = rows.GroupBy(r => r.Key, StringComparer.Ordinal)
            .Select(g => new StoreGroupSales(g.Key, g.First().Name, g.Select(r => r.Line.Order.Id).Distinct().Count(), g.Count(), g.Sum(r => r.Line.Amount)));
        return byKey
            ? groups.OrderBy(g => int.Parse(g.Key, CultureInfo.InvariantCulture)).ToList()
            : groups.OrderByDescending(g => g.Revenue).ThenBy(g => g.Name, StringComparer.Ordinal).ToList();
    }

    private static StoreSchemeReport Schemes(IReadOnlyList<MarkingSchemeRequest> requests)
    {
        var reviewed = requests
            .Where(r => r.Approval == MarkingSchemeApproval.Reviewed || r.Status == MarkingSchemeRequestStatus.Declined)
            .Where(r => r.DecidedAt is not null)
            .Select(r => (r.DecidedAt!.Value - (r.ReviewableFrom ?? r.RequestedAt)).TotalHours)
            .ToList();
        var fulfilled = requests.Where(r => r.FulfilledAt is not null).Select(r => (r.FulfilledAt!.Value - r.RequestedAt).TotalHours).ToList();
        return new StoreSchemeReport(
            requests.Count,
            requests.Count(r => r.Status == MarkingSchemeRequestStatus.Fulfilled),
            requests.Count(r => r.Status == MarkingSchemeRequestStatus.Declined),
            requests.Count(r => r.Status == MarkingSchemeRequestStatus.Cancelled),
            requests.Count(r => r.Status is MarkingSchemeRequestStatus.UnderReview or MarkingSchemeRequestStatus.AwaitingPayment),
            requests.Count(r => r.Approval == MarkingSchemeApproval.Bundled),
            requests.Count(r => r.Approval == MarkingSchemeApproval.Role),
            requests.Count(r => r.Approval == MarkingSchemeApproval.Reviewed),
            requests.Where(r => r.Status == MarkingSchemeRequestStatus.Fulfilled).Sum(r => r.Price ?? 0),
            Median(reviewed),
            Median(fulfilled));
    }

    internal static decimal? Conversion(int copies, int previews) =>
        previews == 0 ? null : Math.Round(100m * copies / previews, 1, MidpointRounding.AwayFromZero);

    internal static double? Median(IReadOnlyList<double> values)
    {
        if (values.Count == 0)
        {
            return null;
        }

        var sorted = values.Order().ToList();
        var mid = sorted.Count / 2;
        var median = sorted.Count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
        return Math.Round(median, 1, MidpointRounding.AwayFromZero);
    }

    internal static DateOnly Start(DateOnly day, StoreReportGrouping grouping) => grouping switch
    {
        StoreReportGrouping.Day => day,
        StoreReportGrouping.Week => day.AddDays(-(((int)day.DayOfWeek + 6) % 7)),
        _ => new DateOnly(day.Year, day.Month, 1),
    };
}

internal sealed class ExportStoreSalesHandler(StoreSales sales) : IQueryHandler<ExportStoreSales, CsvFile>
{
    public async Task<Result<CsvFile>> Handle(ExportStoreSales query, CancellationToken cancellationToken)
    {
        if (StoreSales.Check(query.From, query.To) is { } invalid)
        {
            return invalid;
        }

        var (from, to) = StoreSales.Range(query.From, query.To);
        var s = await sales.ReadAsync(from, to, [], cancellationToken);
        var content = Csv.Write(
            ["Invoice", "Paid at (EAT)", "Product", "Paper", "Title", "Grades", "Subjects", "County", "Amount (KES)"],
            s.Lines.OrderBy(l => l.Order.PaidAt).ThenBy(l => l.Order.InvoiceNumber).Select(l =>
            {
                var paper = s.Papers.GetValueOrDefault(l.PaperId);
                return (IReadOnlyList<string?>)
                [
                    l.Order.Reference, ExportFinanceHandler.When(l.Order.PaidAt!.Value), l.Item.Description, paper?.Reference, paper?.Title,
                    paper is null ? null : string.Join("; ", paper.Grades), paper is null ? null : string.Join("; ", paper.Subjects.Select(x => x.Name)),
                    l.County is { } c ? Counties.Find(c)?.Name : null, ExportFinanceHandler.Money(l.Amount),
                ];
            }));
        return new CsvFile($"Phronesis store sales {query.From:yyyy-MM-dd} to {query.To:yyyy-MM-dd}.csv", content);
    }
}
