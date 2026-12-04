using Phronesis.Domain.Common;

namespace Phronesis.Domain.Assessments;

public enum AttemptStatus
{
    InProgress,

    /// <summary>Submitted; some answers are waiting to be graded by a person.</summary>
    AwaitingGrading,

    /// <summary>Every answer is marked.</summary>
    Completed,
}

/// <summary>A learner's answer to one question, as last saved.</summary>
public sealed record SavedAnswer(Guid QuestionId, QuestionResponse Response, DateTimeOffset SavedAt);

/// <summary>The mark for one question: automatic, or from a person with feedback.</summary>
public sealed record ItemResult(Guid QuestionId, int Marks, decimal? Score, bool NeedsGrading, string? Feedback, Guid? GradedBy, DateTimeOffset? GradedAt);

/// <summary>How one question was laid out for this attempt: its option, pair-answer or item order (null when not shuffled or not applicable).</summary>
public sealed record QuestionLayout(Guid QuestionId, IReadOnlyList<string>? Order);

/// <summary>A learner has finished an attempt and every answer is marked.</summary>
public sealed record AttemptCompleted(Guid AttemptId, Guid AssessmentId, Guid LearnerUserId, decimal Score, int TotalMarks, DateTimeOffset At) : DomainEvent(At);

/// <summary>
/// One learner's attempt at a frozen assessment version. The server owns the clock: the deadline is fixed when the
/// attempt starts, answers are refused after it (allowing a short grace for slow connections), and an attempt past
/// its deadline is submitted with what was saved. Question and option order are fixed at the start, so a reload
/// never reshuffles them.
/// </summary>
public sealed class Attempt : AggregateRoot
{
    /// <summary>Allowance for a last save sent just before the deadline but arriving after it.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromSeconds(30);

    public const int MaxFeedbackLength = 2000;
    public const int MaxTextAnswerLength = 20000;

    private readonly List<QuestionLayout> _layout = [];
    private readonly List<SavedAnswer> _answers = [];
    private readonly List<ItemResult> _results = [];

    private Attempt()
    {
    }

    public Guid AssessmentId { get; private set; }

    public int AssessmentVersion { get; private set; }

    public Guid ResourceId { get; private set; }

    public Guid LearnerUserId { get; private set; }

    /// <summary>This learner's attempt number at the assessment: 1, 2…</summary>
    public int Number { get; private set; }

    public AttemptStatus Status { get; private set; }

    public DateTimeOffset StartedAt { get; private set; }

    /// <summary>When answers stop being accepted; null for untimed practice with no closing time.</summary>
    public DateTimeOffset? Deadline { get; private set; }

    public DateTimeOffset? SubmittedAt { get; private set; }

    /// <summary>Submitted by the server because time ran out.</summary>
    public bool SubmittedAutomatically { get; private set; }

    public DateTimeOffset? CompletedAt { get; private set; }

    public decimal? Score { get; private set; }

    public int TotalMarks { get; private set; }

    /// <summary>The questions in the order this learner sees them, each with its option order.</summary>
    public IReadOnlyList<QuestionLayout> Layout => _layout.AsReadOnly();

    public IReadOnlyList<SavedAnswer> Answers => _answers.AsReadOnly();

    public IReadOnlyList<ItemResult> Results => _results.AsReadOnly();

    /// <summary>
    /// Starts an attempt at <paramref name="version"/>. <paramref name="questions"/> are the version's questions,
    /// used to fix the layout (shuffled with <paramref name="random"/> when the settings say so).
    /// </summary>
    public static Attempt Start(
        Guid resourceId, Guid assessmentId, AssessmentVersion version, IReadOnlyDictionary<Guid, QuestionVersion> questions, Guid learnerUserId, int number,
        DateTimeOffset now, Random random)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(questions);
        ArgumentNullException.ThrowIfNull(random);
        var settings = version.Settings;
        DateTimeOffset? deadline = settings.TimeLimitMinutes is { } minutes ? now.AddMinutes(minutes) : null;
        if (settings.ClosesAt is { } closes && (deadline is null || closes < deadline))
        {
            deadline = closes;
        }

        var attempt = new Attempt
        {
            ResourceId = resourceId, AssessmentId = assessmentId, AssessmentVersion = version.Number, LearnerUserId = learnerUserId, Number = number,
            Status = AttemptStatus.InProgress, StartedAt = now, Deadline = deadline, TotalMarks = version.TotalMarks,
        };

        var items = version.Items.ToList();
        if (settings.ShuffleQuestions)
        {
            Shuffle(items, random);
        }

        foreach (var item in items)
        {
            var question = questions[item.QuestionId];
            IReadOnlyList<string>? order = question.Type switch
            {
                QuestionType.MultipleChoice or QuestionType.MultipleSelect when settings.ShuffleOptions => Shuffled(question.Key.Options.Select(o => o.Id), random),
                QuestionType.Matching => Shuffled(question.Key.Pairs.Select(p => p.Id), random),
                QuestionType.Ordering => Shuffled(question.Key.Order.Select(o => o.Id), random),
                _ => null,
            };
            attempt._layout.Add(new QuestionLayout(item.QuestionId, order));
        }

