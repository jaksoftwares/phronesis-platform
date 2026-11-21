using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Phronesis.Domain.Identity;

namespace Phronesis.Application.Identity;

/// <summary>
/// Time-based one-time passwords (RFC 6238, the format every authenticator app uses): HMAC-SHA1,
/// 6 digits, 30-second steps. A code from the step before or after is also accepted, for phone clocks
/// that are slightly off.
/// </summary>
public static class Totp
{
    public const int Digits = 6;
    public const int StepSeconds = 30;
    private const string Base32Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    /// <summary>160 random bits, the size RFC 4226 recommends.</summary>
    public static byte[] NewSecret() => RandomNumberGenerator.GetBytes(20);

    public static long StepAt(DateTimeOffset at) => at.ToUnixTimeSeconds() / StepSeconds;

    public static string CodeAt(byte[] secret, long step)
    {
        ArgumentNullException.ThrowIfNull(secret);
        Span<byte> counter = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(counter, step);
#pragma warning disable CA5350 // HMAC-SHA1 is what RFC 6238 and authenticator apps use; it is sound as an HMAC.
        var hash = HMACSHA1.HashData(secret, counter);
#pragma warning restore CA5350
        var offset = hash[^1] & 0x0F;
        var binary = ((hash[offset] & 0x7F) << 24) | (hash[offset + 1] << 16) | (hash[offset + 2] << 8) | hash[offset + 3];
        return (binary % 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>The time step the code belongs to, or null if it matches none of now, just before or just after.</summary>
    public static long? MatchingStep(byte[] secret, string? code, DateTimeOffset at)
    {
        var digits = new string((code ?? string.Empty).Where(char.IsAsciiDigit).ToArray());
        if (digits.Length != Digits)
        {
            return null;
        }

        var now = StepAt(at);
        for (var step = now - 1; step <= now + 1; step++)
        {
            if (CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(CodeAt(secret, step)), Encoding.ASCII.GetBytes(digits)))
            {
                return step;
            }
        }

        return null;
    }

    public static string ToBase32(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var output = new StringBuilder();
        int buffer = 0, bits = 0;
        foreach (var b in data)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                output.Append(Base32Alphabet[(buffer >> (bits - 5)) & 31]);
                bits -= 5;
            }
        }

        if (bits > 0)
        {
            output.Append(Base32Alphabet[(buffer << (5 - bits)) & 31]);
        }

        return output.ToString();
    }

    /// <summary>
    /// The link authenticator apps read from the QR code. Kept as a string: <see cref="Uri"/> would
    /// un-escape the label, which some authenticator apps then misread.
    /// </summary>
    public static string OtpAuthUri(byte[] secret, string accountEmail)
    {
        const string issuer = "Phronesis Homeschool";
        var label = Uri.EscapeDataString($"{issuer}:{accountEmail}");
        return $"otpauth://totp/{label}?secret={ToBase32(secret)}&issuer={Uri.EscapeDataString(issuer)}&algorithm=SHA1&digits={Digits}&period={StepSeconds}";
    }
}

/// <summary>Single-use recovery codes, e.g. <c>k7mq-x2pd</c>: easy to read aloud, no 0/o or 1/l confusion.</summary>
public static class RecoveryCodes
{
    private const string Alphabet = "abcdefghjkmnpqrstuvwxyz23456789";

    public static IReadOnlyList<string> Generate() =>
        Enumerable.Range(0, MfaPolicy.RecoveryCodeCount).Select(_ =>
        {
            var chars = RandomNumberGenerator.GetItems<char>(Alphabet, 8);
            return $"{new string(chars, 0, 4)}-{new string(chars, 4, 4)}";
        }).ToList();

    public static string Normalize(string code) =>
        new((code ?? string.Empty).ToLowerInvariant().Where(char.IsAsciiLetterOrDigit).ToArray());

    /// <summary>Hashed with the user ID, so equal codes on different accounts hash differently.</summary>
    public static string Hash(Guid userId, string code) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{userId:N}:{Normalize(code)}")));

    /// <summary>A recovery code has 8 letters/digits; an authenticator code has 6 digits.</summary>
    public static bool LooksLikeRecoveryCode(string? code) => Normalize(code ?? string.Empty).Length == 8;
}

/// <summary>Encrypts TOTP secrets at rest (AES-GCM with the platform's MFA key, <c>Mfa:SecretKey</c>).</summary>
public interface ISecretProtector
{
    string Protect(byte[] secret);

    byte[] Unprotect(string protectedSecret);
}

public interface IMfaRepository
{
    Task<Authenticator?> FindAuthenticatorAsync(Guid userId, CancellationToken cancellationToken);

    Task<MfaChallenge?> FindChallengeAsync(string tokenHash, CancellationToken cancellationToken);

    void Add(Authenticator authenticator);

    void Remove(Authenticator authenticator);

    void Add(MfaChallenge challenge);
}
