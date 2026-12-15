using System.Text.RegularExpressions;
using Phronesis.Domain.Common;

namespace Phronesis.Domain.Classes;

public enum ClassSessionStatus
{
    Open,
    Cancelled,
}

/// <summary>The reminders sent before a session, in order (P8.5). A session remembers the latest one sent.</summary>
public enum ClassReminder
{
    None = 0,

    /// <summary>24 hours before.</summary>
    DayBefore = 1,

    /// <summary>2 hours before.</summary>
    TwoHours = 2,

    /// <summary>15 minutes before.</summary>
    FifteenMinutes = 3,
}

/// <summary>Google Meet links entered by hand (P8.5): only <c>https://meet.google.com/abc-defg-hij</c>, kept in that form.</summary>
public static partial class MeetLinks
{
    public const int MaxLength = 64;

    public static Result<string> Parse(string? link)
    {
        var text = link?.Trim() ?? string.Empty;
        if (!text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !text.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            text = "https://" + text;
        }

        if (text.Length <= MaxLength * 2
            && Uri.TryCreate(text, UriKind.Absolute, out var uri)
            && uri.Host.Equals("meet.google.com", StringComparison.OrdinalIgnoreCase)
            && uri.IsDefaultPort
            && string.IsNullOrEmpty(uri.UserInfo))
        {
            var code = uri.AbsolutePath.Trim('/').ToLowerInvariant();
            if (Code().IsMatch(code))
            {
                return $"https://meet.google.com/{code}";
            }
        }

        return Result.Failure<string>(new ValidationError(new Dictionary<string, string[]>
        {
            ["meetLink"] = ["Paste the Google Meet link, like https://meet.google.com/abc-defg-hij."],
        }));
    }

    [GeneratedRegex("^[a-z]{3}-[a-z]{4}-[a-z]{3}$", RegexOptions.CultureInvariant)]
    private static partial Regex Code();
}

/// <summary>
/// One sitting of a class at a set time (P8.3). Staff schedule group sessions; a one-to-one session is made when a
/// learner asks for a time. Seats are taken as bookings are confirmed and never beyond capacity: callers lock the
/// session row while taking one, and the database refuses more seats than places.
/// </summary>
public sealed class ClassSession : AggregateRoot
{
    private ClassSession()
    {
    }

    public Guid OfferingId { get; private set; }

    public ClassKind Kind { get; private set; }

    public Guid TeacherUserId { get; private set; }

    public DateTimeOffset StartsAt { get; private set; }

    public DateTimeOffset EndsAt { get; private set; }

    public int Capacity { get; private set; }

    public int SeatsTaken { get; private set; }

    public int SeatsLeft => Capacity - SeatsTaken;

    public ClassSessionStatus Status { get; private set; }

    public Guid CreatedByUserId { get; private set; }

    /// <summary>Where the class meets, once the teacher (or staff) add it. Shown only to people booked in.</summary>
    public string? MeetLink { get; private set; }

    public DateTimeOffset? MeetLinkSetAt { get; private set; }

    /// <summary>The latest reminder sent for the current start time.</summary>
    public ClassReminder LastReminder { get; private set; }

    /// <summary>The teacher's notes on the session (what was covered, what to practise), shared with the learners booked in.</summary>
    public string? Notes { get; private set; }

    public DateTimeOffset? NotesUpdatedAt { get; private set; }

    /// <summary>A sitting of a published class with a teacher, at <paramref name="startsAt"/> for the class's length.</summary>
    public static Result<ClassSession> For(ClassOffering offering, DateTimeOffset startsAt, Guid createdBy, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(offering);
        if (!offering.IsPublished || offering.TeacherUserId is not { } teacher)
        {
            return Result.Failure<ClassSession>(Error.Conflict("classes.offering_not_published", "Only a published class with a teacher can be booked or scheduled."));
        }

        var local = NairobiTime.Local(startsAt);
        if (startsAt <= now || local.Minute % 15 != 0 || local.Second != 0 || local.Millisecond != 0)
        {
            return Result.Failure<ClassSession>(new ValidationError(new Dictionary<string, string[]>
            {
                ["startsAt"] = ["Choose a time ahead, on a quarter hour."],
            }));
        }

        return new ClassSession
        {
            OfferingId = offering.Id,
            Kind = offering.Kind,
            TeacherUserId = teacher,
            StartsAt = startsAt.ToUniversalTime(),
            EndsAt = startsAt.ToUniversalTime().AddMinutes(offering.DurationMinutes),
            Capacity = offering.Capacity,
            Status = ClassSessionStatus.Open,
            CreatedByUserId = createdBy,
        };
    }

