using System.Collections.Frozen;
using System.ComponentModel;
using System.Reflection;

namespace Phronesis.Application.Authorization;

/// <summary>A permission code with its human description, as shown in the Staff Console and the permission matrix.</summary>
public sealed record PermissionDefinition(string Code, string Module, string Description);

/// <summary>
/// Catalogue of permission codes (<c>module.action</c>). Endpoints require these through policies;
/// roles bundle them (<see cref="Roles"/>). A policy that names a code not listed here is refused at
/// runtime and fails the endpoint-policy test, so a typo can never silently allow or deny access.
/// The catalogue grows module by module: a code is added with the first endpoint that needs it.
/// </summary>
public static class Permissions
{
    public static class Admin
    {
        [Description("Open the background jobs dashboard.")]
        public const string Jobs = "admin.jobs";

        [Description("Release or withdraw platform modules.")]
        public const string FeatureFlags = "admin.feature_flags";
    }

    public static class Legal
    {
        [Description("Publish a new version of the terms of use or the privacy notice.")]
        public const string Publish = "legal.publish";
    }

    public static class Roles
    {
        [Description("See roles, the permissions each one grants and how many people hold it.")]
        public const string View = "roles.view";
    }

    private static readonly Lazy<IReadOnlyList<PermissionDefinition>> Definitions = new(Discover);
    private static readonly Lazy<FrozenSet<string>> AllCodes = new(() => Definitions.Value.Select(d => d.Code).ToFrozenSet(StringComparer.Ordinal));

    /// <summary>Every permission, ordered by code.</summary>
    public static IReadOnlyList<PermissionDefinition> Catalogue => Definitions.Value;

    public static IReadOnlySet<string> All => AllCodes.Value;

    public static bool IsKnown(string code) => AllCodes.Value.Contains(code);

    private static List<PermissionDefinition> Discover() =>
        typeof(Permissions).GetNestedTypes(BindingFlags.Public | BindingFlags.Static)
            .SelectMany(t => t.GetFields(BindingFlags.Public | BindingFlags.Static))
            .Where(f => f is { IsLiteral: true, IsInitOnly: false } && f.FieldType == typeof(string))
            .Select(f =>
            {
                var code = (string)f.GetRawConstantValue()!;
                var description = f.GetCustomAttribute<DescriptionAttribute>()?.Description
                    ?? throw new InvalidOperationException($"Permission '{code}' has no [Description].");
                return new PermissionDefinition(code, code[..code.IndexOf('.', StringComparison.Ordinal)], description);
            })
            .OrderBy(d => d.Code, StringComparer.Ordinal)
            .ToList();
}
