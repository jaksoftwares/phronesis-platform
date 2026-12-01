using Microsoft.AspNetCore.Mvc;
using Phronesis.Api.Authorization;
using Phronesis.Api.Errors;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Academic;
using Phronesis.Application.Authorization;

namespace Phronesis.Api.Endpoints.Academic;

public sealed record CreateLevelRequest(string Code, string Name);

public sealed record CreateGradeRequest(int Number, string Name, string LevelCode);

public sealed record CreateSubjectRequest(string Code, string Name);

public sealed record UpdateItemRequest(string? Name, bool? Archived);

public sealed record OfferingRequest(bool Offered);

public sealed record CreateStrandRequest(string Number, string Name);

public sealed record UpdateStrandRequest(string? Number, string? Name, bool? Archived);

public sealed record CreateSubStrandRequest(string Number, string Name, int? Lessons);

/// <param name="SetLessons">True to change the suggested lessons to <paramref name="Lessons"/> (null clears them).</param>
public sealed record UpdateSubStrandRequest(string? Number, string? Name, bool SetLessons, int? Lessons, bool? Archived, IReadOnlyList<Guid>? Prerequisites);

public sealed record CreateOutcomeRequest(string Text);

public sealed record UpdateOutcomeRequest(string? Text, bool? Archived);

public sealed record ReorderRequest(OrderedKind Kind, Guid ParentId, IReadOnlyList<Guid> Ids);

