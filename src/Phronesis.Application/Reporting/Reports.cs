using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Commerce;
using Phronesis.Domain.Common;
using Phronesis.Domain.Reporting;

namespace Phronesis.Application.Reporting;

public enum ReportGrouping
{
    Day,

    /// <summary>From Monday.</summary>
    Week,
    Month,
}

/// <summary>How a figure is written.</summary>
public enum ReportUnit
{
    Count,

    /// <summary>Kenyan shillings.</summary>
    Money,
    Percent,
    Days,

    /// <summary>Out of five.</summary>
    Rating,
}

/// <param name="Note">What it counts, where the name alone could mislead.</param>
/// <param name="Now">It is how things stand now, whatever the period.</param>
/// <param name="Value">Null when there is nothing to work it out from, such as an average of no results.</param>
public sealed record ReportFigure(string Key, string Name, ReportUnit Unit, bool Now, string? Note, decimal? Value);

public sealed record ReportColumn(string Key, string Name, ReportUnit Unit);

/// <param name="Values">One per column, in order.</param>
public sealed record ReportRow(string Key, string Name, IReadOnlyList<decimal?> Values);

public sealed record ReportTable(string Key, string Name, IReadOnlyList<ReportColumn> Columns, IReadOnlyList<ReportRow> Rows);

/// <summary>
/// One report over a period: its headline figures, how they went day by day (or by week or month), and what they break
/// down into. Days are Kenyan days. A period's row key is its first day.
/// </summary>
public sealed record ReportView(
    ReportKind Kind, DateOnly From, DateOnly To, ReportGrouping GroupBy, DateTimeOffset AsOf, IReadOnlyList<ReportFigure> Figures, ReportTable Periods,
    IReadOnlyList<ReportTable> Breakdowns);

/// <summary>The period and filters as the database reads them. <paramref name="To"/> is the first moment after the last day.</summary>
public sealed record ReportScope(DateTimeOffset From, DateTimeOffset To, DateTimeOffset Now, int? Grade = null, string? Subject = null, string? Plan = null,
    int? CountyCode = null);

/// <summary>A dashboard figure, with the same figure for the period before when it is about the period.</summary>
public sealed record DashboardFigure(string Key, string Name, ReportUnit Unit, bool Now, string? Note, decimal? Value, decimal? Previous);

/// <param name="Report">The report with the detail, where there is one.</param>
public sealed record DashboardSection(string Key, string Name, ReportKind? Report, IReadOnlyList<DashboardFigure> Figures);

/// <summary>
/// How the platform is doing (P10.2). Figures about a period are for <paramref name="From"/> to <paramref name="To"/>
/// with the same number of days before it to compare with; the rest are as things stand at <paramref name="AsOf"/>.
/// </summary>
/// <param name="IncludesMoney">Whether the reader may see amounts of money; without it those figures are left out.</param>
public sealed record Dashboard(
    DateOnly From, DateOnly To, DateOnly PreviousFrom, DateOnly PreviousTo, DateTimeOffset AsOf, bool IncludesMoney, IReadOnlyList<DashboardSection> Sections);

/// <summary>Reads the reports' figures and rows.</summary>
public interface IReportData
{
    Task<IReadOnlyList<ReportFigure>> FiguresAsync(ReportKind kind, ReportScope scope, CancellationToken cancellationToken);

    /// <summary>Only periods in which something happened; the caller fills the gaps.</summary>
    Task<ReportTable> PeriodsAsync(ReportKind kind, ReportScope scope, ReportGrouping groupBy, CancellationToken cancellationToken);

    Task<IReadOnlyList<ReportTable>> BreakdownsAsync(ReportKind kind, ReportScope scope, CancellationToken cancellationToken);

    /// <summary>Exam paper sales.</summary>
    Task<IReadOnlyList<ReportFigure>> PaperSalesAsync(ReportScope scope, CancellationToken cancellationToken);

    /// <summary>Safeguarding concerns and help requests that are still open.</summary>
    Task<IReadOnlyList<ReportFigure>> ConcernsAsync(ReportScope scope, CancellationToken cancellationToken);

    IReadOnlyList<string> Headers(ReportKind kind);

    /// <summary>The rows behind the report, read one at a time so a large report never sits in memory.</summary>
    IAsyncEnumerable<IReadOnlyList<string?>> RowsAsync(ReportKind kind, ReportScope scope, int? limit, CancellationToken cancellationToken);
}

/// <summary>What was asked for: whole days in Kenyan time, both ends included.</summary>
public sealed record ReportRequest(ReportKind Kind, DateOnly From, DateOnly To, int? Grade, string? Subject, string? Plan)
{
    public ReportScope At(DateTimeOffset now)
    {
        var (from, to) = StoreSales.Range(From, To);
        return new ReportScope(from, to, now, Grade, Text(Subject), Text(Plan));
    }

