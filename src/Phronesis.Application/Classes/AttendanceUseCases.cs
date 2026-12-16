using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Commerce;
using Phronesis.Application.People;
using Phronesis.Domain.Classes;
using Phronesis.Domain.Commerce;
using Phronesis.Domain.Common;
using Phronesis.Domain.Safeguarding;

namespace Phronesis.Application.Classes;

// ---------------------------------------------------------------- ports

public interface IClassJoinRepository
{
    void Add(ClassJoin join);

    /// <summary>Everyone who joined the session, in the order they joined.</summary>
    Task<IReadOnlyList<ClassJoin>> ForSessionAsync(Guid sessionId, CancellationToken cancellationToken);
}

public interface IClassIncidentRepository
{
    void Add(ClassIncident incident);

    Task<ClassIncident?> FindAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Incidents, optionally by status: open ones oldest first (to work through), others newest first.</summary>
    Task<IReadOnlyList<ClassIncident>> ListAsync(ClassIncidentStatus? status, CancellationToken cancellationToken);

    Task<bool> OpenExistsAsync(Guid sessionId, ClassIncidentKind kind, CancellationToken cancellationToken);
}

/// <summary>Who hears about class incidents: the safeguarding leads, or the super admins while there are none.</summary>
public interface ISafeguardingContacts
{
    Task<IReadOnlyList<(Guid UserId, EmailAddress Email)>> IncidentHandlersAsync(CancellationToken cancellationToken);
}

// ---------------------------------------------------------------- views

/// <param name="MeetLink">Open it to join; the join has been recorded.</param>
public sealed record ClassJoinView(string MeetLink);

/// <param name="Party">Learner (or the guardian who booked) or Teacher.</param>
public sealed record SessionJoinView(ClassPerson Person, BookingParty Party, DateTimeOffset JoinedAt);

/// <summary>A session the teacher teaches, with everyone booked in and who joined: where attendance is marked.</summary>
public sealed record TaughtSessionDetail(TaughtSessionView Session, string? Notes, IReadOnlyList<ClassBookingView> Bookings, IReadOnlyList<SessionJoinView> Joins);

/// <param name="SessionStartsAt">Nairobi time.</param>
public sealed record ClassIncidentView(
    Guid Id, ClassIncidentKind Kind, ClassIncidentStatus Status, Guid SessionId, Guid OfferingId, string Title, DateTimeOffset SessionStartsAt,
    ClassPerson Teacher, Guid? BookingId, ClassPerson RaisedByPerson, BookingParty RaisedBy, string Description, DateTimeOffset RaisedAt,
    ClassPerson? ResolvedBy, DateTimeOffset? ResolvedAt, string? ResolutionNote);

/// <summary>An incident with the session's bookings and the join record, to judge it by.</summary>
public sealed record ClassIncidentDetail(ClassIncidentView Incident, IReadOnlyList<ClassBookingView> Bookings, IReadOnlyList<SessionJoinView> Joins);

public sealed record AttendanceMark(Guid BookingId, Attendance Attendance);

