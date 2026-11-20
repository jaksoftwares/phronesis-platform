using System.Collections.Frozen;
using System.Reflection;

namespace Phronesis.Application.Authorization;

/// <summary>
/// Catalogue of permission codes (<c>module.action</c>). Endpoints require these through policies;
/// roles are granted them through seeded reference data (Phase 2).
/// A policy that names a code not listed here fails the build-time endpoint test and is refused at runtime,
/// so a typo can never silently allow or deny access.
/// </summary>
public static class Permissions
{
    public static class Admin
    {
        public const string Jobs = "admin.jobs";
        public const string FeatureFlags = "admin.feature_flags";
    }

    private static readonly Lazy<FrozenSet<string>> AllCodes = new(Discover);

    public static IReadOnlySet<string> All => AllCodes.Value;

    public static bool IsKnown(string code) => AllCodes.Value.Contains(code);

    private static FrozenSet<string> Discover() =>
        typeof(Permissions).GetNestedTypes(BindingFlags.Public | BindingFlags.Static)
            .SelectMany(t => t.GetFields(BindingFlags.Public | BindingFlags.Static))
            .Where(f => f is { IsLiteral: true, IsInitOnly: false } && f.FieldType == typeof(string))
            .Select(f => (string)f.GetRawConstantValue()!)
            .ToFrozenSet(StringComparer.Ordinal);
}
