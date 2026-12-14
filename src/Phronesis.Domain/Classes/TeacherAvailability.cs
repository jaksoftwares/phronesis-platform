using Phronesis.Domain.Common;

namespace Phronesis.Domain.Classes;

/// <summary>
/// Class times are set and shown in Kenyan time (Africa/Nairobi, EAT). Kenya keeps UTC+03:00 all year (no daylight
/// saving), so local times convert to instants with a fixed offset; instants are stored in UTC.
/// </summary>
public static class NairobiTime
{
    public static readonly TimeSpan Offset = TimeSpan.FromHours(3);

    public static DateTimeOffset At(DateOnly date, TimeOnly time) => new DateTimeOffset(date.ToDateTime(time), Offset).ToUniversalTime();

    public static DateOnly DateOf(DateTimeOffset instant) => DateOnly.FromDateTime(instant.ToOffset(Offset).DateTime);

    public static DateTimeOffset Local(DateTimeOffset instant) => instant.ToOffset(Offset);
}

/// <summary>A stretch of one day in Nairobi time, on quarter hours. <see cref="End"/> of midnight means the end of the day.</summary>
public sealed record TimeWindow(TimeOnly Start, TimeOnly End)
{
    internal TimeSpan Length => (End == TimeOnly.MinValue ? TimeSpan.FromDays(1) : End.ToTimeSpan()) - Start.ToTimeSpan();

    public bool Overlaps(TimeWindow other) =>
        Start.ToTimeSpan() < other.EndSpan && other.Start.ToTimeSpan() < EndSpan;

    internal TimeSpan EndSpan => End == TimeOnly.MinValue ? TimeSpan.FromDays(1) : End.ToTimeSpan();

    internal bool IsValid => Length > TimeSpan.Zero && OnQuarter(Start) && OnQuarter(End);

    private static bool OnQuarter(TimeOnly t) => t.Second == 0 && t.Millisecond == 0 && t.Minute % 15 == 0;

    public override string ToString() => $"{Start:HH\\:mm}–{(End == TimeOnly.MinValue ? "24:00" : End.ToString("HH\\:mm", System.Globalization.CultureInfo.InvariantCulture))}";
}

/// <summary>A weekly opening: every <see cref="Day"/> during <see cref="Window"/>, Nairobi time.</summary>
public sealed record WeeklyAvailability(DayOfWeek Day, TimeWindow Window);

/// <summary>One date that doesn't follow the weekly pattern: open only during <see cref="Windows"/>, or closed all day when there are none.</summary>
public sealed record DateOverride(DateOnly Date, IReadOnlyList<TimeWindow> Windows);

/// <summary>Time off across days (leave, travel, exams marking), between two instants.</summary>
public sealed record BlockedPeriod(Guid Id, DateTimeOffset StartsAt, DateTimeOffset EndsAt, string? Reason);

/// <summary>An open stretch, as instants.</summary>
public sealed record OpenInterval(DateTimeOffset StartsAt, DateTimeOffset EndsAt)
{
    public bool Contains(DateTimeOffset start, DateTimeOffset end) => StartsAt <= start && end <= EndsAt;

    public bool Overlaps(DateTimeOffset start, DateTimeOffset end) => StartsAt < end && start < EndsAt;
}

/// <summary>
/// When a teacher can teach (P8.2): a weekly pattern in Nairobi time, dates that differ from it (a different
/// window, or closed), and blocked periods across days. Learners may only book within open time, at least
/// <see cref="MinNoticeHours"/> ahead and no more than <see cref="HorizonDays"/> ahead. Windows on one day may not
/// overlap; nor may blocked periods. Busy time (other bookings) is taken out by the caller.
/// </summary>
public sealed class TeacherAvailability : AggregateRoot
{
    public const int MaxWeeklyWindows = 42;
    public const int MaxWindowsPerDate = 6;
    public const int MaxOverrides = 120;
    public const int MaxBlocks = 50;
    public const int MaxReasonLength = 200;
    public const int MaxBlockDays = 120;
    public const int DefaultMinNoticeHours = 12;
    public const int MinNoticeHoursLimit = 1;
    public const int MaxNoticeHours = 72;
    public const int DefaultHorizonDays = 28;
    public const int MinHorizonDays = 7;
    public const int MaxHorizonDays = 90;

