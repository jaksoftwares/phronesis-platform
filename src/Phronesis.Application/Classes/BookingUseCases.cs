using Phronesis.Application.Abstractions;
using Phronesis.Application.Commerce;
using Phronesis.Application.Content;
using Phronesis.Application.People;
using Phronesis.Domain.Classes;
using Phronesis.Domain.Commerce;
using Phronesis.Domain.Common;
using Phronesis.Domain.People;
using Phronesis.Domain.Safeguarding;

namespace Phronesis.Application.Classes;

// ---------------------------------------------------------------- ports

public interface IClassSessionRepository
{
    void Add(ClassSession session);

    Task<ClassSession?> FindAsync(Guid id, CancellationToken cancellationToken);

    Task<IReadOnlyList<ClassSession>> FindManyAsync(IEnumerable<Guid> ids, CancellationToken cancellationToken);

    /// <summary>
    /// Open sessions starting within 24 hours whose next reminder is due, soonest first, locked; sessions another
    /// sender holds are skipped.
    /// </summary>
    Task<IReadOnlyList<ClassSession>> DueForReminderAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken);

    /// <summary>The session, with its row locked until the transaction ends, so two people can't take the last seat at once.</summary>
    Task<ClassSession?> LockAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>A class's sessions starting from <paramref name="from"/>, earliest first; open ones only unless <paramref name="includeCancelled"/>.</summary>
    Task<IReadOnlyList<ClassSession>> ForOfferingAsync(Guid offeringId, DateTimeOffset from, bool includeCancelled, CancellationToken cancellationToken);

    /// <summary>Open sessions the teacher teaches that overlap the range.</summary>
    Task<IReadOnlyList<ClassSession>> TeacherSessionsAsync(Guid teacherUserId, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken);
}

public interface IClassBookingRepository
{
    void Add(ClassBooking booking);

    Task<ClassBooking?> FindAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The learner's bookings that hold a place and overlap the range.</summary>
    Task<IReadOnlyList<ClassBooking>> LearnerActiveAsync(Guid learnerUserId, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken);

    /// <summary>Bookings for the learner, or that the person made for others: newest class first.</summary>
    Task<IReadOnlyList<ClassBooking>> MineAsync(Guid userId, CancellationToken cancellationToken);

    /// <summary>Bookings for the teacher's classes, optionally by status: soonest first.</summary>
    Task<IReadOnlyList<ClassBooking>> ForTeacherAsync(Guid teacherUserId, BookingStatus? status, CancellationToken cancellationToken);

    /// <summary>Bookings holding a place in the session (tracked, to change them).</summary>
    Task<IReadOnlyList<ClassBooking>> ActiveForSessionAsync(Guid sessionId, CancellationToken cancellationToken);

    /// <summary>Every booking in the session, earliest made first.</summary>
    Task<IReadOnlyList<ClassBooking>> ForSessionAsync(Guid sessionId, CancellationToken cancellationToken);

    /// <summary>Every booking in the session, tracked to change them.</summary>
    Task<IReadOnlyList<ClassBooking>> InSessionAsync(Guid sessionId, CancellationToken cancellationToken);

    /// <summary>Requests whose time to confirm has passed.</summary>
    Task<IReadOnlyList<ClassBooking>> LapsedAsync(DateTimeOffset at, int limit, CancellationToken cancellationToken);
}

/// <summary>A teacher's availability with its row locked, so two requests for the same teacher's time are decided one after the other.</summary>
public interface ITeacherAvailabilityLock
{
    Task<TeacherAvailability?> LockAsync(Guid teacherUserId, CancellationToken cancellationToken);
}

// ---------------------------------------------------------------- views

public sealed record ClassPerson(Guid UserId, string Name);

/// <param name="StartsAt">Nairobi time.</param>
/// <param name="MeetLink">Only for staff; learners see it on their booking once they hold a place.</param>
public sealed record ClassSessionView(
    Guid Id, Guid OfferingId, ClassKind Kind, DateTimeOffset StartsAt, DateTimeOffset EndsAt, int Capacity, int SeatsLeft, ClassSessionStatus Status,
    string? MeetLink)
{
    public static ClassSessionView Of(ClassSession s, bool withLink = false) =>
        new(s.Id, s.OfferingId, s.Kind, NairobiTime.Local(s.StartsAt), NairobiTime.Local(s.EndsAt), s.Capacity, s.SeatsLeft, s.Status, withLink ? s.MeetLink : null);
}