    public bool Overlaps(DateTimeOffset start, DateTimeOffset end) => StartsAt < end && start < EndsAt;

    /// <summary>Takes one place. The caller holds the session's row lock.</summary>
    public Result TakeSeat()
    {
        if (Status != ClassSessionStatus.Open)
        {
            return Result.Failure(Error.Conflict("classes.session_cancelled", "This session was cancelled."));
        }

        if (SeatsTaken >= Capacity)
        {
            return Result.Failure(Error.Conflict("classes.session_full", "This session is full."));
        }

        SeatsTaken++;
        return Result.Success();
    }

    /// <summary>Gives a place back when a confirmed booking is cancelled.</summary>
    public void ReleaseSeat() => SeatsTaken = Math.Max(0, SeatsTaken - 1);

    /// <summary>Stops the session: its time no longer counts against the teacher.</summary>
    public void Cancel() => Status = ClassSessionStatus.Cancelled;

    /// <summary>Staff call the session off, saying why (the bookings in it are cancelled one by one).</summary>
    public void Withdraw(string reason, DateTimeOffset at)
    {
        Cancel();
        Raise(new ClassSessionCancelled(Id, OfferingId, TeacherUserId, Kind, StartsAt, reason, at));
    }

    /// <summary>Adds or replaces the Meet link, up to the end of the session. Bookings in it then become scheduled.</summary>
    public Result SetMeetLink(string? link, Guid by, DateTimeOffset at)
    {
        if (Status != ClassSessionStatus.Open)
        {
            return Result.Failure(Error.Conflict("classes.session_cancelled", "This session was cancelled."));
        }

        if (EndsAt <= at)
        {
            return Result.Failure(Error.Conflict("classes.session_ended", "This session has ended."));
        }

        var parsed = MeetLinks.Parse(link);
        if (parsed.IsFailure)
        {
            return Result.Failure(parsed.Error!);
        }

        if (parsed.Value == MeetLink)
        {
            return Result.Success();
        }

        var first = MeetLink is null;
        MeetLink = parsed.Value;
        MeetLinkSetAt = at;
        Raise(new ClassMeetLinkSet(Id, by, first, at));
        return Result.Success();
    }

    public const int MaxNotesLength = 2000;

    /// <summary>The teacher writes up the session, from its start; empty text clears the notes.</summary>
    public Result SetNotes(string? notes, DateTimeOffset at)
    {
        if (Status != ClassSessionStatus.Open)
        {
            return Result.Failure(Error.Conflict("classes.session_cancelled", "This session was cancelled."));
        }

        if (at < StartsAt)
        {
            return Result.Failure(Error.Conflict("classes.class_not_started", "Notes can be written once the session has started."));
        }

        var text = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim();
        if (text is { Length: > MaxNotesLength })
        {
            return Result.Failure(new ValidationError(new Dictionary<string, string[]> { ["notes"] = [$"Keep the notes to {MaxNotesLength} characters."] }));
        }

        Notes = text;
        NotesUpdatedAt = at;
        return Result.Success();
    }

    /// <summary>The reminder now due, if one is: the latest whose time has come and that wasn't sent yet.</summary>
    public ClassReminder DueReminder(DateTimeOffset now)
    {
        if (Status != ClassSessionStatus.Open || StartsAt <= now)
        {
            return ClassReminder.None;
        }

        var left = StartsAt - now;
        var due = left <= TimeSpan.FromMinutes(15) ? ClassReminder.FifteenMinutes
            : left <= TimeSpan.FromHours(2) ? ClassReminder.TwoHours
            : left <= TimeSpan.FromHours(24) ? ClassReminder.DayBefore
            : ClassReminder.None;
        return due > LastReminder ? due : ClassReminder.None;
    }

