using System.Globalization;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Identity;
using Phronesis.Application.Notifications;
using Phronesis.Domain.Classes;
using Phronesis.Domain.Common;
using Phronesis.Domain.Notifications;
using EmailAddress = Phronesis.Application.Abstractions.EmailAddress;
using User = Phronesis.Domain.Identity.User;

namespace Phronesis.Application.Classes;

/// <summary>Whose page a class email's button opens.</summary>
public enum ClassPageFor
{
    /// <summary>The learner's own booking page.</summary>
    Learner,

    /// <summary>The guardian's page for a booking they made for a linked learner.</summary>
    Guardian,

    /// <summary>The teacher's booking page (requests and one-to-one classes).</summary>
    Teacher,

    /// <summary>The teacher's session page (where the Meet link is added).</summary>
    TeacherSession,

    /// <summary>The class incident in the Staff Console (safeguarding).</summary>
    StaffIncident,

    /// <summary>The teacher's earnings in the Teacher Arena.</summary>
    TeacherEarnings,

    /// <summary>A class's questions, as its teacher sees them (P9.4); the page id is the class.</summary>
    TeacherQuestions,

    /// <summary>A class's questions, as a learner in it sees them.</summary>
    LearnerQuestions,

    /// <summary>A class's questions, as a guardian who booked a place sees them.</summary>
    GuardianQuestions,
}

/// <param name="After">A paragraph after the message (what happens next).</param>
/// <param name="NoteIntro">Introduces <paramref name="Note"/>, words someone wrote (a reason, a learner's note), quoted.</param>
/// <param name="PageId">The booking, or for <see cref="ClassPageFor.TeacherSession"/> the session, the button opens.</param>
public sealed record ClassNotice(string Subject, string Message, string? After, string? NoteIntro, string? Note, string Button, ClassPageFor Page, Guid PageId)
{
    /// <summary>The page in the web app the notice opens.</summary>
    public string Path => Page switch
    {
        ClassPageFor.Learner => $"/learn/classes/bookings/{PageId}",
        ClassPageFor.Guardian => $"/family/classes/bookings/{PageId}",
        ClassPageFor.Teacher => $"/teach/classes/bookings/{PageId}",
        ClassPageFor.StaffIncident => $"/staff/classes/incidents/{PageId}",
        ClassPageFor.TeacherEarnings => "/teach/earnings",
        ClassPageFor.TeacherQuestions => $"/teach/classes/{PageId}/questions",
        ClassPageFor.LearnerQuestions => $"/learn/classes/{PageId}/questions",
        ClassPageFor.GuardianQuestions => $"/family/classes/{PageId}/questions",
        _ => $"/teach/classes/sessions/{PageId}",
    };
}

/// <summary>Class emails (Razor template in Infrastructure). Sent from outbox handlers only.</summary>
public interface IClassEmails
{
    Task SendAsync(EmailAddress to, ClassNotice notice, CancellationToken cancellationToken);
}

