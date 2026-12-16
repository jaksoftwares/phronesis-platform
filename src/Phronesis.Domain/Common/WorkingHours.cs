namespace Phronesis.Domain.Common;

/// <summary>
/// Phronesis working hours for service targets: Monday to Friday, 08:00 to 17:00 Nairobi time (nine hours a day).
/// Public holidays are not taken out.
/// </summary>
public static class WorkingHours
{
    /// <summary>One working day.</summary>
    public static readonly TimeSpan Day = TimeSpan.FromHours(9);

    private static readonly TimeSpan Eat = TimeSpan.FromHours(3);
    private static readonly TimeSpan DayStarts = TimeSpan.FromHours(8);
    private static readonly TimeSpan DayEnds = TimeSpan.FromHours(17);

    /// <summary>The moment <paramref name="duration"/> of working time after <paramref name="from"/>, in UTC.</summary>
    public static DateTimeOffset Add(DateTimeOffset from, TimeSpan duration)
    {
        var t = from.ToOffset(Eat);
        var remaining = duration;
        while (remaining > TimeSpan.Zero)
        {
            if (t.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday || t.TimeOfDay >= DayEnds)
            {
                t = new DateTimeOffset(t.Date.AddDays(1) + DayStarts, Eat);
                continue;
            }

            if (t.TimeOfDay < DayStarts)
            {
                t = new DateTimeOffset(t.Date + DayStarts, Eat);
            }

            var take = TimeSpan.FromTicks(Math.Min((DayEnds - t.TimeOfDay).Ticks, remaining.Ticks));
            t += take;
            remaining -= take;
        }

        return t.ToUniversalTime();
    }

    /// <summary>The working time between two moments; zero when <paramref name="to"/> isn't after <paramref name="from"/>.</summary>
    public static TimeSpan Between(DateTimeOffset from, DateTimeOffset to)
    {
        var (start, end) = (from.ToOffset(Eat).DateTime, to.ToOffset(Eat).DateTime);
        var total = TimeSpan.Zero;
        for (var day = start.Date; day <= end.Date; day = day.AddDays(1))
        {
            if (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
            {
                continue;
            }

            var opens = start > day + DayStarts ? start : day + DayStarts;
            var closes = end < day + DayEnds ? end : day + DayEnds;
            if (closes > opens)
            {
                total += closes - opens;
            }
        }

        return total;
    }
}
