using Phronesis.Application.Abstractions;
using Phronesis.Application.Content;
using Phronesis.Domain.Assessments;
using Phronesis.Domain.Common;
using Phronesis.Domain.Content;

namespace Phronesis.Application.Assessments;

// ---------------------------------------------------------------- ports

public interface IAttemptRepository
{
    void Add(Attempt attempt);

    Task<Attempt?> FindAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>This learner's attempts at the assessment, newest first.</summary>
    Task<IReadOnlyList<Attempt>> ForLearnerAsync(Guid learnerUserId, Guid assessmentId, CancellationToken cancellationToken);

    /// <summary>Attempts still open whose deadline (plus grace) has passed.</summary>
    Task<IReadOnlyList<Attempt>> ExpiredAsync(DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Attempts waiting for grading, oldest submission first.</summary>
    Task<IReadOnlyList<Attempt>> AwaitingGradingAsync(int limit, CancellationToken cancellationToken);
}

// ---------------------------------------------------------------- read models

public sealed record ChoiceView(string Id, string Text);

/// <summary>A question as a learner sees it: never its answer key, unless answers are released.</summary>
/// <param name="Options">Choice questions, in this attempt's order.</param>
/// <param name="Prompts">Matching: the prompts (pair IDs).</param>
/// <param name="Answers">Matching: the answers to choose from (identified by their pair's ID), shuffled.</param>
/// <param name="Items">Ordering: the items, shuffled.</param>
public sealed record AttemptQuestionView(
    Guid QuestionId,
    int Position,
    QuestionType Type,
    string Stem,
    int Marks,
    IReadOnlyList<ChoiceView>? Options,
    IReadOnlyList<ChoiceView>? Prompts,
    IReadOnlyList<ChoiceView>? Answers,
    IReadOnlyList<ChoiceView>? Items,
    QuestionResponse? Response,
    AttemptItemOutcome? Outcome);

/// <summary>Shown once answers are released (D-034): the mark, feedback, correct answer and explanation.</summary>
public sealed record AttemptItemOutcome(decimal? Score, bool AwaitingGrading, string? Feedback, AnswerKey Key, string? Explanation);

public sealed record AttemptView(
    Guid Id,
    int Number,
    Guid ResourceId,
    string Title,
    AssessmentKind Kind,
    string? Instructions,
    AttemptStatus Status,
    DateTimeOffset StartedAt,
    DateTimeOffset? Deadline,
    DateTimeOffset? SubmittedAt,
    bool SubmittedAutomatically,
    int TotalMarks,
    decimal? Score,
    bool AnswersReleased,
    DateTimeOffset? AnswersReleaseAt,
    IReadOnlyList<AttemptQuestionView> Questions);

public sealed record AttemptSummary(Guid Id, int Number, AttemptStatus Status, DateTimeOffset StartedAt, DateTimeOffset? SubmittedAt, decimal? Score, int TotalMarks);

/// <summary>A written answer waiting for a grader. The learner isn't named, so marking is blind.</summary>
public sealed record AnswerToGrade(Guid AttemptId, string AttemptReference, Guid QuestionId, string Assessment, string Question, int Marks, DateTimeOffset SubmittedAt);

public sealed record AnswerToGradeDetail(
    Guid AttemptId, string AttemptReference, Guid QuestionId, string Assessment, QuestionType Type, string Stem, int Marks, string? GradingGuide, string? Explanation,
    AnswerKey Key, QuestionResponse? Response, decimal? Score, string? Feedback, bool Graded);

public static class AttemptAppErrors
{
    public static readonly Error NotFound = Error.NotFound("assessment.attempt_not_found", "There is no such attempt, or it isn't yours.");

    public static readonly Error NotAvailable = Error.NotFound("assessment.not_available", "There is no such assessment to take.");

    public static readonly Error Locked = Error.Forbidden("assessment.locked", "This assessment is premium. Sign in with a plan that includes it to take it.");

    public static readonly Error NotOpen = Error.Conflict("assessment.not_open", "This assessment isn't open now.");