internal sealed class ClassRecords(
    IClassSessionRepository sessions, IClassOfferingRepository offerings, IClassJoinRepository joins, ITeacherReviewDirectory directory, BookingViews views)
{
    /// <summary>The session as the teacher sees it, from <paramref name="bookings"/> as they stand in this request (changed or not).</summary>
    public async Task<TaughtSessionDetail> TaughtAsync(ClassSession session, IEnumerable<ClassBooking> bookings, CancellationToken cancellationToken)
    {
        var title = (await offerings.FindAsync(session.OfferingId, cancellationToken))?.Title ?? "Class";
        return new TaughtSessionDetail(
            TaughtSessionView.Of(session, title), session.Notes, await views.OfAsync(bookings.OrderBy(b => b.RequestedAt).ToList(), cancellationToken),
            await JoinsAsync(session.Id, cancellationToken));
    }

    /// <summary>The incident with the session's bookings (not requests) as they stand in this request.</summary>
    public async Task<ClassIncidentDetail> IncidentDetailAsync(ClassIncident incident, IEnumerable<ClassBooking> bookings, CancellationToken cancellationToken) =>
        new(await IncidentAsync(incident, cancellationToken),
            await views.OfAsync(bookings.Where(b => b.Status != BookingStatus.Requested).OrderBy(b => b.RequestedAt).ToList(), cancellationToken),
            await JoinsAsync(incident.SessionId, cancellationToken));

    public async Task<IReadOnlyList<SessionJoinView>> JoinsAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        var found = await joins.ForSessionAsync(sessionId, cancellationToken);
        var names = await directory.NamesAsync(found.Select(j => j.UserId).Distinct(), cancellationToken);
        return found.Select(j => new SessionJoinView(
            new ClassPerson(j.UserId, names.TryGetValue(j.UserId, out var n) ? n.Name : "Unknown"), j.Party, NairobiTime.Local(j.JoinedAt))).ToList();
    }

    public async Task<IReadOnlyList<ClassIncidentView>> IncidentsAsync(IReadOnlyList<ClassIncident> incidents, CancellationToken cancellationToken)
    {
        if (incidents.Count == 0)
        {
            return [];
        }

        var titles = (await offerings.FindManyAsync(incidents.Select(i => i.OfferingId).Distinct(), cancellationToken)).ToDictionary(o => o.Id, o => o.Title);
        var starts = (await sessions.FindManyAsync(incidents.Select(i => i.SessionId).Distinct(), cancellationToken)).ToDictionary(s => s.Id, s => s.StartsAt);
        var people = incidents.SelectMany(i => new[] { i.TeacherUserId, i.RaisedByUserId }.Concat(i.ResolvedByUserId is { } r ? [r] : [])).Distinct();
        var names = await directory.NamesAsync(people, cancellationToken);
        ClassPerson Person(Guid id) => new(id, names.TryGetValue(id, out var n) ? n.Name : "Unknown");
        return incidents.Select(i => new ClassIncidentView(
            i.Id, i.Kind, i.Status, i.SessionId, i.OfferingId, titles.GetValueOrDefault(i.OfferingId, "Class"), NairobiTime.Local(starts.GetValueOrDefault(i.SessionId)),
            Person(i.TeacherUserId), i.BookingId, Person(i.RaisedByUserId), i.RaisedBy, i.Description, i.RaisedAt,
            i.ResolvedByUserId is { } by ? Person(by) : null, i.ResolvedAt, i.ResolutionNote)).ToList();
    }

    public async Task<ClassIncidentView> IncidentAsync(ClassIncident incident, CancellationToken cancellationToken) =>
        (await IncidentsAsync([incident], cancellationToken))[0];
}

public static class AttendanceErrors
{
    public static readonly Error NotJoinableYet = Error.Conflict("classes.not_joinable_yet", "You can join from 15 minutes before the class.");

    public static readonly Error ClassOver = Error.Conflict("classes.class_over", "This class has ended.");

    public static readonly Error LinkMissing = Error.Conflict("classes.link_missing", "The teacher hasn't added the joining link yet.");

    public static readonly Error IncidentNotFound = Error.NotFound("classes.incident_not_found", "There is no such incident.");

    public static readonly Error AlreadyReported = Error.Conflict("classes.already_reported", "This missed class has already been reported. Staff are looking into it.");
}

// ---------------------------------------------------------------- joining

/// <summary>
/// The learner (or the guardian who booked) joins a scheduled class through the platform, from 15 minutes before it
/// until it ends: the join is recorded as attendance evidence and the Meet link returned to open.
/// </summary>
public sealed record JoinClass(Guid BookingId) : ICommand<ClassJoinView>;

internal sealed class JoinClassHandler(
    BookingAccess access, IClassSessionRepository sessions, IClassJoinRepository joins, Safeguarding.SafeguardingGate gate, ICurrentUser user, IClock clock)
    : ICommandHandler<JoinClass, ClassJoinView>
{
    public async Task<Result<ClassJoinView>> Handle(JoinClass command, CancellationToken cancellationToken)
    {
        var found = await access.FindAsync(command.BookingId, BookingParty.Learner, cancellationToken);
        if (found.IsFailure)
        {
            return found.Error!;
        }

        var booking = found.Value;
        var now = clock.UtcNow;
        if (booking.Status == BookingStatus.Confirmed)
        {
            return AttendanceErrors.LinkMissing;
        }

        if (booking.Status != BookingStatus.Scheduled)
        {
            return Error.Conflict("classes.booking_not_scheduled", "Only a scheduled class can be joined.");
        }

        if (now < booking.StartsAt - ClassBooking.JoinEarly)
        {
            return AttendanceErrors.NotJoinableYet;
        }

        if (now >= booking.EndsAt)
        {
            return AttendanceErrors.ClassOver;
        }

        if (await sessions.FindAsync(booking.SessionId, cancellationToken) is not { MeetLink: { } link } session)
        {
            return AttendanceErrors.LinkMissing;
        }

        // Nobody goes into a class whose teacher was stopped from teaching.
        if (await gate.IsRestrictedAsync(session.TeacherUserId, RestrictionKind.Teaching, cancellationToken))
        {
            return Error.Conflict("classes.on_hold", "This class isn't going ahead for now. Ask our help desk about another teacher or your credit.");
        }

        joins.Add(ClassJoin.Record(booking.SessionId, booking.Id, user.RequiredUserId, BookingParty.Learner, now));
        return new ClassJoinView(link);
    }
}

