using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Phronesis.Application.Abstractions;

namespace Phronesis.Api.Tests.Infrastructure;

/// <summary>Collects outgoing email instead of sending it (registered by test factories only).</summary>
public sealed partial class CapturedEmails : IEmailSender
{
    private readonly ConcurrentQueue<EmailMessage> _sent = new();

    public IReadOnlyList<EmailMessage> Sent => [.. _sent];

    public IReadOnlyList<EmailMessage> To(string address) =>
        _sent.Where(m => string.Equals(m.To.Address, address, StringComparison.OrdinalIgnoreCase)).ToList();

    public Task SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        _sent.Enqueue(message);
        return Task.CompletedTask;
    }

    /// <summary>The first button link in an email's HTML.</summary>
    public static Uri LinkIn(EmailMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return new Uri(System.Net.WebUtility.HtmlDecode(Href().Match(message.HtmlBody).Groups[1].Value));
    }

    [GeneratedRegex("<a href=\"([^\"]+)\"")]
    private static partial Regex Href();
}
