using Phronesis.Domain.Commerce;
using Phronesis.Domain.Common;

namespace Phronesis.Domain.Tests.Commerce;

public sealed class PlanTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 9, 0, 0, TimeSpan.Zero);

    private static readonly PlanEntitlement Premium = new(EntitlementCatalogue.ContentPremium, null, null);

    private static Plan Month() =>
        Plan.Create(" Learner-Month ", PlanAudience.Learner, " Monthly ", null, 8000, "P1M", [Premium, new(EntitlementCatalogue.SessionCredits, 4, null)], 2).Value;

    [Theory]
    [InlineData("PT1H", "2026-12-05T10:00:00Z")]
    [InlineData("p1d", "2026-12-06T09:00:00Z")]
    [InlineData("P2W", "2026-12-19T09:00:00Z")]
    [InlineData("P1M", "2027-01-05T09:00:00Z")]
    [InlineData("P1Y", "2027-12-05T09:00:00Z")]
    public void Durations_follow_the_calendar(string duration, string end) =>
        PlanDuration.Parse(duration)!.EndFrom(Now).ShouldBe(DateTimeOffset.Parse(end, System.Globalization.CultureInfo.InvariantCulture));

    [Theory]
    [InlineData("")]
    [InlineData("P0D")]
    [InlineData("PT73H")]
    [InlineData("P1M2D")]
    [InlineData("P4Y")]
    [InlineData("1 month")]
    public void Only_single_unit_durations_within_limits_are_accepted(string duration) => PlanDuration.Parse(duration).ShouldBeNull();

    [Fact]
    public void A_plan_is_created_as_a_draft_with_its_terms_tidied()
    {
        var plan = Month();
        (plan.Code, plan.Name, plan.Price, plan.Duration, plan.Status).ShouldBe(("learner-month", "Monthly", 8000m, "P1M", PlanStatus.Draft));
        plan.Entitlements.Single(e => e.Key == EntitlementCatalogue.SessionCredits).Quantity.ShouldBe(4);
    }

    [Fact]
    public void Terms_are_checked()
    {
        var error = Plan.Create("A", PlanAudience.Learner, " ", new string('a', 501), 99.5m, "P1M2D", [], -1).Error.ShouldBeOfType<ValidationError>();
        error.Errors.Keys.ShouldBe(["code", "name", "description", "price", "duration", "entitlements", "sortOrder"], ignoreOrder: true);
    }

    [Fact]
    public void Grants_must_suit_the_audience_be_known_unique_and_counted_where_needed()
    {
        string Problem(PlanAudience audience, params PlanEntitlement[] grants) =>
            Plan.Create("p1", audience, "Plan", null, 100, "P1W", grants, 0).Error.ShouldBeOfType<ValidationError>().Errors["entitlements"][0];

        Problem(PlanAudience.Teacher, Premium).ShouldContain("can't be granted by a teacher plan");
        Problem(PlanAudience.Learner, new PlanEntitlement("everything", null, null)).ShouldContain("isn't something a plan can grant");
        Problem(PlanAudience.Learner, Premium, Premium).ShouldContain("listed twice");
        Problem(PlanAudience.Learner, new PlanEntitlement(EntitlementCatalogue.SessionCredits, null, null)).ShouldContain("how many");
        Problem(PlanAudience.Learner, new PlanEntitlement(EntitlementCatalogue.ContentPremium, null, [13])).ShouldContain("Grades run from 1 to 12");

        Plan.Create("teacher-month", PlanAudience.Teacher, "Licence", null, 500, "P1M", [new(EntitlementCatalogue.TeacherArena, 9, [7])], 0)
            .Value.Entitlements.ShouldBe([new PlanEntitlement(EntitlementCatalogue.TeacherArena, null, null)], "quantity and grades are dropped where they don't apply");
    }

    [Fact]
    public void A_plan_goes_on_sale_once_and_is_withdrawn_for_good()
    {
        var plan = Month();
        plan.Offer(Now).IsSuccess.ShouldBeTrue();
        plan.Offer(Now).Error!.Code.ShouldBe("commerce.plan_not_draft");
        plan.Update("Monthly", "Changed", 8500, "P1M", [Premium], 2).IsSuccess.ShouldBeTrue("terms can change while on sale");
        plan.Withdraw(Now).IsSuccess.ShouldBeTrue();
        plan.Update("Monthly", null, 9000, "P1M", [Premium], 2).Error!.Code.ShouldBe("commerce.plan_withdrawn");
        plan.Price.ShouldBe(8500m);
    }
}
