using Phronesis.Domain.Commerce;

namespace Phronesis.Domain.Tests.Commerce;

public sealed class OrderTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 9, 0, 0, TimeSpan.Zero);

    private static readonly Guid Guardian = Guid.CreateVersion7();
    private static readonly Guid Learner = Guid.CreateVersion7();

    private static Plan Month(bool onSale = true)
    {
        var plan = Plan.Create("learner-month", PlanAudience.Learner, "Monthly", null, 8000, "P1M",
            [new PlanEntitlement(EntitlementCatalogue.ContentPremium, null, null)], 0).Value;
        if (onSale)
        {
            plan.Offer(Now).IsSuccess.ShouldBeTrue();
        }

        return plan;
    }

    [Fact]
    public void An_order_keeps_the_plan_as_sold_and_is_referenced_by_its_invoice_number()
    {
        var plan = Month();
        var order = Order.ForPlan(plan, Guardian, Learner, 10001, Now, TimeSpan.FromDays(3)).Value;

        (order.Reference, order.Total, order.Status, order.DueAt).ShouldBe(("PHX-10001", 8000m, OrderStatus.AwaitingPayment, Now.AddDays(3)));
        var item = order.Items.Single();
        (item.Code, item.Description, item.Duration, item.Total).ShouldBe(("learner-month", "Monthly", "P1M", 8000m));
        item.Grants!.Single().Key.ShouldBe(EntitlementCatalogue.ContentPremium);
        (order.PayerId, order.ForUserId).ShouldBe((Guardian, Learner));
    }

    [Fact]
    public void Only_plans_on_sale_are_sold() =>
        Order.ForPlan(Month(onSale: false), Guardian, Guardian, 1, Now, TimeSpan.FromDays(3)).Error!.Code.ShouldBe("commerce.plan_not_on_sale");

    [Fact]
    public void Unpaid_invoices_expire_at_their_due_time()
    {
        var order = Order.ForPlan(Month(), Guardian, Guardian, 1, Now, TimeSpan.FromDays(3)).Value;
        order.Expire(Now.AddDays(2)).ShouldBeFalse();
        (order.IsOpenAt(Now.AddDays(3)), order.StatusAt(Now.AddDays(3))).ShouldBe((false, OrderStatus.Expired));

        order.Expire(Now.AddDays(4)).ShouldBeTrue();
        (order.Status, order.ClosedAt).ShouldBe((OrderStatus.Expired, Now.AddDays(3)));
        order.Expire(Now.AddDays(5)).ShouldBeFalse();
        order.Cancel(Now.AddDays(5)).Error!.Code.ShouldBe("commerce.order_not_open");
    }

    [Fact]
    public void An_open_order_can_be_cancelled_once()
    {
        var order = Order.ForPlan(Month(), Guardian, Guardian, 1, Now, TimeSpan.FromDays(3)).Value;
        order.Cancel(Now.AddHours(1)).IsSuccess.ShouldBeTrue();
        (order.Status, order.ClosedAt).ShouldBe((OrderStatus.Cancelled, Now.AddHours(1)));
        order.Cancel(Now.AddHours(2)).IsFailure.ShouldBeTrue();
        order.Expire(Now.AddDays(4)).ShouldBeFalse();
    }

    [Theory]
    [InlineData("PHX-10001", 10001L)]
    [InlineData(" phx-10 001 ", 10001L)]
    [InlineData("PHX-", null)]
    [InlineData("PHX-12a", null)]
    [InlineData("10001", null)]
    [InlineData(null, null)]
    public void References_read_back_to_invoice_numbers(string? reference, long? number) =>
        Order.ParseReference(reference).ShouldBe(number);
}
