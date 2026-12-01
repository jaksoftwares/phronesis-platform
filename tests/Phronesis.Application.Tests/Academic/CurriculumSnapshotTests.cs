using Phronesis.Application.Academic;

namespace Phronesis.Application.Tests.Academic;

public sealed class CurriculumSnapshotTests
{
    private static CurriculumSnapshot Snapshot(bool archiveSenior = false, bool archiveGrade8 = false, bool archiveChemistry = false) => new(
        [new("junior_school", "Junior School", 1, false), new("senior_school", "Senior School", 2, archiveSenior)],
        [
            new(7, "Grade 7", "junior_school", 7, false, ["english", "mathematics"]),
            new(8, "Grade 8", "junior_school", 8, archiveGrade8, ["english"]),
            new(10, "Grade 10", "senior_school", 10, false, ["english", "chemistry"]),
        ],
        [
            new("mathematics", "Mathematics", 2, false, new HashSet<int> { 7 }),
            new("english", "English", 1, false, new HashSet<int> { 7, 8, 10 }),
            new("chemistry", "Chemistry", 3, archiveChemistry, new HashSet<int> { 10 }),
        ]);

    [Fact]
    public void Offers_only_what_the_grade_offers_in_display_order()
    {
        var s = Snapshot();
        s.SubjectsFor(7).Select(x => x.Code).ShouldBe(["english", "mathematics"]);
        s.IsOffered(7, "chemistry").ShouldBeFalse();
        s.IsOffered(10, "chemistry").ShouldBeTrue();
        s.IsOffered(9, "english").ShouldBeFalse("no such grade");
    }

    [Fact]
    public void Archived_items_stay_findable_but_are_not_offered()
    {
        Snapshot(archiveChemistry: true).IsOffered(10, "chemistry").ShouldBeFalse();
        Snapshot(archiveChemistry: true).FindSubject("chemistry")!.Name.ShouldBe("Chemistry", "old records still name it");

        var grade8 = Snapshot(archiveGrade8: true);
        grade8.IsOpenGrade(8).ShouldBeFalse();
        grade8.SubjectsFor(8).ShouldBeEmpty();

        var senior = Snapshot(archiveSenior: true);
        senior.IsOpenGrade(10).ShouldBeFalse("its school level is archived");
        senior.IsOffered(10, "english").ShouldBeFalse();
    }
}
