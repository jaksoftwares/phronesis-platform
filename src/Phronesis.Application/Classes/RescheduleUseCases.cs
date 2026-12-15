using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Commerce;
using Phronesis.Domain.Classes;
using Phronesis.Domain.Commerce;
using Phronesis.Domain.Common;

namespace Phronesis.Application.Classes;

/// <summary>Finds a booking the actor may act on: the learner or whoever booked it, its teacher, or staff.</summary>
internal sealed class BookingAccess(IClassBookingRepository bookings, ICurrentUser user)
{
    public async Task<Result<ClassBooking>> FindAsync(Guid id, BookingParty actor, CancellationToken cancellationToken)
    {
        var me = user.RequiredUserId;
        if (await bookings.FindAsync(id, cancellationToken) is not { } booking)
        {
            return BookingErrors.NotFound;
        }

        var allowed = actor switch
        {
            BookingParty.Learner => booking.LearnerUserId == me || booking.BookedByUserId == me,
            BookingParty.Teacher => booking.TeacherUserId == me,
            BookingParty.Staff => user.HasPermission(Permissions.Classes.Manage),
            _ => false,
        };
        return allowed ? booking : BookingErrors.NotFound;
    }
}

/// <summary>Gives a booking's place and credit back as O-05 says when it ends early.</summary>
internal sealed class BookingRelease(IClassSessionRepository sessions, EntitlementLedger ledger)
{
    /// <summary>Frees the time or seat a booking held, and returns its credit when <paramref name="returnCredit"/>.</summary>
    public async Task ReleaseAsync(ClassBooking booking, bool heldSeat, bool returnCredit, CancellationToken cancellationToken)
    {
        if (booking.Kind == ClassKind.OneToOne)
        {
            if (await sessions.FindAsync(booking.SessionId, cancellationToken) is { } own)
            {
                own.Cancel();
            }
        }
        else if (heldSeat && await sessions.LockAsync(booking.SessionId, cancellationToken) is { } group)
        {
            group.ReleaseSeat();
        }

        if (returnCredit)
        {
            await ledger.ReturnAsync(booking.LearnerUserId, EntitlementCatalogue.SessionCredits, booking.CreditTag, cancellationToken);
        }
    }
}

// ---------------------------------------------------------------- cancelling

/// <summary>
/// Cancels a booking before the class (O-05). Learners (or whoever booked) withdraw requests freely and get the credit
/// back when they cancel at least 24 hours ahead; later, the credit is used. Teachers and staff give a reason, and the
/// credit always comes back.
/// </summary>
[Audited("classes.booking_cancel")]
public sealed record CancelClassBooking(Guid Id, BookingParty As, string? Reason) : ICommand<ClassBookingView>;

internal sealed class CancelClassBookingHandler(BookingAccess access, BookingRelease release, BookingViews views, IAuditTrail audit, IClock clock)
    : ICommandHandler<CancelClassBooking, ClassBookingView>
{
    public async Task<Result<ClassBookingView>> Handle(CancelClassBooking command, CancellationToken cancellationToken)
    {
        var found = await access.FindAsync(command.Id, command.As, cancellationToken);
        if (found.IsFailure)
        {
            return found.Error!;
        }

        var booking = found.Value;
        var held = booking.Status is BookingStatus.Confirmed or BookingStatus.Scheduled;
        var cancelled = booking.Cancel(command.As, command.Reason, clock.UtcNow);
        if (cancelled.IsFailure)
        {
            return cancelled.Error!;
        }

        await release.ReleaseAsync(booking, held, cancelled.Value, cancellationToken);
        audit.Record("classes.booking_cancel", nameof(ClassBooking), booking.Id.ToString(), after: new
        {
            By = command.As, booking.CancelReason, booking.CreditReturned, booking.LateCancellation,
        });
        return await views.OfAsync(booking, cancellationToken);
    }
}

