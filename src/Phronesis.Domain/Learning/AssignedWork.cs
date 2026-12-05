using Phronesis.Domain.Common;

namespace Phronesis.Domain.Learning;

/// <summary>
/// A published resource a teacher sets for some of the learners assigned to them in one subject (P6.1, D-033):
/// notes to read, a video to watch, an exercise or test to take. It may have a due date and a short note. Whether
/// each learner has done it comes from their own activity, not from this record. Withdrawn work is kept.
/// </summary>
public sealed class AssignedWork : AggregateRoot
{
    public const int MaxNoteLength = 500;
    public const int MaxLearners = 100;

    private List<Guid> _learnerIds = [];

    private AssignedWork()
    {
    }

    public Guid TeacherUserId { get; private set; }

    public Guid ResourceId { get; private set; }

    public string SubjectCode { get; private set; } = string.Empty;

    /// <summary>Learner profile IDs.</summary>
    public IReadOnlyList<Guid> LearnerIds => _learnerIds.AsReadOnly();

    public string? Note { get; private set; }

    public DateTimeOffset? DueAt { get; private set; }

    public DateTimeOffset SetAt { get; private set; }

    public DateTimeOffset? WithdrawnAt { get; private set; }

    public bool IsWithdrawn => WithdrawnAt is not null;

    public static Result<AssignedWork> Set(
        Guid teacherUserId, Guid resourceId, string subjectCode, IReadOnlyCollection<Guid> learnerIds, string? note, DateTimeOffset? dueAt, DateTimeOffset at)
    {
        var errors = new Dictionary<string, string[]>();
        var learners = (learnerIds ?? []).Where(id => id != Guid.Empty).Distinct().ToList();
        if (learners.Count == 0)
        {
            errors["learnerIds"] = ["Choose at least one learner."];
        }
        else if (learners.Count > MaxLearners)
        {
            errors["learnerIds"] = [$"Set work for up to {MaxLearners} learners at a time."];
        }

        var text = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        if (text is { Length: > MaxNoteLength })
        {
            errors["note"] = [$"Keep the note to {MaxNoteLength} characters."];
        }

        if (dueAt is { } due && due <= at)
        {
            errors["dueAt"] = ["The due date must be in the future."];
        }

        if (string.IsNullOrWhiteSpace(subjectCode))
        {
            errors["subjectCode"] = ["Choose the subject."];
        }

        if (errors.Count > 0)
        {
            return Result.Failure<AssignedWork>(new ValidationError(errors));
        }

        return new AssignedWork
        {
            TeacherUserId = teacherUserId,
            ResourceId = resourceId,
            SubjectCode = subjectCode.Trim(),
            _learnerIds = learners,
            Note = text,
            DueAt = dueAt,
            SetAt = at,
        };
    }

    public Result Withdraw(DateTimeOffset at)
    {
        if (IsWithdrawn)
        {
            return Result.Failure(Error.Conflict("learning.work_withdrawn", "This work has already been withdrawn."));
        }

        WithdrawnAt = at;
        return Result.Success();
    }
}
