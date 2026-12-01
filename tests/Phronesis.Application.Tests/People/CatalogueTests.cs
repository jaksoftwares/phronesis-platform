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
    public void Kenyan_dates_roll_over_at_midnight_east_africa_time()
    {
        KenyaTime.Today(new DateTimeOffset(2026, 11, 30, 20, 59, 0, TimeSpan.Zero)).ShouldBe(new DateOnly(2026, 11, 30));
        KenyaTime.Today(new DateTimeOffset(2026, 11, 30, 21, 0, 0, TimeSpan.Zero)).ShouldBe(new DateOnly(2026, 12, 1));
    }
}
