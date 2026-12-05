using Phronesis.Domain.Commerce;
using Phronesis.Domain.Common;

namespace Phronesis.Domain.Tests.Commerce;

public sealed class FeeTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 9, 0, 0, TimeSpan.Zero);

    private static readonly Guid Finance = Guid.CreateVersion7();

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(1500.5)]
    [InlineData(1_000_001)]
    public void A_fee_costs_whole_shillings(decimal price) =>
        Fee.Create(FeeKind.TeacherOnboarding, price, Finance, Now).Error.ShouldBeOfType<ValidationError>();

    [Fact]
    public void An_invoice_keeps_the_price_it_was_issued_at()
    {
        var fee = Fee.Create(FeeKind.TeacherOnboarding, 1500, Finance, Now).Value;
        var teacher = Guid.CreateVersion7();
        var order = Order.ForFee(fee, teacher, 10001, Now, TimeSpan.FromDays(3));

        fee.SetPrice(2000, Finance, Now.AddHours(1)).IsSuccess.ShouldBeTrue();

        (order.Total, order.PayerId, order.ForUserId, order.DueAt).ShouldBe((1500m, teacher, teacher, Now.AddDays(3)));
        var item = order.Items.Single();
        (item.Type, item.Code, item.Description, item.ReferenceId).ShouldBe((OrderItemType.Fee, "teacher-onboarding", "Teacher onboarding fee", fee.Id));
        item.Duration.ShouldBeNull();
        item.Grants.ShouldBeNull();
        (fee.Price, fee.ChangedAt).ShouldBe((2000m, Now.AddHours(1)));
    }
}
