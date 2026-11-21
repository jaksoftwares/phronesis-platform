using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using Phronesis.Infrastructure.Identity;

namespace Phronesis.Infrastructure.Tests.Identity;

public sealed class SecretProtectorTests
{
    private static AesGcmSecretProtector Protector(byte[]? key = null) =>
        new(Options.Create(new MfaOptions { SecretKey = Convert.ToBase64String(key ?? RandomNumberGenerator.GetBytes(32)) }));

    [Fact]
    public void Round_trips_and_never_stores_the_secret_in_the_clear()
    {
        var protector = Protector();
        var secret = RandomNumberGenerator.GetBytes(20);

        var stored = protector.Protect(secret);

        stored.ShouldStartWith("v1.");
        stored.ShouldNotContain(Convert.ToBase64String(secret));
        protector.Unprotect(stored).ShouldBe(secret);
        protector.Protect(secret).ShouldNotBe(stored, "a fresh nonce every time");
    }

    [Fact]
    public void Tampering_or_the_wrong_key_is_detected()
    {
        var protector = Protector();
        var stored = protector.Protect(RandomNumberGenerator.GetBytes(20));
        var bytes = Convert.FromBase64String(stored[3..]);
        bytes[15] ^= 0x01;

        Should.Throw<CryptographicException>(() => protector.Unprotect("v1." + Convert.ToBase64String(bytes)));
        Should.Throw<CryptographicException>(() => Protector().Unprotect(stored));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not base64!")]
    [InlineData("c2hvcnQ=")]
    public void The_key_must_be_32_bytes_of_base64(string key)
    {
        var options = new MfaOptions { SecretKey = key };
        options.Validate(new ValidationContext(options)).ShouldNotBeEmpty();
    }
}