    public static readonly Error NoAttemptsLeft = Error.Conflict("assessment.no_attempts_left", "You have used all your attempts at this assessment.");
}

// ---------------------------------------------------------------- shared steps

/// <summary>Loads what an attempt needs: the frozen assessment version and its question versions.</summary>
public sealed class AttemptMaterials(IAssessmentRepository assessments, IResourceRepository resources)
{
    public sealed record Materials(Assessment Assessment, AssessmentVersion Version, IReadOnlyDictionary<Guid, QuestionVersion> Questions, IReadOnlyDictionary<Guid, Question> Bank, string Title);

    public async Task<Materials?> ForAsync(Guid assessmentId, int version, CancellationToken ct)
    {
        var assessment = await assessments.FindAsync(assessmentId, ct);
        var frozen = assessment?.Versions.FirstOrDefault(v => v.Number == version);
        if (assessment is null || frozen is null)
        {
            return null;
        }

        var bank = (await assessments.QuestionsAsync(frozen.Items.Select(i => i.QuestionId).ToList(), ct)).ToDictionary(q => q.Id);
        var questions = frozen.Items.ToDictionary(i => i.QuestionId, i => bank[i.QuestionId].Versions.Single(v => v.Number == i.QuestionVersion));
        var resource = await resources.FindAsync(assessment.ResourceId, ct);
        return new Materials(assessment, frozen, questions, bank, resource?.Title ?? string.Empty);
    }

    /// <summary>Submits an attempt whose time has run out, with what was saved. True if it did.</summary>
    public async Task<bool> SubmitIfExpiredAsync(Attempt attempt, DateTimeOffset now, CancellationToken ct)
    {
        if (attempt.Status != AttemptStatus.InProgress || !attempt.IsPastDeadline(now))
        {
            return false;
        }

        var materials = await ForAsync(attempt.AssessmentId, attempt.AssessmentVersion, ct);
        return materials is not null && attempt.Submit(materials.Version, materials.Questions, now, automatically: true).IsSuccess;
    }

    /// <summary>The learner's view of an attempt; answer keys, item marks and feedback only once released (D-034).</summary>
    public static AttemptView View(Attempt attempt, Materials m, DateTimeOffset now)
    {
        var settings = m.Version.Settings;
        DateTimeOffset? releaseAt = settings.AnswerRelease switch
        {
            AnswerRelease.AfterSubmit => attempt.SubmittedAt,
            AnswerRelease.AfterClose => settings.ClosesAt,
            _ => null,
        };
        var released = attempt.Status != AttemptStatus.InProgress && releaseAt is { } at && now >= at;
        var questions = attempt.Layout.Select((layout, i) =>
        {
            var q = m.Questions[layout.QuestionId];
            var order = layout.Order;
            List<ChoiceView>? Arrange<T>(IReadOnlyList<T> items, Func<T, string> id, Func<T, string> text) =>
                items.Count == 0 ? null : (order is null ? items : order.Select(o => items.Single(x => id(x) == o)).ToList()).Select(x => new ChoiceView(id(x), text(x))).ToList();

            var response = attempt.Answers.FirstOrDefault(a => a.QuestionId == layout.QuestionId)?.Response;
            var result = attempt.Results.FirstOrDefault(r => r.QuestionId == layout.QuestionId);
            var outcome = released && result is not null ? new AttemptItemOutcome(result.Score, result.NeedsGrading, result.Feedback, q.Key, q.Explanation) : null;
            return new AttemptQuestionView(
                layout.QuestionId,
                i + 1,
                q.Type,
                q.Stem,
                m.Version.Items.Single(x => x.QuestionId == layout.QuestionId).Marks,
                q.Type is QuestionType.MultipleChoice or QuestionType.MultipleSelect ? Arrange(q.Key.Options, o => o.Id, o => o.Text) : null,
                q.Type == QuestionType.Matching ? q.Key.Pairs.Select(p => new ChoiceView(p.Id, p.Prompt)).ToList() : null,
                q.Type == QuestionType.Matching ? Arrange(q.Key.Pairs, p => p.Id, p => p.Answer) : null,
                q.Type == QuestionType.Ordering ? Arrange(q.Key.Order, o => o.Id, o => o.Text) : null,
                response,
                outcome);
        }).ToList();

        return new AttemptView(
            attempt.Id, attempt.Number, attempt.ResourceId, m.Title, m.Assessment.Kind, m.Version.Instructions, attempt.Status, attempt.StartedAt, attempt.Deadline,
            attempt.SubmittedAt, attempt.SubmittedAutomatically, attempt.TotalMarks, attempt.Status == AttemptStatus.Completed ? attempt.Score : null,
            released, releaseAt, questions);
    }

