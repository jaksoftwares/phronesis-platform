using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Phronesis.Application.Identity;
using Phronesis.Domain.Identity;
using Phronesis.Infrastructure.Persistence;

namespace Phronesis.Infrastructure.Identity;

/// <summary>Two-step verification settings (<c>Mfa</c>).</summary>
public sealed class MfaOptions : IValidatableObject
{
    public const string Section = "Mfa";

    /// <summary>
    /// 32 random bytes, base64 (<c>openssl rand -base64 32</c>). Encrypts authenticator secrets at rest.
    /// Never committed; losing it means everyone must set up their authenticator app again.
    /// </summary>
    [Required]
    public string SecretKey { get; init; } = string.Empty;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        byte[]? key = null;
        try
        {
            key = Convert.FromBase64String(SecretKey);
        }
        catch (FormatException)
        {
        }

        if (key is not { Length: 32 })
        {
            yield return new ValidationResult("Mfa:SecretKey must be 32 random bytes in base64 (openssl rand -base64 32).");
        }
    }
}

/// <summary>
/// AES-256-GCM: <c>v1.</c> + base64(nonce ‖ ciphertext ‖ tag). The version prefix leaves room to rotate
/// to a new key later without losing secrets encrypted under this one.
/// </summary>
internal sealed class AesGcmSecretProtector(IOptions<MfaOptions> options) : ISecretProtector
{
    private const string Version = "v1.";
    private const int NonceSize = 12;
    private const int TagSize = 16;

    private byte[] Key => Convert.FromBase64String(options.Value.SecretKey);

    public string Protect(byte[] secret)
    {
        ArgumentNullException.ThrowIfNull(secret);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var cipher = new byte[secret.Length];
        var tag = new byte[TagSize];
        using var aes = new AesGcm(Key, TagSize);
        aes.Encrypt(nonce, secret, cipher, tag);
        return Version + Convert.ToBase64String([.. nonce, .. cipher, .. tag]);
    }

    public byte[] Unprotect(string protectedSecret)
    {
        ArgumentNullException.ThrowIfNull(protectedSecret);
        if (!protectedSecret.StartsWith(Version, StringComparison.Ordinal))
        {
            throw new CryptographicException("Unknown secret format.");
        }

        var data = Convert.FromBase64String(protectedSecret[Version.Length..]);
        var nonce = data.AsSpan(0, NonceSize);
        var tag = data.AsSpan(data.Length - TagSize);
        var cipher = data.AsSpan(NonceSize, data.Length - NonceSize - TagSize);
        var plain = new byte[cipher.Length];
        using var aes = new AesGcm(Key, TagSize);
        aes.Decrypt(nonce, cipher, tag, plain);
        return plain;
    }
}

internal sealed class EfMfaRepository(PhronesisDbContext db) : IMfaRepository
{
    public Task<Authenticator?> FindAuthenticatorAsync(Guid userId, CancellationToken cancellationToken) =>
        db.Set<Authenticator>().SingleOrDefaultAsync(a => a.UserId == userId, cancellationToken);

    public Task<MfaChallenge?> FindChallengeAsync(string tokenHash, CancellationToken cancellationToken) =>
        db.Set<MfaChallenge>().SingleOrDefaultAsync(c => c.TokenHash == tokenHash, cancellationToken);

    public void Add(Authenticator authenticator) => db.Add(authenticator);

    public void Remove(Authenticator authenticator) => db.Remove(authenticator);

    public void Add(MfaChallenge challenge) => db.Add(challenge);
}
