using Phronesis.Domain.Classes;
using Phronesis.Domain.Common;

namespace Phronesis.Domain.Tests.Classes;

public sealed class TeacherAvailabilityTests
{
    // Monday 14 December 2026, 09:00 in Nairobi.
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 6, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Today = new(2026, 12, 14);

    private static TimeWindow W(int fromHour, int toHour, int fromMinute = 0, int toMinute = 0) =>
        new(new TimeOnly(fromHour, fromMinute), toHour == 24 ? TimeOnly.MinValue : new TimeOnly(toHour, toMinute));

    private static DateTimeOffset Eat(int day, int hour, int minute = 0) => new(2026, 12, day, hour, minute, 0, TimeSpan.FromHours(3));

    private static TeacherAvailability Weekdays()
    {
        var a = TeacherAvailability.Start(Guid.CreateVersion7());
        a.SetWeekly([new(DayOfWeek.Monday, W(16, 18)), new(DayOfWeek.Wednesday, W(16, 18)), new(DayOfWeek.Saturday, W(9, 12))], 12, 28).IsSuccess.ShouldBeTrue();
        return a;
    }

    private static string[] Errors(Result result, string key) => result.Error.ShouldBeOfType<ValidationError>().Errors[key];

    [Fact]
    public void Nairobi_time_is_three_hours_ahead_of_utc_all_year()
    {
        NairobiTime.At(new DateOnly(2026, 7, 1), new TimeOnly(16, 0)).ShouldBe(new DateTimeOffset(2026, 7, 1, 13, 0, 0, TimeSpan.Zero));
        NairobiTime.DateOf(new DateTimeOffset(2026, 12, 31, 22, 0, 0, TimeSpan.Zero)).ShouldBe(new DateOnly(2027, 1, 1));
    }

    [Fact]
    public void Weekly_times_run_forward_on_quarter_hours_and_never_overlap_on_a_day()
    {
        var a = TeacherAvailability.Start(Guid.CreateVersion7());

        Errors(a.SetWeekly([new(DayOfWeek.Monday, W(18, 16))], 12, 28), "weekly").ShouldHaveSingleItem();
        Errors(a.SetWeekly([new(DayOfWeek.Monday, W(16, 18, 10))], 12, 28), "weekly").ShouldHaveSingleItem();
        Errors(a.SetWeekly([new(DayOfWeek.Monday, W(16, 18)), new(DayOfWeek.Monday, W(17, 19))], 12, 28), "weekly")[0].ShouldContain("overlap");
        a.SetWeekly([new(DayOfWeek.Monday, W(16, 18)), new(DayOfWeek.Monday, W(18, 20)), new(DayOfWeek.Tuesday, W(17, 19))], 12, 28).IsSuccess.ShouldBeTrue();
        a.SetWeekly([new(DayOfWeek.Friday, W(20, 24))], 12, 28).IsSuccess.ShouldBeTrue("a window may run to midnight");
    }

    [Theory]
    [InlineData(0, 28, "minNoticeHours")]
    [InlineData(73, 28, "minNoticeHours")]
    [InlineData(12, 6, "horizonDays")]
    [InlineData(12, 91, "horizonDays")]
    public void Notice_and_horizon_are_bounded(int notice, int horizon, string key) =>
        Errors(TeacherAvailability.Start(Guid.CreateVersion7()).SetWeekly([], notice, horizon), key).ShouldHaveSingleItem();

    [Fact]
    public void Open_time_follows_the_weekly_pattern_in_nairobi_time()
    {
        var open = Weekdays().OpenBetween(Eat(14, 0), Eat(21, 0));

        open.Select(i => (i.StartsAt, i.EndsAt)).ShouldBe([
            (Eat(14, 16), Eat(14, 18)),
            (Eat(16, 16), Eat(16, 18)),
            (Eat(19, 9), Eat(19, 12)),
        ]);
        open[0].StartsAt.Offset.ShouldBe(TimeSpan.Zero, "instants are kept in UTC");
    }