    public static string Reference(Attempt attempt) => $"T-{attempt.Id.ToString("N")[..8].ToUpperInvariant()}";
}

// ---------------------------------------------------------------- learner commands

/// <summary>
/// Starts an attempt at a published assessment, or resumes the one in progress. The learner must be able to
/// open the resource in full (free, or premium with a plan), within its availability window and attempt limit.
/// </summary>
public sealed record StartAttempt(Guid ResourceId) : ICommand<AttemptView>;

internal sealed class StartAttemptHandler(
    IResourceRepository resources, IAttemptRepository attempts, AttemptMaterials materials, ResourceAccessPolicy policy, ICurrentUser user, IUnitOfWork unitOfWork, IClock clock)
    : ICommandHandler<StartAttempt, AttemptView>
{
    public async Task<Result<AttemptView>> Handle(StartAttempt command, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var learner = user.RequiredUserId;
        var resource = await resources.FindAsync(command.ResourceId, ct);
        var live = resource?.PublishedVersion is { } n ? resource.Versions.Single(v => v.Number == n) : null;
        if (resource is null || resource.Status == ResourceStatus.Archived || resource.AssessmentId is not { } assessmentId || live?.AssessmentVersion is not { } version)
        {
            return AttemptAppErrors.NotAvailable;
        }

        var decision = await policy.DecideAsync(resource.Access, resource.AuthorUserId, live.Grades, null, null, ct);
        if (decision is null)
        {
            return AttemptAppErrors.NotAvailable;
        }

        if (decision.Mode != AccessMode.Full)
        {
            return AttemptAppErrors.Locked;
        }

        var m = await materials.ForAsync(assessmentId, version, ct);
        if (m is null)
        {
            return AttemptAppErrors.NotAvailable;
        }

        var previous = await attempts.ForLearnerAsync(learner, assessmentId, ct);
        foreach (var open in previous.Where(a => a.Status == AttemptStatus.InProgress))
        {
            if (!await materials.SubmitIfExpiredAsync(open, now, ct))
            {
                await unitOfWork.FlushAsync(ct);
                var openMaterials = await materials.ForAsync(open.AssessmentId, open.AssessmentVersion, ct);
                return AttemptMaterials.View(open, openMaterials!, now);
            }
        }

        var settings = m.Version.Settings;
        if (settings.OpensAt > now || settings.ClosesAt <= now)
        {
            return AttemptAppErrors.NotOpen;
        }

        if (settings.MaxAttempts is { } max && previous.Count >= max)
        {
            return AttemptAppErrors.NoAttemptsLeft;
        }

        var attempt = Attempt.Start(resource.Id, assessmentId, m.Version, m.Questions, learner, previous.Count + 1, now, Random.Shared);
        attempts.Add(attempt);
        await unitOfWork.FlushAsync(ct);
        return AttemptMaterials.View(attempt, m, now);
    }
}

/// <summary>Opens one of the learner's attempts. An attempt past its deadline is submitted first, with what was saved.</summary>
public sealed record OpenAttempt(Guid Id) : ICommand<AttemptView>;

internal sealed class OpenAttemptHandler(IAttemptRepository attempts, AttemptMaterials materials, ICurrentUser user, IUnitOfWork unitOfWork, IClock clock)
    : ICommandHandler<OpenAttempt, AttemptView>
{
    public async Task<Result<AttemptView>> Handle(OpenAttempt command, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var attempt = await attempts.FindAsync(command.Id, ct);
        if (attempt is null || attempt.LearnerUserId != user.RequiredUserId)
        {
            return AttemptAppErrors.NotFound;
        }

        await materials.SubmitIfExpiredAsync(attempt, now, ct);
        await unitOfWork.FlushAsync(ct);
        var m = await materials.ForAsync(attempt.AssessmentId, attempt.AssessmentVersion, ct);
        return m is null ? AttemptAppErrors.NotFound : AttemptMaterials.View(attempt, m, now);
    }
}

public sealed record AnswerSaved(Guid QuestionId, DateTimeOffset SavedAt, DateTimeOffset? Deadline);

/// <summary>Saves one answer while the attempt is open (autosave). After the deadline the attempt is submitted instead.</summary>
public sealed record SaveAttemptAnswer(Guid Id, Guid QuestionId, QuestionResponse Response) : ICommand<AnswerSaved>;

internal sealed class SaveAttemptAnswerHandler(IAttemptRepository attempts, AttemptMaterials materials, ICurrentUser user, IUnitOfWork unitOfWork, IClock clock)
    : ICommandHandler<SaveAttemptAnswer, AnswerSaved>
{
    public async Task<Result<AnswerSaved>> Handle(SaveAttemptAnswer command, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var attempt = await attempts.FindAsync(command.Id, ct);
        if (attempt is null || attempt.LearnerUserId != user.RequiredUserId)
        {
            return AttemptAppErrors.NotFound;
        }

        if (await materials.SubmitIfExpiredAsync(attempt, now, ct))
        {
            // Keep the automatic submission even though this save is refused.
            await unitOfWork.FlushAsync(ct);
            return AttemptErrors.TimeUp;
        }

        var saved = attempt.SaveAnswer(command.QuestionId, command.Response ?? new QuestionResponse(), now);
        return saved.IsFailure ? saved.Error : new AnswerSaved(command.QuestionId, now, attempt.Deadline);
    }
}

/// <summary>Submits the attempt: objective answers are marked now; written ones go to the grading queue.</summary>
public sealed record SubmitAttempt(Guid Id) : ICommand<AttemptView>;

internal sealed class SubmitAttemptHandler(IAttemptRepository attempts, AttemptMaterials materials, ICurrentUser user, IUnitOfWork unitOfWork, IClock clock)
    : ICommandHandler<SubmitAttempt, AttemptView>
{
    public async Task<Result<AttemptView>> Handle(SubmitAttempt command, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var attempt = await attempts.FindAsync(command.Id, ct);
        if (attempt is null || attempt.LearnerUserId != user.RequiredUserId)
        {
            return AttemptAppErrors.NotFound;
        }

        var m = await materials.ForAsync(attempt.AssessmentId, attempt.AssessmentVersion, ct);
        if (m is null)
        {
            return AttemptAppErrors.NotFound;
        }

        var submitted = attempt.Submit(m.Version, m.Questions, now, automatically: attempt.IsPastDeadline(now));
        if (submitted.IsFailure)
        {
            return submitted.Error;
        }

        await unitOfWork.FlushAsync(ct);
        return AttemptMaterials.View(attempt, m, now);
    }
}

/// <summary>Run every minute by the background work: submits attempts whose time ran out, so their written answers reach the graders.</summary>
public sealed record SubmitExpiredAttempts : ICommand<int>;

internal sealed class SubmitExpiredAttemptsHandler(IAttemptRepository attempts, AttemptMaterials materials, IClock clock) : ICommandHandler<SubmitExpiredAttempts, int>
{
    public async Task<Result<int>> Handle(SubmitExpiredAttempts command, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var submitted = 0;
        foreach (var attempt in await attempts.ExpiredAsync(now, ct))
        {
            if (await materials.SubmitIfExpiredAsync(attempt, now, ct))
            {
                submitted++;
            }
        }

        return submitted;
    }
}

public sealed record ListMyAttempts(Guid ResourceId) : IQuery<IReadOnlyList<AttemptSummary>>;

internal sealed class ListMyAttemptsHandler(IResourceRepository resources, IAttemptRepository attempts, ICurrentUser user) : IQueryHandler<ListMyAttempts, IReadOnlyList<AttemptSummary>>
{
    public async Task<Result<IReadOnlyList<AttemptSummary>>> Handle(ListMyAttempts query, CancellationToken cancellationToken)
    {
        var resource = await resources.FindAsync(query.ResourceId, cancellationToken);
        if (resource?.AssessmentId is not { } assessmentId)
        {
            return AttemptAppErrors.NotAvailable;
        }

        var list = await attempts.ForLearnerAsync(user.RequiredUserId, assessmentId, cancellationToken);
        return list.Select(a => new AttemptSummary(a.Id, a.Number, a.Status, a.StartedAt, a.SubmittedAt, a.Status == AttemptStatus.Completed ? a.Score : null, a.TotalMarks)).ToList();
    }
}

// ---------------------------------------------------------------- grading (D-032)

/// <summary>Written answers waiting for a grader, oldest first. Learners aren't named.</summary>
public sealed record ListAnswersToGrade(int Page = 1, int Size = PageRequest.DefaultSize) : IQuery<PagedResult<AnswerToGrade>>;

internal sealed class ListAnswersToGradeHandler(IAttemptRepository attempts, AttemptMaterials materials) : IQueryHandler<ListAnswersToGrade, PagedResult<AnswerToGrade>>
{
    private const int Window = 500;