/// <param name="StartsAt">Nairobi time.</param>
/// <param name="UsedCredit">Whether confirming it used a session credit.</param>
/// <param name="ExpiresAt">When an unconfirmed request lapses.</param>
/// <param name="FreeCancellationUntil">Until when the learner can cancel or move a confirmed class and keep the credit (24 hours before it).</param>
/// <param name="CreditReturned">Whether ending it gave the session credit back.</param>
/// <param name="LateCancellation">The learner cancelled inside 24 hours, so the credit was used.</param>
/// <param name="Reschedules">How many times the learner's side has moved it (2 at most).</param>
/// <param name="MeetLink">The session's Meet link, once the booking is scheduled; never for requests or ended bookings, or while the teacher is stopped from teaching.</param>
/// <param name="JoinOpensAt">When joining opens (15 minutes before the start).</param>
/// <param name="FeedbackRating">The learner's rating (1 to 5), seen by the learner's side, the teacher and staff.</param>
/// <param name="TeacherNoShow">Staff upheld a report that the teacher didn't hold the class; the credit came back.</param>
/// <param name="SessionNotes">The teacher's notes on the session, once the class is over for this learner.</param>
public sealed record ClassBookingView(
    Guid Id, Guid SessionId, Guid OfferingId, string Title, ClassKind Kind, ClassPerson Teacher, ClassPerson Learner, ClassPerson BookedBy,
    DateTimeOffset StartsAt, DateTimeOffset EndsAt, BookingStatus Status, string? Note, DateTimeOffset RequestedAt, DateTimeOffset? ExpiresAt,
    DateTimeOffset? ConfirmedAt, bool UsedCredit, DateTimeOffset FreeCancellationUntil, DateTimeOffset? CancelledAt, BookingParty? CancelledBy, string? CancelReason,
    bool CreditReturned, bool LateCancellation, int Reschedules, string? MeetLink, DateTimeOffset JoinOpensAt, Attendance? Attendance,
    DateTimeOffset? AttendanceMarkedAt, int? FeedbackRating, string? FeedbackComment, DateTimeOffset? FeedbackAt, bool TeacherNoShow, string? SessionNotes);

public static class BookingErrors
{
    public static readonly Error NotFound = Error.NotFound("classes.booking_not_found", "There is no such booking.");

    public static readonly Error NotYourLearner = Error.Forbidden("classes.not_your_learner", "You can book only for yourself or a learner linked to you.");

    public static readonly Error NotALearner = Error.Conflict("classes.not_a_learner", "Classes are booked for a learner. Choose the learner you are booking for.");

    public static readonly Error LearnerRestricted = Error.Conflict("safeguarding.learner_restricted", "This learner can't book live classes for now. Their account says why.");

    public static readonly Error TeacherBlocked = Error.Conflict("safeguarding.teacher_blocked", "This teacher is blocked for this learner. Unblock them first to book.");

    public static readonly Error LearnerUnavailable = Error.Conflict("classes.learner_unavailable", "This request can't be confirmed. Please decline it.");

    public static readonly Error WrongGrade = Error.Conflict("classes.wrong_grade", "This class is for another grade.");

    public static readonly Error NoCredits = Error.Conflict("classes.no_credits", "There are no one-to-one session credits left. Buy a plan with session credits to book.");

    public static readonly Error NoGroupAccess = Error.Conflict("classes.no_group_access", "Joining group classes needs a plan that includes them.");

    public static readonly Error TeacherBusy = Error.Conflict("classes.teacher_busy", "The teacher already has a class or a request at that time.");

    public static readonly Error LearnerBusy = Error.Conflict("classes.learner_busy", "The learner already has a class at that time.");

    public static readonly Error AlreadyBooked = Error.Conflict("classes.already_booked", "The learner already has a place in this session.");

    public static readonly Error SessionNotFound = Error.NotFound("classes.session_not_found", "There is no such session.");

    public static Error Invalid(string field, string message) => ClassErrors.Invalid(field, message);
}

// ---------------------------------------------------------------- shared rules

