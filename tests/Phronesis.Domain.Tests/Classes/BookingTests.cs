using Phronesis.Domain.Classes;
using Phronesis.Domain.Common;

namespace Phronesis.Domain.Tests.Classes;

public sealed class BookingTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 6, 0, 0, TimeSpan.Zero);
    private static readonly Guid Teacher = Guid.CreateVersion7();
    private static readonly Guid Learner = Guid.CreateVersion7();

    private static ClassOffering Offering(ClassKind kind = ClassKind.OneToOne, int capacity = 1, bool publish = true)
    {
        var offering = ClassOffering.Create(kind, new ClassTerms("Fractions", null, 7, "mathematics", [], capacity, 60, []), Teacher, Teacher).Value;
        if (publish)
        {
            offering.Publish(Now);
        }

        return offering;
    }

    private static ClassSession Session(ClassKind kind = ClassKind.OneToOne, int capacity = 1, int inDays = 3) =>
        ClassSession.For(Offering(kind, capacity), Now.AddDays(inDays), Teacher, Now).Value;

    [Fact]
    public void A_session_runs_for_the_class_length_from_a_quarter_hour_ahead()
    {
        var session = Session();

        (session.EndsAt - session.StartsAt, session.Capacity, session.SeatsLeft).ShouldBe((TimeSpan.FromHours(1), 1, 1));
        ClassSession.For(Offering(), Now.AddDays(1).AddMinutes(10), Teacher, Now).Error.ShouldBeOfType<ValidationError>();
        ClassSession.For(Offering(), Now.AddHours(-1), Teacher, Now).Error.ShouldBeOfType<ValidationError>();
        ClassSession.For(Offering(publish: false), Now.AddDays(1), Teacher, Now).Error!.Code.ShouldBe("classes.offering_not_published");
    }

    [Fact]
    public void Seats_are_never_taken_beyond_capacity()
    {
        var session = Session(ClassKind.Group, capacity: 2);

        session.TakeSeat().IsSuccess.ShouldBeTrue();
        session.TakeSeat().IsSuccess.ShouldBeTrue();
        session.TakeSeat().Error!.Code.ShouldBe("classes.session_full");

        session.ReleaseSeat();
        session.SeatsLeft.ShouldBe(1);
    }

    [Fact]
    public void A_request_lapses_after_two_days_or_when_the_class_starts_if_sooner()
    {
        ClassBooking.Request(Session(inDays: 5), Learner, Learner, null, Now).Value.ExpiresAt.ShouldBe(Now.AddHours(48));

        var soon = Session(inDays: 1);
        ClassBooking.Request(soon, Learner, Learner, null, Now).Value.ExpiresAt.ShouldBe(soon.StartsAt);
    }

    [Fact]
    public void Confirming_records_the_credit_used_and_only_works_on_an_open_request()
    {
        var booking = ClassBooking.Request(Session(), Learner, Guid.CreateVersion7(), "  Fractions please ", Now).Value;
        booking.Note.ShouldBe("Fractions please");

        booking.Confirm(usedCredit: true, Now.AddHours(1)).IsSuccess.ShouldBeTrue();

        (booking.Status, booking.CreditReference, booking.ExpiresAt).ShouldBe((BookingStatus.Confirmed, $"class-booking:{booking.Id}", (DateTimeOffset?)null));
        booking.Confirm(true, Now).Error!.Code.ShouldBe("classes.booking_not_requested");
        booking.DomainEvents.OfType<ClassBookingConfirmed>().ShouldHaveSingleItem();
    }

    [Fact]
    public void A_lapsed_request_cannot_be_confirmed_and_ends_by_the_system()
    {
        var booking = ClassBooking.Request(Session(inDays: 5), Learner, Learner, null, Now).Value;

        booking.Lapse(Now.AddHours(47)).Error!.Code.ShouldBe("classes.booking_not_lapsed");
        booking.Confirm(true, Now.AddHours(49)).Error!.Code.ShouldBe("classes.booking_lapsed");
        booking.Lapse(Now.AddHours(49)).IsSuccess.ShouldBeTrue();

        (booking.Status, booking.CancelledBy, booking.IsActive).ShouldBe((BookingStatus.Cancelled, (BookingParty?)BookingParty.System, false));
        booking.DomainEvents.OfType<ClassBookingCancelled>().Single().WasConfirmed.ShouldBeFalse();
    }

    [Fact]
    public void A_teacher_declines_a_request_with_a_reason()
    {
        var booking = ClassBooking.Request(Session(), Learner, Learner, null, Now).Value;

        booking.Decline(" ", Now).Error.ShouldBeOfType<ValidationError>();
        booking.Decline("I'm away that week.", Now).IsSuccess.ShouldBeTrue();

        (booking.Status, booking.CancelledBy, booking.CancelReason).ShouldBe((BookingStatus.Cancelled, (BookingParty?)BookingParty.Teacher, "I'm away that week."));
        booking.Decline("Again", Now).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public void A_note_is_kept_short() =>
        ClassBooking.Request(Session(), Learner, Learner, new string('x', 501), Now).Error.ShouldBeOfType<ValidationError>();

    private static ClassBooking Confirmed(int inDays = 3, ClassKind kind = ClassKind.OneToOne)
    {
        var session = Session(kind, kind == ClassKind.Group ? 5 : 1, inDays);
        var booking = ClassBooking.Request(session, Learner, Learner, null, Now).Value;
        booking.Confirm(usedCredit: kind == ClassKind.OneToOne, Now);
        return booking;
    }

    [Fact]
    public void A_learner_cancelling_a_day_or_more_ahead_gets_the_credit_back()
    {
        var booking = Confirmed(inDays: 3);

        booking.Cancel(BookingParty.Learner, null, Now).Value.ShouldBeTrue();

        (booking.Status, booking.CreditReturned, booking.LateCancellation, booking.CancelledBy).ShouldBe((BookingStatus.Cancelled, true, false, (BookingParty?)BookingParty.Learner));
    }

    [Fact]
    public void A_learner_cancelling_inside_a_day_uses_the_credit()
    {
        var booking = Confirmed(inDays: 3);

        booking.Cancel(BookingParty.Learner, "Sick", booking.StartsAt.AddHours(-23)).Value.ShouldBeFalse();

        (booking.CreditReturned, booking.LateCancellation, booking.CancelReason).ShouldBe((false, true, "Sick"));
    }

    [Theory]
    [InlineData(BookingParty.Teacher)]
    [InlineData(BookingParty.Staff)]
    public void Teachers_and_staff_cancel_with_a_reason_and_the_credit_always_comes_back(BookingParty by)
    {
        var booking = Confirmed(inDays: 3);
        var late = booking.StartsAt.AddHours(-1);

        booking.Cancel(by, null, late).Error.ShouldBeOfType<ValidationError>();
        booking.Cancel(by, "Power cut at the school", late).Value.ShouldBeTrue();
    }

    [Fact]
    public void Withdrawing_a_request_or_cancelling_a_group_place_involves_no_credit()
    {
        var request = ClassBooking.Request(Session(), Learner, Learner, null, Now).Value;
        request.Cancel(BookingParty.Learner, null, Now).Value.ShouldBeFalse();
        request.CancelReason.ShouldBe("Request withdrawn.");

        Confirmed(kind: ClassKind.Group).Cancel(BookingParty.Learner, null, Now).Value.ShouldBeFalse();
    }

    [Fact]
    public void Nothing_is_cancelled_once_the_class_has_started_or_ended()
    {
        var booking = Confirmed(inDays: 3);
        booking.Cancel(BookingParty.Staff, "x", booking.StartsAt).Error!.Code.ShouldBe("classes.booking_started");

        booking.Cancel(BookingParty.Learner, null, Now);
        booking.Cancel(BookingParty.Learner, null, Now).Error!.Code.ShouldBe("classes.booking_ended");
    }

    [Fact]
    public void A_learner_moves_a_confirmed_class_twice_at_most_and_a_day_ahead()
    {
        var booking = Confirmed(inDays: 5);
        var later = Session(inDays: 6);

        booking.MoveTo(later, BookingParty.Learner, Now).IsSuccess.ShouldBeTrue();
        (booking.SessionId, booking.StartsAt, booking.Reschedules).ShouldBe((later.Id, later.StartsAt, 1));
        booking.DomainEvents.OfType<ClassBookingMoved>().Single().To.ShouldBe(later.StartsAt);

        booking.MoveTo(Session(inDays: 7), BookingParty.Learner, Now).IsSuccess.ShouldBeTrue();
        booking.MoveTo(Session(inDays: 8), BookingParty.Learner, Now).Error!.Code.ShouldBe("classes.moved_too_often");
        booking.MoveTo(Session(inDays: 8), BookingParty.Teacher, Now).IsSuccess.ShouldBeTrue("teachers aren't limited");

        booking.MoveTo(Session(inDays: 9), BookingParty.Learner, booking.StartsAt.AddHours(-2)).Error!.Code.ShouldBe("classes.too_late_to_move");
    }

    [Fact]
    public void Requests_are_withdrawn_rather_than_moved() =>
        ClassBooking.Request(Session(), Learner, Learner, null, Now).Value.MoveTo(Session(inDays: 4), BookingParty.Learner, Now).Error!.Code.ShouldBe("classes.booking_not_confirmed");

    [Fact]
    public void A_session_moves_to_another_quarter_hour_keeping_its_length()
    {
        var session = Session(inDays: 3);

        session.MoveTo(Now.AddDays(4).AddMinutes(30), Now).IsSuccess.ShouldBeTrue();
        (session.StartsAt, session.EndsAt - session.StartsAt).ShouldBe((Now.AddDays(4).AddMinutes(30), TimeSpan.FromHours(1)));
        session.MoveTo(Now.AddDays(4).AddMinutes(10), Now).Error.ShouldBeOfType<ValidationError>();
    }
}