    /// <summary>
    /// Records that <paramref name="stage"/> is sent (earlier ones it overtook are skipped), and raises the reminder
    /// when anyone holds a place.
    /// </summary>
    public void Remind(ClassReminder stage, bool anyoneBooked, DateTimeOffset at)
    {
        if (stage <= LastReminder)
        {
            return;
        }

        LastReminder = stage;
        if (anyoneBooked)
        {
            Raise(new ClassReminderDue(Id, stage, MeetLink is null, at));
        }
    }

    /// <summary>Moves the session to a new start, keeping its length. The caller has checked the teacher's time.</summary>
    public Result MoveTo(DateTimeOffset startsAt, DateTimeOffset now)
    {
        if (Status != ClassSessionStatus.Open)
        {
            return Result.Failure(Error.Conflict("classes.session_cancelled", "This session was cancelled."));
        }

        if (StartsAt <= now)
        {
            return Result.Failure(Error.Conflict("classes.session_started", "This session has already started."));
        }

        var local = NairobiTime.Local(startsAt);
        if (startsAt <= now || local.Minute % 15 != 0 || local.Second != 0 || local.Millisecond != 0)
        {
            return Result.Failure(new ValidationError(new Dictionary<string, string[]> { ["startsAt"] = ["Choose a time ahead, on a quarter hour."] }));
        }

        var (from, length) = (StartsAt, EndsAt - StartsAt);
        StartsAt = startsAt.ToUniversalTime();
        EndsAt = StartsAt + length;
        LastReminder = ClassReminder.None;
        Raise(new ClassSessionMoved(Id, OfferingId, TeacherUserId, Kind, from, StartsAt, now));
        return Result.Success();
    }
}

/// <summary>Where a booking stands (O-05).</summary>
public enum BookingStatus
{
    /// <summary>Asked for; waiting for the teacher to confirm (one-to-one classes).</summary>
    Requested,

    /// <summary>The place is held and the credit used (or group access checked).</summary>
    Confirmed,

    /// <summary>Confirmed and the session's Meet link is in (P8.5): the learner can join.</summary>
    Scheduled,

    /// <summary>Attended (present or late).</summary>
    Completed,

    Cancelled,

    /// <summary>The learner didn't attend: the credit is used (O-05).</summary>
    NoShow,

    /// <summary>The learner missed it and the teacher excused them: the credit came back.</summary>
    Excused,
}

/// <summary>What the teacher marked for a learner after the class (spec §5).</summary>
public enum Attendance
{
    Present,
    Late,
    Absent,
    Excused,
}

/// <summary>Who ended a booking.</summary>
public enum BookingParty
{
    Learner,
    Teacher,
    Staff,
    System,
}

/// <summary>
/// A learner's place in a class session (P8.3). One-to-one bookings are requested and the teacher confirms them;
/// group bookings are confirmed at once. A request the teacher doesn't confirm in time lapses. Confirming uses a
/// session credit for one-to-one classes (the credit reference is kept so it can be given back under O-05).
/// </summary>
public sealed class ClassBooking : AggregateRoot
{
    public const int MaxNoteLength = 500;
    public const int MaxReasonLength = 500;

    /// <summary>The reason kept when a learner withdraws a request without giving one.</summary>
    public const string WithdrawnReason = "Request withdrawn.";

    /// <summary>The reason kept when a learner cancels a confirmed class without giving one.</summary>
    public const string CancelledByLearnerReason = "Cancelled by the learner.";

    /// <summary>How many times learners may move one booking.</summary>
    public const int MaxLearnerReschedules = 2;

    /// <summary>Cancelling or moving at least this long before the class keeps the credit (O-05).</summary>
    public static readonly TimeSpan FreeCancellationNotice = TimeSpan.FromHours(24);

    /// <summary>How long after the class the teacher may mark attendance.</summary>
    public static readonly TimeSpan AttendanceWindow = TimeSpan.FromDays(7);

    /// <summary>How long after the class the learner may give feedback.</summary>
    public static readonly TimeSpan FeedbackWindow = TimeSpan.FromDays(14);

    /// <summary>How early learners may join.</summary>
    public static readonly TimeSpan JoinEarly = TimeSpan.FromMinutes(15);

