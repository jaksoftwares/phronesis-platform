using Microsoft.AspNetCore.Mvc;
using Phronesis.Api.Authorization;
using Phronesis.Api.Errors;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Reporting;
using Phronesis.Domain.Reporting;

namespace Phronesis.Api.Endpoints.Reporting;

/// <param name="From">First day, in Kenyan time.</param>
/// <param name="To">Last day, included; at most a year after the first.</param>
/// <param name="Grade">Learners, teachers, content, assessments and classes only.</param>
/// <param name="Subject">A subject code; the same reports.</param>
/// <param name="Plan">A plan code; subscriptions only.</param>
public sealed record RequestReportExportRequest(ReportKind Kind, DateOnly From, DateOnly To, int? Grade = null, string? Subject = null, string? Plan = null);

/// <summary>
/// Management reporting (P10.2): the dashboard, a report per area with filters, CSV downloads, and files made in the
/// background for reports too large to wait for. Amounts of money need access to finance reports.
/// </summary>
internal sealed class ReportEndpoints : IEndpointModule
{
    private const string CsvType = "text/csv";

    private sealed record Filters(
        [FromQuery(Name = "from")] DateOnly From, [FromQuery(Name = "to")] DateOnly To, [FromQuery(Name = "grade")] int? Grade,
        [FromQuery(Name = "subject")] string? Subject, [FromQuery(Name = "plan")] string? Plan)
    {
        public ReportRequest For(ReportKind kind) => new(kind, From, To, Grade, Subject, Plan);
    }

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        var reports = api.MapGroup("/reports").WithTags("Staff Console: reports");

        reports.MapGet("/dashboard", async (DateOnly? from, DateOnly? to, IQueryHandler<GetDashboard, Dashboard> handler, CancellationToken ct) =>
                (await handler.Handle(new GetDashboard(from, to), ct)).ToOk())
            .RequirePermission(Permissions.Reports.View)
            .WithName("GetDashboard")
            .WithSummary("How the platform is doing, compared with the same number of days before. This month so far unless dates are given. Money is left out without finance access")
            .Produces<Dashboard>()
            .ProducesValidationProblem();

        foreach (var kind in Enum.GetValues<ReportKind>())
        {
            MapReport(reports, kind);
        }

        MapExports(reports);
    }

    private static void MapReport(RouteGroupBuilder reports, ReportKind kind)
    {
        var name = kind.ToString();
        var path = "/" + name.ToLowerInvariant();
        var permission = ReportRules.PermissionFor(kind);

        reports.MapGet(path, async ([AsParameters] Filters filters, ReportGrouping? groupBy, IQueryHandler<GetReport, ReportView> handler, CancellationToken ct) =>
                (await handler.Handle(new GetReport(filters.For(kind), groupBy ?? ReportGrouping.Month), ct)).ToOk())
            .RequirePermission(permission)
            .WithName($"Get{name}Report")
            .WithSummary($"{name} over a period of up to a year: figures, how they went over time, and breakdowns")
            .Produces<ReportView>()
            .ProducesValidationProblem();

        reports.MapGet(path + "/csv", async ([AsParameters] Filters filters, ICommandHandler<ExportReport, CsvFile> handler, HttpContext http, CancellationToken ct) =>
            {
                var file = await handler.Handle(new ExportReport(filters.For(kind)), ct);
                return file.IsFailure ? file.ToProblem() : Private(http, Results.File(file.Value.Content, CsvType + "; charset=utf-8", file.Value.FileName));
            })
            .RequirePermission(permission)
            .WithName($"Download{name}Report")
            .WithSummary($"The rows behind the {name.ToLowerInvariant()} report as CSV, up to {ReportRules.MaxDirectRows:N0}; ask for a file beyond that (409 reports.too_large). Recorded")
            .Produces(StatusCodes.Status200OK, contentType: CsvType)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict);
    }

    private static void MapExports(RouteGroupBuilder reports)
    {
        var exports = reports.MapGroup("/exports").RequirePermission(Permissions.Reports.View);

        exports.MapGet("/", async (IQueryHandler<ListMyReportExports, IReadOnlyList<ReportExportView>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListMyReportExports(), ct)).ToOk())
            .WithName("ListMyReportExports")
            .WithSummary("The report files you asked for, newest first")
            .Produces<IReadOnlyList<ReportExportView>>();

        exports.MapPost("/", async (RequestReportExportRequest body, ICommandHandler<RequestReportExport, ReportExportView> handler, CancellationToken ct) =>
            {
                var requested = await handler.Handle(
                    new RequestReportExport(new ReportRequest(body.Kind, body.From, body.To, body.Grade, body.Subject, body.Plan)), ct);
                return requested.IsFailure ? requested.ToProblem() : Results.Accepted("/api/v1/reports/exports", requested.Value);
            })
            .WithName("RequestReportExport")
            .WithSummary("Ask for a report's rows as a file, made in the background. You are told when it is ready; it is kept for 7 days")
            .Produces<ReportExportView>(StatusCodes.Status202Accepted)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict);

        exports.MapGet("/{id:guid}/file", async (Guid id, ICommandHandler<DownloadReportExport, ReportExportFile> handler, HttpContext http, CancellationToken ct) =>
            {
                var file = await handler.Handle(new DownloadReportExport(id), ct);
                return file.IsFailure ? file.ToProblem() : Private(http, Results.Stream(file.Value.Content, CsvType + "; charset=utf-8", file.Value.FileName));
            })
            .WithName("DownloadReportExport")
            .WithSummary("Download a file you asked for. Recorded")
            .Produces(StatusCodes.Status200OK, contentType: CsvType)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
    }

    private static IResult Private(HttpContext http, IResult file)
    {
        http.Response.Headers.CacheControl = "no-store, private";
        http.Response.Headers["X-Content-Type-Options"] = "nosniff";
        return file;
    }
}
