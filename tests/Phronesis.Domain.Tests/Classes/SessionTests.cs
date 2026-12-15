using Phronesis.Domain.Classes;
using Phronesis.Domain.Common;

namespace Phronesis.Domain.Tests.Classes;

/// <summary>Meet links, scheduling and reminders (P8.5).</summary>
public sealed class SessionTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 6, 0, 0, TimeSpan.Zero);
    private static readonly Guid Teacher = Guid.CreateVersion7();
    private static readonly Guid Learner = Guid.CreateVersion7();
    private const string Link = "https://meet.google.com/abc-defg-hij";

    private static ClassSession Session(ClassKind kind = ClassKind.Group, int capacity = 5, int inDays = 3)
    {
        var offering = ClassOffering.Create(kind, new ClassTerms("Fractions", null, 7, "mathematics", [], capacity, 60, []), Teacher, Teacher).Value;
        offering.Publish(Now);
        return ClassSession.For(offering, Now.AddDays(inDays), Teacher, Now).Value;
    }

    private static ClassBooking Confirmed(ClassSession session)
    {
        var booking = ClassBooking.Request(session, Learner, Learner, null, Now).Value;
        session.TakeSeat().IsSuccess.ShouldBeTrue();
        booking.Confirm(usedCredit: false, Now).IsSuccess.ShouldBeTrue();
        return booking;
    }

    [Theory]
    [InlineData("https://meet.google.com/abc-defg-hij")]
    [InlineData("  https://meet.google.com/ABC-DEFG-HIJ  ")]
    [InlineData("meet.google.com/abc-defg-hij")]
    [InlineData("http://meet.google.com/abc-defg-hij")]
    [InlineData("https://meet.google.com/abc-defg-hij?authuser=0")]
    [InlineData("https://meet.google.com/abc-defg-hij/")]
    public void Meet_links_are_kept_in_one_form(string entered) =>
        MeetLinks.Parse(entered).Value.ShouldBe(Link);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("https://zoom.us/j/123456789")]
    [InlineData("https://meet.google.com/")]
    [InlineData("https://meet.google.com/abc-defg")]
    [InlineData("https://meet.google.com/abc-defg-hij-klm")]
    [InlineData("https://meet.google.com.evil.example/abc-defg-hij")]
    [InlineData("https://user@meet.google.com/abc-defg-hij")]
    [InlineData("https://meet.google.com:8443/abc-defg-hij")]
    [InlineData("https://meet.google.com/lookup/abc-defg-hij")]
    [InlineData("javascript:alert(1)")]
    public void Other_links_are_refused(string? entered) =>
        MeetLinks.Parse(entered).Error.ShouldBeOfType<ValidationError>();

    [Fact]
    public void Adding_the_link_is_raised_once_and_changing_it_again()
    {
        var session = Session();

        session.SetMeetLink(Link, Teacher, Now).IsSuccess.ShouldBeTrue();
        session.SetMeetLink(Link.ToUpperInvariant().Replace("HTTPS://MEET.GOOGLE.COM", "https://meet.google.com", StringComparison.Ordinal), Teacher, Now).IsSuccess.ShouldBeTrue();
        session.SetMeetLink("https://meet.google.com/xyz-wxyz-xyz", Teacher, Now.AddMinutes(5)).IsSuccess.ShouldBeTrue();

        (session.MeetLink, session.MeetLinkSetAt).ShouldBe(("https://meet.google.com/xyz-wxyz-xyz", (DateTimeOffset?)Now.AddMinutes(5)));
        session.DomainEvents.OfType<ClassMeetLinkSet>().Select(e => e.First).ShouldBe([true, false]);
    }

    [Fact]
    public void The_link_can_be_set_until_the_session_ends_but_not_on_a_cancelled_one()
    {
        var session = Session();
        session.SetMeetLink(Link, Teacher, session.StartsAt.AddMinutes(10)).IsSuccess.ShouldBeTrue();
        session.SetMeetLink(Link, Teacher, session.EndsAt).Error!.Code.ShouldBe("classes.session_ended");

        var cancelled = Session();
        cancelled.Cancel();
        cancelled.SetMeetLink(Link, Teacher, Now).Error!.Code.ShouldBe("classes.session_cancelled");
        Session().SetMeetLink("https://zoom.us/j/1", Teacher, Now).Error.ShouldBeOfType<ValidationError>();
    }

    [Fact]
    public void Only_confirmed_bookings_become_scheduled()
    {
        var session = Session();
        var booking = Confirmed(session);
        var request = ClassBooking.Request(Session(ClassKind.OneToOne, 1), Learner, Learner, null, Now).Value;

        booking.Schedule().ShouldBeTrue();
        booking.Status.ShouldBe(BookingStatus.Scheduled);
        booking.Schedule().ShouldBeFalse();
        request.Schedule().ShouldBeFalse();
        request.Status.ShouldBe(BookingStatus.Requested);
    }

    [Fact]
    public void A_moved_booking_is_scheduled_only_if_its_new_session_has_a_link()
    {
        var from = Session();
        var booking = Confirmed(from);
        booking.Schedule();

        var bare = Session(inDays: 4);
        booking.MoveTo(bare, BookingParty.Staff, Now).IsSuccess.ShouldBeTrue();
        booking.Status.ShouldBe(BookingStatus.Confirmed);

        var linked = Session(inDays: 5);
        linked.SetMeetLink(Link, Teacher, Now);
        booking.MoveTo(linked, BookingParty.Staff, Now).IsSuccess.ShouldBeTrue();
        booking.Status.ShouldBe(BookingStatus.Scheduled);
    }

    [Fact]
    public void Reminders_come_a_day_two_hours_and_fifteen_minutes_before_each_once()
    {
        var session = Session(inDays: 2);
        var start = session.StartsAt;

        session.DueReminder(start.AddHours(-25)).ShouldBe(ClassReminder.None);
        session.DueReminder(start.AddHours(-24)).ShouldBe(ClassReminder.DayBefore);
        session.Remind(ClassReminder.DayBefore, anyoneBooked: true, start.AddHours(-24));
        session.DueReminder(start.AddHours(-3)).ShouldBe(ClassReminder.None);
        session.DueReminder(start.AddHours(-2)).ShouldBe(ClassReminder.TwoHours);
        session.Remind(ClassReminder.TwoHours, true, start.AddHours(-2));
        session.DueReminder(start.AddMinutes(-15)).ShouldBe(ClassReminder.FifteenMinutes);
        session.Remind(ClassReminder.FifteenMinutes, true, start.AddMinutes(-15));
        session.DueReminder(start.AddMinutes(-5)).ShouldBe(ClassReminder.None);
        session.DueReminder(start).ShouldBe(ClassReminder.None);

        session.DomainEvents.OfType<ClassReminderDue>().Select(e => (e.Stage, e.LinkMissing))
            .ShouldBe([(ClassReminder.DayBefore, true), (ClassReminder.TwoHours, true), (ClassReminder.FifteenMinutes, true)]);
    }

    [Fact]
    public void A_late_booked_session_skips_the_reminders_it_overtook()
    {
        var session = Session(inDays: 2);
        session.SetMeetLink(Link, Teacher, Now);

        var due = session.DueReminder(session.StartsAt.AddMinutes(-90));
        due.ShouldBe(ClassReminder.TwoHours);
        session.Remind(due, true, session.StartsAt.AddMinutes(-90));

        session.DueReminder(session.StartsAt.AddMinutes(-60)).ShouldBe(ClassReminder.None);
        session.DomainEvents.OfType<ClassReminderDue>().ShouldHaveSingleItem().LinkMissing.ShouldBeFalse();
    }

    [Fact]
    public void Nobody_is_reminded_about_an_empty_or_cancelled_session()
    {
        var empty = Session(inDays: 2);
        empty.Remind(ClassReminder.DayBefore, anyoneBooked: false, Now);
        empty.LastReminder.ShouldBe(ClassReminder.DayBefore);
        empty.DomainEvents.OfType<ClassReminderDue>().ShouldBeEmpty();

        var cancelled = Session(inDays: 2);
        cancelled.Cancel();
        cancelled.DueReminder(cancelled.StartsAt.AddHours(-1)).ShouldBe(ClassReminder.None);
    }

    [Fact]
    public void Moving_a_session_starts_its_reminders_again()
    {
        var session = Session(inDays: 2);
        session.Remind(ClassReminder.DayBefore, true, session.StartsAt.AddHours(-20));

        session.MoveTo(session.StartsAt.AddDays(1), Now).IsSuccess.ShouldBeTrue();

        session.LastReminder.ShouldBe(ClassReminder.None);
        session.DueReminder(session.StartsAt.AddHours(-23)).ShouldBe(ClassReminder.DayBefore);
        session.DomainEvents.OfType<ClassSessionMoved>().ShouldHaveSingleItem();
    }
}