/// <summary>The teacher opens their session through the platform, from 30 minutes before it until it ends; the join is recorded.</summary>
public sealed record JoinTaughtSession(Guid SessionId) : ICommand<ClassJoinView>;

internal sealed class JoinTaughtSessionHandler(
    IClassSessionRepository sessions, IClassJoinRepository joins, Safeguarding.SafeguardingGate gate, ICurrentUser user, IClock clock)
    : ICommandHandler<JoinTaughtSession, ClassJoinView>
{
    private static readonly TimeSpan Early = TimeSpan.FromMinutes(30);

    public async Task<Result<ClassJoinView>> Handle(JoinTaughtSession command, CancellationToken cancellationToken)
    {
        var me = user.RequiredUserId;
        if (await sessions.FindAsync(command.SessionId, cancellationToken) is not { } session || session.TeacherUserId != me)
        {
            return BookingErrors.SessionNotFound;
        }

        if (await gate.RefusalAsync(me, RestrictionKind.Teaching, cancellationToken) is { } refused)
        {
            return refused;
        }

        var now = clock.UtcNow;
        if (session.Status != ClassSessionStatus.Open)
        {
            return Error.Conflict("classes.session_cancelled", "This session was cancelled.");
        }

        if (now < session.StartsAt - Early)
        {
            return Error.Conflict("classes.not_joinable_yet", "You can open the session from 30 minutes before it starts.");
        }

        if (now >= session.EndsAt)
        {
            return AttendanceErrors.ClassOver;
        }

        if (session.MeetLink is not { } link)
        {
            return Error.Conflict("classes.link_missing", "Add the Meet link first.");
        }

        joins.Add(ClassJoin.Record(session.Id, null, me, BookingParty.Teacher, now));
        return new ClassJoinView(link);
    }
}

// ---------------------------------------------------------------- teachers: the session, attendance, notes

/// <summary>One of the teacher's sessions with everyone booked in and who joined.</summary>
public sealed record GetTaughtSession(Guid SessionId) : IQuery<TaughtSessionDetail>;

internal sealed class GetTaughtSessionHandler(IClassSessionRepository sessions, IClassBookingRepository bookings, ClassRecords records, ICurrentUser user)
    : IQueryHandler<GetTaughtSession, TaughtSessionDetail>
{
    public async Task<Result<TaughtSessionDetail>> Handle(GetTaughtSession query, CancellationToken cancellationToken)
    {
        if (await sessions.FindAsync(query.SessionId, cancellationToken) is not { } session || session.TeacherUserId != user.RequiredUserId)
        {
            return BookingErrors.SessionNotFound;
        }

        return await records.TaughtAsync(session, await bookings.ForSessionAsync(session.Id, cancellationToken), cancellationToken);
    }
}

/// <summary>
/// The teacher marks attendance after the class starts (spec §5), once per learner, up to 7 days after: present or
/// late completes the booking; absent is a no-show and the credit stays used; excused gives the credit back (O-05).
/// </summary>
[Audited("classes.attendance_mark")]
public sealed record MarkClassAttendance(Guid SessionId, IReadOnlyList<AttendanceMark> Marks) : ICommand<TaughtSessionDetail>;