/// <summary>Staff cancel a whole session, saying why: every place in it ends and any credits come back.</summary>
[Audited("classes.session_cancel")]
public sealed record CancelClassSession(Guid OfferingId, Guid SessionId, string Reason) : ICommand<ClassSessionView>;

internal sealed class CancelClassSessionHandler(
    IClassSessionRepository sessions, IClassBookingRepository bookings, EntitlementLedger ledger, IAuditTrail audit, IClock clock)
    : ICommandHandler<CancelClassSession, ClassSessionView>
{
    public async Task<Result<ClassSessionView>> Handle(CancelClassSession command, CancellationToken cancellationToken)
    {
        var reason = command.Reason?.Trim() ?? string.Empty;
        if (reason.Length is 0 or > ClassBooking.MaxReasonLength)
        {
            return BookingErrors.Invalid("reason", $"Tell the learners why, in up to {ClassBooking.MaxReasonLength} characters.");
        }

        if (await sessions.LockAsync(command.SessionId, cancellationToken) is not { } session || session.OfferingId != command.OfferingId)
        {
            return BookingErrors.SessionNotFound;
        }

        var now = clock.UtcNow;
        if (session.Status != ClassSessionStatus.Open || session.StartsAt <= now)
        {
            return Error.Conflict("classes.session_not_open", "Only an open session that hasn't started can be cancelled.");
        }

        var ended = 0;
        foreach (var booking in await bookings.ActiveForSessionAsync(session.Id, cancellationToken))
        {
            var cancelled = booking.Cancel(BookingParty.Staff, reason, now);
            if (cancelled.IsFailure)
            {
                return cancelled.Error!;
            }

            if (cancelled.Value)
            {
                await ledger.ReturnAsync(booking.LearnerUserId, EntitlementCatalogue.SessionCredits, booking.CreditTag, cancellationToken);
            }

            session.ReleaseSeat();
            ended++;
        }

        session.Withdraw(reason, now);
        audit.Record("classes.session_cancel", nameof(ClassSession), session.Id.ToString(), after: new { Reason = reason, BookingsEnded = ended });
        return ClassSessionView.Of(session, withLink: true);
    }
}

// ---------------------------------------------------------------- moving

/// <summary>
/// Moves a confirmed booking, keeping its credit: a one-to-one class to another time in the teacher's open time
/// (<paramref name="StartsAt"/>), or a group place to another session of the class (<paramref name="SessionId"/>).
/// Learners do so at least 24 hours ahead, twice at most, within the teacher's notice and horizon.
/// </summary>
[Audited("classes.booking_move")]
public sealed record RescheduleClassBooking(Guid Id, BookingParty As, DateTimeOffset? StartsAt, Guid? SessionId) : ICommand<ClassBookingView>;

