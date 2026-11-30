using Phronesis.Domain.Staff;

namespace Phronesis.Domain.Tests.Staff;

public sealed class StaffInvitationTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 21, 9, 0, 0, TimeSpan.Zero);
    private static readonly Guid Inviter = Guid.CreateVersion7();

    private static StaffInvitation NewInvitation(params string[] roles) =>
        StaffInvitation.Create(
            "Otieno@Phronesis.test", "otieno@phronesis.test", " Otieno Ouma ", null, " Payments officer ", roles.Length == 0 ? ["finance_admin"] : roles, Inviter, Now).Value;

    [Fact]
    public void A_new_invitation_is_pending_for_seven_days_and_asks_for_an_email()
    {
        var invitation = NewInvitation("support_agent", "finance_admin", "support_agent");

        invitation.NormalizedEmail.ShouldBe("otieno@phronesis.test");
        invitation.DisplayName.ShouldBe("Otieno Ouma");
        invitation.JobTitle.ShouldBe("Payments officer");
        invitation.RoleKeys.ShouldBe(["finance_admin", "support_agent"]);
        invitation.StatusAt(Now.AddDays(6)).ShouldBe(InvitationStatus.Pending);
        invitation.StatusAt(Now.AddDays(7)).ShouldBe(InvitationStatus.Expired);
        invitation.DomainEvents.ShouldHaveSingleItem().ShouldBeOfType<StaffInvitationSent>();
    }

    [Fact]
    public void An_invitation_needs_a_role() =>
        StaffInvitation.Create("a@phronesis.test", "a@phronesis.test", "A", null, null, [], Inviter, Now).Error.ShouldBe(InvitationErrors.RoleRequired);

    [Fact]
    public void Sending_again_gives_a_new_window_and_drops_the_old_link()
    {
        var invitation = NewInvitation();
        invitation.UseLink("old-hash", Now);
        invitation.ClearDomainEvents();

        invitation.Resend(Now.AddDays(10)).IsSuccess.ShouldBeTrue();

        invitation.TokenHash.ShouldBeNull();
        invitation.StatusAt(Now.AddDays(16)).ShouldBe(InvitationStatus.Pending);
        invitation.DomainEvents.ShouldHaveSingleItem().ShouldBeOfType<StaffInvitationSent>();
    }

    [Fact]
    public void Withdrawn_and_accepted_invitations_cannot_be_used()
    {
        var withdrawn = NewInvitation();
        withdrawn.Revoke(Inviter, Now).IsSuccess.ShouldBeTrue();
        withdrawn.StatusAt(Now).ShouldBe(InvitationStatus.Revoked);
        withdrawn.Accept(Guid.CreateVersion7(), Now).Error.ShouldBe(InvitationErrors.LinkInvalid);

        var accepted = NewInvitation();
        accepted.Accept(Guid.CreateVersion7(), Now).IsSuccess.ShouldBeTrue();
        accepted.StatusAt(Now).ShouldBe(InvitationStatus.Accepted);
        accepted.Resend(Now).Error.ShouldBe(InvitationErrors.AlreadyAccepted);
        accepted.Revoke(Inviter, Now).Error.ShouldBe(InvitationErrors.NotOpen);
    }

    [Fact]
    public void Department_names_are_trimmed_and_compared_without_case()
    {
        var department = Department.Create("  Finance ").Value;

        department.Name.ShouldBe("Finance");
        department.NormalizedName.ShouldBe("finance");
        Department.Create(" ").Error.ShouldBe(StaffErrors.InvalidDepartmentName);
    }
}
