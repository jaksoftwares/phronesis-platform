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

public sealed class PaymentSubmissionTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 9, 0, 0, TimeSpan.Zero);

    private static Order NewOrder()
    {
        var plan = Plan.Create("learner-month", PlanAudience.Learner, "Monthly", null, 8000, "P1M",
            [new PlanEntitlement(EntitlementCatalogue.ContentPremium, null, null)], 0).Value;
        plan.Offer(Now);
        return Order.ForPlan(plan, Guid.CreateVersion7(), Guid.CreateVersion7(), 10001, Now, TimeSpan.FromDays(3)).Value;
    }

    [Fact]
    public void A_report_is_tidied_and_tells_finance()
    {
        var s = PaymentSubmission.Submit(Guid.CreateVersion7(), Guid.CreateVersion7(), " skl4 abcd12 ", 8000, "0712 345 678", Now.AddHours(1), Now, null, Now.AddHours(2)).Value;
        (s.Code, s.Phone, s.Status).ShouldBe(("SKL4ABCD12", "+254712345678", PaymentSubmissionStatus.Submitted));
        s.DomainEvents.Single().ShouldBeOfType<PaymentSubmitted>().SubmissionId.ShouldBe(s.Id);
    }

    [Fact]
    public void Reports_are_checked()
    {
        var error = PaymentSubmission.Submit(Guid.CreateVersion7(), Guid.CreateVersion7(), "12345", 99.5m, "12345", Now.AddDays(1), Now, null, Now)
            .Error.ShouldBeOfType<Phronesis.Domain.Common.ValidationError>();
        error.Errors.Keys.ShouldBe(["code", "amount", "phone", "paidAt"], ignoreOrder: true);
        PaymentSubmission.Submit(Guid.CreateVersion7(), Guid.CreateVersion7(), "SKL4ABCD12", 100, "0712345678", Now.AddHours(-1), Now, null, Now)
            .Error.ShouldBeOfType<Phronesis.Domain.Common.ValidationError>().Errors.Keys.ShouldBe(["paidAt"]);
    }

    [Fact]
    public void An_order_awaits_confirmation_once_paid_in_time_and_stops_expiring()
    {
        var order = NewOrder();
        order.PaymentReported(Now.AddDays(1)).IsSuccess.ShouldBeTrue();
        order.Status.ShouldBe(OrderStatus.AwaitingConfirmation);
        order.Expire(Now.AddDays(10)).ShouldBeFalse();
        order.StatusAt(Now.AddDays(10)).ShouldBe(OrderStatus.AwaitingConfirmation);
        order.Cancel(Now.AddHours(1)).IsFailure.ShouldBeTrue("a reported payment can't be cancelled by the payer");
    }

    [Fact]
    public void Paying_in_time_counts_even_when_reported_after_expiry_but_not_paying_late()
    {
        var late = NewOrder();
        late.Expire(Now.AddDays(4));
        late.PaymentReported(Now.AddDays(3).AddMinutes(1)).Error!.Code.ShouldBe("commerce.order_expired_when_paid");
        late.PaymentReported(Now.AddDays(2)).IsSuccess.ShouldBeTrue();
        (late.Status, late.ClosedAt).ShouldBe((OrderStatus.AwaitingConfirmation, null));

        var cancelled = NewOrder();
        cancelled.Cancel(Now);
        cancelled.PaymentReported(Now).Error!.Code.ShouldBe("commerce.order_not_payable");
    }
}
