using Phronesis.Application.People;

namespace Phronesis.Application.Tests.People;

public sealed class CatalogueTests
{
    [Fact]
    public void There_are_47_counties_with_codes_1_to_47_and_unique_names()
    {
        Counties.All.Select(c => c.Code).ShouldBe(Enumerable.Range(1, 47));
        Counties.All.Select(c => c.Name).Distinct().Count().ShouldBe(47);
        Counties.Find(47)!.Name.ShouldBe("Nairobi City");
        Counties.Find(48).ShouldBeNull();
    }

    [Fact]
    public void Every_grade_from_7_to_12_offers_subjects_and_subject_codes_are_unique()
    {
        CurriculumCatalogue.Grades.Select(g => g.Number).ShouldBe([7, 8, 9, 10, 11, 12]);
        CurriculumCatalogue.Grades.ShouldAllBe(g => CurriculumCatalogue.SubjectsFor(g.Number).Any());
        CurriculumCatalogue.Subjects.Select(s => s.Code).Distinct().Count().ShouldBe(CurriculumCatalogue.Subjects.Count);
        CurriculumCatalogue.Subjects.ShouldAllBe(s => s.Grades.All(g => g >= 7 && g <= 12));
    }

    [Fact]
    public void Kenyan_dates_roll_over_at_midnight_east_africa_time()
    {
        KenyaTime.Today(new DateTimeOffset(2026, 11, 30, 20, 59, 0, TimeSpan.Zero)).ShouldBe(new DateOnly(2026, 11, 30));
        KenyaTime.Today(new DateTimeOffset(2026, 11, 30, 21, 0, 0, TimeSpan.Zero)).ShouldBe(new DateOnly(2026, 12, 1));
    }
}
