using System.Text.RegularExpressions;
using Phronesis.Domain.Common;

namespace Phronesis.Domain.Assessments;

/// <summary>How a question is answered (P6.3).</summary>
public enum QuestionType
{
    /// <summary>Pick the one correct option.</summary>
    MultipleChoice,

    /// <summary>Pick every correct option.</summary>
    MultipleSelect,

    TrueFalse,

    /// <summary>A word or short phrase. Marked automatically when accepted answers are given; otherwise by a person.</summary>
    ShortAnswer,

    /// <summary>A written answer, always marked by a person against the grading guide.</summary>
    LongAnswer,

    /// <summary>Match each prompt to its answer.</summary>
    Matching,

    /// <summary>Put the items in the right order.</summary>
    Ordering,
}

public enum Difficulty
{
    Easy,
    Medium,
    Hard,
}

public enum QuestionStatus
{
    Active,

    /// <summary>Withdrawn from new assessments; kept, so past attempts still show it.</summary>
    Archived,
}

/// <summary>An option of a multiple-choice or multiple-select question.</summary>
public sealed record QuestionOption(string Id, string Text, bool Correct);

/// <summary>A matching pair: the prompt shown, and the answer that goes with it.</summary>
public sealed record MatchPair(string Id, string Prompt, string Answer);

/// <summary>An item of an ordering question; items are stored in their correct order.</summary>
public sealed record OrderItem(string Id, string Text);

/// <summary>
/// What a question asks and how it is marked. Only the parts its type uses are filled in; option, pair and item
/// IDs are given by the server (o1, o2… / p1… / i1…) so answers can refer to them.
/// </summary>
public sealed record AnswerKey(
    IReadOnlyList<QuestionOption> Options,
    bool? TrueAnswer,
    IReadOnlyList<string> AcceptedAnswers,
    IReadOnlyList<MatchPair> Pairs,
    IReadOnlyList<OrderItem> Order)
{
    public static readonly AnswerKey Empty = new([], null, [], [], []);
}

/// <summary>A learner's answer to one question. Only the part its type uses is filled in.</summary>
/// <param name="Matches">For matching: each pair's ID → the ID of the pair whose answer the learner chose.</param>
public sealed record QuestionResponse(
    IReadOnlyList<string>? SelectedOptions = null,
    bool? TrueFalse = null,
    string? Text = null,
    IReadOnlyDictionary<string, string>? Matches = null,
    IReadOnlyList<string>? Order = null);

/// <summary>The automatic mark for a response: a score, or that a person must grade it.</summary>
public sealed record AutoMark(decimal? Score, bool NeedsGrading)
{
    public static AutoMark ByPerson { get; } = new(null, true);
}

/// <summary>
/// One version of a question's content. Once an assessment uses a version it is locked: editing the question
/// then makes a new version, so attempts are always marked against what the learner saw.
/// </summary>
public sealed class QuestionVersion : Entity
{
    private QuestionVersion()
    {
    }

    public Guid QuestionId { get; private set; }

    public int Number { get; private set; }

    public QuestionType Type { get; private set; }

    public string Stem { get; private set; } = string.Empty;

    public int Marks { get; private set; }

    public Difficulty Difficulty { get; private set; }

    /// <summary>The worked answer or marking scheme learners may see after submitting (D-034).</summary>
    public string? Explanation { get; private set; }

    /// <summary>For whoever grades by hand: what a good answer contains and how marks are given. Never shown to learners.</summary>
    public string? GradingGuide { get; private set; }

    public AnswerKey Key { get; private set; } = AnswerKey.Empty;

