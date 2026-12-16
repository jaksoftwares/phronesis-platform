using Phronesis.Domain.Common;

namespace Phronesis.Domain.Safeguarding;

/// <summary>What someone may not do for now. Suspending the whole account is separate (users and teacher standing).</summary>
public enum RestrictionKind
{
    /// <summary>Booking live classes, for themselves or for a learner.</summary>
    Booking = 1,

    /// <summary>Offering, confirming and holding live classes. Their classes aren't shown, and nobody can join them.</summary>
    Teaching,

    /// <summary>Asking and answering questions in classes.</summary>
    Questions,

    /// <summary>Writing lessons, papers and questions.</summary>
    Publishing,
}

/// <summary>A restriction on one person (P10.5), until a date or until staff lift it.</summary>
public sealed class Restriction : AggregateRoot
{
    public const int MaxReasonLength = 500;

    private Restriction()
    {
    }

    public Guid UserId { get; private set; }

    public RestrictionKind Kind { get; private set; }

    /// <summary>The person reads it.</summary>
    public string Reason { get; private set; } = string.Empty;

    /// <summary>The concern it was made for.</summary>
    public Guid? ConcernId { get; private set; }

    public Guid ImposedByUserId { get; private set; }

    public DateTimeOffset StartsAt { get; private set; }

    /// <summary>Null until staff lift it.</summary>
    public DateTimeOffset? EndsAt { get; private set; }

    public DateTimeOffset? LiftedAt { get; private set; }

    public Guid? LiftedByUserId { get; private set; }

    public bool IsActiveAt(DateTimeOffset at) => LiftedAt is null && (EndsAt is null || EndsAt > at);

    public static Restriction Impose(Guid userId, RestrictionKind kind, string reason, Guid? concernId, Guid by, DateTimeOffset at, DateTimeOffset? endsAt)
    {
        var restriction = new Restriction
        {
            UserId = userId, Kind = kind, Reason = reason.Trim(), ConcernId = concernId, ImposedByUserId = by, StartsAt = at, EndsAt = endsAt,
        };
        restriction.Raise(new RestrictionChanged(restriction.Id, Lifted: false, at));
        return restriction;
    }

    public Result Lift(Guid by, DateTimeOffset at)
    {
        if (!IsActiveAt(at))
        {
            return Result.Failure(Error.Conflict("safeguarding.restriction_ended", "This restriction has already ended."));
        }

        (LiftedAt, LiftedByUserId) = (at, by);
        Raise(new RestrictionChanged(Id, Lifted: true, at));
        return Result.Success();
    }
}

public sealed record RestrictionChanged(Guid RestrictionId, bool Lifted, DateTimeOffset At) : DomainEvent(At);

/// <summary>A learner, or their guardian, doesn't want classes with a teacher (P10.5). Classes booked already stay.</summary>
public sealed class TeacherBlock : AggregateRoot
{
    private TeacherBlock()
    {
    }

    public Guid LearnerUserId { get; private set; }

    public Guid TeacherUserId { get; private set; }

    public Guid BlockedByUserId { get; private set; }

    public DateTimeOffset BlockedAt { get; private set; }

    public static TeacherBlock Create(Guid learnerUserId, Guid teacherUserId, Guid by, DateTimeOffset at) =>
        new() { LearnerUserId = learnerUserId, TeacherUserId = teacherUserId, BlockedByUserId = by, BlockedAt = at };
}
