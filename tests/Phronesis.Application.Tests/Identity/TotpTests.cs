using System.Text;
using Phronesis.Application.Identity;

namespace Phronesis.Application.Tests.Identity;

public sealed class TotpTests
{
    // RFC 6238 appendix B: SHA-1 secret "12345678901234567890"; the 6-digit codes are the last 6 of the 8-digit vectors.
    private static readonly byte[] RfcSecret = Encoding.ASCII.GetBytes("12345678901234567890");

    [Theory]
    [InlineData(59, "287082")]
    [InlineData(1111111109, "081804")]
    [InlineData(1111111111, "050471")]
    [InlineData(1234567890, "005924")]
    [InlineData(2000000000, "279037")]
    public void Matches_the_RFC_6238_test_vectors(long unixSeconds, string expected) =>
        Totp.CodeAt(RfcSecret, Totp.StepAt(DateTimeOffset.FromUnixTimeSeconds(unixSeconds))).ShouldBe(expected);

    [Fact]
    public void Base32_matches_the_standard_encoding() =>
        Totp.ToBase32(RfcSecret).ShouldBe("GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ");

    [Fact]
    public void Accepts_the_previous_and_next_step_for_slightly_wrong_phone_clocks()
    {
        var at = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        var step = Totp.StepAt(at);

        Totp.MatchingStep(RfcSecret, Totp.CodeAt(RfcSecret, step - 1), at).ShouldBe(step - 1);
        Totp.MatchingStep(RfcSecret, Totp.CodeAt(RfcSecret, step + 1), at).ShouldBe(step + 1);
        Totp.MatchingStep(RfcSecret, Totp.CodeAt(RfcSecret, step + 2), at).ShouldBeNull();
        Totp.MatchingStep(RfcSecret, Totp.CodeAt(RfcSecret, step - 2), at).ShouldBeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("12345")]
    [InlineData("1234567")]
    [InlineData("abcdef")]
    public void Malformed_codes_never_match(string code) =>
        Totp.MatchingStep(RfcSecret, code, DateTimeOffset.UtcNow).ShouldBeNull();

    [Fact]
    public void Spaces_in_a_typed_code_are_ignored()
    {
        var at = DateTimeOffset.FromUnixTimeSeconds(59);
        Totp.MatchingStep(RfcSecret, "287 082", at).ShouldBe(1);
    }

    [Fact]
    public void The_authenticator_link_names_the_issuer_and_account()
    {
        var uri = Totp.OtpAuthUri(RfcSecret, "achieng@example.co.ke");

        uri.ShouldStartWith("otpauth://totp/Phronesis%20Homeschool%3Aachieng%40example.co.ke?");
        uri.ShouldContain("secret=GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ");
        uri.ShouldContain("issuer=Phronesis%20Homeschool");
        uri.ShouldContain("digits=6&period=30");
    }

    [Fact]
    public void Recovery_codes_are_ten_readable_distinct_codes()
    {
        var codes = RecoveryCodes.Generate();

        codes.Count.ShouldBe(10);
        codes.ShouldBeUnique();
        codes.ShouldAllBe(c => System.Text.RegularExpressions.Regex.IsMatch(c, "^[a-hjkmnp-z2-9]{4}-[a-hjkmnp-z2-9]{4}$"));
    }

    [Fact]
    public void Recovery_code_hashes_ignore_case_and_dashes_but_differ_per_account()
    {
        var user = Guid.CreateVersion7();

        RecoveryCodes.Hash(user, "K7MQ X2PD").ShouldBe(RecoveryCodes.Hash(user, "k7mq-x2pd"));
        RecoveryCodes.Hash(Guid.CreateVersion7(), "k7mq-x2pd").ShouldNotBe(RecoveryCodes.Hash(user, "k7mq-x2pd"));
        RecoveryCodes.LooksLikeRecoveryCode("k7mq-x2pd").ShouldBeTrue();
        RecoveryCodes.LooksLikeRecoveryCode("287082").ShouldBeFalse();
    }
}
