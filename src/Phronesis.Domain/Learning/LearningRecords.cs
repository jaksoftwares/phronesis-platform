using Phronesis.Domain.Common;

namespace Phronesis.Domain.Learning;

/// <summary>
/// A learner's use of one resource: when they first and last opened it, how often, roughly how long they spent,
/// and whether they finished it (P6.2). Kept deliberately small (privacy): no page-by-page trail, no addresses,
/// one row per learner and resource.
/// </summary>
public sealed class ResourceProgress : AggregateRoot
{
    /// <summary>The most time one report may add: the learning screens report time in short chunks while open.</summary>
    public const int MaxSecondsPerReport = 300;

    private ResourceProgress()
    {
    }

    public Guid LearnerUserId { get; private set; }

    public Guid ResourceId { get; private set; }

    public DateTimeOffset FirstOpenedAt { get; private set; }

    public DateTimeOffset LastOpenedAt { get; private set; }

    public int Opens { get; private set; }

    public int SecondsSpent { get; private set; }

    public DateTimeOffset? CompletedAt { get; private set; }

    public static ResourceProgress Begin(Guid learnerUserId, Guid resourceId, DateTimeOffset at)
    {
        if (learnerUserId == Guid.Empty || resourceId == Guid.Empty)
        {
            throw new ArgumentException("Progress belongs to a learner and a resource.");
        }

        return new ResourceProgress { LearnerUserId = learnerUserId, ResourceId = resourceId, FirstOpenedAt = at, LastOpenedAt = at };
    }

    public void Open(DateTimeOffset at)
    {
        Opens++;
        LastOpenedAt = at;
    }

    public Result Spend(int seconds, DateTimeOffset at)
    {
        if (seconds is < 1 or > MaxSecondsPerReport)
        {
            return Result.Failure(new ValidationError(new Dictionary<string, string[]> { ["seconds"] = [$"Report from 1 to {MaxSecondsPerReport} seconds at a time."] }));
        }

        SecondsSpent += seconds;
        LastOpenedAt = at;
        return Result.Success();
    }

    /// <summary>Marks the resource finished. Finishing again keeps the first completion time.</summary>
    public void Complete(DateTimeOffset at)
    {
        CompletedAt ??= at;
        LastOpenedAt = at > LastOpenedAt ? at : LastOpenedAt;
    }
}

/// <summary>A resource a learner saved to come back to.</summary>
public sealed class Bookmark : AggregateRoot
{
    private Bookmark()
    {
    }

    public Guid LearnerUserId { get; private set; }

    public Guid ResourceId { get; private set; }

    public DateTimeOffset SavedAt { get; private set; }

    public static Bookmark Save(Guid learnerUserId, Guid resourceId, DateTimeOffset at) =>
        new() { LearnerUserId = learnerUserId, ResourceId = resourceId, SavedAt = at };
}
