using Phronesis.Application.Abstractions;

namespace Phronesis.Infrastructure.Time;

/// <summary>Wraps <see cref="TimeProvider"/> so tests can substitute FakeTimeProvider.</summary>
internal sealed class SystemClock(TimeProvider timeProvider) : IClock
{
    public DateTimeOffset UtcNow => timeProvider.GetUtcNow();
}