    /// <summary>An assessment uses this version, so it can no longer change.</summary>
    public bool IsLocked { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public Guid CreatedBy { get; private set; }

    internal static QuestionVersion Create(Guid questionId, int number, QuestionDraft draft, Guid by, DateTimeOffset at)
    {
        var version = new QuestionVersion { QuestionId = questionId, Number = number, CreatedBy = by, CreatedAt = at };
        version.Apply(draft);
        return version;
    }

    internal void Apply(QuestionDraft draft)
    {
        Type = draft.Type;
        Stem = draft.Stem;
        Marks = draft.Marks;
        Difficulty = draft.Difficulty;
        Explanation = draft.Explanation;
        GradingGuide = draft.GradingGuide;
        Key = draft.Key;
    }

    internal void Lock() => IsLocked = true;

    /// <summary>
    /// Marks a response automatically where the type allows. Multiple choice, true/false and short answer score
    /// all or nothing; multiple select loses a correct option's share for each wrong one picked; matching and
    /// ordering score the share of pairs or positions right. Long answers, and short answers without accepted
    /// answers, go to a person.
    /// </summary>
    public AutoMark Mark(QuestionResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        decimal Share(decimal right, decimal of) => of == 0 ? 0 : Math.Round(Marks * Math.Clamp(right / of, 0, 1), 2);
        switch (Type)
        {
            case QuestionType.MultipleChoice:
                var correct = Key.Options.Single(o => o.Correct).Id;
                return new AutoMark(response.SelectedOptions is [var only] && only == correct ? Marks : 0, false);
            case QuestionType.MultipleSelect:
                var chosen = (response.SelectedOptions ?? []).ToHashSet(StringComparer.Ordinal);
                var rightIds = Key.Options.Where(o => o.Correct).Select(o => o.Id).ToHashSet(StringComparer.Ordinal);
                var hits = chosen.Count(rightIds.Contains);
                var misses = chosen.Count(c => !rightIds.Contains(c));
                return new AutoMark(Share(hits - misses, rightIds.Count), false);
            case QuestionType.TrueFalse:
                return new AutoMark(response.TrueFalse == Key.TrueAnswer ? Marks : 0, false);
            case QuestionType.ShortAnswer when Key.AcceptedAnswers.Count > 0:
                var given = QuestionRules.Normalize(response.Text);
                return new AutoMark(Key.AcceptedAnswers.Any(a => QuestionRules.Normalize(a) == given) && given.Length > 0 ? Marks : 0, false);
            case QuestionType.Matching:
                var matches = response.Matches ?? new Dictionary<string, string>();
                return new AutoMark(Share(Key.Pairs.Count(p => matches.TryGetValue(p.Id, out var picked) && picked == p.Id), Key.Pairs.Count), false);
            case QuestionType.Ordering:
                var order = response.Order ?? [];
                return new AutoMark(Share(Key.Order.Where((item, i) => i < order.Count && order[i] == item.Id).Count(), Key.Order.Count), false);
            default:
                return AutoMark.ByPerson;
        }
    }
}

/// <summary>A question's content as an author submits it, checked by <see cref="QuestionRules.Draft"/>.</summary>
public sealed record QuestionDraft(QuestionType Type, string Stem, int Marks, Difficulty Difficulty, string? Explanation, string? GradingGuide, AnswerKey Key);

/// <summary>The content an author sends, before checking: options, pairs and items as plain text.</summary>
public sealed record QuestionInput(
    QuestionType Type,
    string? Stem,
    int Marks,
    Difficulty Difficulty,
    string? Explanation,
    string? GradingGuide,
    IReadOnlyList<(string Text, bool Correct)>? Options = null,
    bool? TrueAnswer = null,
    IReadOnlyList<string>? AcceptedAnswers = null,
    IReadOnlyList<(string Prompt, string Answer)>? Pairs = null,
    IReadOnlyList<string>? Order = null);

public static partial class QuestionRules
{
    public const int MaxStemLength = 4000;
    public const int MaxTextLength = 4000;
    public const int MaxOptionLength = 500;
    public const int MaxMarks = 100;

    /// <summary>Compares short answers: case, outer spaces and repeated spaces don't matter.</summary>
    public static string Normalize(string? text) => Spaces().Replace((text ?? string.Empty).Trim().ToLowerInvariant(), " ");