/// <summary>
/// After commit (P8.5): tells the people involved when a class is requested, confirmed, declined, cancelled or moved,
/// when its joining link is ready, and before it starts. Learners are told on their own account and, when a guardian
/// booked for them, so is the guardian. The Meet link itself is never emailed: people join from the class page.
/// </summary>
internal sealed class TellPeopleAboutClasses(
    IClassBookingRepository bookings, IClassSessionRepository sessions, IClassOfferingRepository offerings, IClassIncidentRepository incidents,
    ISafeguardingContacts safeguarding, IIdentityRepository identity, IClassEmails emails, INotifier notifier)
    : IDomainEventHandler<ClassBookingRequested>, IDomainEventHandler<ClassBookingConfirmed>, IDomainEventHandler<ClassBookingCancelled>,
      IDomainEventHandler<ClassBookingMoved>, IDomainEventHandler<ClassSessionMoved>, IDomainEventHandler<ClassSessionCancelled>,
      IDomainEventHandler<ClassMeetLinkSet>, IDomainEventHandler<ClassReminderDue>, IDomainEventHandler<ClassAttendanceMarked>,
      IDomainEventHandler<ClassIncidentRaised>, IDomainEventHandler<ClassIncidentResolved>, IDomainEventHandler<TeacherPayoutRecorded>
{
    private const string Staff = "Phronesis staff";

    /// <summary>The event being handled; notices are keyed by it.</summary>
    private IDomainEvent? _cause;

    /// <summary>"Tuesday 16 December at 16:00 (Nairobi time)".</summary>
    internal static string When(DateTimeOffset at) => $"{Day(at)} (Nairobi time)";

    private static string Day(DateTimeOffset at) => NairobiTime.Local(at).ToString("dddd d MMMM 'at' HH:mm", CultureInfo.InvariantCulture);

    public async Task Handle(ClassBookingRequested domainEvent, CancellationToken cancellationToken)
    {
        _cause = domainEvent;
        // Group places are confirmed at once; only one-to-one requests wait for the teacher.
        if (domainEvent.Kind != ClassKind.OneToOne
            || await bookings.FindAsync(domainEvent.BookingId, cancellationToken) is not { Status: BookingStatus.Requested } booking)
        {
            return;
        }

        var title = await TitleAsync(booking.OfferingId, cancellationToken);
        var learner = await NameAsync(booking.LearnerUserId, cancellationToken);
        await ToAsync(booking.TeacherUserId, new ClassNotice(
            $"Class request: {title}",
            $"{learner} would like a one-to-one class, {title}, on {When(booking.StartsAt)}.",
            booking.ExpiresAt is { } by ? $"Confirm or decline it by {When(by)}, or the request lapses." : null,
            booking.Note is null ? null : "They would like to cover:",
            booking.Note,
            "Review the request",
            ClassPageFor.Teacher,
            booking.Id), cancellationToken);
    }

    public async Task Handle(ClassBookingConfirmed domainEvent, CancellationToken cancellationToken)
    {
        _cause = domainEvent;
        if (await bookings.FindAsync(domainEvent.BookingId, cancellationToken) is not { IsActive: true } booking)
        {
            return;
        }

        var title = await TitleAsync(booking.OfferingId, cancellationToken);
        var teacher = await NameAsync(booking.TeacherUserId, cancellationToken);
        var until = When(booking.StartsAt - ClassBooking.FreeCancellationNotice);
        var after = booking.Kind == ClassKind.OneToOne
            ? $"{teacher} confirmed it, and one session credit was used. You can cancel or move it until {until} and keep the credit."
            : $"You can cancel or move it until {until}.";
        var link = await LinkReadyAsync(booking.SessionId, cancellationToken)
            ? "The joining link is ready on the class page."
            : "The joining link will be on the class page once the teacher adds it.";
        await ToLearnerSideAsync(booking, (r, page) => new ClassNotice(
            $"Class confirmed: {title}",
            $"{r.Whose} place in {title} on {When(booking.StartsAt)} is confirmed.",
            $"{after} {link}",
            null,
            null,
            "Open the class",
            page,
            booking.Id), cancellationToken);
    }

    public async Task Handle(ClassBookingCancelled domainEvent, CancellationToken cancellationToken)
    {
        _cause = domainEvent;
        if (await bookings.FindAsync(domainEvent.BookingId, cancellationToken) is not { } booking)
        {
            return;
        }

        var title = await TitleAsync(booking.OfferingId, cancellationToken);
        var when = When(booking.StartsAt);
        var teacher = await NameAsync(booking.TeacherUserId, cancellationToken);
        var learner = await NameAsync(booking.LearnerUserId, cancellationToken);
        var credit = booking.CreditReturned ? "The session credit has been returned." : domainEvent.WasConfirmed ? null : "No credit was used.";

        if (domainEvent.By != BookingParty.Learner)
        {
            await ToLearnerSideAsync(booking, (r, page) => domainEvent.By switch
            {
                BookingParty.System => new ClassNotice(
                    $"Request lapsed: {title}",
                    $"{teacher} didn't confirm {r.WhoseMid} request for {title} on {when} in time, so it has lapsed.",
                    $"{credit} You can ask for another time.".Trim(),
                    null,
                    null,
                    "Find another time",
                    page,
                    booking.Id),
                _ when booking.TeacherNoShow => new ClassNotice(
                    $"Class not held: {title}",
                    $"{r.Whose} class, {title}, on {when} is recorded as not held by the teacher.",
                    credit,
                    null,
                    null,
                    "Find another class",
                    page,
                    booking.Id),
                BookingParty.Teacher when !domainEvent.WasConfirmed => new ClassNotice(
                    $"Request declined: {title}",
                    $"{teacher} can't take {r.WhoseMid} class, {title}, on {when}.",
                    credit,
                    $"{teacher} wrote:",
                    domainEvent.Reason,
                    "Find another time",
                    page,
                    booking.Id),
                _ => new ClassNotice(
                    $"Class cancelled: {title}",
                    $"{r.Whose} class, {title}, on {when} has been cancelled by {(domainEvent.By == BookingParty.Teacher ? teacher : Staff)}.",
                    credit,
                    "The reason given:",
                    domainEvent.Reason,
                    "Open the class",
                    page,
                    booking.Id),
            }, cancellationToken);
        }

        // Teachers hear about their one-to-one classes; group places come and go without telling them.
        if (domainEvent.By == BookingParty.Teacher || booking.Kind != ClassKind.OneToOne)
        {
            return;
        }

        var own = domainEvent.Reason is ClassBooking.WithdrawnReason or ClassBooking.CancelledByLearnerReason ? null : domainEvent.Reason;
        var notice = domainEvent.By switch
        {
            BookingParty.System => new ClassNotice(
                $"Request lapsed: {title}",
                $"The request from {learner} for {title} on {when} lapsed because it wasn't confirmed in time.",
                "The time is free again.",
                null,
                null,
                "Open your bookings",
                ClassPageFor.Teacher,
                booking.Id),
            BookingParty.Staff => new ClassNotice(
                $"Class cancelled: {title}",
                $"{Staff} cancelled {title} with {learner} on {when}.",
                "The time is free again.",
                "The reason given:",
                domainEvent.Reason,
                "Open the booking",
                ClassPageFor.Teacher,
                booking.Id),
            _ when !domainEvent.WasConfirmed => new ClassNotice(
                $"Request withdrawn: {title}",
                $"{learner} withdrew the request for {title} on {when}.",
                "The time is free again.",
                own is null ? null : "Their reason:",
                own,
                "Open the booking",
                ClassPageFor.Teacher,
                booking.Id),
            _ => new ClassNotice(
                $"Class cancelled: {title}",
                $"{learner} cancelled {title} on {when}.",
                "The time is free again.",
                own is null ? null : "Their reason:",
                own,
                "Open the booking",
                ClassPageFor.Teacher,
                booking.Id),
        };
        await ToAsync(booking.TeacherUserId, notice, cancellationToken);
    }

    public async Task Handle(ClassBookingMoved domainEvent, CancellationToken cancellationToken)
    {
        _cause = domainEvent;
        if (await bookings.FindAsync(domainEvent.BookingId, cancellationToken) is not { IsActive: true } booking)
        {
            return;
        }

        var title = await TitleAsync(booking.OfferingId, cancellationToken);
        var (from, to) = (When(domainEvent.From), When(domainEvent.To));
        if (domainEvent.By != BookingParty.Learner)
        {
            var by = domainEvent.By == BookingParty.Teacher ? await NameAsync(booking.TeacherUserId, cancellationToken) : Staff;
            await ToLearnerSideAsync(booking, (r, page) => new ClassNotice(
                $"Class moved: {title}",
                $"{by} moved {r.WhoseMid} class, {title}, from {from} to {to}.",
                "Your credit and place are kept. If the new time doesn't suit you, you can cancel it from the class page.",
                null,
                null,
                "Open the class",
                page,
                booking.Id), cancellationToken);
        }

        if (domainEvent.By != BookingParty.Teacher && booking.Kind == ClassKind.OneToOne)
        {
            var learner = await NameAsync(booking.LearnerUserId, cancellationToken);
            var by = domainEvent.By == BookingParty.Staff ? Staff : learner;
            await ToAsync(booking.TeacherUserId, new ClassNotice(
                $"Class moved: {title}",
                $"{by} moved {title} with {learner} from {from} to {to}.",
                "The old time is free again.",
                null,
                null,
                "Open the booking",
                ClassPageFor.Teacher,
                booking.Id), cancellationToken);
        }
    }

    public async Task Handle(ClassSessionMoved domainEvent, CancellationToken cancellationToken)
    {
        _cause = domainEvent;
        // A one-to-one session moves with its booking, which says so itself.
        if (domainEvent.Kind != ClassKind.Group)
        {
            return;
        }

        var title = await TitleAsync(domainEvent.OfferingId, cancellationToken);
        var (from, to) = (When(domainEvent.From), When(domainEvent.To));
        var held = await HeldAsync(domainEvent.SessionId, cancellationToken);
        foreach (var booking in held)
        {
            await ToLearnerSideAsync(booking, (r, page) => new ClassNotice(
                $"Class moved: {title}",
                $"{Staff} moved the {title} session {r.WhoIs} booked into from {from} to {to}.",
                "Your place is kept. If the new time doesn't suit you, you can cancel it from the class page.",
                null,
                null,
                "Open the class",
                page,
                booking.Id), cancellationToken);
        }

        await ToAsync(domainEvent.TeacherUserId, new ClassNotice(
            $"Session moved: {title}",
            $"{Staff} moved your {title} session from {from} to {to}.",
            held.Count == 1 ? "The learner booked in has been told." : $"The {held.Count} learners booked in have been told.",
            null,
            null,
            "Open the session",
            ClassPageFor.TeacherSession,
            domainEvent.SessionId), cancellationToken);
    }

    public async Task Handle(ClassSessionCancelled domainEvent, CancellationToken cancellationToken)
    {
        _cause = domainEvent;
        // Learners hear through their own cancelled bookings; a one-to-one teacher hears through the booking too.
        if (domainEvent.Kind != ClassKind.Group)
        {
            return;
        }

        var title = await TitleAsync(domainEvent.OfferingId, cancellationToken);
        await ToAsync(domainEvent.TeacherUserId, new ClassNotice(
            $"Session cancelled: {title}",
            $"{Staff} cancelled your {title} session on {When(domainEvent.StartsAt)}.",
            "Everyone booked in has been told, and their places have ended.",
            "The reason given:",
            domainEvent.Reason,
            "Open your sessions",
            ClassPageFor.TeacherSession,
            domainEvent.SessionId), cancellationToken);
    }

    public async Task Handle(ClassMeetLinkSet domainEvent, CancellationToken cancellationToken)
    {
        _cause = domainEvent;
        if (await sessions.FindAsync(domainEvent.SessionId, cancellationToken) is not { Status: ClassSessionStatus.Open, MeetLink: not null } session)
        {
            return;
        }

        var title = await TitleAsync(session.OfferingId, cancellationToken);
        var when = When(session.StartsAt);
        foreach (var booking in await HeldAsync(session.Id, cancellationToken))
        {
            await ToLearnerSideAsync(booking, (r, page) => new ClassNotice(
                domainEvent.First ? $"Joining link ready: {title}" : $"Joining link changed: {title}",
                domainEvent.First
                    ? $"The joining link for {r.WhoseMid} class, {title}, on {when} is ready."
                    : $"The joining link for {r.WhoseMid} class, {title}, on {when} has changed.",
                "Join from the class page when it's time.",
                null,
                null,
                "Open the class",
                page,
                booking.Id), cancellationToken);
        }

        if (domainEvent.By != session.TeacherUserId)
        {
            await ToAsync(session.TeacherUserId, new ClassNotice(
                $"Meet link {(domainEvent.First ? "added" : "changed")}: {title}",
                $"{Staff} {(domainEvent.First ? "added" : "changed")} the Meet link for your {title} session on {when}.",
                "Use this link when you teach the session.",
                null,
                null,
                "Open the session",
                ClassPageFor.TeacherSession,
                session.Id), cancellationToken);
        }
    }

    public async Task Handle(ClassReminderDue domainEvent, CancellationToken cancellationToken)
    {
        _cause = domainEvent;
        // A session moved or reminded again since is reminded for its new time instead.
        if (await sessions.FindAsync(domainEvent.SessionId, cancellationToken) is not { Status: ClassSessionStatus.Open } session
            || session.LastReminder != domainEvent.Stage
            || session.StartsAt <= domainEvent.At)
        {
            return;
        }

        var held = await HeldAsync(session.Id, cancellationToken);
        if (held.Count == 0)
        {
            return;
        }

        var title = await TitleAsync(session.OfferingId, cancellationToken);
        var teacher = await NameAsync(session.TeacherUserId, cancellationToken);
        var when = When(session.StartsAt);
        var missing = session.MeetLink is null;
        foreach (var booking in held)
        {
            await ToLearnerSideAsync(booking, (r, page) => new ClassNotice(
                $"Reminder: {title}, {Day(session.StartsAt)}",
                $"{r.Whose} class, {title} with {teacher}, starts on {when}.",
                missing
                    ? "The teacher hasn't added the joining link yet. It will be on the class page as soon as they do."
                    : "Join from the class page when it's time.",
                null,
                null,
                "Open the class",
                page,
                booking.Id), cancellationToken);
        }

        var booked = held.Count == 1 ? "1 learner is" : $"{held.Count} learners are";
        await ToAsync(session.TeacherUserId, missing
            ? new ClassNotice(
                $"Add the Meet link: {title}, {Day(session.StartsAt)}",
                $"{title} starts on {when} and has no Meet link yet. {booked} booked in and can't join until you add one.",
                "Create a Google Meet and paste its link on the session page.",
                null,
                null,
                "Add the link",
                ClassPageFor.TeacherSession,
                session.Id)
            : new ClassNotice(
                $"Reminder: {title}, {Day(session.StartsAt)}",
                $"{title} starts on {when}. {booked} booked in.",
                "Join from the session page when it's time.",
                null,
                null,
                "Open the session",
                ClassPageFor.TeacherSession,
                session.Id), cancellationToken);
    }

    public async Task Handle(ClassAttendanceMarked domainEvent, CancellationToken cancellationToken)
    {
        _cause = domainEvent;
        if (await bookings.FindAsync(domainEvent.BookingId, cancellationToken) is not { Attendance: not null } booking)
        {
            return;
        }

        var title = await TitleAsync(booking.OfferingId, cancellationToken);
        var when = When(booking.StartsAt);
        var reportUntil = When(booking.EndsAt + ClassIncident.ReportWithin);
        await ToLearnerSideAsync(booking, (r, page) => domainEvent.Attendance switch
        {
            Attendance.Absent => new ClassNotice(
                $"Marked absent: {title}",
                $"{r.Whose} class, {title}, on {when} was marked as missed.",
                $"Under the class rules the session credit is used. If the teacher didn't hold the class, report it from the class page by {reportUntil}.",
                null,
                null,
                "Open the class",
                page,
                booking.Id),
            Attendance.Excused => new ClassNotice(
                $"Absence excused: {title}",
                $"The teacher excused {r.WhoseMid} absence from {title} on {when}.",
                domainEvent.CreditReturned ? "The session credit has been returned." : null,
                null,
                null,
                "Open the class",
                page,
                booking.Id),
            _ => new ClassNotice(
                $"How was it? {title}",
                $"{r.Whose} class, {title}, on {when} is marked as attended.",
                $"You can rate it until {When(booking.EndsAt + ClassBooking.FeedbackWindow)}. Ratings go to the teacher and Phronesis, and are never published. The teacher's notes, if any, are on the class page.",
                null,
                null,
                "Rate the class",
                page,
                booking.Id),
        }, cancellationToken);
    }

    public async Task Handle(ClassIncidentRaised domainEvent, CancellationToken cancellationToken)
    {
        _cause = domainEvent;
        if (await incidents.FindAsync(domainEvent.IncidentId, cancellationToken) is not { } incident)
        {
            return;
        }

        var title = await TitleAsync(incident.OfferingId, cancellationToken);
        var teacher = await NameAsync(incident.TeacherUserId, cancellationToken);
        var raiser = await NameAsync(incident.RaisedByUserId, cancellationToken);
        var starts = (await sessions.FindAsync(incident.SessionId, cancellationToken))?.StartsAt;
        var on = starts is { } at ? $" on {When(at)}" : string.Empty;
        var who = incident.RaisedBy == BookingParty.Teacher ? $"{raiser}, the teacher," : $"{raiser}, for the learner,";
        var notice = incident.Kind == ClassIncidentKind.TeacherNoShow
            ? new ClassNotice(
                $"Missed class reported: {title}",
                $"{who} reports that {teacher} didn't hold {title}{on}.",
                "Check who joined, then uphold the report (the learners' credits come back) or dismiss it.",
                "They wrote:",
                incident.Description,
                "Open the incident",
                ClassPageFor.StaffIncident,
                incident.Id)
            : new ClassNotice(
                $"Class concern raised: {title}",
                $"{who} raised a concern about {title} with {teacher}{on}.",
                "Look into it and record what you find.",
                "They wrote:",
                incident.Description,
                "Open the incident",
                ClassPageFor.StaffIncident,
                incident.Id);
        foreach (var (userId, email) in await safeguarding.IncidentHandlersAsync(cancellationToken))
        {
            await SendAsync(userId, email, notice, cancellationToken);
        }
    }

    public async Task Handle(ClassIncidentResolved domainEvent, CancellationToken cancellationToken)
    {
        _cause = domainEvent;
        if (await incidents.FindAsync(domainEvent.IncidentId, cancellationToken) is not { ResolutionNote: { } note } incident)
        {
            return;
        }

        var title = await TitleAsync(incident.OfferingId, cancellationToken);
        var what = incident.Kind == ClassIncidentKind.TeacherNoShow ? "missed class" : "concern";
        var outcome = domainEvent.Upheld
            ? incident.Kind == ClassIncidentKind.TeacherNoShow
                ? "We upheld it: the class is recorded as not held, and any session credits used for it have been returned."
                : "We looked into it and upheld it."
            : "We looked into it and closed it without further action.";
        var (page, pageId) = incident.BookingId is { } booking ? (ClassPageFor.Learner, booking) : (ClassPageFor.TeacherSession, incident.SessionId);
        if (incident.BookingId is { } id && await bookings.FindAsync(id, cancellationToken) is { } b && b.LearnerUserId != incident.RaisedByUserId)
        {
            page = ClassPageFor.Guardian;
        }

        await ToAsync(incident.RaisedByUserId, new ClassNotice(
            $"Your {what} report: {title}",
            $"Thank you for reporting the {what} about {title}. {outcome}",
            null,
            "Our note:",
            note,
            "Open the class",
            page,
            pageId), cancellationToken);

        if (domainEvent.Upheld && incident.Kind == ClassIncidentKind.TeacherNoShow)
        {
            await ToAsync(incident.TeacherUserId, new ClassNotice(
                $"Missed class recorded: {title}",
                $"A report that you didn't hold {title} was upheld after review. The class is recorded as not held and the learners' credits have been returned.",
                "If you think this is wrong, contact Phronesis support.",
                "The reviewer's note:",
                note,
                "Open the session",
                ClassPageFor.TeacherSession,
                incident.SessionId), cancellationToken);
        }
    }

    public async Task Handle(TeacherPayoutRecorded domainEvent, CancellationToken cancellationToken)
    {
        _cause = domainEvent;
        await ToAsync(domainEvent.TeacherUserId, new ClassNotice(
            $"Payout recorded: KES {domainEvent.Amount.ToString("#,##0.00", CultureInfo.InvariantCulture)}",
            $"Phronesis finance has recorded a payment to you of KES {domainEvent.Amount.ToString("#,##0.00", CultureInfo.InvariantCulture)} for your classes.",
            "The classes it covers are marked as paid in your earnings, with the payment reference.",
            null,
            null,
            "Open your earnings",
            ClassPageFor.TeacherEarnings,
            domainEvent.PayoutId), cancellationToken);
    }

    // ---------------------------------------------------------------- helpers

    private async Task<string> TitleAsync(Guid offeringId, CancellationToken cancellationToken) =>
        (await offerings.FindAsync(offeringId, cancellationToken))?.Title ?? "your class";

    private async Task<string> NameAsync(Guid userId, CancellationToken cancellationToken) =>
        (await identity.FindUserAsync(userId, cancellationToken))?.DisplayName ?? "Someone";

    private async Task<bool> LinkReadyAsync(Guid sessionId, CancellationToken cancellationToken) =>
        (await sessions.FindAsync(sessionId, cancellationToken))?.MeetLink is not null;

    /// <summary>The bookings in the session that hold a place.</summary>
    private async Task<IReadOnlyList<ClassBooking>> HeldAsync(Guid sessionId, CancellationToken cancellationToken) =>
        (await bookings.ActiveForSessionAsync(sessionId, cancellationToken)).Where(b => b.Status is BookingStatus.Confirmed or BookingStatus.Scheduled).ToList();

    private async Task ToAsync(Guid userId, ClassNotice notice, CancellationToken cancellationToken)
    {
        if (await identity.FindUserAsync(userId, cancellationToken) is { } user)
        {
            await SendAsync(user.Id, Address(user), notice, cancellationToken);
        }
    }

    /// <summary>
    /// Tells the learner, and the guardian who booked for them if it wasn't the learner. <paramref name="notice"/> gets
    /// who is reading (to say "your class" or "Amina's class") and the page to open.
    /// </summary>
    private async Task ToLearnerSideAsync(ClassBooking booking, Func<Reader, ClassPageFor, ClassNotice> notice, CancellationToken cancellationToken)
    {
        var learner = await identity.FindUserAsync(booking.LearnerUserId, cancellationToken);
        if (learner is not null)
        {
            await SendAsync(learner.Id, Address(learner), notice(new Reader(null), ClassPageFor.Learner), cancellationToken);
        }

        if (booking.BookedByUserId != booking.LearnerUserId && await identity.FindUserAsync(booking.BookedByUserId, cancellationToken) is { } guardian)
        {
            await SendAsync(guardian.Id, Address(guardian), notice(new Reader(learner?.DisplayName ?? "your learner"), ClassPageFor.Guardian), cancellationToken);
        }
    }

    private static EmailAddress Address(User user) => new(user.Email, user.DisplayName);

    /// <summary>
    /// Puts the notice in the person's inbox and emails it as they chose (P9.1). Keyed by the event, the person and the
    /// page, so a retry doesn't repeat it and a guardian with two learners in one session hears about each.
    /// </summary>
    private Task SendAsync(Guid userId, EmailAddress to, ClassNotice notice, CancellationToken cancellationToken)
    {
        var cause = _cause ?? throw new InvalidOperationException("Class notices are sent while handling an event.");
        var name = EventName(cause);
        var topic = notice.Page switch
        {
            ClassPageFor.StaffIncident => NotificationTopic.Safeguarding,
            ClassPageFor.TeacherEarnings => NotificationTopic.Teaching,
            _ => NotificationTopic.Classes,
        };
        return notifier.NotifyAsync(
            new UserNotice(userId, topic, name, $"{UserNotice.KeyFor(cause, name)}:{notice.PageId:N}", notice.Subject, notice.Message, notice.Path),
            ct => emails.SendAsync(to, notice, ct),
            cancellationToken);
    }

    /// <summary>"classes.booking_confirmed" for <see cref="ClassBookingConfirmed"/>; "classes.payout_recorded" for <see cref="TeacherPayoutRecorded"/>.</summary>
    internal static string EventName(IDomainEvent domainEvent)
    {
        var type = domainEvent.GetType().Name;
        var bare = type.StartsWith("Class", StringComparison.Ordinal) ? type[5..] : type.StartsWith("Teacher", StringComparison.Ordinal) ? type[7..] : type;
        return "classes." + string.Concat(bare.Select((c, i) => i > 0 && char.IsUpper(c) ? "_" + char.ToLowerInvariant(c) : char.ToLowerInvariant(c).ToString()));
    }

    /// <summary>Who an email about a learner's class is for: the learner, or a guardian reading about <paramref name="Learner"/>.</summary>
    internal sealed record Reader(string? Learner)
    {
        /// <summary>"Your" or "Amina's", to start a sentence.</summary>
        public string Whose => Learner is null ? "Your" : $"{Learner}'s";

        /// <summary>"your" or "Amina's", inside a sentence.</summary>
        public string WhoseMid => Learner is null ? "your" : $"{Learner}'s";

        /// <summary>"you are" or "Amina is".</summary>
        public string WhoIs => Learner is null ? "you are" : $"{Learner} is";
    }
}
