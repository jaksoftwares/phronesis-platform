using Microsoft.AspNetCore.Mvc;
using Phronesis.Api.Authorization;
using Phronesis.Api.Errors;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Features;
using Phronesis.Application.People;
using Phronesis.Domain.Common;
using Phronesis.Domain.People;

namespace Phronesis.Api.Endpoints.People;

/// <summary>The applicant's own application to teach (Teacher Arena). Hidden until teacher applications are released.</summary>
internal sealed class TeacherEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        var application = api.MapGroup("/me/teacher-application")
            .WithTags("Teacher Arena")
            .RequireFeature(Features.TeacherApplications)
            .RequirePermission(Permissions.Teacher.Application);

        application.MapGet("/", async (IQueryHandler<GetMyTeacherApplication, TeacherApplicationResponse> handler, CancellationToken ct) =>
                (await handler.Handle(new GetMyTeacherApplication(), ct)).ToOk())
            .WithName("GetMyTeacherApplication")
            .WithSummary("Your application to teach: where it is, what you've filled in and its history")
            .Produces<TeacherApplicationResponse>();

        application.MapPut("/details", async (SaveMyTeacherDetails body, ICommandHandler<SaveMyTeacherDetails, TeacherApplicationResponse> handler, CancellationToken ct) =>
                (await handler.Handle(body, ct)).ToOk())
            .WithName("SaveMyTeacherDetails")
            .WithSummary("Step 1: your details, qualifications and experience. The first save starts your application")
            .Produces<TeacherApplicationResponse>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict);

        application.MapPut("/competences", async (SaveMyTeacherCompetences body, ICommandHandler<SaveMyTeacherCompetences, TeacherApplicationResponse> handler, CancellationToken ct) =>
                (await handler.Handle(body, ct)).ToOk())
            .WithName("SaveMyTeacherCompetences")
            .WithSummary("Step 2: the grades and subjects you can teach")
            .Produces<TeacherApplicationResponse>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict);

        // Bearer-token API (no cookies), so antiforgery tokens add nothing; size and contents are checked by storage.
        application.MapPost("/documents", async (
                [FromForm] TeacherDocumentType type,
                IFormFile file,
                ICommandHandler<UploadMyTeacherDocument, TeacherApplicationResponse> handler,
                CancellationToken ct) =>
            {
                await using var content = file.OpenReadStream();
                return (await handler.Handle(new UploadMyTeacherDocument(type, content, file.FileName), ct)).ToOk();
            })
            .DisableAntiforgery()
            .WithMetadata(new RequestSizeLimitAttribute(UploadPolicy.VerificationDocument.MaxBytes + (64 * 1024)))
            .WithName("UploadMyTeacherDocument")
            .WithSummary("Step 3: upload a document (PDF, PNG or JPEG, up to 10 MB). Its contents are checked, not just its name")
            .Produces<TeacherApplicationResponse>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict);

        application.MapDelete("/documents/{id:guid}", async (Guid id, ICommandHandler<RemoveMyTeacherDocument, TeacherApplicationResponse> handler, CancellationToken ct) =>
                (await handler.Handle(new RemoveMyTeacherDocument(id), ct)).ToOk())
            .WithName("RemoveMyTeacherDocument")
            .WithSummary("Take a document off your application (not one already accepted); the file is deleted")
            .Produces<TeacherApplicationResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        application.MapPost("/submit", async (SubmitMyTeacherApplication body, ICommandHandler<SubmitMyTeacherApplication, TeacherApplicationResponse> handler, CancellationToken ct) =>
                (await handler.Handle(body, ct)).ToOk())
            .WithName("SubmitMyTeacherApplication")
            .WithSummary("Step 4: send your application to our reviewers (or send it again after changes)")
            .Produces<TeacherApplicationResponse>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict);

        var review = api.MapGroup("/admin/teacher-applications")
            .WithTags("Staff Console: teacher applications")
            .RequireFeature(Features.TeacherApplications)
            .RequirePermission(Permissions.Teachers.Review);

        review.MapGet("/{applicationId:guid}/documents/{documentId:guid}/file", async (
                Guid applicationId,
                Guid documentId,
                ICommandHandler<OpenTeacherDocument, DocumentFile> handler,
                IFileStorage storage,
                HttpContext http,
                CancellationToken ct) =>
            {
                var opened = await handler.Handle(new OpenTeacherDocument(applicationId, documentId), ct);
                if (opened.IsFailure)
                {
                    return opened.ToProblem();
                }

                var stream = await storage.OpenReadAsync(opened.Value.StorageKey, ct);
                if (stream is null)
                {
                    return Result.Failure(Error.NotFound("people.document_file_missing", "The file for this document could not be found.")).ToProblem();
                }

                // Never cached anywhere: each opening goes through the check and the log.
                http.Response.Headers.CacheControl = "no-store, private";
                return Results.File(stream, opened.Value.ContentType, opened.Value.FileName);
            })
            .WithName("OpenTeacherDocument")
            .WithSummary("Stream an applicant's document to a reviewer. Submitted applications only; every view is logged")
            .Produces(StatusCodes.Status200OK, contentType: "application/octet-stream")
            .ProducesProblem(StatusCodes.Status404NotFound);
    }
}