    public ReportExportScope ForExport() => new(Kind, From, To, Grade, Text(Subject), Text(Plan));

    public string FileName => $"Phronesis {Kind.ToString().ToLowerInvariant()} {From:yyyy-MM-dd} to {To:yyyy-MM-dd}.csv";

    public static ReportRequest Of(ReportExport export) => new(export.Kind, export.From, export.To, export.Grade, export.Subject, export.Plan);

    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

public static class ReportRules
{
    /// <summary>The most rows a CSV is written with while the reader waits; beyond it the file is made in the background.</summary>
    public const int MaxDirectRows = 5000;

    /// <summary>The most exports one person may have waiting.</summary>
    public const int MaxWaiting = 3;

    public static readonly Error NotFound = Error.NotFound("reports.export_not_found", "There is no such export.");

    public static readonly Error NotReady = Error.Conflict("reports.export_not_ready", "This file isn't ready, or it has been deleted. Ask for a new one if you still need it.");

    public static readonly Error TooLarge = Error.Conflict(
        "reports.too_large", $"This report has more than {MaxDirectRows:N0} rows. Ask for it as a file: it is made in the background and you are told when it is ready.");

    public static readonly Error TooManyWaiting = Error.Conflict(
        "reports.too_many_exports", $"You already have {MaxWaiting} files being made. Wait for one to finish, then ask again.");

    public static readonly Error MoneyNotAllowed = Error.Forbidden("reports.finance_only", "Only people with access to finance reports may see this report.");

    /// <summary>The permission a report needs. Money is for finance only.</summary>
    public static string PermissionFor(ReportKind kind) => kind == ReportKind.Payments ? Permissions.FinanceReports.View : Permissions.Reports.View;

    /// <summary>Refuses periods out of order or longer than a year, and filters the report doesn't have, rather than ignoring them.</summary>
    public static ValidationError? Check(ReportRequest r)
    {
        ArgumentNullException.ThrowIfNull(r);
        if (StoreSales.Check(r.From, r.To) is { } period)
        {
            return period;
        }

        var academic = r.Kind is not (ReportKind.Subscriptions or ReportKind.Payments);
        var errors = new Dictionary<string, string[]>();
        if (r.Grade is { } grade && (!academic || grade is < 1 or > 12))
        {
            errors["grade"] = [academic ? "Choose a grade from 1 to 12." : "This report can't be filtered by grade."];
        }

        if (!string.IsNullOrWhiteSpace(r.Subject) && (!academic || r.Subject.Length > 60))
        {
            errors["subject"] = [academic ? "Choose a subject." : "This report can't be filtered by subject."];
        }

        if (!string.IsNullOrWhiteSpace(r.Plan) && (r.Kind != ReportKind.Subscriptions || r.Plan.Length > 40))
        {
            errors["plan"] = [r.Kind == ReportKind.Subscriptions ? "Choose a plan." : "This report can't be filtered by plan."];
        }

        return errors.Count > 0 ? new ValidationError(errors) : null;
    }

    public static DateOnly Start(DateOnly day, ReportGrouping grouping) => GetStoreReportHandler.Start(day, grouping switch
    {
        ReportGrouping.Day => StoreReportGrouping.Day,
        ReportGrouping.Week => StoreReportGrouping.Week,
        _ => StoreReportGrouping.Month,
    });

