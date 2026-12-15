using Phronesis.Domain.Classes;
using Phronesis.Domain.Common;

namespace Phronesis.Domain.Tests.Classes;

/// <summary>Rate cards, earnings lines and payouts (P8.7, D-035).</summary>
public sealed class EarningsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 6, 0, 0, TimeSpan.Zero);
    private static readonly Guid Teacher = Guid.CreateVersion7();
    private static readonly Guid Finance = Guid.CreateVersion7();

    private static EarningsRates Rates(decimal oneToOne = 600, decimal group = 400, decimal perLearner = 50, decimal fee = 20) =>
        EarningsRates.Set(oneToOne, group, perLearner, fee, Finance, Now).Value;

    private static ClassSession Session(ClassKind kind = ClassKind.OneToOne, int minutes = 90)
    {
        var offering = ClassOffering.Create(kind, new ClassTerms("Fractions", null, 7, "mathematics", [], kind == ClassKind.OneToOne ? 1 : 10, minutes, []), Teacher, Teacher).Value;
        offering.Publish(Now);
        return ClassSession.For(offering, Now.AddDays(1), Teacher, Now).Value;
    }

    [Fact]
    public void Rates_are_shillings_to_the_cent_and_a_fee_of_at_most_ninety_percent()
    {
        EarningsRates.Set(-1, 0, 0, 0, Finance, Now).Error.ShouldBeOfType<ValidationError>();
        EarningsRates.Set(10.005m, 0, 0, 0, Finance, Now).Error.ShouldBeOfType<ValidationError>();
        EarningsRates.Set(0, 0, 0, 91, Finance, Now).Error.ShouldBeOfType<ValidationError>();
        EarningsRates.Set(0, 0, 0, 0, Finance, Now).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public void A_one_to_one_class_pays_per_hour_less_the_platform_fee()
    {
        var line = TeacherEarning.For(Session(minutes: 90));

        line.Price(1, Rates());

        (line.Gross, line.Fee, line.Net, line.Status).ShouldBe((900m, 180m, 720m, EarningStatus.Earned));
    }

    [Fact]
    public void A_group_session_pays_a_base_per_hour_plus_each_attending_learner()
    {
        var line = TeacherEarning.For(Session(ClassKind.Group, minutes: 60));

        line.Price(6, Rates());

        (line.Gross, line.Fee, line.Net).ShouldBe((700m, 140m, 560m));
    }

    [Fact]
    public void Without_rates_a_delivered_session_waits_and_with_no_earning_places_it_is_void()
    {
        var line = TeacherEarning.For(Session());
        line.Price(1, null);
        (line.Status, line.Net).ShouldBe((EarningStatus.Pending, 0m));

        line.Price(0, Rates());
        (line.Status, line.Net).ShouldBe((EarningStatus.Void, 0m));
    }

    [Fact]
    public void A_payout_settles_exactly_the_owed_lines_and_never_by_the_teacher()
    {
        var a = TeacherEarning.For(Session());
        a.Price(1, Rates());
        var b = TeacherEarning.For(Session(minutes: 60));
        b.Price(1, Rates());
        var today = NairobiTime.DateOf(Now);

        TeacherPayout.Record(Teacher, [a, b], "SKL4ABC123", today, today, null, Teacher, Now).Error!.Code.ShouldBe("classes.own_payout");
        TeacherPayout.Record(Teacher, [a, b], " ", today, today, null, Finance, Now).Error.ShouldBeOfType<ValidationError>();
        TeacherPayout.Record(Teacher, [a, b], "SKL4ABC123", today.AddDays(1), today, null, Finance, Now).Error.ShouldBeOfType<ValidationError>();
        TeacherPayout.Record(Teacher, [], "SKL4ABC123", today, today, null, Finance, Now).Error!.Code.ShouldBe("classes.nothing_owed");

        var payout = TeacherPayout.Record(Teacher, [a, b], " skl4abc123 ", today, today, null, Finance, Now).Value;

        (payout.Amount, payout.Reference, payout.Lines).ShouldBe((720m + 480m, "SKL4ABC123", 2));
        new[] { a.Status, b.Status }.ShouldAllBe(s => s == EarningStatus.Paid);
        a.PayoutId.ShouldBe(payout.Id);
        payout.DomainEvents.OfType<TeacherPayoutRecorded>().ShouldHaveSingleItem();
    }

    [Fact]
    public void A_correction_after_payout_is_an_adjustment_for_the_difference()
    {
        var line = TeacherEarning.For(Session());
        line.Price(1, Rates());
        TeacherPayout.Record(Teacher, [line], "SKL4ABC123", NairobiTime.DateOf(Now), NairobiTime.DateOf(Now), null, Finance, Now);

        Should.Throw<InvalidOperationException>(() => line.Price(0, Rates()));
        var adjustment = TeacherEarning.AdjustmentFor(line, -1, -900m, -180m, null, "Nothing is owed for this session after all.");

        (adjustment.Kind, adjustment.Net, adjustment.Status, adjustment.SessionId).ShouldBe((EarningKind.Adjustment, -720m, EarningStatus.Earned, line.SessionId));
    }
}
