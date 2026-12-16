using Phronesis.Api.Authorization;
using Phronesis.Api.Errors;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Reporting;

namespace Phronesis.Api.Endpoints.Reporting;

/// <summary>Running Phronesis across Kenya (P10.7): activity by county, where teachers are needed, and how quickly work is done.</summary>
internal sealed class NationalEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        var national = api.MapGroup("/reports").WithTags("Staff Console: reports").RequirePermission(Permissions.Reports.View);

        national.MapGet("/counties", async (DateOnly? from, DateOnly? to, IQueryHandler<GetCounties, CountiesView> handler, CancellationToken ct) =>
                (await handler.Handle(new GetCounties(from, to), ct)).ToOk())
            .WithName("GetCountiesReport")
            .WithSummary("Learners, guardians, teachers, buyers, class activity and exam paper sales for each county. This month so far unless dates are given")
            .Produces<CountiesView>()
            .ProducesValidationProblem();

        national.MapGet("/counties/csv", async (DateOnly? from, DateOnly? to, IQueryHandler<ExportCounties, CsvFile> handler, HttpContext http, CancellationToken ct) =>
                (await handler.Handle(new ExportCounties(from, to), ct)).ToCsv(http))
            .WithName("DownloadCountiesReport")
            .WithSummary("The same table as CSV, with the country's totals last")
            .Produces(StatusCodes.Status200OK, contentType: ReportFiles.CsvType)
            .ProducesValidationProblem();

        national.MapGet("/coverage", async (int? grade, int? county, IQueryHandler<GetCoverage, CoverageView> handler, CancellationToken ct) =>
                (await handler.Handle(new GetCoverage(grade, county), ct)).ToOk())
            .WithName("GetTeacherCoverage")
            .WithSummary("Active learners and active teachers for each subject, nationally and by county, the widest gaps first. Optionally for one grade or county")
            .Produces<CoverageView>()
            .ProducesValidationProblem();

        national.MapGet("/coverage/csv", async (int? grade, int? county, IQueryHandler<ExportCoverage, CsvFile> handler, HttpContext http, CancellationToken ct) =>
                (await handler.Handle(new ExportCoverage(grade, county), ct)).ToCsv(http))
            .WithName("DownloadTeacherCoverage")
            .WithSummary("Learners and teachers for each county and subject as CSV")
            .Produces(StatusCodes.Status200OK, contentType: ReportFiles.CsvType)
            .ProducesValidationProblem();

        national.MapGet("/service-levels", async (DateOnly? from, DateOnly? to, IQueryHandler<GetServiceLevels, ServiceLevelsView> handler, CancellationToken ct) =>
                (await handler.Handle(new GetServiceLevels(from, to), ct)).ToOk())
            .WithName("GetServiceLevels")
            .WithSummary("How quickly payments are checked, help requests answered and reviews decided, in working hours, against the target where there is one")
            .Produces<ServiceLevelsView>()
            .ProducesValidationProblem();
    }
}