    [Fact]
    public void A_date_override_replaces_the_weekly_pattern_or_closes_the_day()
    {
        var a = Weekdays();

        a.SetOverride(new DateOnly(2026, 12, 16), [W(10, 11), W(14, 15, 0, 30)], Today).IsSuccess.ShouldBeTrue();
        a.SetOverride(new DateOnly(2026, 12, 19), [], Today).IsSuccess.ShouldBeTrue();

        a.OpenBetween(Eat(15, 0), Eat(21, 0)).Select(i => (i.StartsAt, i.EndsAt)).ShouldBe([
            (Eat(16, 10), Eat(16, 11)),
            (Eat(16, 14), Eat(16, 15, 30)),
        ]);

        a.ClearOverride(new DateOnly(2026, 12, 19)).IsSuccess.ShouldBeTrue();
        a.WindowsOn(new DateOnly(2026, 12, 19)).ShouldBe([W(9, 12)]);
        a.ClearOverride(new DateOnly(2026, 12, 19)).Error!.Code.ShouldBe("classes.override_not_found");
    }

    [Fact]
    public void Overrides_are_for_today_or_later_without_overlaps()
    {
        var a = Weekdays();

        Errors(a.SetOverride(Today.AddDays(-1), [W(9, 10)], Today), "windows").ShouldHaveSingleItem();
        Errors(a.SetOverride(Today, [W(9, 11), W(10, 12)], Today), "windows")[0].ShouldContain("overlap");
        a.SetOverride(Today, [W(9, 11)], Today).IsSuccess.ShouldBeTrue();
        a.SetOverride(Today, [W(13, 14)], Today).IsSuccess.ShouldBeTrue();

        a.Overrides.ShouldHaveSingleItem().Windows.ShouldBe([W(13, 14)], "a date has one override; setting it again replaces it");
    }

    [Fact]
    public void Blocked_time_comes_out_of_open_time_and_blocks_never_overlap()
    {
        var a = Weekdays();

        var block = a.Block(Eat(14, 17), Eat(16, 17), "Marking", Now).Value;
        Errors(a.Block(Eat(16, 0), Eat(17, 0), null, Now), "endsAt")[0].ShouldContain("overlaps");
        Errors(a.Block(Eat(16, 0), Eat(15, 0), null, Now), "endsAt").ShouldHaveSingleItem();
        Errors(a.Block(Eat(1, 0), Eat(2, 0), null, Now), "endsAt").ShouldHaveSingleItem();

        a.OpenBetween(Eat(14, 0), Eat(17, 0)).Select(i => (i.StartsAt, i.EndsAt)).ShouldBe([
            (Eat(14, 16), Eat(14, 17)),
            (Eat(16, 17), Eat(16, 18)),
        ]);

        a.Unblock(block.Id).IsSuccess.ShouldBeTrue();
        a.IsOpen(Eat(14, 17), TimeSpan.FromHours(1)).ShouldBeTrue();
        a.Unblock(block.Id).Error!.Code.ShouldBe("classes.block_not_found");
    }

    [Fact]
    public void A_class_must_fall_wholly_in_one_open_stretch()
    {
        var a = Weekdays();

        a.IsOpen(Eat(14, 16), TimeSpan.FromHours(2)).ShouldBeTrue();
        a.IsOpen(Eat(14, 17), TimeSpan.FromMinutes(90)).ShouldBeFalse();
        a.IsOpen(Eat(15, 16), TimeSpan.FromMinutes(30)).ShouldBeFalse("Tuesday is closed");
    }

    [Fact]
    public void Adjacent_windows_join_so_a_class_can_span_them()
    {
        var a = TeacherAvailability.Start(Guid.CreateVersion7());
        a.SetWeekly([new(DayOfWeek.Monday, W(16, 17)), new(DayOfWeek.Monday, W(17, 18))], 12, 28);

        a.IsOpen(Eat(14, 16, 30), TimeSpan.FromHours(1)).ShouldBeTrue();
    }

    [Fact]
    public void Starts_are_on_quarter_hours_where_the_class_fits_and_busy_time_is_left_out()
    {
        var open = TeacherAvailability.Subtract(
            [new OpenInterval(Eat(14, 16, 5), Eat(14, 18))],
            [(Eat(14, 17), Eat(14, 17, 15))]);

        TeacherAvailability.Starts(open, TimeSpan.FromMinutes(30)).ShouldBe([
            Eat(14, 16, 15), Eat(14, 16, 30),
            Eat(14, 17, 15), Eat(14, 17, 30),
        ]);
    }

    [Fact]
    public void Learners_book_between_the_notice_and_the_horizon()
    {
        var (earliest, latest) = Weekdays().BookableRange(Now);

        (earliest, latest).ShouldBe((Now.AddHours(12), Now.AddDays(28)));
    }
}
