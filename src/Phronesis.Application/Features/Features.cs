using System.Collections.Frozen;
using Phronesis.Domain.Admin;

namespace Phronesis.Application.Features;

/// <summary>A releasable, user-facing module.</summary>
public sealed record Feature(string Key, string Name, int Phase);

/// <summary>
/// The release units, one per user-facing module group in the implementation plan. Each starts disabled
/// and is switched on by Super Admin only after its phase exit review. Platform capabilities (sign-in,
/// staff console, health) are not flagged.
/// </summary>
public static class Features
{
    public static readonly Feature Registration = new("registration", "Learner and guardian sign-up", 3);
    public static readonly Feature TeacherApplications = new("teacher-applications", "Teacher applications and verification", 3);
    public static readonly Feature Subjects = new("subjects", "Subject browser: grades, subjects, strands and sub-strands", 4);
    public static readonly Feature Contributions = new("contributions", "Teacher content contributions", 5);
    public static readonly Feature Library = new("library", "Learning resource library and search", 5);
    public static readonly Feature Learning = new("learning", "Learning workspace and progress", 6);
    public static readonly Feature Assessments = new("assessments", "Assessments and practice", 6);
    public static readonly Feature Plans = new("plans", "Plans, subscriptions and Paybill payments", 7);
    public static readonly Feature ExamStore = new("exam-store", "Exam papers store and marking schemes", 7);
    public static readonly Feature Classes = new("classes", "Live classes and booking", 8);
    public static readonly Feature Messaging = new("messaging", "Announcements and notifications", 9);
    public static readonly Feature Support = new("support", "Help desk", 9);

    public static readonly IReadOnlyList<Feature> All =
        [Registration, TeacherApplications, Subjects, Contributions, Library, Learning, Assessments, Plans, ExamStore, Classes, Messaging, Support];

    private static readonly FrozenDictionary<string, Feature> ByKey = All.ToFrozenDictionary(f => f.Key, StringComparer.Ordinal);

    public static Feature? Find(string key) => ByKey.GetValueOrDefault(key);
}

/// <summary>Fast, cached answers to "is this module released?". Used by route gates and navigation.</summary>
public interface IFeatureFlags
{
    Task<bool> IsEnabledAsync(string key, CancellationToken cancellationToken);

    Task<IReadOnlySet<string>> EnabledAsync(CancellationToken cancellationToken);

    /// <summary>Drops cached state after a change so it applies immediately on this instance.</summary>
    void Invalidate();
}

public interface IFeatureFlagRepository
{
    Task<FeatureFlag?> FindAsync(string key, CancellationToken cancellationToken);

    Task<IReadOnlyList<FeatureFlag>> ListAsync(CancellationToken cancellationToken);
}