/// <summary>Builds booking views, with class titles and people's names.</summary>
internal sealed class BookingViews(
    IClassOfferingRepository offerings, IClassSessionRepository sessions, ITeacherReviewDirectory directory, Safeguarding.SafeguardingGate gate)
{
    public async Task<IReadOnlyList<ClassBookingView>> OfAsync(IReadOnlyList<ClassBooking> bookings, CancellationToken cancellationToken)
    {
        if (bookings.Count == 0)
        {
            return [];
        }

        var titles = (await offerings.FindManyAsync(bookings.Select(b => b.OfferingId).Distinct(), cancellationToken)).ToDictionary(o => o.Id, o => o.Title);
        var names = await directory.NamesAsync(bookings.SelectMany(b => new[] { b.TeacherUserId, b.LearnerUserId, b.BookedByUserId }).Distinct(), cancellationToken);
        var wanted = bookings.Where(b => b.Status == BookingStatus.Scheduled || IsOver(b)).Select(b => b.SessionId).Distinct().ToList();
        var found = wanted.Count == 0 ? [] : (await sessions.FindManyAsync(wanted, cancellationToken)).ToDictionary(s => s.Id);
        var stopped = new HashSet<Guid>();
        foreach (var teacher in bookings.Where(b => b.Status == BookingStatus.Scheduled).Select(b => b.TeacherUserId).Distinct())
        {
            if (await gate.IsRestrictedAsync(teacher, RestrictionKind.Teaching, cancellationToken))
            {
                stopped.Add(teacher);
            }
        }

        ClassPerson Person(Guid id) => new(id, names.TryGetValue(id, out var n) ? n.Name : "Unknown");
        return bookings.Select(b => new ClassBookingView(
            b.Id, b.SessionId, b.OfferingId, titles.GetValueOrDefault(b.OfferingId, "Class"), b.Kind, Person(b.TeacherUserId), Person(b.LearnerUserId),
            Person(b.BookedByUserId), NairobiTime.Local(b.StartsAt), NairobiTime.Local(b.EndsAt), b.Status, b.Note, b.RequestedAt, b.ExpiresAt, b.ConfirmedAt,
            b.CreditReference is not null, NairobiTime.Local(b.StartsAt - ClassBooking.FreeCancellationNotice), b.CancelledAt, b.CancelledBy, b.CancelReason,
            b.CreditReturned, b.LateCancellation, b.Reschedules,
            b.Status == BookingStatus.Scheduled && !stopped.Contains(b.TeacherUserId) ? found.GetValueOrDefault(b.SessionId)?.MeetLink : null,
            NairobiTime.Local(b.StartsAt - ClassBooking.JoinEarly), b.Attendance, b.AttendanceMarkedAt, b.FeedbackRating, b.FeedbackComment, b.FeedbackAt,
            b.TeacherNoShow, IsOver(b) ? found.GetValueOrDefault(b.SessionId)?.Notes : null)).ToList();
    }

    /// <summary>The learner's class is over and marked: the session notes are theirs to read.</summary>
    private static bool IsOver(ClassBooking b) => b.Status is BookingStatus.Completed or BookingStatus.NoShow or BookingStatus.Excused;

    public async Task<ClassBookingView> OfAsync(ClassBooking booking, CancellationToken cancellationToken) => (await OfAsync([booking], cancellationToken))[0];
}

/// <summary>Teacher time conflicts: other sessions they teach (including pending requests, whose sessions stay open until decided).</summary>
internal sealed class TeacherTime(IClassSessionRepository sessions)
{
    public async Task<IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)>> BusyAsync(Guid teacherUserId, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken) =>
        (await sessions.TeacherSessionsAsync(teacherUserId, from, to, cancellationToken)).Select(s => (s.StartsAt, s.EndsAt)).ToList();

    public Task<IReadOnlyList<ClassSession>> BusySessionsAsync(Guid teacherUserId, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken) =>
        sessions.TeacherSessionsAsync(teacherUserId, from, to, cancellationToken);

    public async Task<bool> IsBusyAsync(Guid teacherUserId, DateTimeOffset start, DateTimeOffset end, CancellationToken cancellationToken) =>
        (await sessions.TeacherSessionsAsync(teacherUserId, start, end, cancellationToken)).Count > 0;
}

// ---------------------------------------------------------------- staff: group sessions

/// <summary>Schedules a sitting of a published group class, within the teacher's open time and clear of their other classes.</summary>
[Audited("classes.session_schedule")]
public sealed record ScheduleClassSession(Guid OfferingId, DateTimeOffset StartsAt) : ICommand<ClassSessionView>;