/// <summary>The curriculum: public browsing (cached), and editing for Content Managers (every change audited).</summary>
internal sealed class CurriculumEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        api.MapGet("/curriculum/grades/{grade:int}/subjects/{code}", async (int grade, string code, IQueryHandler<GetSubjectOutline, SubjectOutline> handler, HttpContext http, CancellationToken ct) =>
            {
                var result = await handler.Handle(new GetSubjectOutline(grade, code), ct);
                if (result.IsSuccess)
                {
                    // Public and the same for everyone; a few minutes' staleness after an edit is acceptable.
                    http.Response.Headers.CacheControl = "public, max-age=300";
                }

                return result.ToOk();
            })
            .AllowAnonymous()
            .WithTags("Curriculum")
            .WithName("GetSubjectOutline")
            .WithSummary("A subject as taught in a grade: strands, sub-strands and learning outcomes, in order")
            .Produces<SubjectOutline>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        var admin = api.MapGroup("/admin/curriculum").WithTags("Staff Console: curriculum").RequirePermission(Permissions.Curriculum.Manage);

        admin.MapGet("/", async (IQueryHandler<GetCurriculumOverview, CurriculumOverview> handler, CancellationToken ct) =>
                (await handler.Handle(new GetCurriculumOverview(), ct)).ToOk())
            .WithName("GetCurriculumOverview")
            .WithSummary("Levels, grades, subjects and what each grade offers, archived items included")
            .Produces<CurriculumOverview>();

        admin.MapPost("/levels", async (CreateLevelRequest body, ICommandHandler<CreateLevel, CurriculumOverview> handler, CancellationToken ct) =>
                (await handler.Handle(new CreateLevel(body.Code, body.Name), ct)).ToOk())
            .WithName("CreateLevel").WithSummary("Add a school level").Produces<CurriculumOverview>().ProducesValidationProblem().ProducesProblem(StatusCodes.Status409Conflict);

        admin.MapPost("/grades", async (CreateGradeRequest body, ICommandHandler<CreateGrade, CurriculumOverview> handler, CancellationToken ct) =>
                (await handler.Handle(new CreateGrade(body.Number, body.Name, body.LevelCode), ct)).ToOk())
            .WithName("CreateGrade").WithSummary("Add a grade to a school level").Produces<CurriculumOverview>().ProducesValidationProblem().ProducesProblem(StatusCodes.Status409Conflict);

        admin.MapPost("/subjects", async (CreateSubjectRequest body, ICommandHandler<CreateSubject, CurriculumOverview> handler, CancellationToken ct) =>
                (await handler.Handle(new CreateSubject(body.Code, body.Name), ct)).ToOk())
            .WithName("CreateSubject").WithSummary("Add a subject (its code never changes)").Produces<CurriculumOverview>().ProducesValidationProblem().ProducesProblem(StatusCodes.Status409Conflict);

        admin.MapPatch("/{kind}/{key}", async (string kind, string key, UpdateItemRequest body, ICommandHandler<UpdateCurriculumItem, CurriculumOverview> handler, CancellationToken ct) =>
            {
                CurriculumItemKind? k = kind switch { "levels" => CurriculumItemKind.Level, "grades" => CurriculumItemKind.Grade, "subjects" => CurriculumItemKind.Subject, _ => null };
                return k is null
                    ? Results.NotFound()
                    : (await handler.Handle(new UpdateCurriculumItem(k.Value, key, body.Name, body.Archived), ct)).ToOk();
            })
            .WithName("UpdateCurriculumItem")
            .WithSummary("Rename, archive or restore a level (levels/{code}), grade (grades/{number}) or subject (subjects/{code})")
            .Produces<CurriculumOverview>().ProducesValidationProblem().ProducesProblem(StatusCodes.Status404NotFound);

        admin.MapPut("/grades/{grade:int}/subjects/{code}", async (int grade, string code, OfferingRequest body, ICommandHandler<SetOffering, CurriculumOverview> handler, CancellationToken ct) =>
                (await handler.Handle(new SetOffering(grade, code, body.Offered), ct)).ToOk())
            .WithName("SetOffering").WithSummary("Offer a subject in a grade, or stop offering it (kept, archived)").Produces<CurriculumOverview>().ProducesProblem(StatusCodes.Status404NotFound);

        admin.MapGet("/grades/{grade:int}/subjects/{code}", async (int grade, string code, IQueryHandler<GetSubjectOutlineForEditing, SubjectOutline> handler, CancellationToken ct) =>
                (await handler.Handle(new GetSubjectOutlineForEditing(grade, code), ct)).ToOk())
            .WithName("GetSubjectOutlineForEditing").WithSummary("A subject's outline in a grade, archived items included").Produces<SubjectOutline>().ProducesProblem(StatusCodes.Status404NotFound);

        admin.MapPost("/grades/{grade:int}/subjects/{code}/strands", async (int grade, string code, CreateStrandRequest body, ICommandHandler<CreateStrand, SubjectOutline> handler, CancellationToken ct) =>
                (await handler.Handle(new CreateStrand(grade, code, body.Number, body.Name), ct)).ToOk())
            .WithName("CreateStrand").WithSummary("Add a strand").Produces<SubjectOutline>().ProducesValidationProblem().ProducesProblem(StatusCodes.Status409Conflict);

        admin.MapPatch("/strands/{id:guid}", async (Guid id, UpdateStrandRequest body, ICommandHandler<UpdateStrand, SubjectOutline> handler, CancellationToken ct) =>
                (await handler.Handle(new UpdateStrand(id, body.Number, body.Name, body.Archived), ct)).ToOk())
            .WithName("UpdateStrand").WithSummary("Renumber, rename, archive or restore a strand").Produces<SubjectOutline>().ProducesValidationProblem().ProducesProblem(StatusCodes.Status409Conflict);

        admin.MapPost("/strands/{id:guid}/sub-strands", async (Guid id, CreateSubStrandRequest body, ICommandHandler<CreateSubStrand, SubjectOutline> handler, CancellationToken ct) =>
                (await handler.Handle(new CreateSubStrand(id, body.Number, body.Name, body.Lessons), ct)).ToOk())
            .WithName("CreateSubStrand").WithSummary("Add a sub-strand").Produces<SubjectOutline>().ProducesValidationProblem().ProducesProblem(StatusCodes.Status409Conflict);

        admin.MapPatch("/sub-strands/{id:guid}", async (Guid id, UpdateSubStrandRequest body, ICommandHandler<UpdateSubStrand, SubjectOutline> handler, CancellationToken ct) =>
                (await handler.Handle(new UpdateSubStrand(id, body.Number, body.Name, body.SetLessons, body.Lessons, body.Archived, body.Prerequisites), ct)).ToOk())
            .WithName("UpdateSubStrand").WithSummary("Change a sub-strand: number, name, lessons, prerequisites, archived").Produces<SubjectOutline>().ProducesValidationProblem().ProducesProblem(StatusCodes.Status409Conflict);

        admin.MapPost("/sub-strands/{id:guid}/outcomes", async (Guid id, CreateOutcomeRequest body, ICommandHandler<CreateOutcome, SubjectOutline> handler, CancellationToken ct) =>
                (await handler.Handle(new CreateOutcome(id, body.Text), ct)).ToOk())
            .WithName("CreateOutcome").WithSummary("Add a learning outcome").Produces<SubjectOutline>().ProducesValidationProblem();

        admin.MapPatch("/outcomes/{id:guid}", async (Guid id, UpdateOutcomeRequest body, ICommandHandler<UpdateOutcome, SubjectOutline> handler, CancellationToken ct) =>
                (await handler.Handle(new UpdateOutcome(id, body.Text, body.Archived), ct)).ToOk())
            .WithName("UpdateOutcome").WithSummary("Reword, archive or restore a learning outcome").Produces<SubjectOutline>().ProducesValidationProblem();

        const string Xlsx = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

        admin.MapGet("/spreadsheet/template", async (IQueryHandler<GetCurriculumTemplate, SpreadsheetFile> handler, CancellationToken ct) =>
            {
                var file = (await handler.Handle(new GetCurriculumTemplate(), ct)).Value;
                return Results.File(file.Content, Xlsx, file.FileName);
            })
            .WithName("GetCurriculumTemplate").WithSummary("The empty spreadsheet template, with a Read me sheet explaining every column")
            .Produces(StatusCodes.Status200OK, contentType: Xlsx);

        admin.MapGet("/spreadsheet/export", async (IQueryHandler<ExportCurriculum, SpreadsheetFile> handler, CancellationToken ct) =>
            {
                var file = (await handler.Handle(new ExportCurriculum(), ct)).Value;
                return Results.File(file.Content, Xlsx, file.FileName);
            })
            .WithName("ExportCurriculum").WithSummary("The whole curriculum as it stands, in the import format (archived items left out)")
            .Produces(StatusCodes.Status200OK, contentType: Xlsx);

        // Bearer-token API (no cookies): antiforgery adds nothing. Uploads are read into memory, capped at 5 MB.
        admin.MapPost("/import/preview", async (IFormFile file, IQueryHandler<PreviewCurriculumImport, ImportPreview> handler, CancellationToken ct) =>
            {
                await using var content = file.OpenReadStream();
                return (await handler.Handle(new PreviewCurriculumImport(content, file.FileName), ct)).ToOk();
            })
            .DisableAntiforgery()
            .WithMetadata(new RequestSizeLimitAttribute(6 * 1024 * 1024))
            .WithName("PreviewCurriculumImport")
            .WithSummary("Check a spreadsheet and list every change it would make, without changing anything")
            .Produces<ImportPreview>()
            .ProducesValidationProblem();

        admin.MapPost("/import/apply", async (
                IFormFile file,
                [FromForm] string fingerprint,
                [FromForm] string approvedBy,
                [FromForm] DateOnly approvedOn,
                [FromForm] string? notes,
                ICommandHandler<ApplyCurriculumImport, CurriculumVersionItem> handler,
                CancellationToken ct) =>
            {
                await using var content = file.OpenReadStream();
                return (await handler.Handle(new ApplyCurriculumImport(content, file.FileName, fingerprint, approvedBy, approvedOn, notes), ct)).ToOk();
            })
            .DisableAntiforgery()
            .WithMetadata(new RequestSizeLimitAttribute(6 * 1024 * 1024))
            .WithName("ApplyCurriculumImport")
            .WithSummary("Apply a previewed spreadsheet and record it as a new curriculum version, with who approved it")
            .Produces<CurriculumVersionItem>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict);

        admin.MapGet("/versions", async (IQueryHandler<ListCurriculumVersions, IReadOnlyList<CurriculumVersionItem>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListCurriculumVersions(), ct)).ToOk())
            .WithName("ListCurriculumVersions").WithSummary("Imported curriculum versions, newest first, with who approved each")
            .Produces<IReadOnlyList<CurriculumVersionItem>>();

        admin.MapPut("/order", async (ReorderRequest body, ICommandHandler<ReorderCurriculum, SubjectOutline> handler, CancellationToken ct) =>
                (await handler.Handle(new ReorderCurriculum(body.Kind, body.ParentId, body.Ids), ct)).ToOk())
            .WithName("ReorderCurriculum").WithSummary("Put strands, sub-strands or outcomes in a new order (the list must name every one)")
            .Produces<SubjectOutline>().ProducesProblem(StatusCodes.Status409Conflict);
    }
}