internal sealed class RescheduleClassBookingHandler(
    BookingAccess access, IClassSessionRepository sessions, IClassBookingRepository bookings, ITeacherAvailabilityLock availability, TeacherTime time,
    BookingViews views, IAuditTrail audit, IClock clock) : ICommandHandler<RescheduleClassBooking, ClassBookingView>
{
    public async Task<Result<ClassBookingView>> Handle(RescheduleClassBooking command, CancellationToken cancellationToken)
    {
        var found = await access.FindAsync(command.Id, command.As, cancellationToken);
        if (found.IsFailure)
        {
            return found.Error!;
        }

        var booking = found.Value;
        var from = booking.StartsAt;
        var moved = booking.Kind == ClassKind.OneToOne
            ? await MoveOneToOneAsync(booking, command, cancellationToken)
            : await MoveGroupAsync(booking, command, cancellationToken);
        if (moved.IsFailure)
        {
            return moved.Error!;
        }

        audit.Record("classes.booking_move", nameof(ClassBooking), booking.Id.ToString(), new { StartsAt = from }, new { booking.StartsAt, booking.SessionId, By = command.As });
        return await views.OfAsync(booking, cancellationToken);
    }

    private async Task<Result> MoveOneToOneAsync(ClassBooking booking, RescheduleClassBooking command, CancellationToken cancellationToken)
    {
        if (command.StartsAt is not { } startsAt)
        {
            return Result.Failure(BookingErrors.Invalid("startsAt", "Choose the new time."));
        }

        var now = clock.UtcNow;
        var allowed = CanMove(booking, command.As, now);
        if (allowed.IsFailure)
        {
            return allowed;
        }

        var teacher = await availability.LockAsync(booking.TeacherUserId, cancellationToken);
        if (await sessions.FindAsync(booking.SessionId, cancellationToken) is not { } session)
        {
            return Result.Failure(BookingErrors.SessionNotFound);
        }

        var length = session.EndsAt - session.StartsAt;
        var start = startsAt.ToUniversalTime();
        if (command.As == BookingParty.Learner && teacher is not null)
        {
            var (earliest, latest) = teacher.BookableRange(now);
            if (start < earliest || start > latest)
            {
                return Result.Failure(BookingErrors.Invalid("startsAt", $"Choose a time from {teacher.MinNoticeHours} hours to {teacher.HorizonDays} days ahead."));
            }
        }

        if (teacher is null || !teacher.IsOpen(start, length))
        {
            return Result.Failure(BookingErrors.Invalid("startsAt", "The teacher isn't available then. Choose one of the times offered."));
        }

        if ((await time.BusySessionsAsync(booking.TeacherUserId, start, start + length, cancellationToken)).Any(s => s.Id != session.Id))
        {
            return Result.Failure(BookingErrors.TeacherBusy);
        }

        if ((await bookings.LearnerActiveAsync(booking.LearnerUserId, start, start + length, cancellationToken)).Any(b => b.Id != booking.Id))
        {
            return Result.Failure(BookingErrors.LearnerBusy);
        }

        var shifted = session.MoveTo(start, now);
        return shifted.IsFailure ? shifted : booking.MoveTo(session, command.As, now);
    }

    private async Task<Result> MoveGroupAsync(ClassBooking booking, RescheduleClassBooking command, CancellationToken cancellationToken)
    {
        if (command.SessionId is not { } targetId)
        {
            return Result.Failure(BookingErrors.Invalid("sessionId", "Choose the session to move to."));
        }

        if (targetId == booking.SessionId)
        {
            return Result.Failure(Error.Conflict("classes.same_session", "The learner already has a place in that session."));
        }

        var now = clock.UtcNow;
        var allowed = CanMove(booking, command.As, now);
        if (allowed.IsFailure)
        {
            return allowed;
        }

        // Lock both sessions in a fixed order so two moves in opposite directions can't wait on each other.
        ClassSession? current = null, target = null;
        foreach (var id in new[] { booking.SessionId, targetId }.Order())
        {
            var locked = await sessions.LockAsync(id, cancellationToken);
            if (id == targetId)
            {
                target = locked;
            }
            else
            {
                current = locked;
            }
        }

        if (target is null || target.OfferingId != booking.OfferingId || current is null)
        {
            return Result.Failure(BookingErrors.SessionNotFound);
        }

        if (target.StartsAt <= now)
        {
            return Result.Failure(Error.Conflict("classes.session_started", "That session has already started."));
        }

        if ((await bookings.LearnerActiveAsync(booking.LearnerUserId, target.StartsAt, target.EndsAt, cancellationToken)).Any(b => b.Id != booking.Id))
        {
            return Result.Failure(BookingErrors.LearnerBusy);
        }

        var seat = target.TakeSeat();
        if (seat.IsFailure)
        {
            return seat;
        }

        var moved = booking.MoveTo(target, command.As, now);
        if (moved.IsSuccess)
        {
            current.ReleaseSeat();
        }

        return moved;
    }

    /// <summary>Checks the booking may move now, without moving it.</summary>
    private static Result CanMove(ClassBooking booking, BookingParty by, DateTimeOffset now)
    {
        if (booking.Status is not (BookingStatus.Confirmed or BookingStatus.Scheduled))
        {
            return Result.Failure(Error.Conflict("classes.booking_not_confirmed", "Only a confirmed booking can be moved."));
        }

        if (booking.StartsAt <= now)
        {
            return Result.Failure(Error.Conflict("classes.booking_started", "The class has started."));
        }

        if (by == BookingParty.Learner && booking.StartsAt - now < ClassBooking.FreeCancellationNotice)
        {
            return Result.Failure(Error.Conflict("classes.too_late_to_move", "Classes can be moved up to 24 hours before they start."));
        }

        return by == BookingParty.Learner && booking.Reschedules >= ClassBooking.MaxLearnerReschedules
            ? Result.Failure(Error.Conflict("classes.moved_too_often", $"A booking can be moved {ClassBooking.MaxLearnerReschedules} times. Cancel it instead."))
            : Result.Success();
    }
}