    private TeacherAvailability()
    {
    }

    public Guid TeacherUserId { get; private set; }

    public IReadOnlyList<WeeklyAvailability> Weekly { get; private set; } = [];

    public IReadOnlyList<DateOverride> Overrides { get; private set; } = [];

    public IReadOnlyList<BlockedPeriod> Blocks { get; private set; } = [];

    /// <summary>How far ahead a class must be booked.</summary>
    public int MinNoticeHours { get; private set; } = DefaultMinNoticeHours;

    /// <summary>How far ahead learners may book.</summary>
    public int HorizonDays { get; private set; } = DefaultHorizonDays;

    public static TeacherAvailability Start(Guid teacherUserId) => new() { TeacherUserId = teacherUserId };

    /// <summary>Replaces the weekly pattern and booking window.</summary>
    public Result SetWeekly(IReadOnlyList<WeeklyAvailability> weekly, int minNoticeHours, int horizonDays)
    {
        var rules = (weekly ?? []).ToList();
        var errors = new Dictionary<string, string[]>();
        if (rules.Count > MaxWeeklyWindows)
        {
            errors["weekly"] = [$"Keep to {MaxWeeklyWindows} weekly times."];
        }
        else if (rules.FirstOrDefault(r => !Enum.IsDefined(r.Day) || !r.Window.IsValid) is { } bad)
        {
            errors["weekly"] = [$"{bad.Day} {bad.Window}: times run forward on quarter hours (e.g. 16:00–18:30)."];
        }
        else if (FirstOverlap(rules.GroupBy(r => r.Day).Select(g => (g.Key.ToString(), g.Select(r => r.Window).ToList()))) is { } clash)
        {
            errors["weekly"] = [clash];
        }

        if (minNoticeHours is < MinNoticeHoursLimit or > MaxNoticeHours)
        {
            errors["minNoticeHours"] = [$"Ask for {MinNoticeHoursLimit} to {MaxNoticeHours} hours' notice."];
        }

        if (horizonDays is < MinHorizonDays or > MaxHorizonDays)
        {
            errors["horizonDays"] = [$"Open bookings {MinHorizonDays} to {MaxHorizonDays} days ahead."];
        }

        if (errors.Count > 0)
        {
            return Result.Failure(new ValidationError(errors));
        }

        Weekly = rules.OrderBy(r => r.Day).ThenBy(r => r.Window.Start).ToList().AsReadOnly();
        MinNoticeHours = minNoticeHours;
        HorizonDays = horizonDays;
        return Result.Success();
    }

    /// <summary>Sets how one date differs from the weekly pattern: these windows only, or closed when there are none. Replaces any earlier change for that date.</summary>
    public Result SetOverride(DateOnly date, IReadOnlyList<TimeWindow> windows, DateOnly today)
    {
        var list = (windows ?? []).ToList();
        string? problem = null;
        if (date < today)
        {
            problem = "Choose today or a later date.";
        }
        else if (list.Count > MaxWindowsPerDate)
        {
            problem = $"Keep to {MaxWindowsPerDate} times on one date.";
        }
        else if (list.FirstOrDefault(w => !w.IsValid) is { } bad)
        {
            problem = $"{bad}: times run forward on quarter hours.";
        }
        else
        {
            problem = FirstOverlap([(date.ToString("d MMM yyyy", System.Globalization.CultureInfo.InvariantCulture), list)]);
        }

        var kept = Overrides.Where(e => e.Date != date && e.Date >= today).ToList();
        if (problem is null && kept.Count >= MaxOverrides)
        {
            problem = $"Keep to {MaxOverrides} changed dates.";
        }

        if (problem is not null)
        {
            return Result.Failure(new ValidationError(new Dictionary<string, string[]> { ["windows"] = [problem] }));
        }

        kept.Add(new DateOverride(date, list.OrderBy(w => w.Start).ToList().AsReadOnly()));
        Overrides = kept.OrderBy(e => e.Date).ToList().AsReadOnly();
        return Result.Success();
    }

