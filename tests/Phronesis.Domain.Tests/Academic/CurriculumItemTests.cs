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
}
