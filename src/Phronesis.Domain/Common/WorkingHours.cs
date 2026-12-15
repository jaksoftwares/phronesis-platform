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
}
