using Phronesis.Domain.Commerce;
using Phronesis.Domain.Common;

namespace Phronesis.Domain.Tests.Commerce;

public sealed class EntitlementTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 9, 0, 0, TimeSpan.Zero);

    private static readonly Guid Learner = Guid.CreateVersion7();

    private static Entitlement Credits(int quantity = 3) =>
        Entitlement.Grant(Learner, EntitlementCatalogue.SessionCredits, quantity, null, Now, Now.AddMonths(1), EntitlementSource.Subscription, Guid.CreateVersion7(), null, null).Value;

    [Fact]
    public void It_is_active_inside_its_window_until_revoked()
    {
        var e = Entitlement.Grant(Learner, EntitlementCatalogue.ContentPremium, null, [8, 7, 7], Now, Now.AddDays(7), EntitlementSource.Manual, null, " Scholarship ", Guid.CreateVersion7()).Value;

        (e.IsActiveAt(Now.AddSeconds(-1)), e.IsActiveAt(Now), e.IsActiveAt(Now.AddDays(7))).ShouldBe((false, true, false));
        e.Grades.ShouldBe([7, 8]);
        e.Reason.ShouldBe("Scholarship");
        (e.Covers([7]), e.Covers([9]), e.Covers([]), e.Covers(null)).ShouldBe((true, false, false, false));

        e.Revoke("Granted by mistake", null, Now.AddHours(1)).IsSuccess.ShouldBeTrue();
        e.IsActiveAt(Now.AddHours(2)).ShouldBeFalse();
        e.Revoke("Again", null, Now).Error!.Code.ShouldBe("commerce.entitlement_revoked");
    }

    [Fact]
    public void An_unscoped_grant_covers_every_grade() =>
        Entitlement.Grant(Learner, EntitlementCatalogue.ContentPremium, null, null, Now, null, EntitlementSource.Subscription, null, null, null)
            .Value.Covers([]).ShouldBeTrue();

    [Fact]
    public void Grants_are_checked()
    {
        var error = Entitlement.Grant(Learner, EntitlementCatalogue.SessionCredits, null, [7], Now, Now, EntitlementSource.Manual, null, " ", null)
            .Error.ShouldBeOfType<ValidationError>();
        error.Errors.Keys.ShouldBe(["quantity", "grades", "endsAt", "reason"], ignoreOrder: true);
        Entitlement.Grant(Learner, "everything", null, null, Now, null, EntitlementSource.Subscription, null, null, null)
            .Error.ShouldBeOfType<ValidationError>().Errors.Keys.ShouldBe(["key"]);
    }

    [Fact]
    public void Credits_are_used_once_per_reference_returned_and_run_out()
    {
        var e = Credits(2);
        e.Consume(1, "booking-1", Now).IsSuccess.ShouldBeTrue();
        e.Consume(1, "booking-1", Now).IsSuccess.ShouldBeTrue("the same booking again changes nothing");
        e.Remaining.ShouldBe(1);
        e.Consume(2, "booking-2", Now).Error!.Code.ShouldBe("commerce.entitlement_insufficient");
        e.Consume(1, "booking-2", Now).IsSuccess.ShouldBeTrue();
        (e.Remaining, e.IsActiveAt(Now)).ShouldBe((0, false));
        e.Consume(1, "booking-3", Now).Error!.Code.ShouldBe("commerce.entitlement_inactive");

        e.Return("booking-1");
        (e.Remaining, e.IsActiveAt(Now)).ShouldBe((1, true));
        e.Consume(1, "booking-3", Now.AddMonths(2)).Error!.Code.ShouldBe("commerce.entitlement_inactive", "it has ended");
    }

    [Fact]
    public void Only_counted_entitlements_are_used_up() =>
        Entitlement.Grant(Learner, EntitlementCatalogue.MockExams, null, null, Now, null, EntitlementSource.Subscription, null, null, null)
            .Value.Consume(1, "x", Now).Error!.Code.ShouldBe("commerce.entitlement_not_counted");
}
