using Phronesis.Application.Abstractions;
using Phronesis.Application.People;
using Phronesis.Domain.Classes;
using Phronesis.Domain.Common;

namespace Phronesis.Application.Classes;

// ---------------------------------------------------------------- ports

public interface ITeacherAvailabilityRepository
{
    void Add(TeacherAvailability availability);

    Task<TeacherAvailability?> FindAsync(Guid teacherUserId, CancellationToken cancellationToken);
}

// ---------------------------------------------------------------- views

/// <param name="TimeZone">Always Africa/Nairobi: windows are Kenyan times; an end of 00:00 means midnight.</param>
/// <param name="Blocks">Blocked periods not yet over, earliest first.</param>
/// <param name="Overrides">Dates from today that differ from the weekly pattern; no windows means closed that day.</param>
public sealed record AvailabilityView(
    string TimeZone, IReadOnlyList<WeeklyAvailability> Weekly, IReadOnlyList<DateOverride> Overrides, IReadOnlyList<BlockedPeriod> Blocks,
    int MinNoticeHours, int HorizonDays)
{
    public const string Nairobi = "Africa/Nairobi";

    public static AvailabilityView Of(TeacherAvailability? a, DateTimeOffset now)
    {
        var today = NairobiTime.DateOf(now);
        return a is null
            ? new(Nairobi, [], [], [], TeacherAvailability.DefaultMinNoticeHours, TeacherAvailability.DefaultHorizonDays)
            : new(
                Nairobi, a.Weekly, a.Overrides.Where(o => o.Date >= today).ToList(),
                a.Blocks.Where(b => b.EndsAt > now).Select(b => b with { StartsAt = NairobiTime.Local(b.StartsAt), EndsAt = NairobiTime.Local(b.EndsAt) }).ToList(),
                a.MinNoticeHours, a.HorizonDays);
    }
}

/// <summary>Times a one-to-one class can start, in Nairobi time, within the teacher's open time and booking window.</summary>
public sealed record ClassTimes(Guid OfferingId, int DurationMinutes, string TimeZone, DateTimeOffset From, DateTimeOffset To, IReadOnlyList<DateTimeOffset> Starts);

// ---------------------------------------------------------------- teachers

internal sealed class MyAvailability(ITeacherAvailabilityRepository availability, ITeacherRepository teachers, ICurrentUser user)
{
    public Guid Me => user.RequiredUserId;

    /// <summary>The teacher's availability to change, started if they have none. Only active teachers set times.</summary>
    public async Task<Result<TeacherAvailability>> ToChangeAsync(CancellationToken cancellationToken)
    {
        if (await teachers.FindProfileByUserAsync(Me, cancellationToken) is not { CanTeach: true })
        {
            return ClassErrors.NotActiveTeacher;
        }

        if (await availability.FindAsync(Me, cancellationToken) is { } found)
        {
            return found;
        }

        var started = TeacherAvailability.Start(Me);
        availability.Add(started);
        return started;
    }
}

public sealed record GetMyAvailability : IQuery<AvailabilityView>;

internal sealed class GetMyAvailabilityHandler(ITeacherAvailabilityRepository availability, ICurrentUser user, IClock clock)
    : IQueryHandler<GetMyAvailability, AvailabilityView>
{
    public async Task<Result<AvailabilityView>> Handle(GetMyAvailability query, CancellationToken cancellationToken) =>
        AvailabilityView.Of(await availability.FindAsync(user.RequiredUserId, cancellationToken), clock.UtcNow);
}

/// <summary>Replaces the weekly pattern (Nairobi times), the notice learners must give and how far ahead they may book.</summary>
public sealed record SetMyWeeklyAvailability(IReadOnlyList<WeeklyAvailability>? Weekly, int MinNoticeHours, int HorizonDays) : ICommand<AvailabilityView>;

internal sealed class SetMyWeeklyAvailabilityHandler(MyAvailability mine, IClock clock) : ICommandHandler<SetMyWeeklyAvailability, AvailabilityView>
{
    public async Task<Result<AvailabilityView>> Handle(SetMyWeeklyAvailability command, CancellationToken cancellationToken)
    {
        var found = await mine.ToChangeAsync(cancellationToken);
        if (found.IsFailure)
        {
            return found.Error!;
        }

        var set = found.Value.SetWeekly(command.Weekly ?? [], command.MinNoticeHours, command.HorizonDays);
        return set.IsFailure ? set.Error! : AvailabilityView.Of(found.Value, clock.UtcNow);
    }
}

/// <summary>Sets one date's times (Nairobi), replacing the weekly pattern that day; no windows closes the day.</summary>
public sealed record SetMyDateAvailability(DateOnly Date, IReadOnlyList<TimeWindow>? Windows) : ICommand<AvailabilityView>;

internal sealed class SetMyDateAvailabilityHandler(MyAvailability mine, IClock clock) : ICommandHandler<SetMyDateAvailability, AvailabilityView>
{
    public async Task<Result<AvailabilityView>> Handle(SetMyDateAvailability command, CancellationToken cancellationToken)
    {
        var found = await mine.ToChangeAsync(cancellationToken);
        if (found.IsFailure)
        {
            return found.Error!;
        }

        var now = clock.UtcNow;
        var set = found.Value.SetOverride(command.Date, command.Windows ?? [], NairobiTime.DateOf(now));
        return set.IsFailure ? set.Error! : AvailabilityView.Of(found.Value, now);
    }
}

/// <summary>Takes a date back to the weekly pattern.</summary>
public sealed record ClearMyDateAvailability(DateOnly Date) : ICommand<AvailabilityView>;

