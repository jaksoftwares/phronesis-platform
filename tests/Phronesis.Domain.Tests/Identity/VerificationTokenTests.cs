using Phronesis.Domain.Identity;

namespace Phronesis.Domain.Tests.Identity;

public sealed class VerificationTokenTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 21, 9, 0, 0, TimeSpan.Zero);
    private static readonly Guid UserId = Guid.CreateVersion7();
    private const string Hash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    [Fact]
    public void Email_change_links_carry_the_address_they_are_about()
    {
        var token = VerificationToken.Issue(UserId, TokenPurpose.EmailChange, Hash, Now, VerificationPolicy.EmailChangeLifetime, "amina@new.example");

        token.Email.ShouldBe("amina@new.example");
        token.ExpiresAt.ShouldBe(Now.AddHours(24));
    }

    [Theory]
    [InlineData(TokenPurpose.EmailChange, null)]
    [InlineData(TokenPurpose.EmailChangeUndo, null)]
    [InlineData(TokenPurpose.PasswordReset, "amina@new.example")]
    public void Only_email_change_links_carry_an_address(TokenPurpose purpose, string? email) =>
        Should.Throw<ArgumentException>(() => VerificationToken.Issue(UserId, purpose, Hash, Now, TimeSpan.FromHours(1), email));

    [Fact]
    public void An_undo_link_lasts_a_week_and_works_once()
    {
        var token = VerificationToken.Issue(UserId, TokenPurpose.EmailChangeUndo, Hash, Now, VerificationPolicy.EmailChangeUndoLifetime, "old@example.co.ke");

        token.IsUsable(Now.AddDays(6)).ShouldBeTrue();
        token.IsUsable(Now.AddDays(7)).ShouldBeFalse();
        token.Consume(Now).ShouldBeTrue();
        token.Consume(Now).ShouldBeFalse();
    }
}
