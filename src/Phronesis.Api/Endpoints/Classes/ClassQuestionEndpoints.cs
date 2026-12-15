using Phronesis.Api.Authorization;
using Phronesis.Api.Errors;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Classes;
using Phronesis.Application.Features;

namespace Phronesis.Api.Endpoints.Classes;

public sealed record ClassQuestionRequest(string Body);

/// <param name="Reason">Why staff hid it; required to hide, ignored when showing it again.</param>
public sealed record ModerateClassPostRequest(ClassQaModeration Action, string? Reason);

/// <summary>
/// Class Q&amp;A (P9.4, O-08): learners in a class and the guardians who booked for them ask; the class's teacher
/// answers where the whole class can see. No private learner–teacher messages. Staff who look after classes and
/// safeguarding see every post and can hide one, or show it again.
/// </summary>
internal sealed class ClassQuestionEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        var board = api.MapGroup("/classes/{id:guid}/questions")
            .WithTags("Classes")
            .RequireAuthorization(Policies.Authenticated)
            .RequireFeature(Features.Classes);

        board.MapGet("/", async (Guid id, IQueryHandler<GetClassQuestions, ClassQuestionBoard> handler, CancellationToken ct) =>
                (await handler.Handle(new GetClassQuestions(id), ct)).ToOk())
            .WithName("GetClassQuestions")
            .WithSummary("A class's questions and answers, newest first, with how you take part (members, its teacher and staff)")
            .Produces<ClassQuestionBoard>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        board.MapPost("/", async (Guid id, ClassQuestionRequest body, ICommandHandler<AskClassQuestion, ClassQuestionView> handler, CancellationToken ct) =>
                (await handler.Handle(new AskClassQuestion(id, body.Body), ct)).ToOk())
            .WithName("AskClassQuestion")
            .WithSummary("Ask a question the class's teacher answers for everyone in the class (learners in it and guardians who booked)")
            .Produces<ClassQuestionView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        board.MapPost("/{questionId:guid}/answers", async (Guid id, Guid questionId, ClassQuestionRequest body, ICommandHandler<AnswerClassQuestion, ClassQuestionView> handler, CancellationToken ct) =>
                (await handler.Handle(new AnswerClassQuestion(id, questionId, body.Body), ct)).ToOk())
            .WithName("AnswerClassQuestion")
            .WithSummary("Answer a question in your class (its teacher, or staff)")
            .Produces<ClassQuestionView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        var staff = api.MapGroup("/admin/class-questions/{questionId:guid}")
            .WithTags("Classes")
            .RequirePermission(Permissions.Classes.Questions)
            .RequireFeature(Features.Classes);

        staff.MapPost("/moderation", async (Guid questionId, ModerateClassPostRequest body, ICommandHandler<ModerateClassQuestion, ClassQuestionView> handler, CancellationToken ct) =>
                (await handler.Handle(new ModerateClassQuestion(questionId, null, body.Action, body.Reason), ct)).ToOk())
            .WithName("ModerateClassQuestion")
            .WithSummary("Hide a question (and its answers) from the class, or show it again")
            .Produces<ClassQuestionView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        staff.MapPost("/answers/{answerId:guid}/moderation", async (Guid questionId, Guid answerId, ModerateClassPostRequest body, ICommandHandler<ModerateClassQuestion, ClassQuestionView> handler, CancellationToken ct) =>
                (await handler.Handle(new ModerateClassQuestion(questionId, answerId, body.Action, body.Reason), ct)).ToOk())
            .WithName("ModerateClassAnswer")
            .WithSummary("Hide an answer from the class, or show it again")
            .Produces<ClassQuestionView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
    }
}
