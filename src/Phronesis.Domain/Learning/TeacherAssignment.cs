using Phronesis.Domain.Common;

namespace Phronesis.Domain.Learning;

/// <summary>
/// A teacher assigned to a learner for one subject (D-033): the teacher may then follow that learner's progress in
/// that subject. Staff make and end assignments; ended ones are kept for the record. From Phase 8, teaching the
/// learner's class in the subject also counts.
/// </summary>
public sealed class TeacherAssignment : AggregateRoot
{
    private TeacherAssignment()
    {
    }

    public Guid TeacherUserId { get; private set; }

    /// <summary>The learner's profile ID.</summary>
    public Guid LearnerId { get; private set; }

    public string SubjectCode { get; private set; } = string.Empty;

    public Guid AssignedBy { get; private set; }

    public DateTimeOffset AssignedAt { get; private set; }

    public Guid? EndedBy { get; private set; }

    public DateTimeOffset? EndedAt { get; private set; }

    public bool IsActive => EndedAt is null;

    public static TeacherAssignment Assign(Guid teacherUserId, Guid learnerId, string subjectCode, Guid by, DateTimeOffset at)
    {
        if (teacherUserId == Guid.Empty || learnerId == Guid.Empty || string.IsNullOrWhiteSpace(subjectCode))
        {
            throw new ArgumentException("An assignment needs a teacher, a learner and a subject.");
        }

        return new TeacherAssignment { TeacherUserId = teacherUserId, LearnerId = learnerId, SubjectCode = subjectCode.Trim(), AssignedBy = by, AssignedAt = at };
    }

    public Result End(Guid by, DateTimeOffset at)
    {
        if (!IsActive)
        {
            return Result.Failure(Error.Conflict("learning.assignment_ended", "This assignment has already ended."));
        }

        EndedBy = by;
        EndedAt = at;
        return Result.Success();
    }
}
