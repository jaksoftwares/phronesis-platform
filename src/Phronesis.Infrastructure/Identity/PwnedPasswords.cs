using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Phronesis.Application.Identity;

namespace Phronesis.Infrastructure.Identity;

/// <summary>Breached-password check settings (<c>BreachedPasswords</c>).</summary>
public sealed class BreachedPasswordOptions
{
    public const string Section = "BreachedPasswords";

    /// <summary>On by default. Turning it off is a deliberate, logged decision (e.g. a server without internet).</summary>
    public bool Enabled { get; init; } = true;

    [Required]
    public string BaseUrl { get; init; } = "https://api.pwnedpasswords.com";

    /// <summary>The check must never make sign-up or reset feel slow.</summary>
    [Range(1, 30)]
    public int TimeoutSeconds { get; init; } = 3;
}

/// <summary>
/// Have I Been Pwned "Pwned Passwords" range API (k-anonymity). Only the first five hex characters of the
/// password's SHA-1 hash are sent; the comparison happens here. Padding is requested so response sizes
/// reveal nothing either. Nothing about the person (no email, no name, no IP) is ever sent.
/// If the service is unreachable the answer is "unknown" and the password is allowed (fail open, logged).
/// </summary>
internal sealed partial class PwnedPasswordsClient(
    HttpClient http,
    IOptions<BreachedPasswordOptions> options,
    ILogger<PwnedPasswordsClient> logger) : IBreachedPasswords
{
    public const string HttpClientName = "pwned-passwords";

    public async Task<bool?> IsBreachedAsync(string password, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(password);
        if (!options.Value.Enabled)
        {
            return null;
        }

#pragma warning disable CA5350 // SHA-1 is the format the range API uses; it is not used for security here.
        var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(password)));
#pragma warning restore CA5350
        var prefix = hash[..5];
        var suffix = hash[5..];

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(options.Value.TimeoutSeconds));
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"{options.Value.BaseUrl.TrimEnd('/')}/range/{prefix}"));
            request.Headers.Add("Add-Padding", "true");
            using var response = await http.SendAsync(request, timeout.Token);
            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadAsStringAsync(timeout.Token);
            return Contains(body, suffix);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            LogUnavailable(logger, ex.GetType().Name);
            return null;
        }
    }

    /// <summary>Lines are <c>SUFFIX:COUNT</c>; padding lines have a count of 0 and never match.</summary>
    internal static bool Contains(string body, string suffix)
    {
        foreach (var line in body.Split('\n'))
        {
            var parts = line.Trim().Split(':');
            if (parts.Length == 2
                && string.Equals(parts[0], suffix, StringComparison.OrdinalIgnoreCase)
                && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var count)
                && count > 0)
            {
                return true;
            }
        }

        return false;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Breached-password check unavailable ({Reason}); the password was accepted without it")]
    private static partial void LogUnavailable(ILogger logger, string reason);
}
