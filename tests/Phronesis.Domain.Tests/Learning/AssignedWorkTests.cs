using Phronesis.Domain.Common;
using Phronesis.Domain.Learning;

namespace Phronesis.Domain.Tests.Learning;

public sealed class AssignedWorkTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 9, 0, 0, TimeSpan.Zero);

    private static readonly Guid Teacher = Guid.CreateVersion7();

    private static readonly Guid Resource = Guid.CreateVersion7();

    [Fact]
    public void Work_is_set_for_distinct_learners_with_a_trimmed_note()
    {
        var learner = Guid.CreateVersion7();
        var work = AssignedWork.Set(Teacher, Resource, " mathematics ", [learner, learner, Guid.Empty], "  Read before Friday. ", Now.AddDays(3), Now).Value;

        work.LearnerIds.ShouldBe([learner]);
        (work.SubjectCode, work.Note, work.DueAt, work.SetAt).ShouldBe(("mathematics", "Read before Friday.", Now.AddDays(3), Now));
    }

    [Fact]
    public void Work_needs_learners_a_short_note_a_future_due_date_and_a_subject()
    {
        var error = AssignedWork.Set(Teacher, Resource, " ", [], new string('a', AssignedWork.MaxNoteLength + 1), Now, Now).Error.ShouldBeOfType<ValidationError>();
        error.Errors.Keys.ShouldBe(["learnerIds", "note", "dueAt", "subjectCode"], ignoreOrder: true);

        var many = Enumerable.Range(0, AssignedWork.MaxLearners + 1).Select(_ => Guid.CreateVersion7()).ToList();
        AssignedWork.Set(Teacher, Resource, "mathematics", many, null, null, Now).Error.ShouldBeOfType<ValidationError>()
            .Errors.Keys.ShouldBe(["learnerIds"]);
    }

    [Fact]
    public void Work_is_withdrawn_once()
    {
        var work = AssignedWork.Set(Teacher, Resource, "mathematics", [Guid.CreateVersion7()], null, null, Now).Value;

        work.Withdraw(Now).IsSuccess.ShouldBeTrue();
        work.IsWithdrawn.ShouldBeTrue();
        work.Withdraw(Now).Error!.Code.ShouldBe("learning.work_withdrawn");
    }
}
