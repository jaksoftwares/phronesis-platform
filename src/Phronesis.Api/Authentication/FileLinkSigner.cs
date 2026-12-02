using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Phronesis.Application.Content;

namespace Phronesis.Api.Authentication;

/// <summary>
/// Signs file links with HMAC-SHA256. The key is derived from the access-token signing key (HKDF, its own label),
/// so links need no extra secret yet can never be mistaken for, or turned into, an access token.
/// A link is <c>{payload}.{signature}</c>, both base64url; the payload names the resource, version, viewer, mode and expiry.
/// </summary>
internal sealed class HmacFileLinkSigner(IOptions<JwtOptions> options) : IFileLinkSigner
{
    private static readonly byte[] Label = "phronesis file links v1"u8.ToArray();

    private readonly byte[] key = HKDF.DeriveKey(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(options.Value.SigningKey), 32, salt: [], info: Label);

    public string Sign(FileTicket ticket)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(ticket);
        return $"{Base64Url.EncodeToString(payload)}.{Base64Url.EncodeToString(HMACSHA256.HashData(key, payload))}";
    }

    public FileTicket? Verify(string token, DateTimeOffset now)
    {
        var parts = (token ?? string.Empty).Split('.');
        if (parts.Length != 2 || parts[0].Length > 2048)
        {
            return null;
        }

        try
        {
            var payload = Base64Url.DecodeFromChars(parts[0]);
            var signature = Base64Url.DecodeFromChars(parts[1]);
            if (!CryptographicOperations.FixedTimeEquals(signature, HMACSHA256.HashData(key, payload)))
            {
                return null;
            }

            var ticket = JsonSerializer.Deserialize<FileTicket>(payload);
            return ticket is not null && ticket.ExpiresAt > now ? ticket : null;
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return null;
        }
    }
}
