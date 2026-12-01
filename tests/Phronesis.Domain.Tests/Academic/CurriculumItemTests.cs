using Phronesis.Domain.Common;
using Phronesis.Domain.Academic;

namespace Phronesis.Domain.Tests.Academic;

public sealed class CurriculumItemTests
{
    [Theory]
    [InlineData("integrated_science", true)]
    [InlineData("grade_10_maths", true)]
    [InlineData("Integrated Science", false)]
    [InlineData("10_maths", false)]
    [InlineData("a", false)]
    [InlineData("", false)]
    public void Codes_are_stable_lower_case_identifiers(string code, bool valid) =>
        CurriculumRules.IsValidCode(code).ShouldBe(valid);

    [Fact]
    public void Items_are_renamed_reordered_and_archived_never_deleted()
    {
        var subject = Subject.Create(Guid.CreateVersion7(), "chemistry", " Chemistry ", 3).Value;
        subject.Name.ShouldBe("Chemistry");

        subject.Rename(" ").Error.ShouldBeOfType<ValidationError>();
        subject.Rename("Chemistry (Senior School)").IsSuccess.ShouldBeTrue();
        subject.MoveTo(1);
        subject.Archive();

        subject.Code.ShouldBe("chemistry", "the code never changes");
        subject.SortOrder.ShouldBe(1);
        subject.IsArchived.ShouldBeTrue();
        subject.Restore();
        subject.IsArchived.ShouldBeFalse();
    }

    [Fact]
    public void A_grade_number_is_kept_in_range()
    {
        Grade.Create(Guid.CreateVersion7(), Guid.CreateVersion7(), 0, "Grade 0", 0).Error.ShouldBeOfType<ValidationError>();
        Grade.Create(Guid.CreateVersion7(), Guid.CreateVersion7(), 7, "Grade 7", 7).Value.Number.ShouldBe(7);
    }

    [Theory]
    [InlineData("1.0", true)]
    [InlineData("12.3", true)]
    [InlineData("3.1.2", true)]
    [InlineData("1", false)]
    [InlineData("1.a", false)]
    public void Strands_and_sub_strands_use_the_design_numbering(string number, bool valid) =>
        Strand.Create(Guid.CreateVersion7(), number, "Numbers", 1).IsSuccess.ShouldBe(valid);

    [Fact]
    public void A_sub_strand_keeps_its_lessons_in_range_and_is_not_its_own_prerequisite()
    {
        SubStrand.Create(Guid.CreateVersion7(), "1.1", "Whole numbers", 500, 1).Error.ShouldBeOfType<ValidationError>();
        var sub = SubStrand.Create(Guid.CreateVersion7(), "1.1", "Whole numbers", 8, 1).Value;

        sub.SetPrerequisites([sub.Id]).Error.ShouldBeOfType<ValidationError>();
        var other = Guid.CreateVersion7();
        sub.SetPrerequisites([other, other]).IsSuccess.ShouldBeTrue();
        sub.Prerequisites.ShouldBe([other]);
        sub.DomainEvents.OfType<CurriculumChanged>().Count().ShouldBe(1, "one change event per item is enough");
    }

    [Fact]
    public void A_learning_outcome_needs_words()
    {
        LearningOutcome.Create(Guid.CreateVersion7(), " ", 1).Error.ShouldBeOfType<ValidationError>();
        LearningOutcome.Create(Guid.CreateVersion7(), " read and write numbers ", 1).Value.Text.ShouldBe("read and write numbers");
    }
}