internal sealed class MarkClassAttendanceHandler(
    IClassSessionRepository sessions, IClassBookingRepository bookings, EntitlementLedger ledger, ClassEarnings earnings, ClassRecords records,
    ICurrentUser user, IAuditTrail audit, IClock clock) : ICommandHandler<MarkClassAttendance, TaughtSessionDetail>
{
    public async Task<Result<TaughtSessionDetail>> Handle(MarkClassAttendance command, CancellationToken cancellationToken)
    {
        var marks = command.Marks ?? [];
        if (marks.Count == 0 || marks.Count > ClassOffering.MaxGroupCapacity || marks.Select(m => m.BookingId).Distinct().Count() != marks.Count)
        {
            return BookingErrors.Invalid("marks", "Mark each learner once.");
        }

        if (await sessions.FindAsync(command.SessionId, cancellationToken) is not { } session || session.TeacherUserId != user.RequiredUserId)
        {
            return BookingErrors.SessionNotFound;
        }

        var now = clock.UtcNow;
        var inSession = (await bookings.InSessionAsync(session.Id, cancellationToken)).ToDictionary(b => b.Id);
        foreach (var mark in marks)
        {
            if (!inSession.TryGetValue(mark.BookingId, out var booking))
            {
                return BookingErrors.Invalid("marks", "Mark only learners booked into this session.");
            }

            var marked = booking.MarkAttendance(mark.Attendance, now);
            if (marked.IsFailure)
            {
                return marked.Error!;
            }

            if (marked.Value)
            {
                await ledger.ReturnAsync(booking.LearnerUserId, EntitlementCatalogue.SessionCredits, booking.CreditTag, cancellationToken);
            }
        }

        await earnings.SettleAsync(session, inSession.Values, cancellationToken);
        audit.Record("classes.attendance_mark", nameof(ClassSession), session.Id.ToString(), after: marks);
        return await records.TaughtAsync(session, inSession.Values, cancellationToken);
    }
}

/// <summary>The teacher's notes on the session, shared with the learners booked in once it's over for them.</summary>
[Audited("classes.session_notes")]
public sealed record SetSessionNotes(Guid SessionId, string? Notes) : ICommand<TaughtSessionDetail>;

internal sealed class SetSessionNotesHandler(
    IClassSessionRepository sessions, IClassBookingRepository bookings, ClassRecords records, ICurrentUser user, IAuditTrail audit, IClock clock)
    : ICommandHandler<SetSessionNotes, TaughtSessionDetail>
{
    public async Task<Result<TaughtSessionDetail>> Handle(SetSessionNotes command, CancellationToken cancellationToken)
    {
        if (await sessions.FindAsync(command.SessionId, cancellationToken) is not { } session || session.TeacherUserId != user.RequiredUserId)
        {
            return BookingErrors.SessionNotFound;
        }

        var set = session.SetNotes(command.Notes, clock.UtcNow);
        if (set.IsFailure)
        {
            return set.Error!;
        }

        audit.Record("classes.session_notes", nameof(ClassSession), session.Id.ToString(), after: new { Length = session.Notes?.Length ?? 0 });
        return await records.TaughtAsync(session, await bookings.ForSessionAsync(session.Id, cancellationToken), cancellationToken);
    }
}

// ---------------------------------------------------------------- learners: feedback

/// <summary>The learner's side rates a class the learner attended (1 to 5, with an optional comment), once, within 14 days.</summary>
[Audited("classes.feedback")]
public sealed record GiveClassFeedback(Guid BookingId, int Rating, string? Comment) : ICommand<ClassBookingView>;

internal sealed class GiveClassFeedbackHandler(BookingAccess access, BookingViews views, IAuditTrail audit, IClock clock)
    : ICommandHandler<GiveClassFeedback, ClassBookingView>
{
    public async Task<Result<ClassBookingView>> Handle(GiveClassFeedback command, CancellationToken cancellationToken)
    {
        var found = await access.FindAsync(command.BookingId, BookingParty.Learner, cancellationToken);
        if (found.IsFailure)
        {
            return found.Error!;
        }

        var booking = found.Value;
        var given = booking.GiveFeedback(command.Rating, command.Comment, clock.UtcNow);
        if (given.IsFailure)
        {
            return given.Error!;
        }

        audit.Record("classes.feedback", nameof(ClassBooking), booking.Id.ToString(), after: new { booking.FeedbackRating });
        return await views.OfAsync(booking, cancellationToken);
    }
}

// ---------------------------------------------------------------- incidents

/// <summary>
/// The learner's side reports that the teacher didn't hold the class, from 15 minutes after its start until 48 hours
/// after it ends. Staff look into it; if they uphold it, the credits come back (O-05).
/// </summary>
[Audited("classes.no_show_report")]
public sealed record ReportTeacherNoShow(Guid BookingId, string? Description) : ICommand<ClassIncidentView>;