    /// <summary>Goes back to the weekly pattern on that date.</summary>
    public Result ClearOverride(DateOnly date)
    {
        if (Overrides.All(e => e.Date != date))
        {
            return Result.Failure(Error.NotFound("classes.override_not_found", "That date follows your weekly times already."));
        }

        Overrides = Overrides.Where(e => e.Date != date).ToList().AsReadOnly();
        return Result.Success();
    }

    public Result<BlockedPeriod> Block(DateTimeOffset startsAt, DateTimeOffset endsAt, string? reason, DateTimeOffset now)
    {
        var text = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        string? problem = null;
        string key = "endsAt";
        if (endsAt <= startsAt)
        {
            problem = "The blocked time ends after it starts.";
        }
        else if (endsAt <= now)
        {
            problem = "Choose a time that hasn't passed.";
        }
        else if (endsAt - startsAt > TimeSpan.FromDays(MaxBlockDays))
        {
            problem = $"Block up to {MaxBlockDays} days at a time.";
        }
        else if (text is { Length: > MaxReasonLength })
        {
            (key, problem) = ("reason", $"Keep the note to {MaxReasonLength} characters.");
        }
        else if (Blocks.FirstOrDefault(b => b.EndsAt > now && b.StartsAt < endsAt && startsAt < b.EndsAt) is { } clash)
        {
            problem = $"It overlaps time already blocked from {NairobiTime.Local(clash.StartsAt):d MMM HH:mm} to {NairobiTime.Local(clash.EndsAt):d MMM HH:mm}.";
        }
        else if (Blocks.Count(b => b.EndsAt > now) >= MaxBlocks)
        {
            problem = $"Keep to {MaxBlocks} blocked periods.";
        }

        if (problem is not null)
        {
            return Result.Failure<BlockedPeriod>(new ValidationError(new Dictionary<string, string[]> { [key] = [problem] }));
        }

        var block = new BlockedPeriod(Guid.CreateVersion7(), startsAt.ToUniversalTime(), endsAt.ToUniversalTime(), text);
        Blocks = Blocks.Where(b => b.EndsAt > now).Append(block).OrderBy(b => b.StartsAt).ToList().AsReadOnly();
        return block;
    }

    public Result Unblock(Guid blockId)
    {
        if (Blocks.All(b => b.Id != blockId))
        {
            return Result.Failure(Error.NotFound("classes.block_not_found", "There is no such blocked time."));
        }

        Blocks = Blocks.Where(b => b.Id != blockId).ToList().AsReadOnly();
        return Result.Success();
    }

    /// <summary>The windows open on a date: its override if it has one, otherwise the weekly pattern.</summary>
    public IReadOnlyList<TimeWindow> WindowsOn(DateOnly date) =>
        Overrides.FirstOrDefault(e => e.Date == date) is { } dateOverride
            ? dateOverride.Windows
            : Weekly.Where(w => w.Day == date.DayOfWeek).Select(w => w.Window).ToList();

