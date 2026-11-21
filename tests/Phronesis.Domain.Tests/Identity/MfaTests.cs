using Phronesis.Domain.Identity;

namespace Phronesis.Domain.Tests.Identity;

public sealed class AuthenticatorTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 21, 9, 0, 0, TimeSpan.Zero);

    private static Authenticator Confirmed()
    {
        var authenticator = Authenticator.Start(Guid.CreateVersion7(), "v1.secret", Now);
        authenticator.Confirm(100, ["hash-a", "hash-b"], Now);
        authenticator.ClearDomainEvents();
        return authenticator;
    }

    [Fact]
    public void Confirming_turns_it_on_with_recovery_codes()
    {
        var authenticator = Authenticator.Start(Guid.CreateVersion7(), "v1.secret", Now);
        authenticator.IsConfirmed.ShouldBeFalse();

        authenticator.Confirm(100, ["hash-a", "hash-b"], Now);

        authenticator.IsConfirmed.ShouldBeTrue();
        authenticator.RecoveryCodesLeft.ShouldBe(2);
        authenticator.DomainEvents.ShouldHaveSingleItem().ShouldBeOfType<MfaEnabled>();
    }

    [Fact]
    public void A_code_is_never_accepted_twice_or_out_of_order()
    {
        var authenticator = Confirmed();

        authenticator.TryUseStep(100).ShouldBeFalse("used at confirmation");
        authenticator.TryUseStep(101).ShouldBeTrue();
        authenticator.TryUseStep(101).ShouldBeFalse();
        authenticator.TryUseStep(100).ShouldBeFalse();
    }

    [Fact]
    public void Recovery_codes_work_once_and_say_how_many_are_left()
    {
        var authenticator = Confirmed();

        authenticator.TryUseRecoveryCode("hash-a", Now).ShouldBeTrue();
        authenticator.TryUseRecoveryCode("hash-a", Now).ShouldBeFalse();
        authenticator.TryUseRecoveryCode("hash-z", Now).ShouldBeFalse();

        authenticator.RecoveryCodesLeft.ShouldBe(1);
        authenticator.DomainEvents.ShouldHaveSingleItem().ShouldBeOfType<RecoveryCodeUsed>().CodesLeft.ShouldBe(1);
    }

    [Fact]
    public void New_recovery_codes_replace_the_old_ones()
    {
        var authenticator = Confirmed();

        authenticator.ReplaceRecoveryCodes(["hash-c"]);

        authenticator.TryUseRecoveryCode("hash-a", Now).ShouldBeFalse();
        authenticator.TryUseRecoveryCode("hash-c", Now).ShouldBeTrue();
    }

    [Fact]
    public void Challenges_end_after_ten_minutes_five_wrong_codes_or_use()
    {
        var challenge = MfaChallenge.Issue(Guid.CreateVersion7(), MfaChallengePurpose.Verify, new string('a', 64), Now);
        challenge.IsUsable(Now.AddMinutes(9)).ShouldBeTrue();
        challenge.IsUsable(Now + MfaPolicy.ChallengeLifetime).ShouldBeFalse();

        for (var i = 0; i < MfaPolicy.MaxChallengeAttempts; i++)
        {
            challenge.RecordFailure();
        }

        challenge.IsUsable(Now).ShouldBeFalse();

        var used = MfaChallenge.Issue(Guid.CreateVersion7(), MfaChallengePurpose.Verify, new string('b', 64), Now);
        used.Complete(Now);
        used.IsUsable(Now).ShouldBeFalse();
    }
}
