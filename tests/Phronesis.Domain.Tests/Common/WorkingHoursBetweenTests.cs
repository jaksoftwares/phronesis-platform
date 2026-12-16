using System.Globalization;
using Phronesis.Domain.Common;

namespace Phronesis.Domain.Tests.Common;

public sealed class WorkingHoursBetweenTests
{
    private static DateTimeOffset At(string nairobi) => DateTimeOffset.Parse(nairobi + "+03:00", CultureInfo.InvariantCulture);

    [Theory]
    [InlineData("2026-12-16T09:00", "2026-12-16T11:30", 2.5)] // a Wednesday
    [InlineData("2026-12-16T16:00", "2026-12-17T09:00", 2)] // overnight
    [InlineData("2026-12-18T16:00", "2026-12-21T09:00", 2)] // over a weekend
    [InlineData("2026-12-19T10:00", "2026-12-20T10:00", 0)] // all weekend
    [InlineData("2026-12-16T18:00", "2026-12-17T07:00", 0)] // all night
    [InlineData("2026-12-16T11:00", "2026-12-16T09:00", 0)] // backwards
    [InlineData("2026-12-14T00:00", "2026-12-21T00:00", 45)] // a whole week
    public void Only_working_time_counts(string from, string to, double hours) => WorkingHours.Between(At(from), At(to)).TotalHours.ShouldBe(hours);

    [Fact]
    public void It_agrees_with_adding_working_time()
    {
        var from = At("2026-12-18T15:20");
        WorkingHours.Between(from, WorkingHours.Add(from, TimeSpan.FromHours(13))).ShouldBe(TimeSpan.FromHours(13));
    }
}