    /// <summary>A row for every period, so charts show the quiet ones. Counts and money are zero in them; averages stay empty.</summary>
    internal static ReportTable FillGaps(ReportTable table, DateOnly from, DateOnly to, ReportGrouping grouping)
    {
        var found = table.Rows.ToDictionary(r => r.Key, StringComparer.Ordinal);
        var empty = table.Columns.Select(c => c.Unit is ReportUnit.Count or ReportUnit.Money ? 0m : (decimal?)null).ToList();
        var rows = new List<ReportRow>();
        for (var start = Start(from, grouping); start <= to; start = grouping switch
             {
                 ReportGrouping.Day => start.AddDays(1),
                 ReportGrouping.Week => start.AddDays(7),
                 _ => start.AddMonths(1),
             })
        {
            var key = $"{start:yyyy-MM-dd}";
            rows.Add(found.GetValueOrDefault(key) ?? new ReportRow(key, key, empty));
        }

        return table with { Rows = rows };
    }
}

// ---------------------------------------------------------------- reading reports

/// <summary>A report over up to a year.</summary>
public sealed record GetReport(ReportRequest Request, ReportGrouping GroupBy = ReportGrouping.Month) : IQuery<ReportView>;

internal sealed class GetReportHandler(IReportData data, IClock clock) : IQueryHandler<GetReport, ReportView>
{
    public async Task<Result<ReportView>> Handle(GetReport query, CancellationToken cancellationToken)
    {
        var r = query.Request;
        if (ReportRules.Check(r) is { } invalid)
        {
            return invalid;
        }

        var now = clock.UtcNow;
        var scope = r.At(now);
        return new ReportView(
            r.Kind, r.From, r.To, query.GroupBy, now,
            await data.FiguresAsync(r.Kind, scope, cancellationToken),
            ReportRules.FillGaps(await data.PeriodsAsync(r.Kind, scope, query.GroupBy, cancellationToken), r.From, r.To, query.GroupBy),
            await data.BreakdownsAsync(r.Kind, scope, cancellationToken));
    }
}

/// <summary>The dashboard for a period; this month so far when none is given.</summary>
public sealed record GetDashboard(DateOnly? From = null, DateOnly? To = null) : IQuery<Dashboard>;

internal sealed class GetDashboardHandler(IReportData data, ICurrentUser user, IClock clock) : IQueryHandler<GetDashboard, Dashboard>
{
    private static readonly (ReportKind Kind, string Name)[] Reports =
    [
        (ReportKind.Learners, "Learners"),
        (ReportKind.Teachers, "Teachers"),
        (ReportKind.Content, "Content"),
        (ReportKind.Subscriptions, "Subscriptions"),
        (ReportKind.Payments, "Revenue"),
        (ReportKind.Classes, "Classes and attendance"),
        (ReportKind.Assessments, "Assessments"),
    ];

    public async Task<Result<Dashboard>> Handle(GetDashboard query, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var today = StoreSales.Local(now);
        var to = query.To ?? today;
        var from = query.From ?? new DateOnly(to.Year, to.Month, 1);
        if (StoreSales.Check(from, to) is { } invalid)
        {
            return invalid;
        }

        var previousTo = from.AddDays(-1);
        var previousFrom = previousTo.AddDays(from.DayNumber - to.DayNumber);
        var money = user.HasPermission(Permissions.FinanceReports.View);
        var sections = new List<DashboardSection>();

        async Task AddAsync(string key, string name, ReportKind? report, Func<ReportScope, Task<IReadOnlyList<ReportFigure>>> read)
        {
            var current = await read(Scope(from, to, now));
            var previous = (await read(Scope(previousFrom, previousTo, now))).ToDictionary(f => f.Key, f => f.Value, StringComparer.Ordinal);
            sections.Add(new DashboardSection(key, name, report, current
                .Where(f => money || f.Unit != ReportUnit.Money)
                .Select(f => new DashboardFigure(f.Key, f.Name, f.Unit, f.Now, f.Note, f.Value, f.Now ? null : previous.GetValueOrDefault(f.Key)))
                .ToList()));
        }

        foreach (var (kind, name) in Reports)
        {
            if (money || kind != ReportKind.Payments)
            {
                await AddAsync(kind.ToString().ToLowerInvariant(), name, kind, scope => data.FiguresAsync(kind, scope, cancellationToken));
            }

            if (kind == ReportKind.Payments)
            {
                await AddAsync("papers", "Exam paper sales", null, scope => data.PaperSalesAsync(scope, cancellationToken));
            }
        }

        await AddAsync("concerns", "Concerns and support", null, scope => data.ConcernsAsync(scope, cancellationToken));
        return new Dashboard(from, to, previousFrom, previousTo, now, money, sections);
    }

    private static ReportScope Scope(DateOnly from, DateOnly to, DateTimeOffset now)
    {
        var (start, end) = StoreSales.Range(from, to);
        return new ReportScope(start, end, now);
    }
}

/// <summary>The rows behind a report as CSV, when there are few enough to write while the reader waits.</summary>
[Audited("reports.export")]
public sealed record ExportReport(ReportRequest Request) : ICommand<CsvFile>;

internal sealed class ExportReportHandler(IReportData data, IAuditTrail audit, IClock clock) : ICommandHandler<ExportReport, CsvFile>
{
    public async Task<Result<CsvFile>> Handle(ExportReport command, CancellationToken cancellationToken)
    {
        var r = command.Request;
        if (ReportRules.Check(r) is { } invalid)
        {
            return invalid;
        }

        var rows = new List<IReadOnlyList<string?>>();
        await foreach (var row in data.RowsAsync(r.Kind, r.At(clock.UtcNow), ReportRules.MaxDirectRows + 1, cancellationToken))
        {
            rows.Add(row);
        }

        if (rows.Count > ReportRules.MaxDirectRows)
        {
            return ReportRules.TooLarge;
        }

        audit.Record("reports.export", "Report", r.Kind.ToString(), after: new { r.From, r.To, r.Grade, r.Subject, r.Plan, Rows = rows.Count });
        return new CsvFile(r.FileName, Csv.Write(data.Headers(r.Kind), rows));
    }
}