internal sealed class ReportTeacherNoShowHandler(
    BookingAccess access, IClassSessionRepository sessions, IClassIncidentRepository incidents, ClassRecords records, ICurrentUser user, IAuditTrail audit, IClock clock)
    : ICommandHandler<ReportTeacherNoShow, ClassIncidentView>
{
    public async Task<Result<ClassIncidentView>> Handle(ReportTeacherNoShow command, CancellationToken cancellationToken)
    {
        var found = await access.FindAsync(command.BookingId, BookingParty.Learner, cancellationToken);
        if (found.IsFailure)
        {
            return found.Error!;
        }

        var booking = found.Value;
        if (booking.Status is not (BookingStatus.Confirmed or BookingStatus.Scheduled or BookingStatus.Completed or BookingStatus.NoShow))
        {
            return Error.Conflict("classes.no_show_not_open", "Only a class the learner had a place in can be reported.");
        }

        if (await sessions.FindAsync(booking.SessionId, cancellationToken) is not { } session)
        {
            return BookingErrors.SessionNotFound;
        }

        if (await incidents.OpenExistsAsync(session.Id, ClassIncidentKind.TeacherNoShow, cancellationToken))
        {
            return AttendanceErrors.AlreadyReported;
        }

        var raised = ClassIncident.Raise(ClassIncidentKind.TeacherNoShow, session, booking.Id, user.RequiredUserId, BookingParty.Learner, command.Description, clock.UtcNow);
        if (raised.IsFailure)
        {
            return raised.Error!;
        }

        incidents.Add(raised.Value);
        audit.Record("classes.no_show_report", nameof(ClassIncident), raised.Value.Id.ToString(), after: new { session.Id, BookingId = booking.Id });
        return await records.IncidentAsync(raised.Value, cancellationToken);
    }
}

/// <summary>Raises a concern about a class for safeguarding: the learner's side from their booking, or the teacher from the session.</summary>
/// <param name="Id">The booking (learner's side) or the session (teacher).</param>
[Audited("classes.concern")]
public sealed record RaiseClassConcern(Guid Id, BookingParty As, string? Description) : ICommand<ClassIncidentView>;

internal sealed class RaiseClassConcernHandler(
    BookingAccess access, IClassSessionRepository sessions, IClassIncidentRepository incidents, ClassRecords records, Safeguarding.ISafeguardingRepository safeguarding,
    IClassMembership membership, ICurrentUser user, IAuditTrail audit, IClock clock)
    : ICommandHandler<RaiseClassConcern, ClassIncidentView>
{
    public async Task<Result<ClassIncidentView>> Handle(RaiseClassConcern command, CancellationToken cancellationToken)
    {
        var me = user.RequiredUserId;
        ClassSession? session;
        Guid? bookingId = null;
        if (command.As == BookingParty.Teacher)
        {
            session = await sessions.FindAsync(command.Id, cancellationToken);
            if (session is null || session.TeacherUserId != me)
            {
                return BookingErrors.SessionNotFound;
            }
        }
        else if (command.As == BookingParty.Learner)
        {
            var found = await access.FindAsync(command.Id, BookingParty.Learner, cancellationToken);
            if (found.IsFailure)
            {
                return found.Error!;
            }

            bookingId = found.Value.Id;
            session = await sessions.FindAsync(found.Value.SessionId, cancellationToken);
            if (session is null)
            {
                return BookingErrors.SessionNotFound;
            }
        }
        else
        {
            return BookingErrors.NotFound;
        }

        var raised = ClassIncident.Raise(ClassIncidentKind.Concern, session, bookingId, me, command.As, command.Description, clock.UtcNow);
        if (raised.IsFailure)
        {
            return raised.Error!;
        }

        incidents.Add(raised.Value);

        // Safeguarding staff work on it with every other concern (P10.5). From the learner's side it is about the teacher.
        safeguarding.Add(Concern.FromClass(
            await safeguarding.NextNumberAsync(cancellationToken), raised.Value.Id, command.As == BookingParty.Learner ? session.TeacherUserId : null,
            await membership.TitleAsync(session.OfferingId, cancellationToken), me, raised.Value.Description, raised.Value.RaisedAt));
        audit.Record("classes.concern", nameof(ClassIncident), raised.Value.Id.ToString(), after: new { SessionId = session.Id, By = command.As });
        return await records.IncidentAsync(raised.Value, cancellationToken);
    }
}

internal static class ClassIncidentAccess
{
    /// <summary>Reported about this person's teaching: nobody sees or settles those about themselves.</summary>
    public static bool IsAbout(ClassIncident incident, Guid userId) => incident.RaisedBy == BookingParty.Learner && incident.TeacherUserId == userId;
}

/// <summary>Class incidents for safeguarding, optionally by status.</summary>
public sealed record ListClassIncidents(ClassIncidentStatus? Status) : IQuery<IReadOnlyList<ClassIncidentView>>;

