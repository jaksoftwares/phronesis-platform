using Phronesis.Domain.Common;

namespace Phronesis.Domain.Assessments;

/// <summary>What kind of assessment (P6.4).</summary>
public enum AssessmentKind
{
    /// <summary>Practice on a topic: untimed, as many tries as the learner likes by default.</summary>
    TopicalExercise,

    /// <summary>A timed test, usually taken once.</summary>
    TimedTest,

    /// <summary>A full mock exam under exam conditions.</summary>
    MockExam,
}

/// <summary>When learners see the correct answers, explanations and marking scheme after submitting (D-034).</summary>
public enum AnswerRelease
{
    AfterSubmit,

    /// <summary>Once the availability window has closed, so answers can't spread during a live exam.</summary>
    AfterClose,

    Never,
}

/// <summary>How an assessment runs. Checked by <see cref="AssessmentSettings.Create"/>.</summary>
public sealed record AssessmentSettings(
    int? TimeLimitMinutes,
    int? MaxAttempts,
    DateTimeOffset? OpensAt,
    DateTimeOffset? ClosesAt,
    AnswerRelease AnswerRelease,
    bool ShuffleQuestions,
    bool ShuffleOptions)
{
    public const int MaxTimeLimitMinutes = 300;
    public const int MaxAttemptsLimit = 10;

    /// <summary>The defaults for each kind (D-034): exercises untimed, unlimited tries, answers right away; tests and mocks timed, one try, answers after closing.</summary>
    public static AssessmentSettings DefaultFor(AssessmentKind kind) => kind switch
    {
        AssessmentKind.TopicalExercise => new(null, null, null, null, AnswerRelease.AfterSubmit, false, true),
        AssessmentKind.TimedTest => new(40, 1, null, null, AnswerRelease.AfterClose, true, true),
        _ => new(120, 1, null, null, AnswerRelease.AfterClose, false, false),
    };

    public static Result<AssessmentSettings> Create(
        AssessmentKind kind, int? timeLimitMinutes, int? maxAttempts, DateTimeOffset? opensAt, DateTimeOffset? closesAt, AnswerRelease release, bool shuffleQuestions, bool shuffleOptions)
    {
        var errors = new Dictionary<string, string[]>();
        if (kind != AssessmentKind.TopicalExercise && timeLimitMinutes is null)
        {
            errors["timeLimitMinutes"] = ["Timed tests and mock exams need a time limit."];
        }

        if (timeLimitMinutes is < 1 or > MaxTimeLimitMinutes)
        {
            errors["timeLimitMinutes"] = [$"Give a time limit from 1 to {MaxTimeLimitMinutes} minutes."];
        }

        if (maxAttempts is < 1 or > MaxAttemptsLimit)
        {
            errors["maxAttempts"] = [$"Allow from 1 to {MaxAttemptsLimit} attempts, or leave it open."];
        }

        if (opensAt is { } opens && closesAt is { } closes && closes <= opens)
        {
            errors["closesAt"] = ["The assessment must close after it opens."];
        }

        if (!Enum.IsDefined(release))
        {
            errors["answerRelease"] = ["Choose when learners see the answers."];
        }
        else if (release == AnswerRelease.AfterClose && closesAt is null)
        {
            errors["answerRelease"] = ["Set a closing time, or show the answers after submitting or never."];
        }

        return errors.Count > 0
            ? Result.Failure<AssessmentSettings>(new ValidationError(errors))
            : new AssessmentSettings(timeLimitMinutes, maxAttempts, opensAt, closesAt, release, shuffleQuestions, shuffleOptions);
    }
}

/// <summary>A question in a frozen assessment version: the exact question version and the marks it carries.</summary>
public sealed record AssessmentItem(Guid QuestionId, int QuestionVersion, int Marks);

/// <summary>
/// An assessment as it was sent for review: its questions (each pinned to a question version) and settings.
/// Attempts are taken against a version, so later edits never change what a learner was marked on.
/// </summary>
public sealed class AssessmentVersion : Entity
{
    private readonly List<AssessmentItem> _items = [];

    private AssessmentVersion()
    {
    }

    public Guid AssessmentId { get; private set; }

    public int Number { get; private set; }

    public IReadOnlyList<AssessmentItem> Items => _items.AsReadOnly();

    public AssessmentSettings Settings { get; private set; } = AssessmentSettings.DefaultFor(AssessmentKind.TopicalExercise);

    public string? Instructions { get; private set; }

