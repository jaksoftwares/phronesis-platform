using Phronesis.Domain.Common;
using Phronesis.Domain.Identity;

namespace Phronesis.Application.Identity;

/// <summary>
/// Whether a password is known from public data breaches (Have I Been Pwned "Pwned Passwords",
/// k-anonymity: only the first 5 characters of its SHA-1 hash leave the server). Null when the check
/// could not be made, in which case the password is accepted rather than blocking the person.
/// </summary>
public interface IBreachedPasswords
{
    Task<bool?> IsBreachedAsync(string password, CancellationToken cancellationToken);
}

/// <summary>
/// The password policy (NIST SP 800-63B style): 12 to 128 characters, no composition rules, not the
/// email address or name, and not a password already circulating from breaches elsewhere.
/// Used for sign-up, reset, change and the bootstrap Super Admin.
/// </summary>
public sealed class PasswordPolicy(IBreachedPasswords breached)
{
    public const string BreachedMessage =
        "This password has appeared in a data breach on another website, so it is easy to guess. Please choose a different one.";

    public const string BrandMessage = "That password is too easy to guess for a Phronesis account. Please choose a different one.";

    /// <summary>Passwords made only of these words, whatever digits or symbols are added (ASVS 6.1.2).</summary>
    private static readonly string[] BrandWords = ["phronesis", "homeschool", "school", "learning", "education", "kenya", "password"];

    public const string PersonalMessage = "Don't use your email address or name as your password.";

    /// <param name="field">The form field to attach the error to (e.g. <c>password</c>, <c>newPassword</c>).</param>
    public async Task<ValidationError?> CheckAsync(
        string? password, string field, string? email, string? displayName, CancellationToken cancellationToken)
    {
        if (PasswordRules.Check(password) is not null)
        {
            return Error(field, $"Use {PasswordRules.MinLength} to {PasswordRules.MaxLength} characters. A short sentence you will remember works well.");
        }

        if (IsPersonal(password!, email, displayName))
        {
            return Error(field, PersonalMessage);
        }

        if (IsOnlyBrandWords(password!))
        {
            return Error(field, BrandMessage);
        }

        return await breached.IsBreachedAsync(password!, cancellationToken) == true ? Error(field, BreachedMessage) : null;
    }

    private static bool IsOnlyBrandWords(string password)
    {
        var letters = new string([.. password.Where(char.IsLetter)]);
        return letters.Length > 0
            && BrandWords.Aggregate(letters, (left, word) => left.Replace(word, string.Empty, StringComparison.OrdinalIgnoreCase)).Length == 0;
    }

    private static bool IsPersonal(string password, string? email, string? displayName)
    {
        var candidate = password.Trim();
        bool Same(string? value) => !string.IsNullOrWhiteSpace(value) && string.Equals(candidate, value.Trim(), StringComparison.OrdinalIgnoreCase);

        var local = email is null ? null : email.Split('@')[0];
        return Same(email) || Same(local) || Same(displayName) || Same(displayName?.Replace(" ", string.Empty, StringComparison.Ordinal));
    }

    private static ValidationError Error(string field, string message) =>
        new(new Dictionary<string, string[]> { [field] = [message] });
}
