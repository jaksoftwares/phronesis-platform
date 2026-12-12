using Phronesis.Domain.Common;

namespace Phronesis.Domain.Commerce;

/// <summary>Where an entitlement came from.</summary>
public enum EntitlementSource
{
    /// <summary>A subscription to a plan (P7.5–P7.6).</summary>
    Subscription,

    /// <summary>An item bought from the store (P7.14).</summary>
    Purchase,

    /// <summary>Granted by staff, with a reason: a scholarship, a replacement, a goodwill gesture.</summary>
    Manual,
}

/// <summary>One use of a counted entitlement, e.g. a session credit for a booking. The reference makes it idempotent.</summary>
public sealed record EntitlementUse(string Reference, int Amount, DateTimeOffset At);

/// <summary>
/// Something a person holds for a time (P7.2): premium content, mock exams, session credits, the Teacher Arena
/// licence. Access checks ask whether someone holds a key now, never whether they paid. It is active from its start
/// until its end (if any), unless revoked or, when counted, used up. Ending by time needs no job: checks compare
/// against the clock. Records are never deleted, so every grant, use and revocation can be traced.
/// </summary>
public sealed class Entitlement : AggregateRoot
{
    public const int MaxReasonLength = 500;
    public const int MaxReferenceLength = 100;

    private List<EntitlementUse> _uses = [];

    private Entitlement()
    {
    }

    public Guid UserId { get; private set; }

    public string Key { get; private set; } = string.Empty;

    /// <summary>For counted entitlements: how many were granted.</summary>
    public int? Quantity { get; private set; }

    /// <summary>For premium content: the grades it opens; null for every grade.</summary>
    public IReadOnlyList<int>? Grades { get; private set; }

    public DateTimeOffset StartsAt { get; private set; }

    /// <summary>Null for no end.</summary>
    public DateTimeOffset? EndsAt { get; private set; }

    public EntitlementSource Source { get; private set; }

    /// <summary>The subscription, order item or (for manual grants) nothing it came from.</summary>
    public Guid? SourceId { get; private set; }

    /// <summary>Why staff granted it (manual grants only).</summary>
    public string? Reason { get; private set; }

    public Guid? GrantedBy { get; private set; }

    public IReadOnlyList<EntitlementUse> Uses => _uses.AsReadOnly();

    public int Used => _uses.Sum(u => u.Amount);

    public int? Remaining => Quantity is { } q ? q - Used : null;

    public DateTimeOffset? RevokedAt { get; private set; }

    public string? RevokedReason { get; private set; }

    public Guid? RevokedBy { get; private set; }

    /// <summary>Paused while its subscription is suspended; the clock keeps running.</summary>
    public DateTimeOffset? SuspendedAt { get; private set; }

    public static Result<Entitlement> Grant(
        Guid userId, string key, int? quantity, IReadOnlyList<int>? grades, DateTimeOffset startsAt, DateTimeOffset? endsAt,
        EntitlementSource source, Guid? sourceId, string? reason, Guid? grantedBy)
    {
        var errors = new Dictionary<string, string[]>();
        var known = EntitlementCatalogue.KindOf(key);
        var kind = known.GetValueOrDefault();
        if (known is null)
        {
            errors["key"] = ["That isn't something that can be granted."];
        }
        else
        {
            if (kind.Counted && quantity is not (>= 1 and <= Plan.MaxQuantity))
            {
                errors["quantity"] = [$"Give how many, from 1 to {Plan.MaxQuantity}."];
            }

            if (grades is { Count: > 0 } g && (!kind.GradeScoped || g.Any(x => x is < 1 or > 12)))
            {
                errors["grades"] = [kind.GradeScoped ? "Grades run from 1 to 12." : "Only premium content can be limited to grades."];
            }
        }

        if (endsAt is { } end && end <= startsAt)
        {
            errors["endsAt"] = ["It must end after it starts."];
        }

        var text = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        if (source == EntitlementSource.Manual && text is null)
        {
            errors["reason"] = ["Say why you're granting it."];
        }
        else if (text is { Length: > MaxReasonLength })
        {
            errors["reason"] = [$"Keep the reason to {MaxReasonLength} characters."];
        }

        if (errors.Count > 0)
        {
            return Result.Failure<Entitlement>(new ValidationError(errors));
        }

        return new Entitlement
        {
            UserId = userId,
            Key = key!,
            Quantity = kind.Counted ? quantity : null,
            Grades = kind.GradeScoped && grades is { Count: > 0 } ? grades.Distinct().Order().ToList() : null,
            StartsAt = startsAt,
            EndsAt = endsAt,
            Source = source,
            SourceId = sourceId,
            Reason = text,
            GrantedBy = grantedBy,
        };
    }

    public bool IsActiveAt(DateTimeOffset at) =>
        RevokedAt is null && SuspendedAt is null && StartsAt <= at && (EndsAt is null || at < EndsAt) && Remaining is null or > 0;

    public void Suspend(DateTimeOffset at) => SuspendedAt ??= at;

    public void Resume() => SuspendedAt = null;

    /// <summary>Whether it opens something classified for <paramref name="grades"/> (any grade when unscoped).</summary>
    public bool Covers(IReadOnlyCollection<int>? grades) => Grades is null || (grades is not null && grades.Any(Grades.Contains));

    /// <summary>Uses <paramref name="amount"/> of a counted entitlement. Using the same reference again changes nothing.</summary>
    public Result Consume(int amount, string reference, DateTimeOffset at)
    {
        var tag = reference?.Trim() ?? string.Empty;
        if (tag.Length is 0 or > MaxReferenceLength || amount < 1)
        {
            throw new ArgumentException("A use needs a reference and a positive amount.");
        }

        if (_uses.Any(u => u.Reference == tag))
        {
            return Result.Success();
        }

        if (Quantity is null)
        {
            return Result.Failure(Error.Conflict("commerce.entitlement_not_counted", "This entitlement isn't used up by count."));
        }

        if (!IsActiveAt(at))
        {
            return Result.Failure(Error.Conflict("commerce.entitlement_inactive", "This entitlement has ended, was revoked or is used up."));
        }

        if (Remaining < amount)
        {
            return Result.Failure(Error.Conflict("commerce.entitlement_insufficient", $"Only {Remaining} left."));
        }

        _uses = [.. _uses, new EntitlementUse(tag, amount, at)];
        return Result.Success();
    }

    /// <summary>Gives back a use, e.g. when a booking is cancelled in time. Unknown references change nothing.</summary>
    public void Return(string reference)
    {
        var tag = reference?.Trim() ?? string.Empty;
        _uses = _uses.Where(u => u.Reference != tag).ToList();
    }

    public Result Revoke(string reason, Guid? by, DateTimeOffset at)
    {
        if (RevokedAt is not null)
        {
            return Result.Failure(Error.Conflict("commerce.entitlement_revoked", "This entitlement has already been revoked."));
        }

        var text = reason?.Trim() ?? string.Empty;
        if (text.Length is 0 or > MaxReasonLength)
        {
            return Result.Failure(new ValidationError(new Dictionary<string, string[]> { ["reason"] = [$"Say why, in up to {MaxReasonLength} characters."] }));
        }

        RevokedAt = at;
        RevokedReason = text;
        RevokedBy = by;
        return Result.Success();
    }
}