    public async Task<Result<PagedResult<AnswerToGrade>>> Handle(ListAnswersToGrade query, CancellationToken cancellationToken)
    {
        var page = new PageRequest(query.Page, query.Size);
        var all = new List<AnswerToGrade>();
        foreach (var attempt in await attempts.AwaitingGradingAsync(Window, cancellationToken))
        {
            var m = await materials.ForAsync(attempt.AssessmentId, attempt.AssessmentVersion, cancellationToken);
            if (m is null)
            {
                continue;
            }

            all.AddRange(attempt.Results.Where(r => r.NeedsGrading).Select(r => new AnswerToGrade(
                attempt.Id, AttemptMaterials.Reference(attempt), r.QuestionId, m.Title, m.Bank[r.QuestionId].Reference, r.Marks, attempt.SubmittedAt!.Value)));
        }

        return new PagedResult<AnswerToGrade>(all.Skip(page.Skip).Take(page.Size).ToList(), page.Page, page.Size, all.Count);
    }
}

public sealed record GetAnswerToGrade(Guid AttemptId, Guid QuestionId) : IQuery<AnswerToGradeDetail>;

internal sealed class GetAnswerToGradeHandler(IAttemptRepository attempts, AttemptMaterials materials) : IQueryHandler<GetAnswerToGrade, AnswerToGradeDetail>
{
    public async Task<Result<AnswerToGradeDetail>> Handle(GetAnswerToGrade query, CancellationToken cancellationToken)
    {
        var attempt = await attempts.FindAsync(query.AttemptId, cancellationToken);
        var result = attempt?.Results.FirstOrDefault(r => r.QuestionId == query.QuestionId);
        var m = attempt is null ? null : await materials.ForAsync(attempt.AssessmentId, attempt.AssessmentVersion, cancellationToken);
        if (attempt is null || result is null || m is null || (!result.NeedsGrading && result.GradedBy is null))
        {
            return AttemptAppErrors.NotFound;
        }

        var q = m.Questions[query.QuestionId];
        return new AnswerToGradeDetail(
            attempt.Id, AttemptMaterials.Reference(attempt), query.QuestionId, m.Title, q.Type, q.Stem, result.Marks,
            q.GradingGuide, q.Explanation, q.Key, attempt.Answers.FirstOrDefault(a => a.QuestionId == query.QuestionId)?.Response,
            result.Score, result.Feedback, result.GradedBy is not null);
    }
}

[Audited("assessment.answer_grade")]
public sealed record GradeAnswer(Guid AttemptId, Guid QuestionId, decimal Score, string? Feedback) : ICommand<AnswerToGradeDetail>;

internal sealed class GradeAnswerHandler(
    IAttemptRepository attempts, IQueryHandler<GetAnswerToGrade, AnswerToGradeDetail> details, ICurrentUser user, IAuditTrail audit, IUnitOfWork unitOfWork, IClock clock)
    : ICommandHandler<GradeAnswer, AnswerToGradeDetail>
{
    public async Task<Result<AnswerToGradeDetail>> Handle(GradeAnswer command, CancellationToken ct)
    {
        var attempt = await attempts.FindAsync(command.AttemptId, ct);
        if (attempt is null)
        {
            return AttemptAppErrors.NotFound;
        }

        var before = attempt.Results.FirstOrDefault(r => r.QuestionId == command.QuestionId);
        var graded = attempt.Grade(command.QuestionId, command.Score, command.Feedback, user.RequiredUserId, clock.UtcNow);
        if (graded.IsFailure)
        {
            return graded.Error;
        }

        audit.Record("assessment.answer_grade", "Attempt", attempt.Id.ToString(), new { before?.Score }, new { command.QuestionId, command.Score });
        await unitOfWork.FlushAsync(ct);
        return await details.Handle(new GetAnswerToGrade(command.AttemptId, command.QuestionId), ct);
    }
}