    public const int MinRating = 1;
    public const int MaxRating = 5;
    public const int MaxFeedbackLength = 1000;

    /// <summary>The reason kept when staff uphold a teacher no-show.</summary>
    public const string TeacherNoShowReason = "The teacher didn't hold the class.";

    /// <summary>How long a teacher has to confirm a request (or until the class starts, if sooner).</summary>
    public static readonly TimeSpan ConfirmWithin = TimeSpan.FromHours(48);

    private ClassBooking()
    {
    }

    public Guid SessionId { get; private set; }

    public Guid OfferingId { get; private set; }

    public ClassKind Kind { get; private set; }

    public Guid TeacherUserId { get; private set; }

    /// <summary>The learner's account; credits are used from it.</summary>
    public Guid LearnerUserId { get; private set; }

    /// <summary>Who booked: the learner, or a guardian linked to them.</summary>
    public Guid BookedByUserId { get; private set; }

    public DateTimeOffset StartsAt { get; private set; }

    public DateTimeOffset EndsAt { get; private set; }

    public BookingStatus Status { get; private set; }

    /// <summary>What the learner would like to cover, for the teacher.</summary>
    public string? Note { get; private set; }

    public DateTimeOffset RequestedAt { get; private set; }

    /// <summary>When an unconfirmed request lapses.</summary>
    public DateTimeOffset? ExpiresAt { get; private set; }

    public DateTimeOffset? ConfirmedAt { get; private set; }

    /// <summary>The session-credit use this booking made, if any (<c>class-booking:{id}</c>).</summary>
    public string? CreditReference { get; private set; }

    public DateTimeOffset? CancelledAt { get; private set; }

    public BookingParty? CancelledBy { get; private set; }

    public string? CancelReason { get; private set; }

    /// <summary>Whether ending it gave the session credit back (O-05).</summary>
    public bool CreditReturned { get; private set; }

    /// <summary>The learner cancelled a confirmed class less than <see cref="FreeCancellationNotice"/> before it, so the credit was used.</summary>
    public bool LateCancellation { get; private set; }

    /// <summary>How many times the learner's side has moved it.</summary>
    public int Reschedules { get; private set; }

    public Attendance? Attendance { get; private set; }

    public DateTimeOffset? AttendanceMarkedAt { get; private set; }

    /// <summary>The learner's rating of the class, 1 to 5. Seen by the teacher and staff, never published.</summary>
    public int? FeedbackRating { get; private set; }

    public string? FeedbackComment { get; private set; }

    public DateTimeOffset? FeedbackAt { get; private set; }

    /// <summary>Staff upheld a report that the teacher didn't hold the class: the credit came back (O-05).</summary>
    public bool TeacherNoShow { get; private set; }

    /// <summary>Holds a place or time: requested, confirmed or scheduled.</summary>
    public bool IsActive => Status is BookingStatus.Requested or BookingStatus.Confirmed or BookingStatus.Scheduled;

    public string CreditTag => $"class-booking:{Id}";

    public static Result<ClassBooking> Request(ClassSession session, Guid learnerUserId, Guid bookedBy, string? note, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(session);
        var text = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        if (text is { Length: > MaxNoteLength })
        {
            return Result.Failure<ClassBooking>(new ValidationError(new Dictionary<string, string[]> { ["note"] = [$"Keep the note to {MaxNoteLength} characters."] }));
        }

        var booking = new ClassBooking
        {
            SessionId = session.Id,
            OfferingId = session.OfferingId,
            Kind = session.Kind,
            TeacherUserId = session.TeacherUserId,
            LearnerUserId = learnerUserId,
            BookedByUserId = bookedBy,
            StartsAt = session.StartsAt,
            EndsAt = session.EndsAt,
            Status = BookingStatus.Requested,
            Note = text,
            RequestedAt = now,
        };
        var lapse = now + ConfirmWithin;
        booking.ExpiresAt = lapse < session.StartsAt ? lapse : session.StartsAt;
        booking.Raise(new ClassBookingRequested(booking.Id, session.Id, booking.TeacherUserId, learnerUserId, booking.Kind, now));
        return booking;
    }

    public bool IsLapsedAt(DateTimeOffset at) => Status == BookingStatus.Requested && ExpiresAt <= at;