        return attempt;
    }

    /// <summary>True once answers can no longer be saved.</summary>
    public bool IsPastDeadline(DateTimeOffset now) => Deadline is { } deadline && now > deadline + Grace;

    /// <summary>Saves (replaces) the answer to one question while the attempt is open.</summary>
    public Result SaveAnswer(Guid questionId, QuestionResponse response, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (Status != AttemptStatus.InProgress)
        {
            return Result.Failure(AttemptErrors.NotInProgress);
        }

        if (IsPastDeadline(now))
        {
            return Result.Failure(AttemptErrors.TimeUp);
        }

        if (_layout.All(l => l.QuestionId != questionId))
        {
            return Result.Failure(new ValidationError(new Dictionary<string, string[]> { ["questionId"] = ["That question isn't in this attempt."] }));
        }

        if (response.Text is { Length: > MaxTextAnswerLength })
        {
            return Result.Failure(new ValidationError(new Dictionary<string, string[]> { ["text"] = [$"Keep the answer to {MaxTextAnswerLength} characters."] }));
        }

        _answers.RemoveAll(a => a.QuestionId == questionId);
        _answers.Add(new SavedAnswer(questionId, response, now));
        return Result.Success();
    }

    /// <summary>
    /// Submits the attempt and marks what can be marked automatically. Answers waiting for a person leave it
    /// awaiting grading. <paramref name="automatically"/> records that time ran out.
    /// </summary>
    public Result Submit(AssessmentVersion version, IReadOnlyDictionary<Guid, QuestionVersion> questions, DateTimeOffset now, bool automatically = false)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(questions);
        if (Status != AttemptStatus.InProgress)
        {
            return Result.Failure(AttemptErrors.NotInProgress);
        }

        SubmittedAt = now;
        SubmittedAutomatically = automatically;
        foreach (var item in version.Items)
        {
            var answer = _answers.FirstOrDefault(a => a.QuestionId == item.QuestionId)?.Response ?? new QuestionResponse();
            var mark = questions[item.QuestionId].Mark(answer);

            // Marks come from the frozen item; the question version's own marks scale the automatic score.
            var questionMarks = questions[item.QuestionId].Marks;
            decimal? score = mark.Score is { } s ? Math.Round(questionMarks == 0 ? 0 : s * item.Marks / questionMarks, 2) : null;
            var unanswered = string.IsNullOrWhiteSpace(answer.Text) && mark.NeedsGrading;
            _results.Add(new ItemResult(item.QuestionId, item.Marks, unanswered ? 0 : score, mark.NeedsGrading && !unanswered, null, null, null));
        }

        Status = AttemptStatus.AwaitingGrading;
        TryComplete(now);
        return Result.Success();
    }

    /// <summary>A person grades a written answer: a score from 0 to its marks (in half marks) and feedback.</summary>
    public Result Grade(Guid questionId, decimal score, string? feedback, Guid grader, DateTimeOffset now)
    {
        if (grader == LearnerUserId)
        {
            return Result.Failure(AttemptErrors.OwnAttempt);
        }

        var index = _results.FindIndex(r => r.QuestionId == questionId);
        if (Status == AttemptStatus.InProgress || index < 0 || _results[index].GradedBy is null && !_results[index].NeedsGrading)
        {
            return Result.Failure(AttemptErrors.NothingToGrade);
        }

        var result = _results[index];
        var text = string.IsNullOrWhiteSpace(feedback) ? null : feedback.Trim();
        if (score < 0 || score > result.Marks || score * 2 != Math.Floor(score * 2) || text is { Length: > MaxFeedbackLength })
        {
            return Result.Failure(new ValidationError(new Dictionary<string, string[]>
            {
                ["score"] = [$"Give from 0 to {result.Marks} marks, in half marks, with up to {MaxFeedbackLength} characters of feedback."],
            }));
        }

        _results[index] = result with { Score = score, NeedsGrading = false, Feedback = text, GradedBy = grader, GradedAt = now };
        if (Status == AttemptStatus.Completed)
        {
            // A regrade after completion updates the total.
            Score = _results.Sum(r => r.Score ?? 0);
        }

        TryComplete(now);
        return Result.Success();
    }

    private void TryComplete(DateTimeOffset now)
    {
        if (Status != AttemptStatus.AwaitingGrading || _results.Any(r => r.NeedsGrading))
        {
            return;
        }

        Status = AttemptStatus.Completed;
        CompletedAt = now;
        Score = _results.Sum(r => r.Score ?? 0);
        Raise(new AttemptCompleted(Id, AssessmentId, LearnerUserId, Score.Value, TotalMarks, now));
    }

    private static List<string> Shuffled(IEnumerable<string> ids, Random random)
    {
        var list = ids.ToList();
        Shuffle(list, random);
        return list;
    }

    private static void Shuffle<T>(List<T> list, Random random)
    {
        for (var i = list.Count - 1; i > 0; i--)
        {
            var j = random.Next(i + 1);
            (list[i], list[j]) = (list[j], list[i]);
        }
    }
}

public static class AttemptErrors
{
    public static readonly Error NotInProgress = Error.Conflict("assessment.attempt_closed", "This attempt has been submitted.");

    public static readonly Error TimeUp = Error.Conflict("assessment.time_up", "Time is up for this attempt. It has been submitted with your saved answers.");

    public static readonly Error OwnAttempt = Error.Conflict("assessment.own_attempt", "You can't grade your own attempt.");

    public static readonly Error NothingToGrade = Error.Conflict("assessment.nothing_to_grade", "This answer is marked automatically or the attempt hasn't been submitted.");
}
