using Phronesis.Domain.Admin;

namespace Phronesis.Domain.Tests.Admin;

public class FeatureFlagTests
{
    private static readonly DateTimeOffset At = new(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void New_flags_start_disabled()
    {
        var flag = FeatureFlag.Create("exam-store");
        flag.Enabled.ShouldBeFalse();
        flag.DomainEvents.ShouldBeEmpty();
    }

    [Fact]
    public void Changing_state_records_who_and_when_and_raises_an_event()
    {
        var admin = Guid.CreateVersion7();
        var flag = FeatureFlag.Create("exam-store");

        flag.Set(true, admin, At).ShouldBeTrue();

        flag.Enabled.ShouldBeTrue();
        flag.ChangedBy.ShouldBe(admin);
        flag.ChangedAt.ShouldBe(At);
        var changed = flag.DomainEvents.ShouldHaveSingleItem().ShouldBeOfType<FeatureFlagChanged>();
        changed.Key.ShouldBe("exam-store");
        changed.Enabled.ShouldBeTrue();
    }

    [Fact]
    public void Setting_the_same_state_is_a_no_op()
    {
        var flag = FeatureFlag.Create("exam-store");
        flag.Set(false, Guid.CreateVersion7(), At).ShouldBeFalse();
        flag.ChangedBy.ShouldBeNull();
        flag.DomainEvents.ShouldBeEmpty();
    }
}
