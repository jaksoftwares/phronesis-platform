using Phronesis.Domain.Commerce;
using Phronesis.Domain.Common;

namespace Phronesis.Domain.Tests.Commerce;

public sealed class SubscriptionTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 9, 0, 0, TimeSpan.Zero);

    private static Subscription Start(string duration = "P1M") =>
        Subscription.Start(Guid.CreateVersion7(), new OrderItem(OrderItemType.Plan, Guid.CreateVersion7(), "learner-month", "Monthly", 1, 8000, duration, []), Guid.CreateVersion7(), Now);

    [Theory]
    [InlineData("P1M", 72)]
    [InlineData("P1W", 42)]
    [InlineData("P1D", 6)]
    public void Renewal_is_reminded_once_ahead_of_the_end(string duration, int hoursBefore)
    {
        var s = Start(duration);
        s.RemindFrom.ShouldBe(s.EndsAt.AddHours(-hoursBefore));
        s.RemindIfEnding(s.RemindFrom!.Value.AddMinutes(-1)).ShouldBeFalse();
        s.RemindIfEnding(s.RemindFrom!.Value).ShouldBeTrue();
        s.RemindIfEnding(s.RemindFrom!.Value.AddHours(1)).ShouldBeFalse();
        s.DomainEvents.OfType<SubscriptionEnding>().ShouldHaveSingleItem();
    }

    [Fact]
    public void Plans_shorter_than_a_day_get_no_reminder() => Start("PT1H").RemindFrom.ShouldBeNull();

    [Fact]
    public void It_ends_at_its_end_once()
    {
        var s = Start();
        s.EndIfDue(s.EndsAt.AddSeconds(-1)).ShouldBeFalse();
        s.IsRunningAt(s.EndsAt.AddSeconds(-1)).ShouldBeTrue();
        s.EndIfDue(s.EndsAt.AddMinutes(1)).ShouldBeTrue();
        (s.Status, s.ChangedAt).ShouldBe((SubscriptionStatus.Ended, s.EndsAt));
        s.EndIfDue(s.EndsAt.AddMinutes(2)).ShouldBeFalse();
        s.Cancel("Late", Guid.CreateVersion7(), s.EndsAt.AddDays(1)).Error!.Code.ShouldBe("commerce.subscription_state");
    }

    [Fact]
    public void Staff_suspend_resume_and_cancel_with_a_reason()
    {
        var s = Start();
        var by = Guid.CreateVersion7();
        s.Suspend(" ", by, Now).Error.ShouldBeOfType<ValidationError>();
        s.Resume("Nothing to resume", by, Now).Error!.Code.ShouldBe("commerce.subscription_state");

        s.Suspend("Payment disputed with M-PESA", by, Now.AddDays(1)).IsSuccess.ShouldBeTrue();
        (s.Status, s.Reason, s.IsRunningAt(Now.AddDays(2))).ShouldBe((SubscriptionStatus.Suspended, "Payment disputed with M-PESA", false));
        s.Resume("Dispute settled", by, Now.AddDays(2)).IsSuccess.ShouldBeTrue();
        s.IsRunningAt(Now.AddDays(3)).ShouldBeTrue();

        s.Cancel("Bought by mistake; refunded", by, Now.AddDays(3)).IsSuccess.ShouldBeTrue();
        s.Status.ShouldBe(SubscriptionStatus.Cancelled);
        s.Suspend("Again", by, Now.AddDays(4)).IsFailure.ShouldBeTrue();
        s.DomainEvents.OfType<SubscriptionChanged>().Select(e => e.Status)
            .ShouldBe([SubscriptionStatus.Suspended, SubscriptionStatus.Active, SubscriptionStatus.Cancelled]);
    }

    [Fact]
    public void A_suspended_entitlement_gives_no_access_until_resumed()
    {
        var e = Entitlement.Grant(Guid.CreateVersion7(), EntitlementCatalogue.ContentPremium, null, null, Now, Now.AddDays(30), EntitlementSource.Subscription, Guid.CreateVersion7(), null, null).Value;
        e.Suspend(Now.AddDays(1));
        e.IsActiveAt(Now.AddDays(2)).ShouldBeFalse();
        e.Resume();
        e.IsActiveAt(Now.AddDays(2)).ShouldBeTrue();
    }
}
