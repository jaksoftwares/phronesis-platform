using System.Globalization;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Commerce;
using Phronesis.Domain.Common;

namespace Phronesis.Application.Reporting;

/// <summary>
/// Phronesis across Kenya (P10.7, D-016): people, sales and class activity by the county on each person's profile.
/// Every county has a row, so places Phronesis hasn't reached yet show too.
/// </summary>
/// <param name="Totals">The country as a whole, one per column.</param>
/// <param name="IncludesMoney">Whether the reader may see amounts of money; without it that column is left out.</param>
public sealed record CountiesView(DateOnly From, DateOnly To, DateTimeOffset AsOf, bool IncludesMoney, ReportTable Counties, IReadOnlyList<decimal?> Totals);

/// <param name="LearnersPerTeacher">Null when no active teacher is approved for it.</param>
/// <param name="CountiesWithoutTeacher">Counties with learners taking it and no teacher of it. Classes are online, so this shows where to recruit, not who goes untaught.</param>
public sealed record CoverageSubject(string Code, string Name, int Learners, int Teachers, decimal? LearnersPerTeacher, int CountiesWithoutTeacher);

/// <summary>One subject in one county; only pairs with a learner or a teacher are listed.</summary>
public sealed record CoverageCell(int CountyCode, string County, string SubjectCode, int Learners, int Teachers);

/// <summary>Active learners taking each subject, and active teachers approved for it, across the country and by county.</summary>
public sealed record CoverageView(DateTimeOffset AsOf, int? Grade, int? CountyCode, IReadOnlyList<CoverageSubject> Subjects, IReadOnlyList<CoverageCell> Cells);

/// <summary>How quickly one kind of work is done. Times are working hours (Monday to Friday, 08:00 to 17:00 in Kenya).</summary>
/// <param name="Target">The target in words; null where Phronesis hasn't set one.</param>
/// <param name="Finished">Finished in the period.</param>
/// <param name="OnTimePercent">Of those finished, how many met the target; null without a target or when none finished.</param>
/// <param name="MedianHours">Half took less than this.</param>
/// <param name="SlowestTenthHours">Nine in ten took no longer than this.</param>
/// <param name="Waiting">Waiting now, whatever the period.</param>
/// <param name="Overdue">Waiting now and past the target; null without a target.</param>
/// <param name="LongestWaitHours">How long the oldest one waiting has waited so far.</param>
public sealed record ServiceLevel(
    string Key, string Name, string? Target, int Finished, decimal? OnTimePercent, decimal? MedianHours, decimal? SlowestTenthHours, int Waiting, int? Overdue,
    decimal? LongestWaitHours);

public sealed record ServiceLevelsView(DateOnly From, DateOnly To, DateTimeOffset AsOf, IReadOnlyList<ServiceLevel> Levels);

/// <param name="Finished">Null while it is still waiting.</param>
/// <param name="Due">Null where there is no target, or the target is worked out from <paramref name="Started"/>.</param>
public sealed record ServiceItem(string Key, DateTimeOffset Started, DateTimeOffset? Finished, DateTimeOffset? Due);

public sealed record CoverageData(IReadOnlyList<(string Code, string Name)> Subjects, IReadOnlyList<CoverageCell> Cells);

public interface INationalData
{
    /// <summary>A row for every county, and one for "Not given" when something has no county.</summary>
    Task<ReportTable> CountiesAsync(ReportScope scope, CancellationToken cancellationToken);

    Task<CoverageData> CoverageAsync(int? grade, int? countyCode, CancellationToken cancellationToken);

    /// <summary>Work finished in the period, and everything waiting now.</summary>
    Task<IReadOnlyList<ServiceItem>> ServiceItemsAsync(ReportScope scope, CancellationToken cancellationToken);
}

// ---------------------------------------------------------------- by county

/// <summary>This month so far when no dates are given.</summary>
public sealed record GetCounties(DateOnly? From = null, DateOnly? To = null) : IQuery<CountiesView>;

