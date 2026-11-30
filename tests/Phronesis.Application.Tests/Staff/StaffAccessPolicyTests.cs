using Phronesis.Application.Authorization;
using Phronesis.Application.Staff;

namespace Phronesis.Application.Tests.Staff;

public sealed class StaffAccessPolicyTests
{
    private static readonly Guid Target = Guid.CreateVersion7();

    private static StaffActor As(params RoleDefinition[] roles) =>
        new(Guid.CreateVersion7(), roles.Select(r => r.Key).ToHashSet(), roles.SelectMany(r => r.Permissions).ToHashSet());

    [Fact]
    public void Nobody_changes_their_own_account()
    {
        var actor = As(Roles.SuperAdmin);

        StaffAccessPolicy.CanActOnAccount(actor, actor.Id, []).ShouldBe(SeparationOfDutiesErrors.SelfChange);
        StaffAccessPolicy.CanGrant(actor, actor.Id, true, [], Roles.SupportAgent, 0).ShouldBe(SeparationOfDutiesErrors.SelfChange);
    }

    [Fact]
    public void Only_a_super_admin_acts_on_privileged_accounts_and_roles()
    {
        var admin = As(Roles.Admin);

        StaffAccessPolicy.CanActOnAccount(admin, Target, ["admin"]).ShouldBe(SeparationOfDutiesErrors.ProtectedAccount);
        StaffAccessPolicy.CanActOnAccount(admin, Target, ["super_admin"]).ShouldBe(SeparationOfDutiesErrors.ProtectedAccount);
        StaffAccessPolicy.CanActOnAccount(admin, Target, ["support_agent"]).ShouldBeNull();
        StaffAccessPolicy.CanGrant(admin, Target, true, [], Roles.Admin, 0)!.Code.ShouldBe("staff.super_admin_only");
        StaffAccessPolicy.CanRemove(admin, Target, ["support_agent"], Roles.SupportAgent).ShouldBeNull();

        var owner = As(Roles.SuperAdmin);
        StaffAccessPolicy.CanGrant(owner, Target, true, [], Roles.Admin, 0).ShouldBeNull();
        StaffAccessPolicy.CanActOnAccount(owner, Target, ["admin"]).ShouldBeNull();
    }

    [Fact]
    public void Staff_roles_go_to_staff_members_within_their_limits()
    {
        var owner = As(Roles.SuperAdmin);

        StaffAccessPolicy.CanGrant(owner, Target, false, [], Roles.SupportAgent, 0).ShouldBe(SeparationOfDutiesErrors.NotStaffMember);
        StaffAccessPolicy.CanGrant(owner, Target, true, [], Roles.Learner, 0).ShouldBe(SeparationOfDutiesErrors.NotStaffRole);
        StaffAccessPolicy.CanGrant(owner, Target, true, [], Roles.SuperAdmin, 2)!.Code.ShouldBe("staff.role_limit_reached");
        StaffAccessPolicy.CanGrant(owner, Target, true, [], Roles.SuperAdmin, 1).ShouldBeNull();
        StaffAccessPolicy.CanGrant(owner, Target, true, ["support_agent"], Roles.SupportAgent, 0)!.Code.ShouldBe("staff.role_already_held");
        StaffAccessPolicy.CanRemove(owner, Target, [], Roles.SupportAgent)!.Code.ShouldBe("staff.role_not_held");
    }

    [Fact]
    public void Invitations_never_make_a_super_admin()
    {
        StaffAccessPolicy.CanInviteWith(As(Roles.SuperAdmin), "super_admin").ShouldBe(SeparationOfDutiesErrors.SuperAdminByInvitation);
        StaffAccessPolicy.CanInviteWith(As(Roles.SuperAdmin), "admin").ShouldBeNull();
        StaffAccessPolicy.CanInviteWith(As(Roles.Admin), "admin")!.Code.ShouldBe("staff.super_admin_only");
        StaffAccessPolicy.CanInviteWith(As(Roles.Admin), "finance_admin").ShouldBeNull();
        StaffAccessPolicy.CanInviteWith(As(Roles.Admin), "teacher").ShouldBe(SeparationOfDutiesErrors.NotStaffRole);
        StaffAccessPolicy.CanInviteWith(As(Roles.Admin), "nope").ShouldBe(SeparationOfDutiesErrors.UnknownRole);
    }
}
