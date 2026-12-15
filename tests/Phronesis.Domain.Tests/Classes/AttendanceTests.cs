using Phronesis.Domain.Classes;
using Phronesis.Domain.Common;

namespace Phronesis.Domain.Tests.Classes;

/// <summary>Attendance, feedback, notes, teacher no-shows and class incidents (P8.6, O-05).</summary>
public sealed class AttendanceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 6, 0, 0, TimeSpan.Zero);
    private static readonly Guid Teacher = Guid.CreateVersion7();
    private static readonly Guid Learner = Guid.CreateVersion7();

    private static ClassSession Session(ClassKind kind = ClassKind.OneToOne, int capacity = 1)
    {
        var offering = ClassOffering.Create(kind, new ClassTerms("Fractions", null, 7, "mathematics", [], capacity, 60, []), Teacher, Teacher).Value;
        offering.Publish(Now);
        return ClassSession.For(offering, Now.AddDays(1), Teacher, Now).Value;
    }

    /// <summary>A confirmed one-to-one booking that used a credit.</summary>
    private static (ClassSession Session, ClassBooking Booking) Booked()
    {
        var session = Session();
        var booking = ClassBooking.Request(session, Learner, Learner, null, Now).Value;
        session.TakeSeat();
        booking.Confirm(usedCredit: true, Now).IsSuccess.ShouldBeTrue();
        return (session, booking);
    }

    [Theory]
    [InlineData(Attendance.Present, BookingStatus.Completed, false)]
    [InlineData(Attendance.Late, BookingStatus.Completed, false)]
    [InlineData(Attendance.Absent, BookingStatus.NoShow, false)]
    [InlineData(Attendance.Excused, BookingStatus.Excused, true)]
    public void Attendance_settles_the_booking_and_only_an_excused_absence_returns_the_credit(Attendance mark, BookingStatus status, bool creditBack)
    {
        var (session, booking) = Booked();

        var marked = booking.MarkAttendance(mark, session.EndsAt);

        marked.Value.ShouldBe(creditBack);
        (booking.Status, booking.Attendance, booking.CreditReturned).ShouldBe((status, (Attendance?)mark, creditBack));
        booking.DomainEvents.OfType<ClassAttendanceMarked>().ShouldHaveSingleItem().Attendance.ShouldBe(mark);
    }

    [Fact]
    public void Attendance_is_marked_once_between_the_start_and_a_week_after()
    {
        var (session, booking) = Booked();

        booking.MarkAttendance(Attendance.Present, session.StartsAt.AddMinutes(-1)).Error!.Code.ShouldBe("classes.class_not_started");
        booking.MarkAttendance(Attendance.Present, session.EndsAt + ClassBooking.AttendanceWindow + TimeSpan.FromMinutes(1)).Error!.Code.ShouldBe("classes.attendance_closed");
        booking.MarkAttendance(Attendance.Present, session.StartsAt).IsSuccess.ShouldBeTrue();
        booking.MarkAttendance(Attendance.Absent, session.EndsAt).Error!.Code.ShouldBe("classes.attendance_not_open");
    }

    [Fact]
    public void Learners_rate_an_attended_class_once_within_two_weeks()
    {
        var (session, booking) = Booked();
        booking.GiveFeedback(5, null, session.EndsAt).Error!.Code.ShouldBe("classes.feedback_not_open");

        booking.MarkAttendance(Attendance.Present, session.EndsAt);
        booking.GiveFeedback(0, null, session.EndsAt).Error.ShouldBeOfType<ValidationError>();
        booking.GiveFeedback(6, null, session.EndsAt).Error.ShouldBeOfType<ValidationError>();
        booking.GiveFeedback(4, new string('x', ClassBooking.MaxFeedbackLength + 1), session.EndsAt).Error.ShouldBeOfType<ValidationError>();
        booking.GiveFeedback(4, "  Clear and patient. ", session.EndsAt + ClassBooking.FeedbackWindow + TimeSpan.FromMinutes(1)).Error!.Code.ShouldBe("classes.feedback_closed");

        booking.GiveFeedback(4, "  Clear and patient. ", session.EndsAt.AddHours(1)).IsSuccess.ShouldBeTrue();
        (booking.FeedbackRating, booking.FeedbackComment).ShouldBe((4, "Clear and patient."));
        booking.GiveFeedback(5, null, session.EndsAt.AddHours(2)).Error!.Code.ShouldBe("classes.feedback_given");
    }

    [Fact]
    public void Absent_and_excused_learners_cannot_rate()
    {
        var (session, booking) = Booked();
        booking.MarkAttendance(Attendance.Absent, session.EndsAt);
        booking.GiveFeedback(3, null, session.EndsAt).Error!.Code.ShouldBe("classes.feedback_not_open");
    }

    [Fact]
    public void An_upheld_teacher_no_show_returns_the_credit_even_after_attendance_was_marked()
    {
        var (session, booking) = Booked();
        booking.MarkAttendance(Attendance.Absent, session.EndsAt);

        booking.EndForTeacherNoShow(session.EndsAt.AddHours(1)).ShouldBeTrue();

        (booking.Status, booking.TeacherNoShow, booking.CreditReturned, booking.CancelledBy).ShouldBe((BookingStatus.Cancelled, true, true, (BookingParty?)BookingParty.Teacher));
        booking.CancelReason.ShouldBe(ClassBooking.TeacherNoShowReason);
        booking.EndForTeacherNoShow(session.EndsAt.AddHours(2)).ShouldBeFalse("already ended");
    }

    [Fact]
    public void An_excused_booking_already_got_its_credit_back()
    {
        var (session, booking) = Booked();
        booking.MarkAttendance(Attendance.Excused, session.EndsAt);

        booking.EndForTeacherNoShow(session.EndsAt.AddHours(1)).ShouldBeFalse();
        booking.TeacherNoShow.ShouldBeFalse();
    }

    [Fact]
    public void Notes_are_written_from_the_start_of_the_session()
    {
        var session = Session();

        session.SetNotes("Covered", session.StartsAt.AddMinutes(-1)).Error!.Code.ShouldBe("classes.class_not_started");
        session.SetNotes(new string('x', ClassSession.MaxNotesLength + 1), session.EndsAt).Error.ShouldBeOfType<ValidationError>();
        session.SetNotes("  Adding unlike fractions; practise page 12. ", session.EndsAt).IsSuccess.ShouldBeTrue();
        session.Notes.ShouldBe("Adding unlike fractions; practise page 12.");
        session.SetNotes("  ", session.EndsAt).IsSuccess.ShouldBeTrue();
        session.Notes.ShouldBeNull();
    }

    [Fact]
    public void A_missed_class_is_reported_by_the_learners_side_from_a_quarter_hour_in_until_two_days_after()
    {
        var session = Session();
        ClassIncident Report(DateTimeOffset at, BookingParty party = BookingParty.Learner) =>
            ClassIncident.Raise(ClassIncidentKind.TeacherNoShow, session, null, Learner, party, "Nobody came.", at).Value;

        ClassIncident.Raise(ClassIncidentKind.TeacherNoShow, session, null, Learner, BookingParty.Learner, "Nobody came.", session.StartsAt.AddMinutes(10))
            .Error!.Code.ShouldBe("classes.no_show_not_open");
        ClassIncident.Raise(ClassIncidentKind.TeacherNoShow, session, null, Learner, BookingParty.Learner, "Nobody came.", session.EndsAt.AddHours(49))
            .Error!.Code.ShouldBe("classes.no_show_not_open");
        ClassIncident.Raise(ClassIncidentKind.TeacherNoShow, session, null, Teacher, BookingParty.Teacher, "Nobody came.", session.EndsAt)
            .Error!.Code.ShouldBe("classes.no_show_not_open");
        ClassIncident.Raise(ClassIncidentKind.TeacherNoShow, session, null, Learner, BookingParty.Learner, " ", session.EndsAt).Error.ShouldBeOfType<ValidationError>();

        var incident = Report(session.StartsAt.AddMinutes(20));
        (incident.Status, incident.TeacherUserId, incident.Description).ShouldBe((ClassIncidentStatus.Open, Teacher, "Nobody came."));
        incident.DomainEvents.OfType<ClassIncidentRaised>().ShouldHaveSingleItem();
    }

    [Fact]
    public void Concerns_can_be_raised_at_any_time_and_incidents_are_resolved_once_with_a_note()
    {
        var session = Session(ClassKind.Group, 5);
        var concern = ClassIncident.Raise(ClassIncidentKind.Concern, session, null, Teacher, BookingParty.Teacher, "A learner shared their phone number.", Now).Value;

        concern.Resolve(true, Teacher, "", Now).Error.ShouldBeOfType<ValidationError>();
        concern.Resolve(true, Teacher, "Spoke to the guardian.", Now).IsSuccess.ShouldBeTrue();
        (concern.Status, concern.ResolutionNote).ShouldBe((ClassIncidentStatus.Upheld, "Spoke to the guardian."));
        concern.Resolve(false, Teacher, "Again", Now).Error!.Code.ShouldBe("classes.incident_resolved");
        concern.DomainEvents.OfType<ClassIncidentResolved>().ShouldHaveSingleItem().Upheld.ShouldBeTrue();
    }
}
