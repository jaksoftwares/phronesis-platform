using Phronesis.Domain.People;

namespace Phronesis.Domain.Tests.People;

public sealed class GuardianLinkTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
    private static readonly Guid Guardian = Guid.CreateVersion7();
    private static readonly Guid Learner = Guid.CreateVersion7();

    [Fact]
    public void A_guardian_invitation_carries_consent_and_becomes_active_when_the_learner_accepts()
    {
        var link = GuardianLink.InviteLearner(Guardian, "wanjiku@example.co.ke", Relationship.Mother, true, Now);

        link.Status.ShouldBe(LinkStatus.Invited);
        link.LearnerId.ShouldBeNull();
        link.HasConsent.ShouldBeTrue();
        link.ConsentVersion.ShouldBe(GuardianLink.CurrentConsentVersion);
        link.IsPendingAt(Now.AddDays(7)).ShouldBeFalse();

        link.AcceptAsLearner(Learner, Now.AddDays(1)).IsSuccess.ShouldBeTrue();

        link.IsActive.ShouldBeTrue();
        link.LearnerId.ShouldBe(Learner);
        link.InvitedEmail.ShouldBeNull();
        link.DomainEvents.OfType<GuardianLinkAccepted>().ShouldHaveSingleItem();
    }

    [Fact]
    public void A_learner_invitation_gets_consent_only_when_the_guardian_accepts()
    {
        var link = GuardianLink.InviteGuardian(Learner, "kamau@example.co.ke", Now);
        link.HasConsent.ShouldBeFalse();

        link.AcceptAsLearner(Learner, Now).Error.ShouldBe(LinkErrors.InvitationInvalid, "the other side accepts");
        link.AcceptAsGuardian(Guardian, Relationship.Father, false, Now).IsSuccess.ShouldBeTrue();

        link.HasConsent.ShouldBeTrue();
        link.Relationship.ShouldBe(Relationship.Father);
        link.GuardianUserId.ShouldBe(Guardian);
    }

    [Fact]
    public void Expired_and_ended_invitations_cannot_be_accepted()
    {
        var expired = GuardianLink.InviteGuardian(Learner, "kamau@example.co.ke", Now);
        expired.AcceptAsGuardian(Guardian, Relationship.Father, false, Now.AddDays(8)).Error.ShouldBe(LinkErrors.InvitationInvalid);

        var withdrawn = GuardianLink.InviteGuardian(Learner, "kamau@example.co.ke", Now);
        withdrawn.End(Learner, Now).ShouldBeTrue();
        withdrawn.End(Learner, Now).ShouldBeFalse();
        withdrawn.AcceptAsGuardian(Guardian, Relationship.Father, false, Now).Error.ShouldBe(LinkErrors.InvitationInvalid);
    }

    [Fact]
    public void Only_an_adult_learner_narrows_what_a_guardian_sees()
    {
        var link = GuardianLink.InviteLearner(Guardian, "wanjiku@example.co.ke", Relationship.Mother, false, Now);
        link.AcceptAsLearner(Learner, Now);

        link.ChangeVisibility(new GuardianVisibility(true, true, false), learnerIsMinor: true).Error.ShouldBe(LinkErrors.MinorCannotNarrowVisibility);
        link.Visibility.ShouldBe(GuardianVisibility.Everything);

        link.ChangeVisibility(new GuardianVisibility(true, true, false), learnerIsMinor: false).IsSuccess.ShouldBeTrue();
        link.CanSeePayments.ShouldBeFalse();
    }
}