    /// <summary>Checks an author's input and gives the server's IDs to options, pairs and items.</summary>
    public static Result<QuestionDraft> Draft(QuestionInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var errors = new Dictionary<string, string[]>();
        void Fail(string field, string message) => errors[field] = [message];

        var stem = input.Stem?.Trim() ?? string.Empty;
        if (!Enum.IsDefined(input.Type))
        {
            Fail("type", "Choose what kind of question this is.");
        }

        if (stem.Length is 0 or > MaxStemLength)
        {
            Fail("stem", $"Write the question, in up to {MaxStemLength} characters.");
        }

        if (input.Marks is < 1 or > MaxMarks)
        {
            Fail("marks", $"Give from 1 to {MaxMarks} marks.");
        }

        if (!Enum.IsDefined(input.Difficulty))
        {
            Fail("difficulty", "Choose easy, medium or hard.");
        }

        var explanation = Optional(input.Explanation);
        var guide = Optional(input.GradingGuide);
        if (explanation is { Length: > MaxTextLength })
        {
            Fail("explanation", $"Keep the explanation to {MaxTextLength} characters.");
        }

        if (guide is { Length: > MaxTextLength })
        {
            Fail("gradingGuide", $"Keep the grading guide to {MaxTextLength} characters.");
        }

        var key = AnswerKey.Empty;
        switch (input.Type)
        {
            case QuestionType.MultipleChoice or QuestionType.MultipleSelect:
                var options = (input.Options ?? []).Select((o, i) => new QuestionOption($"o{i + 1}", o.Text?.Trim() ?? string.Empty, o.Correct)).ToList();
                var single = input.Type == QuestionType.MultipleChoice;
                var max = single ? 8 : 10;
                if (options.Count < 2 || options.Count > max || options.Any(o => o.Text.Length is 0 or > MaxOptionLength) || HasDuplicates(options.Select(o => o.Text)))
                {
                    Fail("options", $"Give from 2 to {max} different options, each up to {MaxOptionLength} characters.");
                }
                else if (single && options.Count(o => o.Correct) != 1)
                {
                    Fail("options", "Mark exactly one option as correct.");
                }
                else if (!single && !options.Any(o => o.Correct))
                {
                    Fail("options", "Mark at least one option as correct.");
                }

                key = key with { Options = options };
                break;
            case QuestionType.TrueFalse:
                if (input.TrueAnswer is null)
                {
                    Fail("trueAnswer", "Say whether the statement is true or false.");
                }

                key = key with { TrueAnswer = input.TrueAnswer };
                break;
            case QuestionType.ShortAnswer:
                var accepted = (input.AcceptedAnswers ?? []).Select(a => a?.Trim() ?? string.Empty).Where(a => a.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (accepted.Count > 10 || accepted.Any(a => a.Length > MaxOptionLength))
                {
                    Fail("acceptedAnswers", $"Give up to 10 accepted answers, each up to {MaxOptionLength} characters.");
                }
                else if (accepted.Count == 0 && guide is null)
                {
                    Fail("gradingGuide", "Give accepted answers to mark it automatically, or a grading guide for whoever grades it.");
                }

                key = key with { AcceptedAnswers = accepted };
                break;
            case QuestionType.LongAnswer:
                if (guide is null)
                {
                    Fail("gradingGuide", "Write the grading guide: what a good answer contains and how marks are given.");
                }

                break;
            case QuestionType.Matching:
                var pairs = (input.Pairs ?? []).Select((p, i) => new MatchPair($"p{i + 1}", p.Prompt?.Trim() ?? string.Empty, p.Answer?.Trim() ?? string.Empty)).ToList();
                if (pairs.Count is < 2 or > 10 || pairs.Any(p => p.Prompt.Length is 0 or > MaxOptionLength || p.Answer.Length is 0 or > MaxOptionLength)
                    || HasDuplicates(pairs.Select(p => p.Prompt)) || HasDuplicates(pairs.Select(p => p.Answer)))
                {
                    Fail("pairs", $"Give from 2 to 10 pairs, with different prompts and different answers, each up to {MaxOptionLength} characters.");
                }

                key = key with { Pairs = pairs };
                break;
            case QuestionType.Ordering:
                var items = (input.Order ?? []).Select((t, i) => new OrderItem($"i{i + 1}", t?.Trim() ?? string.Empty)).ToList();
                if (items.Count is < 2 or > 10 || items.Any(i => i.Text.Length is 0 or > MaxOptionLength) || HasDuplicates(items.Select(i => i.Text)))
                {
                    Fail("order", $"Give from 2 to 10 different items in their correct order, each up to {MaxOptionLength} characters.");
                }

                key = key with { Order = items };
                break;
        }

        return errors.Count > 0
            ? Result.Failure<QuestionDraft>(new ValidationError(errors))
            : new QuestionDraft(input.Type, stem, input.Marks, input.Difficulty, explanation, guide, key);
    }

    private static string? Optional(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private static bool HasDuplicates(IEnumerable<string> texts)
    {
        var list = texts.Select(Normalize).ToList();
        return list.Distinct(StringComparer.Ordinal).Count() != list.Count;
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}

/// <summary>
/// A question in the bank: its versions, who wrote it, and where it sits in the curriculum. Classification is
/// kept on the question, not per version: it says where the question belongs, not how it is marked.
/// </summary>
public sealed class Question : AggregateRoot
{
    public const int MaxGrades = 6;
    public const int MaxSubjects = 10;
    public const int MaxTopics = 30;
    public const int MaxObjectives = 50;
    public const int MaxTags = 20;
    public const int MaxTagLength = 40;

    private readonly List<QuestionVersion> _versions = [];
    private readonly List<int> _grades = [];
    private readonly List<string> _subjectCodes = [];
    private readonly List<Guid> _topicIds = [];
    private readonly List<Guid> _objectiveIds = [];
    private readonly List<string> _tags = [];

    private Question()
    {
    }

    /// <summary>A sequential number from the database, shown as <see cref="Reference"/>.</summary>
    public int Number { get; private set; }

    public string Reference => Number > 0 ? $"Q{Number:D6}" : string.Empty;

    public Guid AuthorUserId { get; private set; }

    public QuestionStatus Status { get; private set; }

    public IReadOnlyList<QuestionVersion> Versions => _versions.AsReadOnly();

    public QuestionVersion Current => _versions.MaxBy(v => v.Number)!;

    public IReadOnlyList<int> Grades => _grades.AsReadOnly();

    public IReadOnlyList<string> SubjectCodes => _subjectCodes.AsReadOnly();

    public IReadOnlyList<Guid> TopicIds => _topicIds.AsReadOnly();

    public IReadOnlyList<Guid> ObjectiveIds => _objectiveIds.AsReadOnly();

    public IReadOnlyList<string> Tags => _tags.AsReadOnly();

    public static Question Create(Guid authorUserId, QuestionDraft draft, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(draft);
        if (authorUserId == Guid.Empty)
        {
            throw new ArgumentException("A question has an author.", nameof(authorUserId));
        }

        var question = new Question { AuthorUserId = authorUserId, Status = QuestionStatus.Active };
        question._versions.Add(QuestionVersion.Create(question.Id, 1, draft, authorUserId, at));
        return question;
    }

    /// <summary>Changes the content: in place while no assessment uses the current version, otherwise as a new version.</summary>
    public Result Edit(QuestionDraft draft, Guid by, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(draft);
        if (Status == QuestionStatus.Archived)
        {
            return Result.Failure(QuestionErrors.Archived);
        }

        if (Current.IsLocked)
        {
            _versions.Add(QuestionVersion.Create(Id, Current.Number + 1, draft, by, at));
        }
        else
        {
            Current.Apply(draft);
        }

        return Result.Success();
    }

    /// <summary>Freezes the current version because an assessment uses it (P6.4). Returns its number.</summary>
    public int LockCurrent()
    {
        Current.Lock();
        return Current.Number;
    }

    /// <summary>Replaces the classification and tags; the caller checks them against the curriculum.</summary>
    public Result Classify(IEnumerable<int> grades, IEnumerable<string> subjectCodes, IEnumerable<Guid> topicIds, IEnumerable<Guid> objectiveIds, IEnumerable<string> tags)
    {
        if (Status == QuestionStatus.Archived)
        {
            return Result.Failure(QuestionErrors.Archived);
        }

        var g = grades.Distinct().Order().ToList();
        var s = subjectCodes.Distinct(StringComparer.Ordinal).ToList();
        var t = topicIds.Distinct().ToList();
        var o = objectiveIds.Distinct().ToList();
        var tagList = tags.Select(QuestionRules.Normalize).Where(x => x.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        if (g.Count > MaxGrades || s.Count > MaxSubjects || t.Count > MaxTopics || o.Count > MaxObjectives || tagList.Count > MaxTags
            || tagList.Any(x => x.Length > MaxTagLength))
        {
            return Result.Failure(new ValidationError(new Dictionary<string, string[]>
            {
                ["classification"] = [$"Choose up to {MaxGrades} grades, {MaxSubjects} subjects, {MaxTopics} sub-strands, {MaxObjectives} learning outcomes and {MaxTags} tags."],
            }));
        }

        Replace(_grades, g);
        Replace(_subjectCodes, s);
        Replace(_topicIds, t);
        Replace(_objectiveIds, o);
        Replace(_tags, tagList);
        return Result.Success();
    }

    public Result Archive()
    {
        if (Status == QuestionStatus.Archived)
        {
            return Result.Failure(QuestionErrors.Archived);
        }

        Status = QuestionStatus.Archived;
        return Result.Success();
    }

    private static void Replace<T>(List<T> list, IEnumerable<T> items)
    {
        list.Clear();
        list.AddRange(items);
    }
}

public static class QuestionErrors
{
    public static readonly Error Archived = Error.Conflict("assessment.question_archived", "This question is archived and can't be changed.");
}