internal sealed class ScheduleClassSessionHandler(
    IClassOfferingRepository offerings, IClassSessionRepository sessions, ITeacherAvailabilityLock availability, ClassCatalogue catalogue, TeacherTime time,
    ICurrentUser user, IAuditTrail audit, IClock clock) : ICommandHandler<ScheduleClassSession, ClassSessionView>
{
    public async Task<Result<ClassSessionView>> Handle(ScheduleClassSession command, CancellationToken cancellationToken)
    {
        if (await offerings.FindAsync(command.OfferingId, cancellationToken) is not { } offering)
        {
            return ClassErrors.NotFound;
        }

        if (offering.Kind != ClassKind.Group)
        {
            return Error.Conflict("classes.not_group", "One-to-one classes are booked at times learners choose. Only group classes are scheduled.");
        }

        var now = clock.UtcNow;
        var made = ClassSession.For(offering, command.StartsAt, user.RequiredUserId, now);
        if (made.IsFailure)
        {
            return made.Error!;
        }

        var session = made.Value;
        if (!await catalogue.TeachesNowAsync(session.TeacherUserId, cancellationToken))
        {
            return ClassErrors.TeacherCannotTeach;
        }

        var teacher = await availability.LockAsync(session.TeacherUserId, cancellationToken);
        if (teacher is null || !teacher.IsOpen(session.StartsAt, session.EndsAt - session.StartsAt))
        {
            return BookingErrors.Invalid("startsAt", "That's outside the teacher's available time. Ask them to open it in their availability first.");
        }

        if (await time.IsBusyAsync(session.TeacherUserId, session.StartsAt, session.EndsAt, cancellationToken))
        {
            return BookingErrors.TeacherBusy;
        }

        sessions.Add(session);
        audit.Record("classes.session_schedule", nameof(ClassSession), session.Id.ToString(), after: new { session.OfferingId, session.StartsAt, session.TeacherUserId });
        return ClassSessionView.Of(session, withLink: true);
    }
}

/// <summary>A class's sessions from now (staff see cancelled ones too).</summary>
public sealed record ListClassSessions(Guid OfferingId, bool ForStaff) : IQuery<IReadOnlyList<ClassSessionView>>;

internal sealed class ListClassSessionsHandler(IClassOfferingRepository offerings, IClassSessionRepository sessions, IClock clock)
    : IQueryHandler<ListClassSessions, IReadOnlyList<ClassSessionView>>
{
    public async Task<Result<IReadOnlyList<ClassSessionView>>> Handle(ListClassSessions query, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var offering = query.ForStaff
            ? await offerings.FindAsync(query.OfferingId, cancellationToken)
            : await offerings.FindOfferedAsync(query.OfferingId, now, cancellationToken);
        if (offering is null)
        {
            return ClassErrors.NotFound;
        }

        var found = await sessions.ForOfferingAsync(offering.Id, now, query.ForStaff, cancellationToken);
        return Result.Success<IReadOnlyList<ClassSessionView>>(found.Select(s => ClassSessionView.Of(s, query.ForStaff)).ToList());
    }
}

// ---------------------------------------------------------------- learners and guardians

/// <summary>
/// Books a class for the learner (or, for a guardian, a linked learner). A one-to-one class is requested at
/// <paramref name="StartsAt"/>, inside the teacher's open time and booking window, clear of their other classes and
/// requests; the teacher confirms it, using a session credit. A place in a group <paramref name="SessionId"/> is
/// confirmed at once for learners whose plan includes group classes.
/// </summary>
[Audited("classes.booking_create")]
public sealed record BookClass(Guid OfferingId, DateTimeOffset? StartsAt, Guid? SessionId, Guid? ForLearnerId, string? Note) : ICommand<ClassBookingView>;

