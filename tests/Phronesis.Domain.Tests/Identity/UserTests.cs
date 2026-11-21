using Phronesis.Domain.Common;
using Phronesis.Domain.Identity;

namespace Phronesis.Domain.Tests.Identity;

public sealed class UserTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 9, 0, 0, TimeSpan.Zero);
    private static readonly Guid Staff = Guid.CreateVersion7();

    private static User NewUser(string email = "Amina.Otieno@Example.co.ke") => User.Create(email, "  Amina Otieno ", Now).Value;

    private static User ActiveUser()
    {
        var user = NewUser();
        user.VerifyEmail(Now).IsSuccess.ShouldBeTrue();
        user.ClearDomainEvents();
        return user;
    }

    [Fact]
    public void A_new_account_awaits_verification_and_cannot_sign_in()
    {
        var user = NewUser();

        user.Status.ShouldBe(AccountStatus.PendingVerification);
        user.CanSignIn.ShouldBeFalse();
        user.Email.ShouldBe("Amina.Otieno@Example.co.ke");
        user.NormalizedEmail.ShouldBe("amina.otieno@example.co.ke");
        user.DisplayName.ShouldBe("Amina Otieno");
        user.DomainEvents.ShouldHaveSingleItem().ShouldBeOfType<UserCreated>().UserId.ShouldBe(user.Id);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-an-email")]
    [InlineData("a@b")]
    [InlineData("two words@example.com")]
    [InlineData("Name <name@example.com>")]
    [InlineData("name@example.com.")]
    public void Invalid_email_addresses_are_rejected(string email)
    {
        var result = User.Create(email, "Name", Now);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBeOfType<ValidationError>().Errors.Keys.ShouldBe(["email"]);
    }

    [Fact]
    public void Overlong_email_addresses_are_rejected() =>
        User.Create(new string('a', 250) + "@x.ke", "Name", Now).IsFailure.ShouldBeTrue();

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void A_display_name_is_required(string name) =>
        User.Create("a@example.com", name, Now).Error.ShouldBeOfType<ValidationError>().Errors.Keys.ShouldBe(["displayName"]);

    [Fact]
    public void Verifying_the_email_activates_the_account()
    {
        var user = NewUser();
        user.ClearDomainEvents();

        user.VerifyEmail(Now).IsSuccess.ShouldBeTrue();

        user.Status.ShouldBe(AccountStatus.Active);
        user.CanSignIn.ShouldBeTrue();
        user.EmailVerifiedAt.ShouldBe(Now);
        var changed = user.DomainEvents.ShouldHaveSingleItem().ShouldBeOfType<UserStatusChanged>();
        (changed.From, changed.To, changed.ChangedBy).ShouldBe((AccountStatus.PendingVerification, AccountStatus.Active, (Guid?)null));
    }

    [Fact]
    public void Verifying_twice_is_refused() =>
        ActiveUser().VerifyEmail(Now).Error!.Code.ShouldBe("identity.account_not_pending");

    [Fact]
    public void Suspension_records_who_why_and_when_and_blocks_sign_in()
    {
        var user = ActiveUser();

        user.Suspend("  Repeated abuse reports  ", Staff, Now).IsSuccess.ShouldBeTrue();

        user.Status.ShouldBe(AccountStatus.Suspended);
        user.CanSignIn.ShouldBeFalse();
        user.StatusReason.ShouldBe("Repeated abuse reports");
        user.StatusChangedBy.ShouldBe(Staff);
        user.StatusChangedAt.ShouldBe(Now);
        user.DomainEvents.ShouldHaveSingleItem().ShouldBeOfType<UserStatusChanged>().To.ShouldBe(AccountStatus.Suspended);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void Suspension_needs_a_reason(string reason)
    {
        var user = ActiveUser();

        user.Suspend(reason, Staff, Now).Error.ShouldBeOfType<ValidationError>().Errors.Keys.ShouldBe(["reason"]);
        user.Status.ShouldBe(AccountStatus.Active);
    }

    [Fact]
    public void Reactivation_restores_a_suspended_account_and_clears_the_reason()
    {
        var user = ActiveUser();
        user.Suspend("Investigation", Staff, Now);

        user.Reactivate(Staff, Now.AddDays(1)).IsSuccess.ShouldBeTrue();

        user.Status.ShouldBe(AccountStatus.Active);
        user.StatusReason.ShouldBeNull();
        user.StatusChangedAt.ShouldBe(Now.AddDays(1));
    }

    [Fact]
    public void Deactivation_is_terminal()
    {
        var user = ActiveUser();
        user.Deactivate("Requested by the account holder", by: null, Now).IsSuccess.ShouldBeTrue();
        user.ClearDomainEvents();

        user.Reactivate(Staff, Now).Error!.Code.ShouldBe("identity.invalid_status_change");
        user.Suspend("x", Staff, Now).Error!.Code.ShouldBe("identity.invalid_status_change");
        user.Deactivate("again", Staff, Now).Error!.Code.ShouldBe("identity.invalid_status_change");
        user.VerifyEmail(Now).IsFailure.ShouldBeTrue();
        user.Status.ShouldBe(AccountStatus.Deactivated);
        user.DomainEvents.ShouldBeEmpty();
    }

    [Fact]
    public void Pending_accounts_can_be_deactivated_but_not_suspended_or_reactivated()
    {
        NewUser().Suspend("x", Staff, Now).Error!.Code.ShouldBe("identity.invalid_status_change");
        NewUser().Reactivate(Staff, Now).Error!.Code.ShouldBe("identity.invalid_status_change");
        NewUser().Deactivate("Invitation withdrawn", Staff, Now).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public void Refusals_explain_the_states_in_plain_words() =>
        ActiveUser().Reactivate(Staff, Now).Error!.Message.ShouldBe("An account that is active cannot become active.");

    [Fact]
    public void Renaming_trims_and_checks_the_length()
    {
        var user = ActiveUser();

        user.Rename("  Amina W. Otieno ").IsSuccess.ShouldBeTrue();
        user.DisplayName.ShouldBe("Amina W. Otieno");
        user.Rename("   ").Error.ShouldBe(UserErrors.InvalidDisplayName);
        user.Rename(new string('a', User.MaxDisplayNameLength + 1)).Error.ShouldBe(UserErrors.InvalidDisplayName);
        user.DisplayName.ShouldBe("Amina W. Otieno");
    }

    [Fact]
    public void Asking_to_change_email_changes_nothing_until_confirmed()
    {
        var user = ActiveUser();

        user.RequestEmailChange(EmailAddress.Create("amina@new.example").Value, Now).IsSuccess.ShouldBeTrue();

        user.Email.ShouldBe("Amina.Otieno@Example.co.ke");
        user.DomainEvents.ShouldHaveSingleItem().ShouldBeOfType<EmailChangeRequested>().NewEmail.ShouldBe("amina@new.example");
    }

    [Fact]
    public void The_same_address_in_other_letter_case_is_not_a_change()
    {
        var user = ActiveUser();

        user.RequestEmailChange(EmailAddress.Create("amina.otieno@example.co.ke").Value, Now).Error.ShouldBe(UserErrors.SameEmail);
        user.DomainEvents.ShouldBeEmpty();
    }

    [Fact]
    public void Changing_email_switches_the_address_and_remembers_the_previous_one()
    {
        var user = ActiveUser();
        var later = Now.AddHours(1);

        user.ChangeEmail(EmailAddress.Create("Amina@New.example").Value, later).IsSuccess.ShouldBeTrue();

        user.Email.ShouldBe("Amina@New.example");
        user.NormalizedEmail.ShouldBe("amina@new.example");
        user.EmailVerifiedAt.ShouldBe(later);
        var changed = user.DomainEvents.ShouldHaveSingleItem().ShouldBeOfType<EmailChanged>();
        changed.PreviousEmail.ShouldBe("Amina.Otieno@Example.co.ke");
        changed.NewEmail.ShouldBe("Amina@New.example");
        changed.Undone.ShouldBeFalse();
    }

    [Fact]
    public void Only_an_active_account_can_change_its_email()
    {
        var user = NewUser();

        user.RequestEmailChange(EmailAddress.Create("amina@new.example").Value, Now).IsFailure.ShouldBeTrue();
        user.ChangeEmail(EmailAddress.Create("amina@new.example").Value, Now).IsFailure.ShouldBeTrue();
    }
}
