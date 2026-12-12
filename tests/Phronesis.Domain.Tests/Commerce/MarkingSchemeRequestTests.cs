using Phronesis.Domain.Commerce;
using Phronesis.Domain.Common;

namespace Phronesis.Domain.Tests.Commerce;

public sealed class MarkingSchemeRequestTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 9, 0, 0, TimeSpan.Zero);

    private static MarkingSchemeRequest Request(MarkingSchemeApproval? auto = null, DateTimeOffset? heldSince = null) =>
        MarkingSchemeRequest.Create(
            Guid.CreateVersion7(), "learner", Guid.CreateVersion7(), Guid.CreateVersion7(), null, null, null, auto, heldSince ?? Now, Now).Value;

    [Fact]
    public void A_reviewed_request_waits_a_day_after_the_paper_was_bought()
    {
        var request = Request(heldSince: Now.AddHours(-2));

        (request.Status, request.ReviewableFrom).ShouldBe((MarkingSchemeRequestStatus.UnderReview, Now.AddHours(22)));
        request.Approve(Guid.CreateVersion7(), Now.AddHours(21)).Error.ShouldBe(MarkingSchemeRequest.NotYet);
        request.Approve(Guid.CreateVersion7(), Now.AddHours(22)).IsSuccess.ShouldBeTrue();
        request.Approval.ShouldBe(MarkingSchemeApproval.Reviewed);
    }

    [Fact]
    public void Once_approved_a_free_scheme_is_fulfilled_and_a_priced_one_waits_for_payment()
    {
        var free = Request(MarkingSchemeApproval.Role);
        free.ReviewableFrom.ShouldBeNull();
        free.Approved(null, null, Now);
        (free.Status, free.FulfilledAt).ShouldBe((MarkingSchemeRequestStatus.Fulfilled, Now));

        var priced = Request(MarkingSchemeApproval.Bundled);
        var order = Guid.CreateVersion7();
        priced.Approved(50, order, Now);
        (priced.Status, priced.Price, priced.OrderId).ShouldBe((MarkingSchemeRequestStatus.AwaitingPayment, 50m, order));
        priced.Paid(Now.AddHours(1));
        (priced.Status, priced.FulfilledAt).ShouldBe((MarkingSchemeRequestStatus.Fulfilled, Now.AddHours(1)));
        priced.DomainEvents.OfType<MarkingSchemeRequestChanged>().Select(e => e.Status)
            .ShouldBe([MarkingSchemeRequestStatus.AwaitingPayment, MarkingSchemeRequestStatus.Fulfilled]);
    }

    [Fact]
    public void A_decline_needs_a_reason_and_closes_the_request()
    {
        var request = Request();
        request.Decline(" ", Guid.CreateVersion7(), Now).Error.ShouldBeOfType<ValidationError>();
        request.Decline("Ask your teacher.", Guid.CreateVersion7(), Now).IsSuccess.ShouldBeTrue();
        (request.Status, request.DeclineReason).ShouldBe((MarkingSchemeRequestStatus.Declined, "Ask your teacher."));
        request.Cancel(Now).Error.ShouldBe(MarkingSchemeRequest.NotOpen);
        request.Approve(Guid.CreateVersion7(), Now.AddDays(2)).Error.ShouldBe(MarkingSchemeRequest.NotOpen);
    }

    [Fact]
    public void A_requester_withdraws_an_open_request()
    {
        var request = Request();
        request.Cancel(Now).IsSuccess.ShouldBeTrue();
        request.Status.ShouldBe(MarkingSchemeRequestStatus.Cancelled);
    }
}