internal sealed class BookClassHandler(
    IClassOfferingRepository offerings, IClassSessionRepository sessions, IClassBookingRepository bookings, ITeacherAvailabilityLock availability,
    IPeopleRepository people, IGuardianLinkRepository links, IEntitlementRepository entitlements, IEntitlements holds,
    TeacherTime time, BookingViews views, Safeguarding.SafeguardingGate gate, ICurrentUser user, IAuditTrail audit, IClock clock) : ICommandHandler<BookClass, ClassBookingView>
{
    public async Task<Result<ClassBookingView>> Handle(BookClass command, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var me = user.RequiredUserId;
        var learner = await LearnerAsync(command.ForLearnerId, me, cancellationToken);
        if (learner.IsFailure)
        {
            return learner.Error!;
        }

        if (await offerings.FindOfferedAsync(command.OfferingId, now, cancellationToken) is not { } offering)
        {
            return ClassErrors.NotFound;
        }

        if (await gate.RefusalAsync(me, RestrictionKind.Booking, cancellationToken) is { } refused)
        {
            return refused;
        }

        if (learner.Value.UserId != me && await gate.IsRestrictedAsync(learner.Value.UserId, RestrictionKind.Booking, cancellationToken))
        {
            return BookingErrors.LearnerRestricted;
        }

        if (offering.TeacherUserId is { } teaches && await gate.IsBlockedAsync(learner.Value.UserId, teaches, cancellationToken))
        {
            return BookingErrors.TeacherBlocked;
        }

        if (learner.Value.Grade != offering.Grade)
        {
            return BookingErrors.WrongGrade;
        }

        var booked = offering.Kind == ClassKind.OneToOne
            ? await RequestOneToOneAsync(offering, learner.Value, me, command, now, cancellationToken)
            : await JoinGroupAsync(offering, learner.Value, me, command, now, cancellationToken);
        if (booked.IsFailure)
        {
            return booked.Error!;
        }

        var booking = booked.Value;
        bookings.Add(booking);
        audit.Record("classes.booking_create", nameof(ClassBooking), booking.Id.ToString(), after: new { booking.OfferingId, booking.SessionId, booking.LearnerUserId, booking.StartsAt, booking.Status });
        return await views.OfAsync(booking, cancellationToken);
    }

    private async Task<Result<LearnerProfile>> LearnerAsync(Guid? forLearnerId, Guid me, CancellationToken cancellationToken)
    {
        if (forLearnerId is { } id)
        {
            return await links.FindLearnerAsync(id, cancellationToken) is { } linked
                && (linked.UserId == me || await links.ActiveLinkExistsAsync(id, me, cancellationToken))
                    ? linked
                    : BookingErrors.NotYourLearner;
        }

        return await people.FindLearnerByUserAsync(me, cancellationToken) is { } self ? self : BookingErrors.NotALearner;
    }

    private async Task<Result<ClassBooking>> RequestOneToOneAsync(
        ClassOffering offering, LearnerProfile learner, Guid me, BookClass command, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (command.StartsAt is not { } startsAt)
        {
            return BookingErrors.Invalid("startsAt", "Choose a time for the class.");
        }

        var made = ClassSession.For(offering, startsAt, me, now);
        if (made.IsFailure)
        {
            return made.Error!;
        }

        var session = made.Value;
        var (start, end) = (session.StartsAt, session.EndsAt);

        // One request at a time per teacher: whoever gets the lock first gets the time.
        var teacher = await availability.LockAsync(session.TeacherUserId, cancellationToken);
        if (teacher is null)
        {
            return BookingErrors.Invalid("startsAt", "The teacher hasn't opened any times yet.");
        }

        var (earliest, latest) = teacher.BookableRange(now);
        if (start < earliest || start > latest)
        {
            return BookingErrors.Invalid("startsAt", $"Book from {teacher.MinNoticeHours} hours to {teacher.HorizonDays} days ahead.");
        }

        if (!teacher.IsOpen(start, end - start))
        {
            return BookingErrors.Invalid("startsAt", "The teacher isn't available then. Choose one of the times offered.");
        }

        if (await time.IsBusyAsync(session.TeacherUserId, start, end, cancellationToken))
        {
            return BookingErrors.TeacherBusy;
        }

        if ((await bookings.LearnerActiveAsync(learner.UserId, start, end, cancellationToken)).Count > 0)
        {
            return BookingErrors.LearnerBusy;
        }

        // Credits are used when the teacher confirms; asking needs at least one left.
        var credits = await entitlements.CurrentAsync(learner.UserId, EntitlementCatalogue.SessionCredits, now, cancellationToken);
        if (!credits.Any(e => e.IsActiveAt(now) && e.Remaining > 0))
        {
            return BookingErrors.NoCredits;
        }

        var requested = ClassBooking.Request(session, learner.UserId, me, command.Note, now);
        if (requested.IsSuccess)
        {
            sessions.Add(session);
        }

        return requested;
    }

    private async Task<Result<ClassBooking>> JoinGroupAsync(
        ClassOffering offering, LearnerProfile learner, Guid me, BookClass command, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (command.SessionId is not { } sessionId)
        {
            return BookingErrors.Invalid("sessionId", "Choose a session of the class.");
        }

        if (!await holds.HoldsAsync(learner.UserId, EntitlementCatalogue.GroupClasses, null, cancellationToken))
        {
            return BookingErrors.NoGroupAccess;
        }

        // The row lock makes the last seat go to exactly one person.
        if (await sessions.LockAsync(sessionId, cancellationToken) is not { } session || session.OfferingId != offering.Id)
        {
            return BookingErrors.SessionNotFound;
        }

        if (session.StartsAt <= now)
        {
            return Error.Conflict("classes.session_started", "This session has already started.");
        }

        // A session keeps its own teacher when the class is given to another one.
        if (await gate.IsBlockedAsync(learner.UserId, session.TeacherUserId, cancellationToken))
        {
            return BookingErrors.TeacherBlocked;
        }

        if (await gate.IsRestrictedAsync(session.TeacherUserId, RestrictionKind.Teaching, cancellationToken))
        {
            return BookingErrors.SessionNotFound;
        }

        var overlapping = await bookings.LearnerActiveAsync(learner.UserId, session.StartsAt, session.EndsAt, cancellationToken);
        if (overlapping.Any(b => b.SessionId == session.Id))
        {
            return BookingErrors.AlreadyBooked;
        }

        if (overlapping.Count > 0)
        {
            return BookingErrors.LearnerBusy;
        }

        var seat = session.TakeSeat();
        if (seat.IsFailure)
        {
            return seat.Error!;
        }

        var requested = ClassBooking.Request(session, learner.UserId, me, command.Note, now);
        if (requested.IsFailure)
        {
            return requested;
        }

        var confirmed = requested.Value.Confirm(usedCredit: false, now);
        if (confirmed.IsFailure)
        {
            return confirmed.Error!;
        }

        // Joining a session whose link is already in: ready to join straight away.
        if (session.MeetLink is not null)
        {
            requested.Value.Schedule();
        }

        return requested;
    }
}

