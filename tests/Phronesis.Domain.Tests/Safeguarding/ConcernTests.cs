using Phronesis.Domain.Content;
using Phronesis.Domain.Safeguarding;

namespace Phronesis.Domain.Tests.Safeguarding;

/// <summary>Concerns, restrictions and takedowns (P10.5).</summary>
public sealed class ConcernTests
{
    // Monday 14 December 2026, 09:00 in Nairobi.
    private static readonly DateTimeOffset Monday9 = new(2026, 12, 14, 6, 0, 0, TimeSpan.Zero);
    private static readonly Guid Reporter = Guid.CreateVersion7();
    private static readonly Guid About = Guid.CreateVersion7();
    private static readonly Guid Lead = Guid.CreateVersion7();

    private static Concern Raised(ConcernSubject subject = ConcernSubject.Person, bool inDanger = false) =>
        Concern.Raise(7, subject, About, About, "Words", Reporter, " It worries me. ", inDanger, Monday9).Value;

    [Theory]
    [InlineData(ConcernSubject.Person, true, ConcernSeverity.Urgent, 1)]
    [InlineData(ConcernSubject.Person, false, ConcernSeverity.High, 4)]
    [InlineData(ConcernSubject.ClassAnswer, false, ConcernSeverity.High, 4)]
    [InlineData(ConcernSubject.Resource, false, ConcernSeverity.Normal, 24)]
    public void How_serious_it_is_decides_how_soon_someone_takes_it_on(ConcernSubject subject, bool inDanger, ConcernSeverity severity, int dueInHours)
    {
        var c = Raised(subject, inDanger);
        (c.Reference, c.Severity, c.Status, c.Description).ShouldBe(("C-00007", severity, ConcernStatus.New, "It worries me."));

        // A working day is nine hours, so it ends as the day after begins: Monday 09:00 to Tuesday 09:00.
        c.PickUpDue.ShouldBe(Monday9.AddHours(dueInHours));
        c.DomainEvents.OfType<ConcernRaised>().ShouldHaveSingleItem();
    }

    [Fact]
    public void It_needs_words()
    {
        Concern.Raise(1, ConcernSubject.Other, null, null, null, Reporter, "  ", false, Monday9).IsFailure.ShouldBeTrue();
        Concern.Raise(1, ConcernSubject.Other, null, null, null, Reporter, new string('x', Concern.MaxDescriptionLength + 1), false, Monday9).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public void It_is_taken_on_worked_on_and_closed_with_everything_on_record()
    {
        var c = Raised();
        c.Assign(About, "Them", Lead, Monday9).Error.ShouldBe(ConcernErrors.AboutThem);
        c.Assign(Lead, "Jane", Lead, Monday9.AddHours(1)).IsSuccess.ShouldBeTrue();
        (c.Status, c.PickedUpAt).ShouldBe((ConcernStatus.InProgress, Monday9.AddHours(1)));
        c.DomainEvents.OfType<ConcernAssigned>().ShouldBeEmpty("nobody is told of what they did themselves");

        c.AddNote("Spoke to the family.", Lead, Monday9.AddHours(2));
        c.Close(ConcernOutcome.ActionTaken, "Teacher stopped.", Lead, Monday9.AddHours(3)).IsSuccess.ShouldBeTrue();
        c.Close(ConcernOutcome.ActionTaken, "Again", Lead, Monday9.AddHours(3)).Error.ShouldBe(ConcernErrors.Closed);
        c.Judge(ConcernSeverity.Normal, null, Lead, Monday9.AddHours(3)).Error.ShouldBe(ConcernErrors.Closed);

        c.Reopen("The family wrote again.", Lead, Monday9.AddHours(4)).IsSuccess.ShouldBeTrue();
        (c.Status, c.Outcome, c.ClosedAt).ShouldBe((ConcernStatus.InProgress, null, null));
        c.Records.Select(r => r.Kind).ShouldBe([ConcernRecordKind.Assigned, ConcernRecordKind.Note, ConcernRecordKind.Closed, ConcernRecordKind.Reopened]);
    }

    [Fact]
    public void Making_it_urgent_tells_the_admins_and_counts_from_when_it_was_raised()
    {
        var c = Raised(ConcernSubject.Resource);
        c.Judge(ConcernSeverity.Urgent, "A child is named.", Lead, Monday9.AddHours(3)).IsSuccess.ShouldBeTrue();
        (c.PickUpDue, c.EscalatedAt).ShouldBe((Monday9.AddHours(1), Monday9.AddHours(3)));
        c.IsOverdueAt(Monday9.AddHours(3)).ShouldBeTrue();
        c.DomainEvents.OfType<ConcernEscalated>().ShouldHaveSingleItem();
    }

    [Fact]
    public void One_from_a_class_tells_nobody_a_second_time()
    {
        var c = Concern.FromClass(1, Guid.NewGuid(), About, "Fractions", Reporter, "x", Monday9);
        c.Close(ConcernOutcome.NoActionNeeded, "Fine", Lead, Monday9);
        c.DomainEvents.ShouldBeEmpty();
    }

    [Fact]
    public void Restrictions_end_at_their_time_or_when_lifted()
    {
        var timed = Restriction.Impose(About, RestrictionKind.Booking, "Missed five classes.", null, Lead, Monday9, Monday9.AddDays(7));
        timed.IsActiveAt(Monday9.AddDays(6)).ShouldBeTrue();
        timed.IsActiveAt(Monday9.AddDays(7)).ShouldBeFalse();
        timed.Lift(Lead, Monday9.AddDays(8)).IsFailure.ShouldBeTrue();

        var open = Restriction.Impose(About, RestrictionKind.Teaching, "While we look into it.", null, Lead, Monday9, null);
        open.Lift(Lead, Monday9.AddDays(30)).IsSuccess.ShouldBeTrue();
        open.IsActiveAt(Monday9.AddDays(30)).ShouldBeFalse();
        open.DomainEvents.OfType<RestrictionChanged>().Select(e => e.Lifted).ShouldBe([false, true]);
    }

    [Fact]
    public void Only_published_resources_are_taken_down()
    {
        var draft = Resource.Draft(About, ResourceType.Notes, "Photosynthesis", null, ResourceLicence.Create(LicenceType.PhronesisOriginal, "Phronesis", null, null).Value, Monday9).Value;
        draft.TakeDown("Names a child.", Lead, Monday9).IsFailure.ShouldBeTrue();
        draft.Restore(Monday9).IsFailure.ShouldBeTrue();
        draft.WithdrawForGood(Monday9).IsFailure.ShouldBeTrue();
    }
}
