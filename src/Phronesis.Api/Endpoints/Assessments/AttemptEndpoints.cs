using Phronesis.Api.Authorization;
using Phronesis.Api.Errors;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Assessments;
using Phronesis.Application.Authorization;
using Phronesis.Application.Features;
using Phronesis.Domain.Assessments;

namespace Phronesis.Api.Endpoints.Assessments;

public sealed record GradeAnswerRequest(decimal Score, string? Feedback);

/// <summary>
/// Taking assessments (P6.5): learners start or resume attempts at published assessments, save answers as they
/// go and submit; the server keeps the time. Written answers are graded blind under <c>/admin/grading</c> (D-032).
/// </summary>
internal sealed class AttemptEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        var library = api.MapGroup("/library/resources/{id:guid}/attempts")
            .WithTags("Library")
            .RequireFeature(Features.Assessments)
            .RequirePermission(Permissions.Learning.Attempt);

        library.MapPost("/", async (Guid id, ICommandHandler<StartAttempt, AttemptView> handler, CancellationToken ct) =>
                (await handler.Handle(new StartAttempt(id), ct)).ToOk())
            .WithName("StartAttempt")
            .WithSummary("Start an attempt at this assessment, or resume the one in progress. The clock starts now")
            .Produces<AttemptView>()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        library.MapGet("/", async (Guid id, IQueryHandler<ListMyAttempts, IReadOnlyList<AttemptSummary>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListMyAttempts(id), ct)).ToOk())
            .WithName("ListMyAttempts")
            .WithSummary("Your attempts at this assessment, newest first")
            .Produces<IReadOnlyList<AttemptSummary>>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        var mine = api.MapGroup("/me/attempts")
            .WithTags("Learner: attempts")
            .RequireFeature(Features.Assessments)
            .RequirePermission(Permissions.Learning.Attempt);

        mine.MapGet("/{id:guid}", async (Guid id, ICommandHandler<OpenAttempt, AttemptView> handler, HttpContext http, CancellationToken ct) =>
            {
                http.Response.Headers.CacheControl = "no-store, private";
                return (await handler.Handle(new OpenAttempt(id), ct)).ToOk();
            })
            .WithName("OpenAttempt")
            .WithSummary("An attempt: its questions in your order, your saved answers, the deadline, and results once released. Past its deadline, it is submitted first")
            .Produces<AttemptView>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        mine.MapPut("/{id:guid}/answers/{questionId:guid}", async (Guid id, Guid questionId, QuestionResponse body, ICommandHandler<SaveAttemptAnswer, AnswerSaved> handler, CancellationToken ct) =>
                (await handler.Handle(new SaveAttemptAnswer(id, questionId, body), ct)).ToOk())
            .WithName("SaveAttemptAnswer")
            .WithSummary("Save your answer to one question (autosave). Refused once time is up")
            .Produces<AnswerSaved>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        mine.MapPost("/{id:guid}/submit", async (Guid id, ICommandHandler<SubmitAttempt, AttemptView> handler, CancellationToken ct) =>
                (await handler.Handle(new SubmitAttempt(id), ct)).ToOk())
            .WithName("SubmitAttempt")
            .WithSummary("Submit the attempt: objective answers are marked now, written ones go to a grader")
            .Produces<AttemptView>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        var grading = api.MapGroup("/admin/grading")
            .WithTags("Staff Console: grading")
            .RequirePermission(Permissions.Assessments.Grade);

        grading.MapGet("/", async (int? page, int? size, IQueryHandler<ListAnswersToGrade, PagedResult<AnswerToGrade>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListAnswersToGrade(page ?? 1, size ?? PageRequest.DefaultSize), ct)).ToPage())
            .WithName("ListAnswersToGrade")
            .WithSummary("Written answers waiting for a grade, oldest first. Learners aren't named")
            .Produces<PageEnvelope<AnswerToGrade>>();

        grading.MapGet("/{attemptId:guid}/{questionId:guid}", async (Guid attemptId, Guid questionId, IQueryHandler<GetAnswerToGrade, AnswerToGradeDetail> handler, CancellationToken ct) =>
                (await handler.Handle(new GetAnswerToGrade(attemptId, questionId), ct)).ToOk())
            .WithName("GetAnswerToGrade")
            .WithSummary("An answer to grade, with its question, marks and grading guide")
            .Produces<AnswerToGradeDetail>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        grading.MapPut("/{attemptId:guid}/{questionId:guid}", async (Guid attemptId, Guid questionId, GradeAnswerRequest body, ICommandHandler<GradeAnswer, AnswerToGradeDetail> handler, CancellationToken ct) =>
                (await handler.Handle(new GradeAnswer(attemptId, questionId, body.Score, body.Feedback), ct)).ToOk())
            .WithName("GradeAnswer")
            .WithSummary("Give marks (in half marks) and feedback. Grading the last answer completes the attempt")
            .Produces<AnswerToGradeDetail>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
    }
}