    public int TotalMarks { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    internal static AssessmentVersion Freeze(Guid assessmentId, int number, IEnumerable<AssessmentItem> items, AssessmentSettings settings, string? instructions, DateTimeOffset at)
    {
        var version = new AssessmentVersion
        {
            AssessmentId = assessmentId, Number = number, Settings = settings, Instructions = instructions, CreatedAt = at,
        };
        version._items.AddRange(items);
        version.TotalMarks = version._items.Sum(i => i.Marks);
        return version;
    }
}

/// <summary>
/// An assessment: questions from the bank and how they are taken. It travels as a learning resource (linked by
/// <see cref="ResourceId"/>), which carries its title, classification, access, review and publishing. While that
/// resource can be edited, so can the assessment; sending it for review freezes a version.
/// </summary>
public sealed class Assessment : AggregateRoot
{
    public const int MaxQuestions = 200;
    public const int MaxInstructionsLength = 4000;

    private readonly List<Guid> _questionIds = [];
    private readonly List<AssessmentVersion> _versions = [];

    private Assessment()
    {
    }

    public int Number { get; private set; }

    public string Reference => Number > 0 ? $"A{Number:D6}" : string.Empty;

    /// <summary>The learning resource it is published as (Content module).</summary>
    public Guid ResourceId { get; private set; }

    public Guid AuthorUserId { get; private set; }

    public AssessmentKind Kind { get; private set; }

    public string? Instructions { get; private set; }

    public AssessmentSettings Settings { get; private set; } = AssessmentSettings.DefaultFor(AssessmentKind.TopicalExercise);

    /// <summary>The questions being put together, in order. Pinned to versions only when frozen.</summary>
    public IReadOnlyList<Guid> QuestionIds => _questionIds.AsReadOnly();

    public IReadOnlyList<AssessmentVersion> Versions => _versions.AsReadOnly();

    public static Assessment Create(Guid resourceId, Guid authorUserId, AssessmentKind kind)
    {
        if (resourceId == Guid.Empty || authorUserId == Guid.Empty || !Enum.IsDefined(kind))
        {
            throw new ArgumentException("An assessment has a resource, an author and a kind.");
        }

        return new Assessment { ResourceId = resourceId, AuthorUserId = authorUserId, Kind = kind, Settings = AssessmentSettings.DefaultFor(kind) };
    }

    public Result Configure(AssessmentSettings settings, string? instructions)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var text = string.IsNullOrWhiteSpace(instructions) ? null : instructions.Trim();
        if (text is { Length: > MaxInstructionsLength })
        {
            return Result.Failure(new ValidationError(new Dictionary<string, string[]> { ["instructions"] = [$"Keep the instructions to {MaxInstructionsLength} characters."] }));
        }

        Settings = settings;
        Instructions = text;
        return Result.Success();
    }

    /// <summary>Sets the questions, in order. The caller checks they exist and the author may use them.</summary>
    public Result SetQuestions(IReadOnlyList<Guid> questionIds)
    {
        ArgumentNullException.ThrowIfNull(questionIds);
        if (questionIds.Count > MaxQuestions || questionIds.Distinct().Count() != questionIds.Count || questionIds.Contains(Guid.Empty))
        {
            return Result.Failure(new ValidationError(new Dictionary<string, string[]> { ["questions"] = [$"Choose up to {MaxQuestions} different questions."] }));
        }

        _questionIds.Clear();
        _questionIds.AddRange(questionIds);
        return Result.Success();
    }

    /// <summary>
    /// Freezes the current questions and settings as a new version, given each question's locked version and
    /// marks (in the same order). Returns the version number. An assessment needs at least one question.
    /// </summary>
    public Result<int> Freeze(IReadOnlyList<AssessmentItem> items, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count == 0 || !items.Select(i => i.QuestionId).SequenceEqual(_questionIds))
        {
            return Result.Failure<int>(new ValidationError(new Dictionary<string, string[]> { ["questions"] = ["Add at least one question before sending it for review."] }));
        }

        // The defaults may still need completing (a timed test's answers wait for a closing time that isn't set yet).
        var settings = AssessmentSettings.Create(
            Kind, Settings.TimeLimitMinutes, Settings.MaxAttempts, Settings.OpensAt, Settings.ClosesAt, Settings.AnswerRelease, Settings.ShuffleQuestions, Settings.ShuffleOptions);
        if (settings.IsFailure)
        {
            return Result.Failure<int>(settings.Error);
        }

        var number = _versions.Count + 1;
        _versions.Add(AssessmentVersion.Freeze(Id, number, items, Settings, Instructions, at));
        return number;
    }
}
