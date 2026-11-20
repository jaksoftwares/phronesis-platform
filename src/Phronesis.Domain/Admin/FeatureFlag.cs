using Phronesis.Domain.Common;

namespace Phronesis.Domain.Admin;

/// <summary>
/// Release switch for one user-facing module. While off, the module's routes return 404 and its
/// navigation is hidden, so unfinished work is never visible (plan §3.5). Changed only by Super Admin.
/// </summary>
public sealed class FeatureFlag : AggregateRoot
{
    private FeatureFlag()
    {
    }

    private FeatureFlag(string key)
    {
        Key = key;
    }

    /// <summary>Stable module key, e.g. <c>exam-store</c>.</summary>
    public string Key { get; private set; } = string.Empty;

    public bool Enabled { get; private set; }

    public Guid? ChangedBy { get; private set; }

    public DateTimeOffset? ChangedAt { get; private set; }

    /// <summary>New flags always start disabled.</summary>
    public static FeatureFlag Create(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return new FeatureFlag(key);
    }

    /// <summary>Returns false when the flag is already in the requested state (no event, no audit noise).</summary>
    public bool Set(bool enabled, Guid changedBy, DateTimeOffset at)
    {
        if (Enabled == enabled)
        {
            return false;
        }

        Enabled = enabled;
        ChangedBy = changedBy;
        ChangedAt = at;
        Raise(new FeatureFlagChanged(Key, enabled, changedBy, at));
        return true;
    }
}

public sealed record FeatureFlagChanged(string Key, bool Enabled, Guid ChangedBy, DateTimeOffset At) : DomainEvent(At);