    /// <summary>
    /// Open time between two instants, as instants: the windows of each Nairobi date, less blocked periods, clipped
    /// to the range. Adjacent pieces are joined.
    /// </summary>
    public IReadOnlyList<OpenInterval> OpenBetween(DateTimeOffset from, DateTimeOffset to)
    {
        var open = new List<OpenInterval>();
        if (to <= from)
        {
            return open;
        }

        for (var date = NairobiTime.DateOf(from).AddDays(-1); date <= NairobiTime.DateOf(to); date = date.AddDays(1))
        {
            foreach (var w in WindowsOn(date))
            {
                var start = NairobiTime.At(date, w.Start);
                var end = start + w.Length;
                if (end > from && start < to)
                {
                    open.Add(new OpenInterval(start < from ? from : start, end > to ? to : end));
                }
            }
        }

        return Subtract(Merge(open), Blocks.Select(b => (b.StartsAt, b.EndsAt)));
    }

    /// <summary>Whether a class from <paramref name="start"/> lasting <paramref name="length"/> falls wholly in open time.</summary>
    public bool IsOpen(DateTimeOffset start, TimeSpan length) =>
        OpenBetween(start, start + length).Any(i => i.Contains(start, start + length));

    /// <summary>The earliest and latest a class may start if booked at <paramref name="now"/>.</summary>
    public (DateTimeOffset Earliest, DateTimeOffset Latest) BookableRange(DateTimeOffset now) =>
        (now + TimeSpan.FromHours(MinNoticeHours), now + TimeSpan.FromDays(HorizonDays));

    /// <summary>Takes busy stretches (e.g. other classes) out of open time.</summary>
    public static IReadOnlyList<OpenInterval> Subtract(IReadOnlyList<OpenInterval> open, IEnumerable<(DateTimeOffset Start, DateTimeOffset End)> busy)
    {
        var result = open.ToList();
        foreach (var (start, end) in busy.Where(b => b.End > b.Start))
        {
            result = result.SelectMany(i => !i.Overlaps(start, end)
                ? [i]
                : new[] { new OpenInterval(i.StartsAt, start), new OpenInterval(end, i.EndsAt) }.Where(p => p.EndsAt > p.StartsAt)).ToList();
        }

        return result.AsReadOnly();
    }

    /// <summary>Start times on <paramref name="stepMinutes"/> boundaries (Nairobi time) where a class of <paramref name="length"/> fits in open time.</summary>
    public static IReadOnlyList<DateTimeOffset> Starts(IReadOnlyList<OpenInterval> open, TimeSpan length, int stepMinutes = 15)
    {
        var step = TimeSpan.FromMinutes(stepMinutes);
        var starts = new List<DateTimeOffset>();
        foreach (var i in open)
        {
            var local = NairobiTime.Local(i.StartsAt);
            var midnight = new DateTimeOffset(local.Date, NairobiTime.Offset);
            var first = midnight.AddMinutes(Math.Ceiling((local - midnight).TotalMinutes / stepMinutes) * stepMinutes);
            for (var s = first.ToUniversalTime(); s + length <= i.EndsAt; s += step)
            {
                starts.Add(s);
            }
        }

        return starts;
    }

    private static List<OpenInterval> Merge(List<OpenInterval> intervals)
    {
        var merged = new List<OpenInterval>();
        foreach (var i in intervals.OrderBy(i => i.StartsAt))
        {
            if (merged.Count > 0 && merged[^1].EndsAt >= i.StartsAt)
            {
                merged[^1] = merged[^1] with { EndsAt = i.EndsAt > merged[^1].EndsAt ? i.EndsAt : merged[^1].EndsAt };
            }
            else
            {
                merged.Add(i);
            }
        }

        return merged;
    }

    private static string? FirstOverlap(IEnumerable<(string Label, List<TimeWindow> Windows)> days)
    {
        foreach (var (label, windows) in days)
        {
            var sorted = windows.OrderBy(w => w.Start).ToList();
            for (var i = 1; i < sorted.Count; i++)
            {
                if (sorted[i - 1].Overlaps(sorted[i]))
                {
                    return $"{label}: {sorted[i - 1]} and {sorted[i]} overlap. Join them into one time.";
                }
            }
        }

        return null;
    }
}