    /// <summary>Holds the place. The caller has taken the session seat and, for one-to-one classes, used the credit under <see cref="CreditTag"/>.</summary>
    public Result Confirm(bool usedCredit, DateTimeOffset at)
    {
        if (Status != BookingStatus.Requested)
        {
            return Result.Failure(Error.Conflict("classes.booking_not_requested", "Only a requested booking can be confirmed."));
        }

        if (IsLapsedAt(at))
        {
            return Result.Failure(Error.Conflict("classes.booking_lapsed", "This request lapsed before it was confirmed."));
        }

        Status = BookingStatus.Confirmed;
        ConfirmedAt = at;
        ExpiresAt = null;
        CreditReference = usedCredit ? CreditTag : null;
        Raise(new ClassBookingConfirmed(Id, SessionId, TeacherUserId, LearnerUserId, BookedByUserId, at));
        return Result.Success();
    }

    /// <summary>A confirmed booking whose session now has its Meet link. Returns whether it changed.</summary>
    public bool Schedule()
    {
        if (Status != BookingStatus.Confirmed)
        {
            return false;
        }

        Status = BookingStatus.Scheduled;
        return true;
    }

    /// <summary>The teacher turns a request down, saying why.</summary>
    public Result Decline(string reason, DateTimeOffset at)
    {
        if (Status != BookingStatus.Requested)
        {
            return Result.Failure(Error.Conflict("classes.booking_not_requested", "Only a requested booking can be declined."));
        }

        var text = reason?.Trim() ?? string.Empty;
        if (text.Length is 0 or > MaxReasonLength)
        {
            return Result.Failure(new ValidationError(new Dictionary<string, string[]> { ["reason"] = [$"Tell the learner why, in up to {MaxReasonLength} characters."] }));
        }

        End(BookingParty.Teacher, text, at);
        return Result.Success();
    }

    /// <summary>An unconfirmed request whose time to confirm has passed.</summary>
    public Result Lapse(DateTimeOffset at)
    {
        if (!IsLapsedAt(at))
        {
            return Result.Failure(Error.Conflict("classes.booking_not_lapsed", "This request is still open."));
        }

        End(BookingParty.System, "The teacher didn't confirm the request in time.", at);
        return Result.Success();
    }

    /// <summary>
    /// Ends the booking before the class (O-05). A request is simply withdrawn. For a confirmed class, the credit comes
    /// back when the teacher or staff cancel, or when the learner cancels at least 24 hours ahead; a later learner
    /// cancellation uses it, like a no-show. Teachers and staff say why. Returns whether the credit is to be given back.
    /// </summary>
    public Result<bool> Cancel(BookingParty by, string? reason, DateTimeOffset at)
    {
        if (!IsActive)
        {
            return Result.Failure<bool>(Error.Conflict("classes.booking_ended", "This booking has already ended."));
        }

        if (StartsAt <= at)
        {
            return Result.Failure<bool>(Error.Conflict("classes.booking_started", "The class has started. Attendance is marked after it instead."));
        }

        var text = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        if ((by != BookingParty.Learner && text is null) || text is { Length: > MaxReasonLength })
        {
            return Result.Failure<bool>(new ValidationError(new Dictionary<string, string[]>
            {
                ["reason"] = [by == BookingParty.Learner ? $"Keep the reason to {MaxReasonLength} characters." : $"Tell the learner why, in up to {MaxReasonLength} characters."],
            }));
        }

        var held = Status is BookingStatus.Confirmed or BookingStatus.Scheduled;
        var late = held && by == BookingParty.Learner && StartsAt - at < FreeCancellationNotice;
        LateCancellation = late;
        CreditReturned = held && CreditReference is not null && !late;
        End(by, text ?? (Status == BookingStatus.Requested ? WithdrawnReason : CancelledByLearnerReason), at);
        return CreditReturned;
    }

