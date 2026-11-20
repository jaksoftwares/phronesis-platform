using Phronesis.Domain.Common;

namespace Phronesis.Domain.Tests.Common;

public class ResultTests
{
    [Fact]
    public void Success_carries_a_value()
    {
        Result<int> result = 42;
        result.IsSuccess.ShouldBeTrue();
        result.Value.ShouldBe(42);
    }

    [Fact]
    public void Reading_the_value_of_a_failure_throws()
    {
        Result<int> result = Error.NotFound("content.not_found", "Missing.");
        result.IsFailure.ShouldBeTrue();
        result.Error!.Code.ShouldBe("content.not_found");
        Should.Throw<InvalidOperationException>(() => result.Value);
    }
}

public class EntityTests
{
    private sealed class Sample : AggregateRoot
    {
        public Sample() { }

        public Sample(Guid id) : base(id) { }

        public void DoSomething(DateTimeOffset at) => Raise(new SomethingHappened(Id, at));
    }

    private sealed record SomethingHappened(Guid SampleId, DateTimeOffset At) : DomainEvent(At);

    [Fact]
    public void New_entities_get_time_ordered_uuid_v7_ids()
    {
        var first = new Sample();
        var second = new Sample();
        first.Id.Version.ShouldBe(7);

        // v7 orders by its 48-bit millisecond timestamp prefix (the first 12 hex digits).
        string.CompareOrdinal(first.Id.ToString("N")[..12], second.Id.ToString("N")[..12]).ShouldBeLessThanOrEqualTo(0);
    }

    [Fact]
    public void Equality_is_by_type_and_id()
    {
        var id = Guid.CreateVersion7();
        (new Sample(id) == new Sample(id)).ShouldBeTrue();
        (new Sample() == new Sample()).ShouldBeFalse();
    }

    [Fact]
    public void Empty_ids_are_rejected()
    {
        Should.Throw<ArgumentException>(() => new Sample(Guid.Empty));
    }

    [Fact]
    public void Aggregates_collect_and_clear_domain_events()
    {
        var sample = new Sample();
        sample.DoSomething(DateTimeOffset.UnixEpoch);
        sample.DomainEvents.ShouldHaveSingleItem().ShouldBeOfType<SomethingHappened>();
        sample.ClearDomainEvents();
        sample.DomainEvents.ShouldBeEmpty();
    }
}
