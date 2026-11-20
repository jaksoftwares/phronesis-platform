using System.Net.Mail;
using Phronesis.Domain.Common;

namespace Phronesis.Domain.Identity;

/// <summary>
/// A syntactically valid email address. Deliverability is proven by the verification email, not here.
/// <see cref="Normalized"/> is the identity used for uniqueness and look-ups.
/// </summary>
public sealed record EmailAddress
{
    /// <summary>RFC 5321 path limit.</summary>
    public const int MaxLength = 254;

    private EmailAddress(string value)
    {
        Value = value;
        Normalized = Normalize(value);
    }

    public string Value { get; }

    public string Normalized { get; }

    public static string Normalize(string email)
    {
        ArgumentNullException.ThrowIfNull(email);
        return email.Trim().ToLowerInvariant();
    }

    public static Result<EmailAddress> Create(string? email)
    {
        var value = email?.Trim() ?? string.Empty;
        if (value.Length is 0 or > MaxLength
            || value.Any(char.IsWhiteSpace)
            || !MailAddress.TryCreate(value, out var parsed)
            || !string.Equals(parsed.Address, value, StringComparison.Ordinal)
            || !parsed.Host.Contains('.', StringComparison.Ordinal)
            || parsed.Host.StartsWith('.') || parsed.Host.EndsWith('.'))
        {
            return UserErrors.InvalidEmail;
        }

        return new EmailAddress(value);
    }
}