internal sealed class ClearMyDateAvailabilityHandler(MyAvailability mine, IClock clock) : ICommandHandler<ClearMyDateAvailability, AvailabilityView>
{
    public async Task<Result<AvailabilityView>> Handle(ClearMyDateAvailability command, CancellationToken cancellationToken)
    {
        var found = await mine.ToChangeAsync(cancellationToken);
        if (found.IsFailure)
        {
            return found.Error!;
        }

        var cleared = found.Value.ClearOverride(command.Date);
        return cleared.IsFailure ? cleared.Error! : AvailabilityView.Of(found.Value, clock.UtcNow);
    }
}

/// <summary>Blocks time across days (leave, travel); it can't overlap time already blocked.</summary>
public sealed record BlockMyTime(DateTimeOffset StartsAt, DateTimeOffset EndsAt, string? Reason) : ICommand<AvailabilityView>;

internal sealed class BlockMyTimeHandler(MyAvailability mine, IClock clock) : ICommandHandler<BlockMyTime, AvailabilityView>
{
    public async Task<Result<AvailabilityView>> Handle(BlockMyTime command, CancellationToken cancellationToken)
    {
        var found = await mine.ToChangeAsync(cancellationToken);
        if (found.IsFailure)
        {
            return found.Error!;
        }

        var now = clock.UtcNow;
        var blocked = found.Value.Block(command.StartsAt, command.EndsAt, command.Reason, now);
        return blocked.IsFailure ? blocked.Error! : AvailabilityView.Of(found.Value, now);
    }
}

public sealed record UnblockMyTime(Guid BlockId) : ICommand<AvailabilityView>;

internal sealed class UnblockMyTimeHandler(MyAvailability mine, IClock clock) : ICommandHandler<UnblockMyTime, AvailabilityView>
{
    public async Task<Result<AvailabilityView>> Handle(UnblockMyTime command, CancellationToken cancellationToken)
    {
        var found = await mine.ToChangeAsync(cancellationToken);
        if (found.IsFailure)
        {
            return found.Error!;
        }

        var unblocked = found.Value.Unblock(command.BlockId);
        return unblocked.IsFailure ? unblocked.Error! : AvailabilityView.Of(found.Value, clock.UtcNow);
    }
}

// ---------------------------------------------------------------- staff

/// <summary>A teacher's availability, for staff arranging classes.</summary>
public sealed record GetTeacherAvailability(Guid TeacherUserId) : IQuery<AvailabilityView>;

internal sealed class GetTeacherAvailabilityHandler(ITeacherAvailabilityRepository availability, ITeacherRepository teachers, IClock clock)
    : IQueryHandler<GetTeacherAvailability, AvailabilityView>
{
    public async Task<Result<AvailabilityView>> Handle(GetTeacherAvailability query, CancellationToken cancellationToken) =>
        await teachers.FindProfileByUserAsync(query.TeacherUserId, cancellationToken) is null
            ? Error.NotFound("classes.teacher_not_found", "There is no such teacher.")
            : AvailabilityView.Of(await availability.FindAsync(query.TeacherUserId, cancellationToken), clock.UtcNow);
}

// ---------------------------------------------------------------- learners and guardians

/// <summary>
/// When a one-to-one class can start: quarter hours in the teacher's open time where the whole class fits, from the
/// notice the teacher asks for to their booking horizon, clear of their other classes and pending requests. Up to 14 days
/// at a time from <paramref name="From"/>.
/// </summary>
public sealed record GetClassTimes(Guid OfferingId, DateOnly? From, int? Days) : IQuery<ClassTimes>;

internal sealed class GetClassTimesHandler(IClassOfferingRepository offerings, ITeacherAvailabilityRepository availability, TeacherTime time, IClock clock)
    : IQueryHandler<GetClassTimes, ClassTimes>
{
    public const int MaxDays = 14;

    public async Task<Result<ClassTimes>> Handle(GetClassTimes query, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        if (await offerings.FindOfferedAsync(query.OfferingId, now, cancellationToken) is not { } offering)
        {
            return ClassErrors.NotFound;
        }

        if (offering.Kind != ClassKind.OneToOne)
        {
            return Error.Conflict("classes.group_times", "Group classes run at the times Phronesis schedules. See the class's sessions.");
        }

        if (query.Days is < 1 or > MaxDays)
        {
            return ClassErrors.Invalid("days", $"Ask for 1 to {MaxDays} days.");
        }

        var teacher = await availability.FindAsync(offering.TeacherUserId!.Value, cancellationToken);
        var (earliest, latest) = teacher is null ? (now, now) : teacher.BookableRange(now);
        var start = query.From is { } day ? NairobiTime.At(day, TimeOnly.MinValue) : now;
        var from = start < earliest ? earliest : start;
        var to = NairobiTime.At(NairobiTime.DateOf(from).AddDays(query.Days ?? 7), TimeOnly.MinValue);
        to = to > latest ? latest : to;

        IReadOnlyList<DateTimeOffset> starts = [];
        if (teacher is not null && to > from)
        {
            // Other classes and pending requests come out of the open time.
            var open = TeacherAvailability.Subtract(teacher.OpenBetween(from, to), await time.BusyAsync(teacher.TeacherUserId, from, to, cancellationToken));
            starts = TeacherAvailability.Starts(open, TimeSpan.FromMinutes(offering.DurationMinutes)).Select(NairobiTime.Local).ToList();
        }

        return new ClassTimes(offering.Id, offering.DurationMinutes, AvailabilityView.Nairobi, NairobiTime.Local(from), NairobiTime.Local(to > from ? to : from), starts);
    }
}