    /// <summary>
    /// Moves a confirmed booking to another session (or its own one-to-one session to another time), keeping its credit.
    /// Learners may do so up to <see cref="MaxLearnerReschedules"/> times, at least 24 hours before the class.
    /// </summary>
    public Result MoveTo(ClassSession session, BookingParty by, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (Status is not (BookingStatus.Confirmed or BookingStatus.Scheduled))
        {
            return Result.Failure(Error.Conflict("classes.booking_not_confirmed", Status == BookingStatus.Requested
                ? "A request can't be moved: withdraw it and ask for another time."
                : "This booking has already ended."));
        }

        if (StartsAt <= at)
        {
            return Result.Failure(Error.Conflict("classes.booking_started", "The class has started."));
        }

        if (by == BookingParty.Learner)
        {
            if (StartsAt - at < FreeCancellationNotice)
            {
                return Result.Failure(Error.Conflict("classes.too_late_to_move", "Classes can be moved up to 24 hours before they start."));
            }

            if (Reschedules >= MaxLearnerReschedules)
            {
                return Result.Failure(Error.Conflict("classes.moved_too_often", $"A booking can be moved {MaxLearnerReschedules} times. Cancel it instead."));
            }

            Reschedules++;
        }

        var from = StartsAt;
        Follow(session);
        Status = session.MeetLink is null ? BookingStatus.Confirmed : BookingStatus.Scheduled;
        Raise(new ClassBookingMoved(Id, SessionId, TeacherUserId, LearnerUserId, BookedByUserId, by, from, StartsAt, at));
        return Result.Success();
    }

    /// <summary>
    /// The teacher marks the learner after the class starts, once, up to <see cref="AttendanceWindow"/> after it ends.
    /// Present or late completes it; absent is a no-show and the credit stays used (O-05); excused gives the credit
    /// back. Returns whether the credit is to be given back.
    /// </summary>
    public Result<bool> MarkAttendance(Attendance attendance, DateTimeOffset at)
    {
        if (Status is not (BookingStatus.Confirmed or BookingStatus.Scheduled))
        {
            return Result.Failure<bool>(Error.Conflict("classes.attendance_not_open", Attendance is null
                ? "Only a confirmed booking can be marked."
                : "Attendance is already marked. Ask support if it needs changing."));
        }

        if (at < StartsAt)
        {
            return Result.Failure<bool>(Error.Conflict("classes.class_not_started", "Attendance is marked once the class has started."));
        }

        if (at > EndsAt + AttendanceWindow)
        {
            return Result.Failure<bool>(Error.Conflict("classes.attendance_closed", "Attendance can be marked up to 7 days after the class. Ask support instead."));
        }

        Attendance = attendance;
        AttendanceMarkedAt = at;
        Status = attendance switch
        {
            Classes.Attendance.Absent => BookingStatus.NoShow,
            Classes.Attendance.Excused => BookingStatus.Excused,
            _ => BookingStatus.Completed,
        };
        CreditReturned = attendance == Classes.Attendance.Excused && CreditReference is not null;
        Raise(new ClassAttendanceMarked(Id, SessionId, TeacherUserId, LearnerUserId, BookedByUserId, attendance, CreditReturned, at));
        return CreditReturned;
    }

    /// <summary>The learner's side rates a class they attended, once, up to <see cref="FeedbackWindow"/> after it.</summary>
    public Result GiveFeedback(int rating, string? comment, DateTimeOffset at)
    {
        if (Status != BookingStatus.Completed)
        {
            return Result.Failure(Error.Conflict("classes.feedback_not_open", "Feedback can be given on a class the learner attended."));
        }

        if (FeedbackAt is not null)
        {
            return Result.Failure(Error.Conflict("classes.feedback_given", "Feedback was already given for this class."));
        }

        if (at > EndsAt + FeedbackWindow)
        {
            return Result.Failure(Error.Conflict("classes.feedback_closed", "Feedback can be given up to 14 days after the class."));
        }

        var text = string.IsNullOrWhiteSpace(comment) ? null : comment.Trim();
        var errors = new Dictionary<string, string[]>();
        if (rating is < MinRating or > MaxRating)
        {
            errors["rating"] = [$"Choose a rating from {MinRating} to {MaxRating}."];
        }

        if (text is { Length: > MaxFeedbackLength })
        {
            errors["comment"] = [$"Keep the comment to {MaxFeedbackLength} characters."];
        }

        if (errors.Count > 0)
        {
            return Result.Failure(new ValidationError(errors));
        }

        FeedbackRating = rating;
        FeedbackComment = text;
        FeedbackAt = at;
        Raise(new ClassFeedbackGiven(Id, SessionId, TeacherUserId, rating, at));
        return Result.Success();
    }

