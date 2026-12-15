using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Domain.Classes;
using Phronesis.Domain.Common;

namespace Phronesis.Application.Classes;

/// <summary>A session the teacher teaches, with how many are booked in and its Meet link.</summary>
/// <param name="StartsAt">Nairobi time.</param>
public sealed record TaughtSessionView(
    Guid Id, Guid OfferingId, string Title, ClassKind Kind, DateTimeOffset StartsAt, DateTimeOffset EndsAt, int Capacity, int SeatsTaken,
    string? MeetLink, DateTimeOffset? MeetLinkSetAt)
{
    public static TaughtSessionView Of(ClassSession s, string title) => new(
        s.Id, s.OfferingId, title, s.Kind, NairobiTime.Local(s.StartsAt), NairobiTime.Local(s.EndsAt), s.Capacity, s.SeatsTaken, s.MeetLink, s.MeetLinkSetAt);
}

// ---------------------------------------------------------------- the Meet link

/// <summary>
/// Adds or replaces a session's Google Meet link (P8.5): its teacher, or staff, up to the end of the session. Confirmed
/// bookings in it become scheduled, and the people booked in are told the link is ready.
/// </summary>
/// <param name="OfferingId">For staff routes: the class the session must belong to.</param>
[Audited("classes.session_link")]
public sealed record SetSessionMeetLink(Guid SessionId, BookingParty As, string? MeetLink, Guid? OfferingId = null) : ICommand<ClassSessionView>;

internal sealed class SetSessionMeetLinkHandler(
    IClassSessionRepository sessions, IClassBookingRepository bookings, ClassCatalogue catalogue, ICurrentUser user, IAuditTrail audit, IClock clock)
    : ICommandHandler<SetSessionMeetLink, ClassSessionView>
{
    public async Task<Result<ClassSessionView>> Handle(SetSessionMeetLink command, CancellationToken cancellationToken)
    {
        var me = user.RequiredUserId;

        // Locked so a learner taking a place at the same moment is either scheduled here or sees the link when confirmed.
        if (await sessions.LockAsync(command.SessionId, cancellationToken) is not { } session
            || (command.OfferingId is { } offering && session.OfferingId != offering)
            || (command.As == BookingParty.Teacher && session.TeacherUserId != me)
            || (command.As == BookingParty.Staff && !user.HasPermission(Permissions.Classes.Manage))
            || command.As is BookingParty.Learner or BookingParty.System)
        {
            return BookingErrors.SessionNotFound;
        }

        if (command.As == BookingParty.Teacher && !await catalogue.TeachesNowAsync(me, cancellationToken))
        {
            return ClassErrors.TeacherCannotTeach;
        }

        var before = session.MeetLink;
        var set = session.SetMeetLink(command.MeetLink, me, clock.UtcNow);
        if (set.IsFailure)
        {
            return set.Error!;
        }

        foreach (var booking in await bookings.ActiveForSessionAsync(session.Id, cancellationToken))
        {
            booking.Schedule();
        }

        audit.Record("classes.session_link", nameof(ClassSession), session.Id.ToString(), new { MeetLink = before }, new { session.MeetLink, By = command.As });
        return ClassSessionView.Of(session, withLink: true);
    }
}

// ---------------------------------------------------------------- teachers

/// <summary>
/// The teacher's sessions from a week ago (attendance can still be marked) onwards, soonest first: group sessions, and one-to-one sessions
/// once confirmed. This is where they add Meet links.
/// </summary>
public sealed record ListTaughtSessions : IQuery<IReadOnlyList<TaughtSessionView>>;

internal sealed class ListTaughtSessionsHandler(IClassSessionRepository sessions, IClassOfferingRepository offerings, ICurrentUser user, IClock clock)
    : IQueryHandler<ListTaughtSessions, IReadOnlyList<TaughtSessionView>>
{
    /// <summary>Staff may schedule group sessions past the learners' booking horizon, so look a year ahead.</summary>
    private static readonly TimeSpan Ahead = TimeSpan.FromDays(365);

    public async Task<Result<IReadOnlyList<TaughtSessionView>>> Handle(ListTaughtSessions query, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        // Sessions from the last week stay listed while their attendance can still be marked.
        var found = (await sessions.TeacherSessionsAsync(user.RequiredUserId, now - ClassBooking.AttendanceWindow, now + Ahead, cancellationToken))
            .Where(s => s.Kind == ClassKind.Group || s.SeatsTaken > 0)
            .OrderBy(s => s.StartsAt)
            .ToList();
        var titles = (await offerings.FindManyAsync(found.Select(s => s.OfferingId).Distinct(), cancellationToken)).ToDictionary(o => o.Id, o => o.Title);
        return Result.Success<IReadOnlyList<TaughtSessionView>>(found.Select(s => TaughtSessionView.Of(s, titles.GetValueOrDefault(s.OfferingId, "Class"))).ToList());
    }
}

// ---------------------------------------------------------------- the system

/// <summary>
/// Sends the reminders now due (24 hours, 2 hours and 15 minutes before a class), to the people booked in and the
/// teacher; the teacher's say the Meet link is missing when it is. A session booked late skips the reminders it
/// overtook. Returns how many sessions were reminded.
/// </summary>
public sealed record SendClassReminders : ICommand<int>;

internal sealed class SendClassRemindersHandler(IClassSessionRepository sessions, IClassBookingRepository bookings, IClock clock)
    : ICommandHandler<SendClassReminders, int>
{
    public async Task<Result<int>> Handle(SendClassReminders command, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var reminded = 0;
        foreach (var session in await sessions.DueForReminderAsync(now, 100, cancellationToken))
        {
            var stage = session.DueReminder(now);
            if (stage == ClassReminder.None)
            {
                continue;
            }

            var booked = (await bookings.ActiveForSessionAsync(session.Id, cancellationToken))
                .Any(b => b.Status is BookingStatus.Confirmed or BookingStatus.Scheduled);
            session.Remind(stage, booked, now);
            reminded++;
        }

        return reminded;
    }
}