internal sealed class GetCountiesHandler(INationalData data, ICurrentUser user, IClock clock) : IQueryHandler<GetCounties, CountiesView>
{
    public async Task<Result<CountiesView>> Handle(GetCounties query, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var (from, to) = NationalRules.Period(query.From, query.To, now);
        if (StoreSales.Check(from, to) is { } invalid)
        {
            return invalid;
        }

        var (start, end) = StoreSales.Range(from, to);
        var table = await data.CountiesAsync(new ReportScope(start, end, now), cancellationToken);
        var money = user.HasPermission(Permissions.FinanceReports.View);
        if (!money)
        {
            var keep = table.Columns.Select((c, i) => (c, i)).Where(x => x.c.Unit != ReportUnit.Money).Select(x => x.i).ToList();
            table = table with
            {
                Columns = keep.Select(i => table.Columns[i]).ToList(),
                Rows = table.Rows.Select(r => r with { Values = keep.Select(i => r.Values[i]).ToList() }).ToList(),
            };
        }

        // Everything counted belongs to one county, so the country is the sum of its rows.
        var totals = table.Columns.Select((_, i) => (decimal?)table.Rows.Sum(r => r.Values[i] ?? 0)).ToList();
        return new CountiesView(from, to, now, money, table, totals);
    }
}

/// <summary>The same table as CSV. It holds totals only, nobody's details.</summary>
public sealed record ExportCounties(DateOnly? From = null, DateOnly? To = null) : IQuery<CsvFile>;

internal sealed class ExportCountiesHandler(IQueryHandler<GetCounties, CountiesView> counties) : IQueryHandler<ExportCounties, CsvFile>
{
    public async Task<Result<CsvFile>> Handle(ExportCounties query, CancellationToken cancellationToken)
    {
        var read = await counties.Handle(new GetCounties(query.From, query.To), cancellationToken);
        if (read.IsFailure)
        {
            return read.Error;
        }

        var view = read.Value;
        IReadOnlyList<string?> Line(string name, IReadOnlyList<decimal?> values) => [name, .. values.Select(v => v?.ToString("0.##", CultureInfo.InvariantCulture))];
        return new CsvFile(
            $"Phronesis counties {view.From:yyyy-MM-dd} to {view.To:yyyy-MM-dd}.csv",
            Csv.Write(
                ["County", .. view.Counties.Columns.Select(c => c.Unit == ReportUnit.Money ? c.Name + " (KES)" : c.Name)],
                view.Counties.Rows.Select(r => Line(r.Name, r.Values)).Append(Line("Kenya", view.Totals))));
    }
}

// ---------------------------------------------------------------- teacher coverage

public sealed record GetCoverage(int? Grade = null, int? CountyCode = null) : IQuery<CoverageView>;

internal sealed class GetCoverageHandler(INationalData data, IClock clock) : IQueryHandler<GetCoverage, CoverageView>
{
    public async Task<Result<CoverageView>> Handle(GetCoverage query, CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string[]>();
        if (query.Grade is < 1 or > 12)
        {
            errors["grade"] = ["Choose a grade from 1 to 12."];
        }

        if (query.CountyCode is { } county && People.Counties.Find(county) is null)
        {
            errors["county"] = ["Choose one of the 47 counties."];
        }

        if (errors.Count > 0)
        {
            return new ValidationError(errors);
        }

        var found = await data.CoverageAsync(query.Grade, query.CountyCode, cancellationToken);
        var cells = found.Cells.ToLookup(c => c.SubjectCode, StringComparer.Ordinal);
        var subjects = found.Subjects.Select(s =>
            {
                var (learners, teachers) = (cells[s.Code].Sum(c => c.Learners), cells[s.Code].Sum(c => c.Teachers));
                return new CoverageSubject(
                    s.Code, s.Name, learners, teachers, teachers == 0 ? null : Math.Round((decimal)learners / teachers, 1, MidpointRounding.AwayFromZero),
                    cells[s.Code].Count(c => c is { Learners: > 0, Teachers: 0 }));
            })
            // The widest gaps first: learners and nobody to teach them, then the most learners to a teacher.
            .OrderByDescending(s => s is { Learners: > 0, Teachers: 0 }).ThenByDescending(s => s.LearnersPerTeacher ?? s.Learners).ThenBy(s => s.Name, StringComparer.Ordinal)
            .ToList();
        return new CoverageView(clock.UtcNow, query.Grade, query.CountyCode, subjects, found.Cells);
    }
}

public sealed record ExportCoverage(int? Grade = null, int? CountyCode = null) : IQuery<CsvFile>;

