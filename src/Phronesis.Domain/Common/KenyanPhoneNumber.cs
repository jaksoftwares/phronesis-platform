using System.Text.RegularExpressions;

namespace Phronesis.Domain.Common;

/// <summary>Kenyan mobile numbers (07… and 01…), written any of the usual ways.</summary>
public static partial class KenyanPhoneNumber
{
    /// <summary><c>+2547XXXXXXXX</c> or <c>+2541XXXXXXXX</c>, or null if it isn't a Kenyan mobile number.</summary>
    public static string? Normalize(string? input)
    {
        var digits = Separators().Replace(input ?? string.Empty, string.Empty);
        if (digits.StartsWith('+'))
        {
            digits = digits[1..];
        }

        if (digits.StartsWith("254", StringComparison.Ordinal))
        {
            digits = digits[3..];
        }
        else if (digits.StartsWith('0'))
        {
            digits = digits[1..];
        }

        return Mobile().IsMatch(digits) ? "+254" + digits : null;
    }

    [GeneratedRegex(@"[\s\-().]")]
    private static partial Regex Separators();

    [GeneratedRegex(@"^[17]\d{8}$")]
    private static partial Regex Mobile();
}
