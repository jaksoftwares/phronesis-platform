namespace Phronesis.Domain.Commerce;

/// <summary>
/// How quickly finance checks a reported payment (O-09): within 4 working hours. Working hours are Monday to
/// Friday, 08:00 to 17:00 East Africa Time. Public holidays are not yet known to the system and count as working days.
/// </summary>
public static class PaymentSla
{
    public static readonly TimeSpan Target = TimeSpan.FromHours(4);

    private static readonly TimeSpan Eat = TimeSpan.FromHours(3);
    private static readonly TimeSpan DayStarts = TimeSpan.FromHours(8);
    private static readonly TimeSpan DayEnds = TimeSpan.FromHours(17);

    public static DateTimeOffset CheckBy(DateTimeOffset submittedAt)
    {
        var t = submittedAt.ToOffset(Eat);
        var remaining = Target;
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
