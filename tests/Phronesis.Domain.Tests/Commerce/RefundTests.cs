using Phronesis.Domain.Commerce;
using Phronesis.Domain.Common;

namespace Phronesis.Domain.Tests.Commerce;

public sealed class RefundTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 9, 0, 0, TimeSpan.Zero);

    private static readonly Guid Finance = Guid.CreateVersion7();

    private static Order Paid(decimal amount = 8000)
    {
        var plan = Plan.Create("learner-month", PlanAudience.Learner, "Monthly", null, 8000, "P1M",
            [new PlanEntitlement(EntitlementCatalogue.ContentPremium, null, null)], 0).Value;
        plan.Offer(Now).IsSuccess.ShouldBeTrue();
        var order = Order.ForPlan(plan, Guid.CreateVersion7(), Guid.CreateVersion7(), 10001, Now, TimeSpan.FromDays(3)).Value;
        order.RecordPayment(amount, null, false, Now.AddHours(1), TimeSpan.FromDays(3)).IsSuccess.ShouldBeTrue();
        return order;
    }

    [Fact]
    public void Refunds_add_up_to_no_more_than_was_paid()
    {
        var order = Paid();
        var first = Refund.Record(order, 3000, "Partly unused.", "skl5ref001", Now.AddDays(1), false, Finance, Now.AddDays(1)).Value;
        (first.Code, first.Amount, first.EndedAccess, order.AmountRefunded).ShouldBe(("SKL5REF001", 3000m, false, 3000m));
        first.DomainEvents.OfType<RefundRecorded>().Single().OrderId.ShouldBe(order.Id);

        var tooMuch = Refund.Record(order, 5001, "Rest", "SKL5REF002", Now.AddDays(1), true, Finance, Now.AddDays(1));
        tooMuch.Error.ShouldBeOfType<ValidationError>().Errors["amount"].Single().ShouldBe("At most KES 5,000 can be refunded on this order.");

        Refund.Record(order, 5000, "Rest", "SKL5REF002", Now.AddDays(1), true, Finance, Now.AddDays(1)).IsSuccess.ShouldBeTrue();
        order.AmountRefunded.ShouldBe(8000m);
        Refund.Record(order, 1, "Again", "SKL5REF003", Now.AddDays(1), false, Finance, Now.AddDays(1)).Error!.Code.ShouldBe("commerce.nothing_to_refund");
    }

    [Fact]
    public void A_refund_needs_a_reason_a_code_whole_shillings_and_a_sensible_time()
    {
        var order = Paid();
        var refused = Refund.Record(order, 10.5m, " ", "nope", Now.AddDays(2), false, Finance, Now);
        refused.Error.ShouldBeOfType<ValidationError>().Errors.Keys.ShouldBe(["amount", "reason", "code", "refundedAt"], ignoreOrder: true);
        Refund.Record(order, 10, "x", "SKL5REF004", Now.AddDays(-1), false, Finance, Now).Error.ShouldBeOfType<ValidationError>().Errors.Keys.ShouldBe(["refundedAt"]);
        order.AmountRefunded.ShouldBe(0m);
    }

    [Fact]
    public void Nothing_can_be_refunded_before_anything_is_paid()
    {
        var plan = Plan.Create("learner-month", PlanAudience.Learner, "Monthly", null, 8000, "P1M",
            [new PlanEntitlement(EntitlementCatalogue.ContentPremium, null, null)], 0).Value;
        plan.Offer(Now);
        var order = Order.ForPlan(plan, Guid.CreateVersion7(), Guid.CreateVersion7(), 10002, Now, TimeSpan.FromDays(3)).Value;
        Refund.Record(order, 100, "x", "SKL5REF005", Now, false, Finance, Now).Error!.Code.ShouldBe("commerce.nothing_to_refund");
    }
}
