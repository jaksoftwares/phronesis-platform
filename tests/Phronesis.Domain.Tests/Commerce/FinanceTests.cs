using Phronesis.Domain.Commerce;
using Phronesis.Domain.Common;

namespace Phronesis.Domain.Tests.Commerce;

public sealed class FinanceTests
{
    // Friday 4 December 2026, 15:00 EAT.
    private static readonly DateTimeOffset Friday3pm = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);

    private static readonly TimeSpan Validity = TimeSpan.FromDays(3);

    private static Order NewOrder(decimal price = 8000)
    {
        var plan = Plan.Create("learner-month", PlanAudience.Learner, "Monthly", null, price, "P1M",
            [new PlanEntitlement(EntitlementCatalogue.ContentPremium, null, null)], 0).Value;
        plan.Offer(Friday3pm);
        var order = Order.ForPlan(plan, Guid.CreateVersion7(), Guid.CreateVersion7(), 10001, Friday3pm, Validity).Value;
        order.PaymentReported(Friday3pm).IsSuccess.ShouldBeTrue();
        return order;
    }

    private static PaymentSubmission Report(Order order, decimal amount = 8000) =>
        PaymentSubmission.Submit(order.Id, order.PayerId, "SKL4ABCD12", amount, "0712345678", Friday3pm, order.IssuedAt, null, Friday3pm).Value;

    [Theory]
    [InlineData("2026-12-04T12:00:00Z", "2026-12-07T07:00:00Z")] // Friday 15:00 EAT: 2 hours Friday, 2 hours Monday → Monday 10:00 EAT
    [InlineData("2026-12-07T05:00:00Z", "2026-12-07T09:00:00Z")] // Monday 08:00 EAT → 12:00 EAT
    [InlineData("2026-12-06T09:00:00Z", "2026-12-07T09:00:00Z")] // Saturday → Monday 12:00 EAT
    [InlineData("2026-12-07T15:00:00Z", "2026-12-08T09:00:00Z")] // Monday 18:00 EAT → Tuesday 12:00 EAT
    public void Payments_are_checked_within_four_working_hours(string submitted, string checkBy) =>
        PaymentSla.CheckBy(DateTimeOffset.Parse(submitted)).ShouldBe(DateTimeOffset.Parse(checkBy));

    [Fact]
    public void Confirming_the_full_amount_pays_the_order()
    {
        var order = NewOrder();
        var payment = Report(order);
        payment.Confirm(8000, Guid.CreateVersion7(), Friday3pm).IsSuccess.ShouldBeTrue();
        order.RecordPayment(8000, null, false, Friday3pm, Validity).Value.ShouldBeTrue();
        (order.Status, order.AmountPaid, order.Balance, order.PaidAt).ShouldBe((OrderStatus.Paid, 8000m, 0m, Friday3pm));
        payment.DomainEvents.OfType<PaymentConfirmed>().ShouldHaveSingleItem();
        payment.Confirm(8000, Guid.CreateVersion7(), Friday3pm).Error!.Code.ShouldBe("commerce.payment_decided");
    }

    [Fact]
    public void A_part_payment_leaves_the_invoice_open_for_the_balance()
    {
        var order = NewOrder();
        order.RecordPayment(5000, null, false, Friday3pm.AddHours(70), Validity).Value.ShouldBeFalse();
        (order.Status, order.Balance, order.DueAt).ShouldBe((OrderStatus.AwaitingPayment, 3000m, Friday3pm.AddHours(70) + Validity));

        order.PaymentReported(Friday3pm.AddDays(3)).IsSuccess.ShouldBeTrue();
        order.RecordPayment(3000, null, false, Friday3pm.AddDays(3), Validity).Value.ShouldBeTrue();
        order.Status.ShouldBe(OrderStatus.Paid);
    }

    [Fact]
    public void A_different_total_is_settled_only_with_a_reason()
    {
        var over = NewOrder();
        over.RecordPayment(8500, null, false, Friday3pm, Validity).Error.ShouldBeOfType<ValidationError>().Errors.Keys.ShouldBe(["differenceReason"]);
        over.RecordPayment(8500, "Paid the old price; excess to be refunded", false, Friday3pm, Validity).Value.ShouldBeTrue();
        over.SettlementNote.ShouldBe("Paid the old price; excess to be refunded");

        var under = NewOrder();
        under.RecordPayment(7990, " M-PESA charge deducted ", false, Friday3pm, Validity).Value.ShouldBeTrue();
        (under.Status, under.SettlementNote).ShouldBe((OrderStatus.Paid, "M-PESA charge deducted"));
    }

    [Fact]
    public void A_rejection_reopens_the_invoice_for_at_least_a_day_unless_another_payment_is_being_checked()
    {
        var order = NewOrder();
        var payment = Report(order);
        payment.Reject(" ", Guid.CreateVersion7(), Friday3pm).Error.ShouldBeOfType<ValidationError>();
        payment.Reject("The code isn't on the statement.", Guid.CreateVersion7(), Friday3pm).IsSuccess.ShouldBeTrue();

        order.PaymentRejected(othersPending: true, Friday3pm.AddDays(2.5));
        order.Status.ShouldBe(OrderStatus.AwaitingConfirmation);
        order.PaymentRejected(othersPending: false, Friday3pm.AddDays(2.5));
        (order.Status, order.DueAt).ShouldBe((OrderStatus.AwaitingPayment, Friday3pm.AddDays(3.5)));
    }

    [Fact]
    public void Finance_is_reminded_once_when_a_check_is_overdue()
    {
        var payment = Report(NewOrder());
        payment.RemindIfOverdue(payment.CheckBy.AddMinutes(-1)).ShouldBeFalse();
        payment.RemindIfOverdue(payment.CheckBy).ShouldBeTrue();
        payment.RemindIfOverdue(payment.CheckBy.AddHours(1)).ShouldBeFalse();
        payment.DomainEvents.OfType<PaymentCheckOverdue>().ShouldHaveSingleItem();
    }

    [Fact]
    public void A_subscription_runs_for_the_length_sold()
    {
        var order = NewOrder();
        var sub = Subscription.Start(order.ForUserId, order.Items[0], order.Id, Friday3pm);
        (sub.EndsAt, sub.PlanCode, sub.Status).ShouldBe((Friday3pm.AddMonths(1), "learner-month", SubscriptionStatus.Active));
    }
}