/// <summary>Staff move a group session to another time in the teacher's open time; its places move with it.</summary>
[Audited("classes.session_move")]
public sealed record MoveClassSession(Guid OfferingId, Guid SessionId, DateTimeOffset StartsAt) : ICommand<ClassSessionView>;

internal sealed class MoveClassSessionHandler(
    IClassSessionRepository sessions, IClassBookingRepository bookings, ITeacherAvailabilityLock availability, TeacherTime time, IAuditTrail audit, IClock clock)
    : ICommandHandler<MoveClassSession, ClassSessionView>
{
    public async Task<Result<ClassSessionView>> Handle(MoveClassSession command, CancellationToken cancellationToken)
    {
        if (await sessions.FindAsync(command.SessionId, cancellationToken) is not { } found || found.OfferingId != command.OfferingId)
        {
            return BookingErrors.SessionNotFound;
        }

        if (found.Kind != ClassKind.Group)
        {
            return Error.Conflict("classes.not_group", "One-to-one classes are moved from the booking.");
        }

        var teacher = await availability.LockAsync(found.TeacherUserId, cancellationToken);
        var session = await sessions.LockAsync(found.Id, cancellationToken) ?? found;
        var now = clock.UtcNow;
        var start = command.StartsAt.ToUniversalTime();
        var length = session.EndsAt - session.StartsAt;
        if (teacher is null || !teacher.IsOpen(start, length))
        {
            return BookingErrors.Invalid("startsAt", "That's outside the teacher's available time. Ask them to open it in their availability first.");
        }

        if ((await time.BusySessionsAsync(session.TeacherUserId, start, start + length, cancellationToken)).Any(s => s.Id != session.Id))
        {
            return BookingErrors.TeacherBusy;
        }

        var from = session.StartsAt;
        var moved = session.MoveTo(start, now);
        if (moved.IsFailure)
        {
            return moved.Error!;
        }

        foreach (var booking in await bookings.ActiveForSessionAsync(session.Id, cancellationToken))
        {
            booking.Follow(session);
        }

        audit.Record("classes.session_move", nameof(ClassSession), session.Id.ToString(), new { StartsAt = from }, new { session.StartsAt });
        return ClassSessionView.Of(session, withLink: true);
    }
}

// ---------------------------------------------------------------- staff view

/// <summary>Everyone booked into a session, for staff.</summary>
public sealed record ListSessionBookings(Guid OfferingId, Guid SessionId) : IQuery<IReadOnlyList<ClassBookingView>>;

internal sealed class ListSessionBookingsHandler(IClassSessionRepository sessions, IClassBookingRepository bookings, BookingViews views)
    : IQueryHandler<ListSessionBookings, IReadOnlyList<ClassBookingView>>
{
    public async Task<Result<IReadOnlyList<ClassBookingView>>> Handle(ListSessionBookings query, CancellationToken cancellationToken)
    {
        if (await sessions.FindAsync(query.SessionId, cancellationToken) is not { } session || session.OfferingId != query.OfferingId)
        {
            return BookingErrors.SessionNotFound;
        }

        return Result.Success(await views.OfAsync(await bookings.ForSessionAsync(session.Id, cancellationToken), cancellationToken));
    }
}
