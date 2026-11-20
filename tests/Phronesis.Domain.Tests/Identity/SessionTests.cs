using Phronesis.Domain.Identity;

namespace Phronesis.Domain.Tests.Identity;

public sealed class SessionTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 9, 0, 0, TimeSpan.Zero);
    private static readonly string HashA = new('a', 64);
    private static readonly string HashB = new('b', 64);
    private static readonly string HashC = new('c', 64);

    private static Session NewSession() => Session.Start(Guid.CreateVersion7(), HashA, Now, new string('x', 500), "203.0.113.7");

    [Fact]
    public void A_new_session_is_active_and_trims_its_device_description()
    {
        var session = NewSession();

        session.IsActive(Now).ShouldBeTrue();
        session.UserAgent!.Length.ShouldBe(SessionPolicy.MaxUserAgentLength);
        session.RefreshExpiresAt.ShouldBe(Now + SessionPolicy.IdleLifetime);
    }

    [Fact]
    public void Rotation_keeps_the_old_token_for_reuse_detection()
    {
        var session = NewSession();

        session.Rotate(HashB, Now.AddMinutes(5), "198.51.100.4");

        session.TokenHash.ShouldBe(HashB);
        session.RetiredTokens.ShouldHaveSingleItem().TokenHash.ShouldBe(HashA);
        session.IpAddress.ShouldBe("198.51.100.4");
        session.WasRetiredWithinGrace(HashA, Now.AddMinutes(5).AddSeconds(10)).ShouldBeTrue();
        session.WasRetiredWithinGrace(HashA, Now.AddMinutes(6)).ShouldBeFalse();
        session.WasRetiredWithinGrace(HashC, Now.AddMinutes(5)).ShouldBeFalse();
    }

    [Fact]
    public void Use_extends_the_idle_limit_but_never_past_the_absolute_lifetime()
    {
        var session = NewSession();
        var at = Now;
        for (var day = 1; day <= 29; day++)
        {
            at = Now.AddDays(day);
            session.Rotate(day % 2 == 0 ? HashA[..63] + day % 10 : HashB[..63] + day % 10, at, null);
        }

        session.RefreshExpiresAt.ShouldBe(Now + SessionPolicy.AbsoluteLifetime);
        session.IsActive(Now + SessionPolicy.AbsoluteLifetime).ShouldBeFalse();
        session.IsActive(at).ShouldBeTrue();
    }

    [Fact]
    public void An_unused_session_lapses_after_the_idle_limit() =>
        NewSession().IsActive(Now + SessionPolicy.IdleLifetime).ShouldBeFalse();

    [Fact]
    public void Ending_is_recorded_once_and_stops_rotation()
    {
        var session = NewSession();

        session.End(SessionEndReason.SignedOut, Now).ShouldBeTrue();
        session.End(SessionEndReason.TokenReuse, Now).ShouldBeFalse();

        session.EndReason.ShouldBe(SessionEndReason.SignedOut);
        session.IsActive(Now).ShouldBeFalse();
        session.DomainEvents.ShouldHaveSingleItem().ShouldBeOfType<SessionEnded>().Reason.ShouldBe(SessionEndReason.SignedOut);
        Should.Throw<InvalidOperationException>(() => session.Rotate(HashB, Now, null));
    }
}

public sealed class PasswordCredentialTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 9, 0, 0, TimeSpan.Zero);

    private static PasswordCredential NewCredential() => PasswordCredential.Create(Guid.CreateVersion7(), "hash", Now);

    [Fact]
    public void The_fifth_consecutive_failure_locks_for_the_lockout_duration()
    {
        var credential = NewCredential();

        for (var i = 1; i < LockoutPolicy.MaxFailedAttempts; i++)
        {
            credential.RecordFailure(Now).ShouldBeFalse();
        }

        credential.RecordFailure(Now).ShouldBeTrue();
        credential.IsLocked(Now.AddMinutes(14)).ShouldBeTrue();
        credential.IsLocked(Now + LockoutPolicy.Duration).ShouldBeFalse();
    }

    [Fact]
    public void Failures_while_locked_do_not_extend_the_lock()
    {
        var credential = NewCredential();
        for (var i = 0; i < LockoutPolicy.MaxFailedAttempts; i++)
        {
            credential.RecordFailure(Now);
        }

        credential.RecordFailure(Now.AddMinutes(10)).ShouldBeFalse();
        credential.LockedUntil.ShouldBe(Now + LockoutPolicy.Duration);
    }

    [Fact]
    public void Success_clears_the_count_and_records_use()
    {
        var credential = NewCredential();
        credential.RecordFailure(Now);

        credential.RecordSuccess(Now.AddMinutes(1));

        credential.FailedAttempts.ShouldBe(0);
        credential.LastUsedAt.ShouldBe(Now.AddMinutes(1));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("eleven char", false)]
    [InlineData("twelve chars", true)]
    public void Passwords_need_at_least_twelve_characters(string? password, bool ok) =>
        (PasswordRules.Check(password) is null).ShouldBe(ok);

    [Fact]
    public void Passwords_over_the_upper_bound_are_rejected() =>
        PasswordRules.Check(new string('a', PasswordRules.MaxLength + 1)).ShouldNotBeNull();
}
