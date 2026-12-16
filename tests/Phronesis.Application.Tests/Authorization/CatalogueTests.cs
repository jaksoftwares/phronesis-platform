using System.Text.RegularExpressions;
using Phronesis.Application.Authorization;
using Phronesis.Domain.Access;

namespace Phronesis.Application.Tests.Authorization;

public sealed partial class CatalogueTests
{
    [GeneratedRegex("^[a-z]+(_[a-z]+)*\\.[a-z]+(_[a-z]+)*$")]
    private static partial Regex PermissionCode();

    [GeneratedRegex("^[a-z]+(_[a-z]+)*$")]
    private static partial Regex SnakeCase();

    [Fact]
    public void Permission_codes_are_module_dot_action_and_described()
    {
        Permissions.Catalogue.ShouldNotBeEmpty();
        Permissions.Catalogue.ShouldAllBe(p => PermissionCode().IsMatch(p.Code) && p.Code.Length <= 100);
        Permissions.Catalogue.ShouldAllBe(p => p.Description.EndsWith('.') && p.Description.Length <= 500);
        Permissions.Catalogue.Select(p => p.Code).ShouldBeUnique();
    }

    [Fact]
    public void Role_keys_are_unique_snake_case_and_fit_the_column()
    {
        Roles.All.Select(r => r.Key).ShouldBeUnique();
        Roles.All.ShouldAllBe(r => SnakeCase().IsMatch(r.Key) && r.Key.Length <= Role.MaxKeyLength);
        Roles.All.ShouldAllBe(r => r.Name.Length <= 100 && r.Description.Length <= 500);
    }

    [Fact]
    public void Roles_grant_only_catalogued_permissions() =>
        Roles.All.SelectMany(r => r.Permissions).ShouldAllBe(code => Permissions.IsKnown(code));

    [Fact]
    public void Super_admin_holds_every_staff_permission_and_is_limited_to_two_people()
    {
        // Learners' and guardians' own details are theirs alone.
        Roles.SuperAdmin.Permissions.Order(StringComparer.Ordinal)
            .ShouldBe(Permissions.All.Except(Permissions.MemberSelfService).Order(StringComparer.Ordinal));
        Roles.SuperAdmin.Permissions.ShouldNotContain(Permissions.Learner.Profile);
        Roles.SuperAdmin.MaxHolders.ShouldBe(2);
    }

    [Fact]
    public void Module_releases_maintenance_mode_and_the_jobs_dashboard_stay_with_super_admin_only() =>
        Roles.All.Where(r => r != Roles.SuperAdmin)
            .ShouldAllBe(r => !r.Permissions.Contains(Permissions.Admin.FeatureFlags) && !r.Permissions.Contains(Permissions.Admin.Maintenance)
                && !r.Permissions.Contains(Permissions.Admin.Jobs));

    [Fact]
    public void Staff_roles_require_mfa_and_member_roles_do_not()
    {
        Roles.All.Where(r => r.Kind == RoleKind.Staff).ShouldAllBe(r => r.RequiresMfa);
        Roles.All.Where(r => r.Kind == RoleKind.Member).Select(r => r.Key).ShouldBe(["teacher", "learner", "guardian", "buyer"]);
        Roles.All.Where(r => r.Kind == RoleKind.Member).ShouldAllBe(r => !r.RequiresMfa);
    }

    [Fact]
    public void The_launch_role_model_has_the_roles_from_the_decisions_log() =>
        Roles.All.Select(r => r.Key).ShouldBe([
            "super_admin", "admin", "finance_admin", "academic_reviewer", "content_manager",
            "support_agent", "safeguarding_lead", "teacher", "learner", "guardian", "buyer",
        ]);

    [Fact]
    public void The_matrix_document_lists_every_role_and_permission()
    {
        var markdown = PermissionMatrix.ToMarkdown();

        Roles.All.ShouldAllBe(r => markdown.Contains($"`{r.Key}`", StringComparison.Ordinal));
        Permissions.Catalogue.ShouldAllBe(p => markdown.Contains($"`{p.Code}`", StringComparison.Ordinal));
        markdown.ShouldNotContain("\r");
    }
}
