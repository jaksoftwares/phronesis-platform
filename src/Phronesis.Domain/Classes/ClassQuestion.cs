using Phronesis.Domain.Common;

namespace Phronesis.Domain.Classes;

/// <summary>Who someone is in a class's Q&amp;A.</summary>
public enum ClassQaRole
{
    /// <summary>A learner with a place in the class.</summary>
    Learner = 1,

    /// <summary>A guardian who booked a place for a linked learner.</summary>
    Guardian,

    /// <summary>The class's teacher, who answers.</summary>
    Teacher,

    /// <summary>Staff who look after classes and safeguarding: see everything and can hide posts.</summary>
    Staff,
}

/// <summary>
/// A question asked in a class (O-08): learners and guardians in the class ask, and the teacher answers where
/// everyone in the class (and staff) can see. There are no private learner–teacher messages. Staff can hide a
/// question or answer that shouldn't be there; hidden posts stay on record for staff.
/// </summary>
public sealed class ClassQuestion : AggregateRoot
{
    public const int MaxBodyLength = 2000;
    public const int MaxHideReasonLength = 500;

    /// <summary>Unanswered questions one person may have open in a class at once.</summary>
    public const int MaxOpenPerPerson = 5;

    private readonly List<ClassAnswer> _answers = [];

    private ClassQuestion()
    {
    }

    public Guid OfferingId { get; private set; }

    public Guid AskedByUserId { get; private set; }

    public ClassQaRole AskedAs { get; private set; }

    public string Body { get; private set; } = string.Empty;

    public DateTimeOffset AskedAt { get; private set; }

    /// <summary>When the first answer came; null while unanswered.</summary>
    public DateTimeOffset? AnsweredAt { get; private set; }

    public DateTimeOffset? HiddenAt { get; private set; }

    public Guid? HiddenByUserId { get; private set; }

    public string? HiddenReason { get; private set; }

    public bool IsHidden => HiddenAt is not null;

    public IReadOnlyList<ClassAnswer> Answers => _answers.AsReadOnly();

    public static Result<ClassQuestion> Ask(Guid offeringId, Guid askedBy, ClassQaRole askedAs, string? text, DateTimeOffset now)
    {
        if (askedAs is not (ClassQaRole.Learner or ClassQaRole.Guardian))
        {
            return Result.Failure<ClassQuestion>(ClassQaErrors.OnlyMembersAsk);
        }

        var body = Text(text, "body", "Write your question.");
        if (body.IsFailure)
        {
            return Result.Failure<ClassQuestion>(body.Error);
        }

        var question = new ClassQuestion { OfferingId = offeringId, AskedByUserId = askedBy, AskedAs = askedAs, Body = body.Value, AskedAt = now };
        question.Raise(new ClassQuestionAsked(question.Id, offeringId, askedBy, now));
        return question;
    }

    /// <summary>The teacher (or staff) answers. A hidden question can't be answered until staff show it again.</summary>
    public Result Answer(Guid by, ClassQaRole role, string? text, DateTimeOffset now)
    {
        if (role is not (ClassQaRole.Teacher or ClassQaRole.Staff))
        {
            return Result.Failure(ClassQaErrors.OnlyTeacherAnswers);
        }

        if (IsHidden)
        {
            return Result.Failure(ClassQaErrors.Hidden);
        }

        var body = Text(text, "body", "Write your answer.");
        if (body.IsFailure)
        {
            return Result.Failure(body.Error);
        }

        var answer = ClassAnswer.Create(Id, by, role == ClassQaRole.Staff, body.Value, now);
        _answers.Add(answer);
        AnsweredAt ??= now;
        Raise(new ClassQuestionAnswered(Id, OfferingId, answer.Id, by, now));
        return Result.Success();
    }

    /// <summary>Staff hide the question (and with it its answers) from the class.</summary>
    public Result Hide(Guid by, string? reason, DateTimeOffset now)
    {
        if (IsHidden)
        {
            return Result.Failure(ClassQaErrors.AlreadyHidden);
        }

        var why = Text(reason, "reason", "Say why it is hidden.", MaxHideReasonLength);
        if (why.IsFailure)
        {
            return Result.Failure(why.Error);
        }

        (HiddenAt, HiddenByUserId, HiddenReason) = (now, by, why.Value);
        return Result.Success();
    }

