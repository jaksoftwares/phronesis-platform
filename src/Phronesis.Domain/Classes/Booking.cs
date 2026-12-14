using Phronesis.Domain.Common;

namespace Phronesis.Domain.Classes;

public enum ClassSessionStatus
{
    Open,
    Cancelled,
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
}

/// <summary>Where a booking stands (O-05).</summary>
public enum BookingStatus
{
    /// <summary>Asked for; waiting for the teacher to confirm (one-to-one classes).</summary>
    Requested,

    /// <summary>The place is held and the credit used (or group access checked).</summary>
    Confirmed,

    /// <summary>Confirmed and the session's Meet link is in (P8.5).</summary>
    Scheduled,

    Completed,

    Cancelled,

    NoShow,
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

    private void End(BookingParty by, string reason, DateTimeOffset at)
    {
        var wasConfirmed = Status is BookingStatus.Confirmed or BookingStatus.Scheduled;
        Status = BookingStatus.Cancelled;
        CancelledAt = at;
        CancelledBy = by;
        CancelReason = reason;
        ExpiresAt = null;
        Raise(new ClassBookingCancelled(Id, SessionId, TeacherUserId, LearnerUserId, BookedByUserId, by, reason, wasConfirmed, at));
    }
}

public sealed record ClassBookingRequested(Guid BookingId, Guid SessionId, Guid TeacherUserId, Guid LearnerUserId, ClassKind Kind, DateTimeOffset At) : DomainEvent(At);

public sealed record ClassBookingConfirmed(Guid BookingId, Guid SessionId, Guid TeacherUserId, Guid LearnerUserId, Guid BookedByUserId, DateTimeOffset At) : DomainEvent(At);

/// <param name="WasConfirmed">Whether it held a place (and possibly a credit) when it ended.</param>
public sealed record ClassBookingCancelled(
    Guid BookingId, Guid SessionId, Guid TeacherUserId, Guid LearnerUserId, Guid BookedByUserId, BookingParty By, string Reason, bool WasConfirmed, DateTimeOffset At)
    : DomainEvent(At);
