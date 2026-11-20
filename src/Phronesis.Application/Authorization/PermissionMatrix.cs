using System.Globalization;
using System.Text;

namespace Phronesis.Application.Authorization;

/// <summary>
/// Renders <c>docs/specs/permission-matrix.md</c> from the catalogues, so the document can never drift from
/// what the system enforces. A snapshot test fails when the committed file differs.
/// </summary>
public static class PermissionMatrix
{
    public static string ToMarkdown()
    {
        var md = new StringBuilder();
        md.AppendLine("# Permission matrix");
        md.AppendLine();
        md.AppendLine("> Generated from `Permissions` and `Roles` in `src/Phronesis.Application/Authorization`. Do not edit by hand:");
        md.AppendLine("> change the code, then run the tests with `UPDATE_SNAPSHOTS=1` and commit this file.");
        md.AppendLine();
        md.AppendLine("Every endpoint requires one permission, or is limited to the signed-in person's own data, or is public.");
        md.AppendLine("Which applies to each endpoint is enforced by the authorization matrix test (`tests/Phronesis.Api.Tests/Authorization`).");
        md.AppendLine();

        md.AppendLine("## Roles");
        md.AppendLine();
        md.AppendLine("| Role | Key | Kind | MFA | Holder limit | Purpose |");
        md.AppendLine("|---|---|---|---|---|---|");
        foreach (var role in Roles.All)
        {
            md.Append(CultureInfo.InvariantCulture, $"| {role.Name} | `{role.Key}` | {role.Kind} | {(role.RequiresMfa ? "Required" : "Optional")} | ")
              .Append(role.MaxHolders?.ToString(CultureInfo.InvariantCulture) ?? "None")
              .AppendLine(CultureInfo.InvariantCulture, $" | {role.Description} |");
        }

        md.AppendLine();
        md.AppendLine("## Permissions by role");
        md.AppendLine();
        md.Append("| Permission | Description |");
        foreach (var role in Roles.All)
        {
            md.Append(CultureInfo.InvariantCulture, $" {role.Name} |");
        }

        md.AppendLine();
        md.Append("|---|---|");
        md.Append(string.Concat(Enumerable.Repeat(":-:|", Roles.All.Count)));
        md.AppendLine();

        foreach (var permission in Permissions.Catalogue)
        {
            md.Append(CultureInfo.InvariantCulture, $"| `{permission.Code}` | {permission.Description} |");
            foreach (var role in Roles.All)
            {
                md.Append(role.Permissions.Contains(permission.Code) ? " ✓ |" : " |");
            }

            md.AppendLine();
        }

        var empty = Roles.All.Where(r => r.Permissions.Count == 0).Select(r => r.Name).ToList();
        if (empty.Count > 0)
        {
            md.AppendLine();
            md.AppendLine(CultureInfo.InvariantCulture,
                $"Roles without permissions yet ({string.Join(", ", empty)}) gain them as their modules are built.");
        }

        return md.ToString().ReplaceLineEndings("\n");
    }
}