    /// <summary>
    /// Staff upheld a report that the teacher didn't hold the class (O-05): the booking ends whatever was marked, and
    /// its credit comes back. Returns whether the credit is to be given back (false if it already was, or none was used).
    /// </summary>
    public bool EndForTeacherNoShow(DateTimeOffset at)
    {
        if (Status is BookingStatus.Requested or BookingStatus.Cancelled or BookingStatus.Excused)
        {
            return false;
        }

        var returnCredit = CreditReference is not null && !CreditReturned;
        TeacherNoShow = true;
        CreditReturned = CreditReference is not null;
        LateCancellation = false;
        End(BookingParty.Teacher, TeacherNoShowReason, at, wasConfirmed: true);
        return returnCredit;
    }

    /// <summary>Takes the times (and session) of the session it now belongs to, e.g. when staff move a group session.</summary>
    public void Follow(ClassSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        SessionId = session.Id;
        StartsAt = session.StartsAt;
        EndsAt = session.EndsAt;
    }

    private void End(BookingParty by, string reason, DateTimeOffset at, bool? wasConfirmed = null)
    {
        var held = wasConfirmed ?? (Status is BookingStatus.Confirmed or BookingStatus.Scheduled);
        Status = BookingStatus.Cancelled;
        CancelledAt = at;
        CancelledBy = by;
        CancelReason = reason;
        ExpiresAt = null;
        Raise(new ClassBookingCancelled(Id, SessionId, TeacherUserId, LearnerUserId, BookedByUserId, by, reason, held, at));
    }
}

public sealed record ClassBookingRequested(Guid BookingId, Guid SessionId, Guid TeacherUserId, Guid LearnerUserId, ClassKind Kind, DateTimeOffset At) : DomainEvent(At);

public sealed record ClassBookingConfirmed(Guid BookingId, Guid SessionId, Guid TeacherUserId, Guid LearnerUserId, Guid BookedByUserId, DateTimeOffset At) : DomainEvent(At);

public sealed record ClassBookingMoved(
    Guid BookingId, Guid SessionId, Guid TeacherUserId, Guid LearnerUserId, Guid BookedByUserId, BookingParty By, DateTimeOffset From, DateTimeOffset To, DateTimeOffset At)
    : DomainEvent(At);

/// <param name="WasConfirmed">Whether it held a place (and possibly a credit) when it ended.</param>
public sealed record ClassBookingCancelled(
    Guid BookingId, Guid SessionId, Guid TeacherUserId, Guid LearnerUserId, Guid BookedByUserId, BookingParty By, string Reason, bool WasConfirmed, DateTimeOffset At)
    : DomainEvent(At);

public sealed record ClassSessionMoved(Guid SessionId, Guid OfferingId, Guid TeacherUserId, ClassKind Kind, DateTimeOffset From, DateTimeOffset To, DateTimeOffset At)
    : DomainEvent(At);

public sealed record ClassSessionCancelled(Guid SessionId, Guid OfferingId, Guid TeacherUserId, ClassKind Kind, DateTimeOffset StartsAt, string Reason, DateTimeOffset At)
    : DomainEvent(At);

/// <param name="First">The link was added rather than changed.</param>
public sealed record ClassMeetLinkSet(Guid SessionId, Guid By, bool First, DateTimeOffset At) : DomainEvent(At);

/// <param name="LinkMissing">The session has no Meet link yet.</param>
public sealed record ClassReminderDue(Guid SessionId, ClassReminder Stage, bool LinkMissing, DateTimeOffset At) : DomainEvent(At);

/// <param name="CreditReturned">Excused: the credit came back.</param>
public sealed record ClassAttendanceMarked(
    Guid BookingId, Guid SessionId, Guid TeacherUserId, Guid LearnerUserId, Guid BookedByUserId, Attendance Attendance, bool CreditReturned, DateTimeOffset At)
    : DomainEvent(At);

public sealed record ClassFeedbackGiven(Guid BookingId, Guid SessionId, Guid TeacherUserId, int Rating, DateTimeOffset At) : DomainEvent(At);
