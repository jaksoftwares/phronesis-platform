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

        application.MapPost("/agreement", async (AcceptTeacherAgreement body, ICommandHandler<AcceptTeacherAgreement, TeacherApplicationResponse> handler, CancellationToken ct) =>
                (await handler.Handle(body, ct)).ToOk())
            .WithName("AcceptTeacherAgreement")
            .WithSummary("Onboarding: accept the current teacher agreement (approved teachers only)")
            .Produces<TeacherApplicationResponse>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        var teachers = api.MapGroup("/admin/teachers")
            .WithTags("Staff Console: teachers")
            .RequireFeature(Features.TeacherApplications)
            .RequirePermission(Permissions.Teachers.Manage);

        teachers.MapGet("/{userId:guid}", async (Guid userId, IQueryHandler<GetTeacherStanding, TeacherStandingResponse> handler, CancellationToken ct) =>
                (await handler.Handle(new GetTeacherStanding(userId), ct)).ToOk())
            .WithName("GetTeacherStanding")
            .WithSummary("A teacher's standing: status, onboarding and the latest suspension or revocation")
            .Produces<TeacherStandingResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        teachers.MapPost("/{userId:guid}/standing", async (Guid userId, StandingRequest body, ICommandHandler<ChangeTeacherStanding, TeacherStandingResponse> handler, CancellationToken ct) =>
                (await handler.Handle(new ChangeTeacherStanding(userId, body.Action, body.Reason), ct)).ToOk())
            .WithName("ChangeTeacherStanding")
            .WithSummary("Suspend, reinstate or revoke a teacher, with the reason the teacher is told")
            .Produces<TeacherStandingResponse>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict);

        var review = api.MapGroup("/admin/teacher-applications")
            .WithTags("Staff Console: teacher applications")
            .RequireFeature(Features.TeacherApplications)
            .RequirePermission(Permissions.Teachers.Review);

        review.MapGet("/", async (ReviewStage? stage, bool? mine, int? page, int? size,
                IQueryHandler<ListTeacherApplications, PagedResult<TeacherApplicationListItem>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListTeacherApplications(stage ?? ReviewStage.Waiting, mine ?? false, page ?? 1, size ?? PageRequest.DefaultSize), ct)).ToPage())
            .WithName("ListTeacherApplications")
            .WithSummary("The review queue: waiting (oldest first), in review, changes requested or decided; optionally only yours")
            .Produces<PageEnvelope<TeacherApplicationListItem>>();

        review.MapGet("/{applicationId:guid}", async (Guid applicationId, IQueryHandler<GetTeacherApplicationForReview, TeacherApplicationReview> handler, CancellationToken ct) =>
                (await handler.Handle(new GetTeacherApplicationForReview(applicationId), ct)).ToOk())
            .WithName("GetTeacherApplicationForReview")
            .WithSummary("Everything a reviewer needs: details, subjects, documents, checklist, notes, interview, history and what blocks approval")
            .Produces<TeacherApplicationReview>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        review.MapPost("/{applicationId:guid}/assign", async (Guid applicationId, ICommandHandler<AssignTeacherApplication, TeacherApplicationReview> handler, CancellationToken ct) =>
                (await handler.Handle(new AssignTeacherApplication(applicationId), ct)).ToOk())
            .WithName("AssignTeacherApplication")
            .WithSummary("Take the application: starts the review, or takes it over from another reviewer")
            .Produces<TeacherApplicationReview>()
            .ProducesProblem(StatusCodes.Status409Conflict);

        review.MapPut("/{applicationId:guid}/documents/{documentId:guid}/review", async (
                Guid applicationId, Guid documentId, DocumentReviewRequest body, ICommandHandler<ReviewTeacherDocument, TeacherApplicationReview> handler, CancellationToken ct) =>
                (await handler.Handle(new ReviewTeacherDocument(applicationId, documentId, body.Accepted, body.Note), ct)).ToOk())
            .WithName("ReviewTeacherDocument")
            .WithSummary("Accept a document, or say why it isn't accepted (the applicant sees the reason)")
            .Produces<TeacherApplicationReview>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict);

        review.MapPut("/{applicationId:guid}/checklist", async (
                Guid applicationId, ChecklistRequest body, ICommandHandler<SetTeacherApplicationChecklist, TeacherApplicationReview> handler, CancellationToken ct) =>
                (await handler.Handle(new SetTeacherApplicationChecklist(applicationId, body.Checks), ct)).ToOk())
            .WithName("SetTeacherApplicationChecklist")
            .WithSummary("The checklist items confirmed so far")
            .Produces<TeacherApplicationReview>()
            .ProducesProblem(StatusCodes.Status409Conflict);

        review.MapPost("/{applicationId:guid}/notes", async (
                Guid applicationId, NoteRequest body, ICommandHandler<AddTeacherApplicationNote, TeacherApplicationReview> handler, CancellationToken ct) =>
                (await handler.Handle(new AddTeacherApplicationNote(applicationId, body.Text), ct)).ToOk())
            .WithName("AddTeacherApplicationNote")
            .WithSummary("Add an internal note (never shown to the applicant)")
            .Produces<TeacherApplicationReview>()
            .ProducesValidationProblem();

        review.MapPut("/{applicationId:guid}/interview", async (
                Guid applicationId, InterviewRequest body, ICommandHandler<ScheduleTeacherInterview, TeacherApplicationReview> handler, CancellationToken ct) =>
                (await handler.Handle(new ScheduleTeacherInterview(applicationId, body.At, body.MeetLink), ct)).ToOk())
            .WithName("ScheduleTeacherInterview")
            .WithSummary("Invite the applicant to an interview with a Google Meet link, or move it; the applicant is emailed")
            .Produces<TeacherApplicationReview>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict);

        review.MapPost("/{applicationId:guid}/decision", async (
                Guid applicationId, DecisionRequest body, ICommandHandler<DecideTeacherApplication, TeacherApplicationReview> handler, CancellationToken ct) =>
                (await handler.Handle(new DecideTeacherApplication(applicationId, body.Decision, body.Note), ct)).ToOk())
            .WithName("DecideTeacherApplication")
            .WithSummary("Request changes, approve or reject, with the reason the applicant will read")
            .Produces<TeacherApplicationReview>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict);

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

public sealed record DocumentReviewRequest(bool Accepted, string? Note);

public sealed record ChecklistRequest(IReadOnlyList<ReviewCheck> Checks);

public sealed record NoteRequest(string Text);

public sealed record InterviewRequest(DateTimeOffset At, string MeetLink);

public sealed record DecisionRequest(ReviewDecision Decision, string Note);

public sealed record StandingRequest(StandingAction Action, string Reason);