/// <summary>Bookings for you as a learner, and those you made for learners linked to you.</summary>
public sealed record ListMyClassBookings : IQuery<IReadOnlyList<ClassBookingView>>;

internal sealed class ListMyClassBookingsHandler(IClassBookingRepository bookings, BookingViews views, ICurrentUser user)
    : IQueryHandler<ListMyClassBookings, IReadOnlyList<ClassBookingView>>
{
    public async Task<Result<IReadOnlyList<ClassBookingView>>> Handle(ListMyClassBookings query, CancellationToken cancellationToken) =>
        Result.Success(await views.OfAsync(await bookings.MineAsync(user.RequiredUserId, cancellationToken), cancellationToken));
}

// ---------------------------------------------------------------- teachers

public sealed record ListTeacherBookings(BookingStatus? Status) : IQuery<IReadOnlyList<ClassBookingView>>;

internal sealed class ListTeacherBookingsHandler(IClassBookingRepository bookings, BookingViews views, ICurrentUser user)
    : IQueryHandler<ListTeacherBookings, IReadOnlyList<ClassBookingView>>
{
    public async Task<Result<IReadOnlyList<ClassBookingView>>> Handle(ListTeacherBookings query, CancellationToken cancellationToken) =>
        Result.Success(await views.OfAsync(await bookings.ForTeacherAsync(user.RequiredUserId, query.Status, cancellationToken), cancellationToken));
}

/// <summary>Confirms a one-to-one request: takes the seat and uses one of the learner's session credits.</summary>
[Audited("classes.booking_confirm")]
public sealed record ConfirmClassBooking(Guid Id) : ICommand<ClassBookingView>;

