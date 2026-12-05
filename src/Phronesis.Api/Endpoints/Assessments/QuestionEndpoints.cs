using Phronesis.Api.Authorization;
using Phronesis.Api.Errors;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Assessments;
using Phronesis.Application.Authorization;
using Phronesis.Application.Features;
using Phronesis.Domain.Assessments;

namespace Phronesis.Api.Endpoints.Assessments;

/// <param name="Options">Choice questions: each option and whether it is correct.</param>
/// <param name="TrueAnswer">True/false questions: whether the statement is true.</param>
/// <param name="AcceptedAnswers">Short answers marked automatically: answers to accept (case and spacing don't matter).</param>
/// <param name="Pairs">Matching questions: each prompt and its answer.</param>
/// <param name="Order">Ordering questions: the items in their correct order.</param>
public sealed record QuestionRequest(
    QuestionType Type,
    string Stem,
    int Marks,
    Difficulty Difficulty,
    string? Explanation,
    string? GradingGuide,
    IReadOnlyList<OptionInput>? Options,
    bool? TrueAnswer,
    IReadOnlyList<string>? AcceptedAnswers,
    IReadOnlyList<PairInput>? Pairs,
    IReadOnlyList<string>? Order)
{
    public QuestionContentInput ToInput() => new(Type, Stem, Marks, Difficulty, Explanation, GradingGuide, Options, TrueAnswer, AcceptedAnswers, Pairs, Order);
}

public sealed record ClassifyQuestionRequest(
    IReadOnlyList<int>? Grades, IReadOnlyList<string>? Subjects, IReadOnlyList<Guid>? Topics, IReadOnlyList<Guid>? Objectives, IReadOnlyList<string>? Tags);

/// <summary>
/// The question bank (P6.3). Content staff manage every question under <c>/admin/questions</c>; active teachers
/// write their own under <c>/me/questions</c> (with the <c>contributions</c> module). Answer keys are shown only
/// here, to authors and content staff. Every change is audited.
/// </summary>
internal sealed class QuestionEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        var mine = api.MapGroup("/me/questions")
            .WithTags("Teacher Arena: my questions")
            .RequireFeature(Features.Contributions)
            .RequirePermission(Permissions.Content.Contribute);

        mine.MapGet("/", async (QuestionType? type, Difficulty? difficulty, int? grade, string? subject, Guid? topic, string? search, bool? archived, int? page, int? size,
                IQueryHandler<ListMyQuestions, PagedResult<QuestionSummary>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListMyQuestions(search, archived ?? false, page ?? 1, size ?? PageRequest.DefaultSize, type, difficulty, grade, subject, topic), ct)).ToPage())
            .WithName("ListMyQuestions")
            .WithSummary("Your questions, most recently changed first: filter by type, difficulty, grade, subject or sub-strand, or search the wording and references")
            .Produces<PageEnvelope<QuestionSummary>>();

        MapShared(mine, "My");

        var admin = api.MapGroup("/admin/questions")
            .WithTags("Staff Console: question bank")
            .RequirePermission(Permissions.Content.Manage);

        admin.MapGet("/", async (QuestionType? type, Difficulty? difficulty, int? grade, string? subject, Guid? topic, string? search, bool? archived, int? page, int? size,
                IQueryHandler<ListQuestions, PagedResult<QuestionSummary>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListQuestions(type, difficulty, grade, subject, topic, search, archived ?? false, page ?? 1, size ?? PageRequest.DefaultSize), ct)).ToPage())
            .WithName("ListQuestions")
            .WithSummary("The question bank: filter by type, difficulty, grade, subject or sub-strand, or search the wording and references")
            .Produces<PageEnvelope<QuestionSummary>>();

        MapShared(admin, string.Empty);
    }

    private static void MapShared(RouteGroupBuilder group, string prefix)
    {
        group.MapPost("/", async (QuestionRequest body, ICommandHandler<CreateQuestion, QuestionDetail> handler, HttpContext http, CancellationToken ct) =>
                (await handler.Handle(new CreateQuestion(body.ToInput()), ct)).ToCreated(q => $"{http.Request.Path.Value!.TrimEnd('/')}/{q.Id}"))
            .WithName($"Create{prefix}Question")
            .WithSummary("Add a question: its wording, marks, difficulty and answer key")
            .Produces<QuestionDetail>(StatusCodes.Status201Created)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapGet("/{id:guid}", async (Guid id, IQueryHandler<GetQuestion, QuestionDetail> handler, CancellationToken ct) =>
                (await handler.Handle(new GetQuestion(id), ct)).ToOk())
            .WithName($"Get{prefix}Question")
            .WithSummary("A question with its answer key, classification and versions")
            .Produces<QuestionDetail>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPut("/{id:guid}", async (Guid id, QuestionRequest body, ICommandHandler<UpdateQuestion, QuestionDetail> handler, CancellationToken ct) =>
                (await handler.Handle(new UpdateQuestion(id, body.ToInput()), ct)).ToOk())
            .WithName($"Update{prefix}Question")
            .WithSummary("Change a question. If an assessment uses its current version, a new version is made and the old one stays as it was")
            .Produces<QuestionDetail>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPut("/{id:guid}/classification", async (Guid id, ClassifyQuestionRequest body, ICommandHandler<ClassifyQuestion, QuestionDetail> handler, CancellationToken ct) =>
                (await handler.Handle(new ClassifyQuestion(id, body.Grades ?? [], body.Subjects ?? [], body.Topics ?? [], body.Objectives ?? [], body.Tags ?? []), ct)).ToOk())
            .WithName($"Classify{prefix}Question")
            .WithSummary("Place a question in the curriculum (grades, subjects, sub-strands, learning outcomes) and tag it")
            .Produces<QuestionDetail>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPost("/{id:guid}/archive", async (Guid id, ICommandHandler<ArchiveQuestion, QuestionDetail> handler, CancellationToken ct) =>
                (await handler.Handle(new ArchiveQuestion(id), ct)).ToOk())
            .WithName($"Archive{prefix}Question")
            .WithSummary("Withdraw a question from new assessments. It is kept, so past attempts still show it")
            .Produces<QuestionDetail>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
    }
}
