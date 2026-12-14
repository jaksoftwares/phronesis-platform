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
}
