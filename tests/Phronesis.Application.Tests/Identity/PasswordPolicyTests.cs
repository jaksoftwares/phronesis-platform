using Phronesis.Application.Identity;

namespace Phronesis.Application.Tests.Identity;

public sealed class PasswordPolicyTests
{
    private sealed class Breached(bool? answer) : IBreachedPasswords
    {
        public int Calls { get; private set; }

        public Task<bool?> IsBreachedAsync(string password, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(answer);
        }
    }

    private static Task<string?> Check(string? password, bool? breached = false, string email = "achieng.odhiambo@example.co.ke", string name = "Achieng Odhiambo") =>
        new PasswordPolicy(new Breached(breached))
            .CheckAsync(password, "password", email, name, TestContext.Current.CancellationToken)
            .ContinueWith(t => t.Result?.Errors["password"][0], TaskScheduler.Default);

    [Theory]
    [InlineData("a perfectly good sentence")]
    [InlineData("twelve chars")]
    [InlineData("ALLCAPSNODIGITS!")] // no composition rules
    public async Task Long_unbreached_passwords_pass(string password) =>
        (await Check(password)).ShouldBeNull();

    [Theory]
    [InlineData("eleven char")]
    [InlineData("")]
    [InlineData(null)]
    public async Task Short_passwords_fail_on_length(string? password) =>
        (await Check(password)).ShouldNotBeNull().ShouldStartWith("Use 12 to 128 characters.");

    [Theory]
    [InlineData("achieng.odhiambo@example.co.ke")]
    [InlineData("ACHIENG.ODHIAMBO@EXAMPLE.CO.KE")]
    [InlineData("achieng.odhiambo")]
    [InlineData("Achieng Odhiambo")]
    [InlineData("achiengodhiambo")]
    public async Task The_email_address_and_name_are_not_passwords(string password) =>
        (await Check(password)).ShouldBe(PasswordPolicy.PersonalMessage);

    [Theory]
    [InlineData("phronesishomeschool")]
    [InlineData("Phronesis2026!")]
    [InlineData("Homeschool-Kenya-1")]
    public async Task The_schools_own_words_are_not_passwords(string password) =>
        (await Check(password)).ShouldBe(PasswordPolicy.BrandMessage);

    [Fact]
    public async Task Those_words_are_fine_inside_a_longer_phrase() =>
        (await Check("my homeschool has nine goats")).ShouldBeNull();

    [Fact]
    public async Task Breached_passwords_fail() =>
        (await Check("a perfectly good sentence", breached: true)).ShouldBe(PasswordPolicy.BreachedMessage);

    [Fact]
    public async Task An_unavailable_breach_check_does_not_block_the_person() =>
        (await Check("a perfectly good sentence", breached: null)).ShouldBeNull();

    [Fact]
    public async Task The_breach_check_is_skipped_for_passwords_already_refused()
    {
        var breached = new Breached(true);
        await new PasswordPolicy(breached).CheckAsync("short", "password", null, null, TestContext.Current.CancellationToken);
        breached.Calls.ShouldBe(0);
    }
}
