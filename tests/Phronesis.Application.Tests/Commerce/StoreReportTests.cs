using Phronesis.Application.Commerce;

namespace Phronesis.Application.Tests.Commerce;

public sealed class StoreReportTests
{
    [Fact]
    public void A_bundle_price_is_shared_to_the_cent_and_adds_back_up()
    {
        StoreSales.Split(400m, 3).ShouldBe([133.33m, 133.33m, 133.34m]);
        StoreSales.Split(400m, 3).Sum().ShouldBe(400m);
        StoreSales.Split(150m, 1).ShouldBe([150m]);
    }

    [Fact]
    public void Periods_start_on_the_day_the_monday_or_the_first_of_the_month()
    {
        var thursday = new DateOnly(2026, 12, 10);
        GetStoreReportHandler.Start(thursday, StoreReportGrouping.Day).ShouldBe(thursday);
        GetStoreReportHandler.Start(thursday, StoreReportGrouping.Week).ShouldBe(new DateOnly(2026, 12, 7));
        GetStoreReportHandler.Start(new DateOnly(2026, 12, 13), StoreReportGrouping.Week).ShouldBe(new DateOnly(2026, 12, 7), "Sunday ends the week");
        GetStoreReportHandler.Start(thursday, StoreReportGrouping.Month).ShouldBe(new DateOnly(2026, 12, 1));
    }

    [Fact]
    public void Conversion_is_copies_per_hundred_previews_and_absent_without_previews()
    {
        GetStoreReportHandler.Conversion(1, 3).ShouldBe(33.3m);
        GetStoreReportHandler.Conversion(3, 0).ShouldBeNull();
    }

    [Fact]
    public void Turnaround_is_the_median()
    {
        GetStoreReportHandler.Median([]).ShouldBeNull();
        GetStoreReportHandler.Median([5, 1, 30]).ShouldBe(5);
        GetStoreReportHandler.Median([2, 4, 6, 100]).ShouldBe(5);
    }

    [Fact]
    public void Periods_longer_than_a_year_or_backwards_are_refused()
    {
        StoreSales.Check(new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31)).ShouldBeNull();
        StoreSales.Check(new DateOnly(2026, 1, 2), new DateOnly(2026, 1, 1)).ShouldNotBeNull();
        StoreSales.Check(new DateOnly(2025, 1, 1), new DateOnly(2026, 6, 1)).ShouldNotBeNull();
    }
}
