using Phronesis.Domain.Common;
using Phronesis.Domain.Support;

namespace Phronesis.Domain.Tests.Support;

/// <summary>Support requests (P9.3): targets, the conversation, escalation, resolution and rating.</summary>
public sealed class SupportTicketTests
{
    // Monday 15 December 2026, 09:00 in Nairobi.
    private static readonly DateTimeOffset Monday9 = new(2026, 12, 15, 6, 0, 0, TimeSpan.Zero);
    private static readonly Guid Requester = Guid.CreateVersion7();
    private static readonly Guid Agent = Guid.CreateVersion7();

    private static SupportTicket Ticket(TicketCategory category = TicketCategory.Other) =>
        SupportTicket.Submit(7, Requester, category, "Help", "Something is wrong.", "/learn", [], Monday9).Value;

    [Fact]
    public void Working_hours_skip_nights_and_weekends()
    {
        WorkingHours.Add(Monday9, TimeSpan.FromHours(4)).ShouldBe(Monday9.AddHours(4));
        var fridayFour = new DateTimeOffset(2026, 12, 18, 13, 0, 0, TimeSpan.Zero);
        WorkingHours.Add(fridayFour, TimeSpan.FromHours(2)).ShouldBe(new DateTimeOffset(2026, 12, 21, 6, 0, 0, TimeSpan.Zero), "one hour on Friday, one on Monday");
        WorkingHours.Add(new DateTimeOffset(2026, 12, 19, 7, 0, 0, TimeSpan.Zero), TimeSpan.FromHours(1))
            .ShouldBe(new DateTimeOffset(2026, 12, 21, 6, 0, 0, TimeSpan.Zero), "Saturday counts from Monday 08:00");
    }

    [Fact]
    public void A_new_request_has_a_reference_targets_and_its_first_message()
    {
        var t = Ticket(TicketCategory.Payments);
        (t.Reference, t.Status, t.Priority).ShouldBe(("T-00007", TicketStatus.New, TicketPriority.High));
        t.FirstResponseDue.ShouldBe(Monday9.AddHours(2));
        t.ResolveDue.ShouldBe(WorkingHours.Add(Monday9, 2 * WorkingHours.Day));
        t.Messages.ShouldHaveSingleItem().AuthorUserId.ShouldBe(Requester);
        t.DomainEvents.OfType<TicketRaised>().ShouldHaveSingleItem();
        Ticket().Priority.ShouldBe(TicketPriority.Normal);
    }

    [Theory]
    [InlineData("", "Body", "/x", "subject")]
    [InlineData("Help", "", "/x", "body")]
    [InlineData("Help", "Body", "https://evil.example", "pagePath")]
    public void Requests_are_checked(string subject, string body, string page, string problem)
    {
        var result = SupportTicket.Submit(1, Requester, TicketCategory.Other, subject, body, page, [], Monday9);
        ((ValidationError)result.Error!).Errors.Keys.ShouldContain(problem);
    }

    [Fact]
    public void An_answer_waits_for_the_requester_and_their_reply_reopens_the_work()
    {
        var t = Ticket();
        t.ReplyAsStaff(Agent, "Checking.", isInternal: true, [], Monday9.AddMinutes(5)).IsSuccess.ShouldBeTrue();
        (t.Status, t.FirstRespondedAt, t.AssigneeUserId).ShouldBe((TicketStatus.New, null, null), "a note isn't an answer");

        t.ReplyAsStaff(Agent, "Try again now.", isInternal: false, [], Monday9.AddMinutes(10));
        (t.Status, t.FirstRespondedAt, t.AssigneeUserId).ShouldBe((TicketStatus.WaitingOnRequester, Monday9.AddMinutes(10), Agent));
        t.ResponseOverdue(Monday9.AddDays(3)).ShouldBeFalse();

        t.ReplyAsRequester("Still broken.", [], Monday9.AddMinutes(20));
        t.Status.ShouldBe(TicketStatus.Open);
    }

    [Fact]
    public void A_new_priority_moves_the_targets_from_when_it_was_raised()
    {
        var t = Ticket();
        t.Triage(TicketCategory.Technical, TicketPriority.Urgent, Monday9.AddHours(1)).IsSuccess.ShouldBeTrue();
        t.FirstResponseDue.ShouldBe(Monday9.AddHours(1));
        t.ResponseOverdue(Monday9.AddHours(1)).ShouldBeTrue();
    }

    [Fact]
    public void Escalation_happens_once_and_not_after_resolving()
    {
        var t = Ticket();
        t.Escalate("", automatic: false, Monday9).IsFailure.ShouldBeTrue();
        t.Escalate("Angry parent", automatic: false, Monday9).IsSuccess.ShouldBeTrue();
        t.Escalate("Again", automatic: true, Monday9).IsFailure.ShouldBeTrue();
        t.DomainEvents.OfType<TicketEscalated>().ShouldHaveSingleItem();

        var resolved = Ticket();
        resolved.Resolve(Monday9);
        resolved.Escalate("Too late", automatic: true, Monday9).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public void Resolved_requests_can_be_reopened_by_a_reply_rated_once_and_close_when_quiet()
    {
        var t = Ticket();
        t.Rate(5, null, Monday9).IsFailure.ShouldBeTrue();
        t.Resolve(Monday9).IsSuccess.ShouldBeTrue();
        t.Resolve(Monday9).IsFailure.ShouldBeTrue();

        t.ReplyAsRequester("One more thing", [], Monday9.AddHours(1));
        (t.Status, t.ResolvedAt).ShouldBe((TicketStatus.Open, null));

        t.Resolve(Monday9.AddHours(2));
        t.Rate(6, null, Monday9).IsFailure.ShouldBeTrue();
        t.Rate(4, "  Helpful ", Monday9.AddHours(3)).IsSuccess.ShouldBeTrue();
        (t.Rating, t.RatingComment).ShouldBe((4, "Helpful"));
        t.Rate(5, null, Monday9).IsFailure.ShouldBeTrue();

        t.CloseIfQuiet(Monday9.AddDays(3)).ShouldBeFalse();
        t.CloseIfQuiet(Monday9.AddHours(2) + SupportTicket.ReopenWindow).ShouldBeTrue();
        t.Status.ShouldBe(TicketStatus.Closed);
        t.ReplyAsRequester("Hello?", [], Monday9.AddDays(9)).IsFailure.ShouldBeTrue();
        t.ReplyAsStaff(Agent, "Note for the file", isInternal: true, [], Monday9.AddDays(9)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public void Assigning_tells_the_assignee_and_moves_a_new_request_on()
    {
        var t = Ticket();
        t.Assign(Agent, Guid.CreateVersion7(), Monday9).IsSuccess.ShouldBeTrue();
        t.Status.ShouldBe(TicketStatus.Open);
        t.DomainEvents.OfType<TicketAssigned>().ShouldHaveSingleItem().AssigneeUserId.ShouldBe(Agent);
        t.Assign(Agent, Agent, Monday9).IsSuccess.ShouldBeTrue();
        t.DomainEvents.OfType<TicketAssigned>().Count().ShouldBe(1, "no change, no news");
    }
}
