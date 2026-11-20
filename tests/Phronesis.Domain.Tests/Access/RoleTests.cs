using Phronesis.Domain.Access;

namespace Phronesis.Domain.Tests.Access;

public sealed class RoleTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 9, 0, 0, TimeSpan.Zero);

    private static Role NewRole() => Role.Create("admin", "Admin", "Operations.", RoleKind.Staff, maxHolders: null);

    [Fact]
    public void Granting_exactly_reports_additions_and_removals()
    {
        var role = NewRole();
        role.GrantExactly(["roles.view", "admin.jobs"]).Added.ShouldBe(["admin.jobs", "roles.view"]);

        var changes = role.GrantExactly(["roles.view", "users.view"]);

        changes.Added.ShouldBe(["users.view"]);
        changes.Removed.ShouldBe(["admin.jobs"]);
        role.Permissions.Select(p => p.PermissionCode).Order().ShouldBe(["roles.view", "users.view"]);
        role.Grants("admin.jobs").ShouldBeFalse();
    }

    [Fact]
    public void Granting_the_same_set_again_changes_nothing()
    {
        var role = NewRole();
        role.GrantExactly(["roles.view"]);

        role.GrantExactly(["roles.view", "roles.view"]).Any.ShouldBeFalse();
        role.Permissions.Count.ShouldBe(1);
    }

    [Fact]
    public void Staff_roles_require_mfa_and_member_roles_do_not()
    {
        NewRole().RequiresMfa.ShouldBeTrue();
        Role.Create("learner", "Learner", "", RoleKind.Member, null).RequiresMfa.ShouldBeFalse();
    }

    [Fact]
    public void Describe_reports_whether_anything_changed()
    {
        var role = NewRole();

        role.Describe("Admin", "Operations.", RoleKind.Staff, null).ShouldBeFalse();
        role.Describe("Admin", "Operations and settings.", RoleKind.Staff, null).ShouldBeTrue();
    }

    [Fact]
    public void A_holder_limit_must_be_positive() =>
        Should.Throw<ArgumentOutOfRangeException>(() => Role.Create("super_admin", "Super Admin", "", RoleKind.Staff, 0));

    [Fact]
    public void Assigning_a_role_raises_an_event_naming_the_role()
    {
        var role = NewRole();
        var user = Guid.CreateVersion7();
        var by = Guid.CreateVersion7();

        var assignment = RoleAssignment.Create(user, role, by, Now);

        (assignment.UserId, assignment.RoleId, assignment.AssignedBy).ShouldBe((user, role.Id, (Guid?)by));
        var raised = assignment.DomainEvents.ShouldHaveSingleItem().ShouldBeOfType<RoleAssigned>();
        raised.RoleKey.ShouldBe("admin");
    }
}