    public Result Show()
    {
        if (!IsHidden)
        {
            return Result.Failure(ClassQaErrors.NotHidden);
        }

        (HiddenAt, HiddenByUserId, HiddenReason) = (null, null, null);
        return Result.Success();
    }

    public Result HideAnswer(Guid answerId, Guid by, string? reason, DateTimeOffset now)
    {
        var answer = _answers.FirstOrDefault(a => a.Id == answerId);
        if (answer is null)
        {
            return Result.Failure(ClassQaErrors.NoSuchAnswer);
        }

        var why = Text(reason, "reason", "Say why it is hidden.", MaxHideReasonLength);
        return why.IsFailure ? Result.Failure(why.Error) : answer.Hide(by, why.Value, now);
    }

    public Result ShowAnswer(Guid answerId)
    {
        var answer = _answers.FirstOrDefault(a => a.Id == answerId);
        return answer is null ? Result.Failure(ClassQaErrors.NoSuchAnswer) : answer.Show();
    }

    private static Result<string> Text(string? text, string field, string empty, int max = MaxBodyLength)
    {
        var value = text?.Trim();
        string? problem = string.IsNullOrEmpty(value) ? empty : value.Length > max ? $"Keep it to {max} characters." : null;
        return problem is null
            ? value!
            : Result.Failure<string>(new ValidationError(new Dictionary<string, string[]> { [field] = [problem] }));
    }
}

/// <summary>An answer to a class question, from the teacher or staff.</summary>
public sealed class ClassAnswer : Entity
{
    private ClassAnswer()
    {
    }

    public Guid QuestionId { get; private set; }

    public Guid AuthorUserId { get; private set; }

    public bool ByStaff { get; private set; }

    public string Body { get; private set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset? HiddenAt { get; private set; }

    public Guid? HiddenByUserId { get; private set; }

    public string? HiddenReason { get; private set; }

    public bool IsHidden => HiddenAt is not null;

    internal static ClassAnswer Create(Guid questionId, Guid by, bool byStaff, string body, DateTimeOffset at) =>
        new() { QuestionId = questionId, AuthorUserId = by, ByStaff = byStaff, Body = body, CreatedAt = at };

    internal Result Hide(Guid by, string reason, DateTimeOffset at)
    {
        if (IsHidden)
        {
            return Result.Failure(ClassQaErrors.AlreadyHidden);
        }

        (HiddenAt, HiddenByUserId, HiddenReason) = (at, by, reason);
        return Result.Success();
    }

    internal Result Show()
    {
        if (!IsHidden)
        {
            return Result.Failure(ClassQaErrors.NotHidden);
        }

        (HiddenAt, HiddenByUserId, HiddenReason) = (null, null, null);
        return Result.Success();
    }
}

public static class ClassQaErrors
{
    public static readonly Error NotFound = Error.NotFound("classes.question_not_found", "There is no such question in a class you belong to.");

    public static readonly Error OnlyMembersAsk = Error.Forbidden(
        "classes.not_in_class", "Questions are for learners in this class and the guardians who booked for them.");

    public static readonly Error OnlyTeacherAnswers = Error.Forbidden("classes.not_class_teacher", "Only the class's teacher answers its questions.");

    public static readonly Error Hidden = Error.Conflict("classes.question_hidden", "This question has been hidden by staff.");

    public static readonly Error AlreadyHidden = Error.Conflict("classes.already_hidden", "It is already hidden.");

    public static readonly Error NotHidden = Error.Conflict("classes.not_hidden", "It isn't hidden.");

    public static readonly Error NoSuchAnswer = Error.NotFound("classes.answer_not_found", "There is no such answer to this question.");

    public static readonly Error TooManyOpen = Error.Conflict(
        "classes.too_many_questions", $"You have {ClassQuestion.MaxOpenPerPerson} questions waiting for an answer in this class. Wait for the teacher to answer before asking more.");
}

/// <summary>A learner or guardian asked in a class; the teacher is told.</summary>
public sealed record ClassQuestionAsked(Guid QuestionId, Guid OfferingId, Guid AskedByUserId, DateTimeOffset At) : DomainEvent(At);

/// <summary>The teacher (or staff) answered; whoever asked is told.</summary>
public sealed record ClassQuestionAnswered(Guid QuestionId, Guid OfferingId, Guid AnswerId, Guid AnsweredByUserId, DateTimeOffset At) : DomainEvent(At);