internal sealed class ExportCoverageHandler(IQueryHandler<GetCoverage, CoverageView> coverage) : IQueryHandler<ExportCoverage, CsvFile>
{
    public async Task<Result<CsvFile>> Handle(ExportCoverage query, CancellationToken cancellationToken)
    {
        var read = await coverage.Handle(new GetCoverage(query.Grade, query.CountyCode), cancellationToken);
        if (read.IsFailure)
        {
            return read.Error;
        }

        var names = read.Value.Subjects.ToDictionary(s => s.Code, s => s.Name, StringComparer.Ordinal);
        return new CsvFile(
            $"Phronesis teacher coverage {StoreSales.Local(read.Value.AsOf):yyyy-MM-dd}.csv",
            Csv.Write(["County", "Subject", "Active learners", "Active teachers"], read.Value.Cells.Select(c => (IReadOnlyList<string?>)
            [
                c.County, names.GetValueOrDefault(c.SubjectCode, c.SubjectCode), c.Learners.ToString(CultureInfo.InvariantCulture), c.Teachers.ToString(CultureInfo.InvariantCulture),
            ])));
    }
}

// ---------------------------------------------------------------- service levels

/// <summary>This month so far when no dates are given.</summary>
public sealed record GetServiceLevels(DateOnly? From = null, DateOnly? To = null) : IQuery<ServiceLevelsView>;

internal sealed class GetServiceLevelsHandler(INationalData data, IClock clock) : IQueryHandler<GetServiceLevels, ServiceLevelsView>
{
    public async Task<Result<ServiceLevelsView>> Handle(GetServiceLevels query, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var (from, to) = NationalRules.Period(query.From, query.To, now);
        if (StoreSales.Check(from, to) is { } invalid)
        {
            return invalid;
        }

        var (start, end) = StoreSales.Range(from, to);
        var items = (await data.ServiceItemsAsync(new ReportScope(start, end, now), cancellationToken)).ToLookup(i => i.Key, StringComparer.Ordinal);
        return new ServiceLevelsView(from, to, now, NationalRules.Services.Select(s => NationalRules.Measure(s, items[s.Key], now)).ToList());
    }
}

/// <param name="Target">The target in words; null where none is set.</param>
public sealed record ServiceDefinition(string Key, string Name, string? Target);

public static class NationalRules
{
    public const string PaymentChecks = "payments";
    public const string FirstReplies = "supportReply";
    public const string Resolutions = "supportResolved";
    public const string ContentReviews = "contentReview";
    public const string TeacherReviews = "teacherReview";
    public const string SchemeReviews = "schemeReview";

    public static readonly IReadOnlyList<ServiceDefinition> Services =
    [
        new(PaymentChecks, "Checking payments", "4 working hours"),
        new(FirstReplies, "First reply to help requests", "1 to 9 working hours, by priority"),
        new(Resolutions, "Resolving help requests", "1 to 5 working days, by priority"),
        new(ContentReviews, "Reviewing content", null),
        new(TeacherReviews, "Deciding on teacher applications", null),
        new(SchemeReviews, "Reviewing marking-scheme requests", null),
    ];

    internal static (DateOnly From, DateOnly To) Period(DateOnly? from, DateOnly? to, DateTimeOffset now)
    {
        var last = to ?? StoreSales.Local(now);
        return (from ?? new DateOnly(last.Year, last.Month, 1), last);
    }

    internal static ServiceLevel Measure(ServiceDefinition service, IEnumerable<ServiceItem> items, DateTimeOffset now)
    {
        var all = items.ToList();
        var finished = all.Where(i => i.Finished is not null).ToList();
        var waiting = all.Where(i => i.Finished is null).ToList();
        var hours = finished.Select(i => Hours(i.Started, i.Finished!.Value)).Order().ToList();
        var hasTarget = service.Target is not null;
        return new ServiceLevel(
            service.Key, service.Name, service.Target, finished.Count,
            hasTarget && finished.Count > 0 ? Round(100m * finished.Count(i => i.Finished <= i.Due) / finished.Count) : null,
            Percentile(hours, 0.5), Percentile(hours, 0.9),
            waiting.Count, hasTarget ? waiting.Count(i => i.Due <= now) : null,
            waiting.Count == 0 ? null : Round(waiting.Max(i => Hours(i.Started, now))));
    }

    private static decimal Hours(DateTimeOffset from, DateTimeOffset to) => (decimal)WorkingHours.Between(from, to).TotalHours;

    private static decimal Round(decimal value) => Math.Round(value, 1, MidpointRounding.AwayFromZero);

    /// <summary>The smallest value that at least this share of them don't exceed.</summary>
    private static decimal? Percentile(List<decimal> sorted, double share) =>
        sorted.Count == 0 ? null : Round(sorted[Math.Max(0, (int)Math.Ceiling(share * sorted.Count) - 1)]);
}