internal sealed class ConfirmClassBookingHandler(
    IClassBookingRepository bookings, IClassSessionRepository sessions, EntitlementLedger ledger, ClassCatalogue catalogue, BookingViews views,
    Safeguarding.SafeguardingGate gate, ICurrentUser user, IAuditTrail audit, IClock clock) : ICommandHandler<ConfirmClassBooking, ClassBookingView>
{
    public async Task<Result<ClassBookingView>> Handle(ConfirmClassBooking command, CancellationToken cancellationToken)
    {
        var me = user.RequiredUserId;
        if (await bookings.FindAsync(command.Id, cancellationToken) is not { } booking || booking.TeacherUserId != me)
        {
            return BookingErrors.NotFound;
        }

        if (!await catalogue.TeachesNowAsync(me, cancellationToken))
        {
            return ClassErrors.TeacherCannotTeach;
        }

        var now = clock.UtcNow;
        if (booking.Status != BookingStatus.Requested || booking.IsLapsedAt(now))
        {
            return booking.Confirm(false, now).Error!;
        }

        // Doesn't say why: a teacher isn't told that a learner blocked them, or that the learner may not book.
        if (await gate.IsBlockedAsync(booking.LearnerUserId, me, cancellationToken)
            || await gate.IsRestrictedAsync(booking.LearnerUserId, RestrictionKind.Booking, cancellationToken))
        {
            return BookingErrors.LearnerUnavailable;
        }

        if (await sessions.LockAsync(booking.SessionId, cancellationToken) is not { } session)
        {
            return BookingErrors.SessionNotFound;
        }

        var seat = session.TakeSeat();
        if (seat.IsFailure)
        {
            return seat.Error!;
        }

        var used = await ledger.ConsumeAsync(booking.LearnerUserId, EntitlementCatalogue.SessionCredits, 1, booking.CreditTag, cancellationToken);
        if (used.IsFailure)
        {
            return BookingErrors.NoCredits;
        }

        var confirmed = booking.Confirm(usedCredit: true, now);
        if (confirmed.IsFailure)
        {
            return confirmed.Error!;
        }

        if (session.MeetLink is not null)
        {
            booking.Schedule();
        }

        audit.Record("classes.booking_confirm", nameof(ClassBooking), booking.Id.ToString(), after: new { booking.LearnerUserId, booking.StartsAt, booking.CreditReference });
        return await views.OfAsync(booking, cancellationToken);
    }
}

/// <summary>Turns a request down, saying why; the time is freed.</summary>
[Audited("classes.booking_decline")]
public sealed record DeclineClassBooking(Guid Id, string Reason) : ICommand<ClassBookingView>;

internal sealed class DeclineClassBookingHandler(
    IClassBookingRepository bookings, IClassSessionRepository sessions, BookingViews views, ICurrentUser user, IAuditTrail audit, IClock clock)
    : ICommandHandler<DeclineClassBooking, ClassBookingView>
{
    public async Task<Result<ClassBookingView>> Handle(DeclineClassBooking command, CancellationToken cancellationToken)
    {
        if (await bookings.FindAsync(command.Id, cancellationToken) is not { } booking || booking.TeacherUserId != user.RequiredUserId)
        {
            return BookingErrors.NotFound;
        }

        var now = clock.UtcNow;
        var declined = booking.Decline(command.Reason, now);
        if (declined.IsFailure)
        {
            return declined.Error!;
        }

        if (booking.Kind == ClassKind.OneToOne && await sessions.FindAsync(booking.SessionId, cancellationToken) is { } session)
        {
            session.Cancel();
        }

        audit.Record("classes.booking_decline", nameof(ClassBooking), booking.Id.ToString(), after: new { booking.CancelReason });
        return await views.OfAsync(booking, cancellationToken);
    }
}

// ---------------------------------------------------------------- the system

/// <summary>Ends requests the teacher didn't confirm in time and frees their times. Returns how many lapsed.</summary>
public sealed record LapseClassRequests : ICommand<int>;

internal sealed class LapseClassRequestsHandler(IClassBookingRepository bookings, IClassSessionRepository sessions, IClock clock)
    : ICommandHandler<LapseClassRequests, int>
{
    public async Task<Result<int>> Handle(LapseClassRequests command, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var lapsed = await bookings.LapsedAsync(now, 200, cancellationToken);
        foreach (var booking in lapsed)
        {
            booking.Lapse(now);
            if (booking.Kind == ClassKind.OneToOne && await sessions.FindAsync(booking.SessionId, cancellationToken) is { } session)
            {
                session.Cancel();
            }
        }

        return lapsed.Count;
    }
}