internal sealed class ListClassIncidentsHandler(IClassIncidentRepository incidents, ClassRecords records, ICurrentUser user)
    : IQueryHandler<ListClassIncidents, IReadOnlyList<ClassIncidentView>>
{
    public async Task<Result<IReadOnlyList<ClassIncidentView>>> Handle(ListClassIncidents query, CancellationToken cancellationToken) =>
        Result.Success(await records.IncidentsAsync(
            (await incidents.ListAsync(query.Status, cancellationToken)).Where(i => !ClassIncidentAccess.IsAbout(i, user.RequiredUserId)).ToList(), cancellationToken));
}

/// <summary>One incident with the session's bookings and who joined.</summary>
public sealed record GetClassIncident(Guid Id) : IQuery<ClassIncidentDetail>;

internal sealed class GetClassIncidentHandler(IClassIncidentRepository incidents, IClassBookingRepository bookings, ClassRecords records, ICurrentUser user)
    : IQueryHandler<GetClassIncident, ClassIncidentDetail>
{
    public async Task<Result<ClassIncidentDetail>> Handle(GetClassIncident query, CancellationToken cancellationToken)
    {
        if (await incidents.FindAsync(query.Id, cancellationToken) is not { } incident || ClassIncidentAccess.IsAbout(incident, user.RequiredUserId))
        {
            return AttendanceErrors.IncidentNotFound;
        }

        return await records.IncidentDetailAsync(incident, await bookings.ForSessionAsync(incident.SessionId, cancellationToken), cancellationToken);
    }
}

/// <summary>
/// Upholds or dismisses an incident, with a note. Upholding a teacher no-show ends every place in the session and
/// returns any credits used (O-05), whatever attendance was marked.
/// </summary>
[Audited("classes.incident_resolve")]
public sealed record ResolveClassIncident(Guid Id, bool Upheld, string? Note) : ICommand<ClassIncidentDetail>;

internal sealed class ResolveClassIncidentHandler(
    IClassIncidentRepository incidents, IClassBookingRepository bookings, IClassSessionRepository sessions, EntitlementLedger ledger, ClassEarnings earnings,
    ClassRecords records, Safeguarding.ISafeguardingRepository safeguarding, ICurrentUser user, IAuditTrail audit, IClock clock) : ICommandHandler<ResolveClassIncident, ClassIncidentDetail>
{
    public async Task<Result<ClassIncidentDetail>> Handle(ResolveClassIncident command, CancellationToken cancellationToken)
    {
        if (!user.HasPermission(Permissions.Safeguarding.Incidents) || await incidents.FindAsync(command.Id, cancellationToken) is not { } incident
            || ClassIncidentAccess.IsAbout(incident, user.RequiredUserId))
        {
            return AttendanceErrors.IncidentNotFound;
        }

        var now = clock.UtcNow;
        var resolved = incident.Resolve(command.Upheld, user.RequiredUserId, command.Note, now);
        if (resolved.IsFailure)
        {
            return resolved.Error!;
        }

        // The same concern in the safeguarding workspace (P10.5); already closed there is fine.
        if (await safeguarding.FindByIncidentAsync(incident.Id, cancellationToken) is { } concern)
        {
            concern.Close(command.Upheld ? ConcernOutcome.ActionTaken : ConcernOutcome.NoActionNeeded, incident.ResolutionNote!, user.RequiredUserId, now);
        }

        var returned = 0;
        var inSession = await bookings.InSessionAsync(incident.SessionId, cancellationToken);
        if (command.Upheld && incident.Kind == ClassIncidentKind.TeacherNoShow)
        {
            foreach (var booking in inSession)
            {
                if (booking.EndForTeacherNoShow(now))
                {
                    await ledger.ReturnAsync(booking.LearnerUserId, EntitlementCatalogue.SessionCredits, booking.CreditTag, cancellationToken);
                    returned++;
                }
            }

            // The teacher earns nothing for a class they didn't hold (D-035).
            if (await sessions.FindAsync(incident.SessionId, cancellationToken) is { } session)
            {
                await earnings.SettleAsync(session, inSession, cancellationToken);
            }
        }

        audit.Record("classes.incident_resolve", nameof(ClassIncident), incident.Id.ToString(), after: new { incident.Status, incident.ResolutionNote, CreditsReturned = returned });
        return await records.IncidentDetailAsync(incident, inSession, cancellationToken);
    }
}
