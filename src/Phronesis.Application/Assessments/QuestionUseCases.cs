using Phronesis.Application.Abstractions;
using Phronesis.Application.Content;
using Phronesis.Domain.Assessments;
using Phronesis.Domain.Common;

namespace Phronesis.Application.Assessments;

// ---------------------------------------------------------------- ports

public interface IQuestionRepository
{
    void Add(Question question);

    Task<Question?> FindAsync(Guid id, CancellationToken cancellationToken);
}

public interface IQuestionReader
{
    Task<QuestionDetail?> GetAsync(Guid id, CancellationToken cancellationToken);

    Task<PagedResult<QuestionSummary>> ListAsync(QuestionFilter filter, PageRequest page, CancellationToken cancellationToken);
}

// ---------------------------------------------------------------- read models

/// <summary>A question's current content, with its answer key: shown only to its author and content staff.</summary>
public sealed record QuestionContentView(
    int Version, QuestionType Type, string Stem, int Marks, Difficulty Difficulty, string? Explanation, string? GradingGuide, AnswerKey Key, bool IsLocked);

public sealed record QuestionVersionSummary(int Number, bool IsLocked, DateTimeOffset CreatedAt);

public sealed record QuestionDetail(
    Guid Id,
    string Reference,
    QuestionStatus Status,
    ResourceAuthor Author,
    QuestionContentView Current,
    ResourceClassification Classification,
    IReadOnlyList<QuestionVersionSummary> Versions,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record QuestionSummary(
    Guid Id, string Reference, QuestionType Type, string Stem, int Marks, Difficulty Difficulty, QuestionStatus Status, ResourceAuthor Author,
    IReadOnlyList<int> Grades, IReadOnlyList<string> SubjectCodes, DateTimeOffset UpdatedAt);

/// <param name="Search">Words in the question, or its reference (Q000042).</param>
public sealed record QuestionFilter(
    Guid? AuthorUserId, QuestionType? Type, Difficulty? Difficulty, int? Grade, string? SubjectCode, Guid? TopicId, string? Search, bool IncludeArchived);

public static class QuestionAppErrors
{
    public static readonly Error NotFound = Error.NotFound("assessment.question_not_found", "There is no such question, or it isn't yours.");
}

/// <summary>An option of a choice question as an author writes it.</summary>
public sealed record OptionInput(string Text, bool Correct);

/// <summary>A matching pair as an author writes it.</summary>
public sealed record PairInput(string Prompt, string Answer);

/// <summary>A question's content as an author sends it. Only the parts its type uses are read.</summary>
public sealed record QuestionContentInput(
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
    public QuestionInput ToDomain() => new(
        Type, Stem, Marks, Difficulty, Explanation, GradingGuide,
        Options?.Select(o => (o.Text, o.Correct)).ToList(), TrueAnswer, AcceptedAnswers,
        Pairs?.Select(p => (p.Prompt, p.Answer)).ToList(), Order);
}

// ---------------------------------------------------------------- shared steps

/// <summary>
/// Who may change a question: content staff, or its author while they may contribute (an active teacher,
/// D-030). Others get "not found", so other people's questions aren't revealed.
/// </summary>
internal sealed class QuestionEditing(IQuestionRepository repository, IQuestionReader reader, ContentAccess access, IAuditTrail audit, IUnitOfWork unitOfWork)
{
    public IQuestionRepository Repository => repository;

    public ContentAccess Access => access;

    public async Task<Result<Question>> EditableAsync(Guid id, CancellationToken ct)
    {
        var question = await repository.FindAsync(id, ct);
        if (question is null || (!access.IsStaff && question.AuthorUserId != access.UserId))
        {
            return QuestionAppErrors.NotFound;
        }

        var allowed = await access.CanContributeAsync(ct);
        return allowed.IsFailure ? allowed.Error : question;
    }

    public async Task<Result<QuestionDetail>> SavedAsync(string action, Question question, object? before, object? after, CancellationToken ct)
    {
        audit.Record(action, "Question", question.Id.ToString(), before, after);
        await unitOfWork.FlushAsync(ct);
        return await reader.GetAsync(question.Id, ct) is { } detail ? detail : QuestionAppErrors.NotFound;
    }
}

// ---------------------------------------------------------------- commands

[Audited("assessment.question_create")]
public sealed record CreateQuestion(QuestionContentInput Content) : ICommand<QuestionDetail>;

internal sealed class CreateQuestionHandler(QuestionEditing editing, IClock clock) : ICommandHandler<CreateQuestion, QuestionDetail>
{
    public async Task<Result<QuestionDetail>> Handle(CreateQuestion command, CancellationToken ct)
    {
        var allowed = await editing.Access.CanContributeAsync(ct);
        if (allowed.IsFailure)
        {
            return allowed.Error;
        }

        var draft = QuestionRules.Draft(command.Content.ToDomain());
        if (draft.IsFailure)
        {
            return draft.Error;
        }

        var question = Question.Create(editing.Access.UserId, draft.Value, clock.UtcNow);
        editing.Repository.Add(question);
        return await editing.SavedAsync("assessment.question_create", question, null, new { draft.Value.Type, draft.Value.Marks }, ct);
    }
}

/// <summary>Changes a question's content. If an assessment uses its current version, this makes a new version instead.</summary>
[Audited("assessment.question_update")]
public sealed record UpdateQuestion(Guid Id, QuestionContentInput Content) : ICommand<QuestionDetail>;

internal sealed class UpdateQuestionHandler(QuestionEditing editing, IClock clock) : ICommandHandler<UpdateQuestion, QuestionDetail>
{
    public async Task<Result<QuestionDetail>> Handle(UpdateQuestion command, CancellationToken ct)
    {
        var found = await editing.EditableAsync(command.Id, ct);
        if (found.IsFailure)
        {
            return found.Error;
        }

        var draft = QuestionRules.Draft(command.Content.ToDomain());
        if (draft.IsFailure)
        {
            return draft.Error;
        }

        var question = found.Value;
        var before = new { Version = question.Current.Number, question.Current.Marks };
        var edited = question.Edit(draft.Value, editing.Access.UserId, clock.UtcNow);
        return edited.IsFailure
            ? edited.Error
            : await editing.SavedAsync("assessment.question_update", question, before, new { Version = question.Current.Number, question.Current.Marks }, ct);
    }
}

[Audited("assessment.question_classify")]
public sealed record ClassifyQuestion(
    Guid Id, IReadOnlyList<int> Grades, IReadOnlyList<string> Subjects, IReadOnlyList<Guid> Topics, IReadOnlyList<Guid> Objectives, IReadOnlyList<string> Tags)
    : ICommand<QuestionDetail>;

internal sealed class ClassifyQuestionHandler(QuestionEditing editing, CurriculumPlacement curriculum) : ICommandHandler<ClassifyQuestion, QuestionDetail>
{
    public async Task<Result<QuestionDetail>> Handle(ClassifyQuestion command, CancellationToken ct)
    {
        var found = await editing.EditableAsync(command.Id, ct);
        if (found.IsFailure)
        {
            return found.Error;
        }

        var placement = CurriculumPlacement.Tidy(command.Grades, command.Subjects, command.Topics, command.Objectives);
        var placed = await curriculum.CheckAsync(placement, ct);
        if (placed.IsFailure)
        {
            return placed.Error;
        }

        var question = found.Value;
        var before = new { question.Grades, question.SubjectCodes, question.TopicIds, question.ObjectiveIds, question.Tags };
        var classified = question.Classify(placement.Grades, placement.Subjects, placement.Topics, placement.Objectives, command.Tags ?? []);
        return classified.IsFailure
            ? classified.Error
            : await editing.SavedAsync("assessment.question_classify", question, before,
                new { question.Grades, question.SubjectCodes, question.TopicIds, question.ObjectiveIds, question.Tags }, ct);
    }
}

/// <summary>Withdraws a question from new assessments. Kept, so past attempts still show it.</summary>
[Audited("assessment.question_archive")]
public sealed record ArchiveQuestion(Guid Id) : ICommand<QuestionDetail>;

internal sealed class ArchiveQuestionHandler(QuestionEditing editing) : ICommandHandler<ArchiveQuestion, QuestionDetail>
{
    public async Task<Result<QuestionDetail>> Handle(ArchiveQuestion command, CancellationToken ct)
    {
        var found = await editing.EditableAsync(command.Id, ct);
        if (found.IsFailure)
        {
            return found.Error;
        }

        var archived = found.Value.Archive();
        return archived.IsFailure ? archived.Error : await editing.SavedAsync("assessment.question_archive", found.Value, null, new { found.Value.Status }, ct);
    }
}

// ---------------------------------------------------------------- queries

public sealed record GetQuestion(Guid Id) : IQuery<QuestionDetail>;

internal sealed class GetQuestionHandler(IQuestionReader reader, ContentAccess access) : IQueryHandler<GetQuestion, QuestionDetail>
{
    public async Task<Result<QuestionDetail>> Handle(GetQuestion query, CancellationToken cancellationToken) =>
        await reader.GetAsync(query.Id, cancellationToken) is { } detail && (access.IsStaff || detail.Author.Id == access.UserId)
            ? detail
            : QuestionAppErrors.NotFound;
}

/// <summary>The bank for content staff: every question, filtered and searched, most recently changed first.</summary>
public sealed record ListQuestions(
    QuestionType? Type, Difficulty? Difficulty, int? Grade, string? SubjectCode, Guid? TopicId, string? Search, bool IncludeArchived,
    int Page = 1, int Size = PageRequest.DefaultSize) : IQuery<PagedResult<QuestionSummary>>;

internal sealed class ListQuestionsHandler(IQuestionReader reader) : IQueryHandler<ListQuestions, PagedResult<QuestionSummary>>
{
    public async Task<Result<PagedResult<QuestionSummary>>> Handle(ListQuestions q, CancellationToken cancellationToken) =>
        await reader.ListAsync(
            new QuestionFilter(null, q.Type, q.Difficulty, q.Grade, q.SubjectCode, q.TopicId, q.Search, q.IncludeArchived),
            new PageRequest(q.Page, q.Size), cancellationToken);
}

/// <summary>The caller's own questions.</summary>
public sealed record ListMyQuestions(
    string? Search, bool IncludeArchived, int Page = 1, int Size = PageRequest.DefaultSize,
    QuestionType? Type = null, Difficulty? Difficulty = null, int? Grade = null, string? SubjectCode = null, Guid? TopicId = null) : IQuery<PagedResult<QuestionSummary>>;

internal sealed class ListMyQuestionsHandler(IQuestionReader reader, ContentAccess access) : IQueryHandler<ListMyQuestions, PagedResult<QuestionSummary>>
{
    public async Task<Result<PagedResult<QuestionSummary>>> Handle(ListMyQuestions q, CancellationToken cancellationToken) =>
        await reader.ListAsync(
            new QuestionFilter(access.UserId, q.Type, q.Difficulty, q.Grade, q.SubjectCode, q.TopicId, q.Search, q.IncludeArchived),
            new PageRequest(q.Page, q.Size), cancellationToken);
}
