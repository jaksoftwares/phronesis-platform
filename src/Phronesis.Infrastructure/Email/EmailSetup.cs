using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Text.RegularExpressions;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MimeKit;
using Phronesis.Application.Abstractions;

namespace Phronesis.Infrastructure.Email;

public sealed class EmailOptions
{
    public const string Section = "Email";

    [Required]
    public string FromAddress { get; init; } = string.Empty;

    public string FromName { get; init; } = "Phronesis Homeschool";

    [Required]
    public string SmtpHost { get; init; } = string.Empty;

    [Range(1, 65535)]
    public int SmtpPort { get; init; } = 587;

    /// <summary><c>StartTls</c> (default), <c>SslOnConnect</c> or <c>None</c> (Mailpit only).</summary>
    public SecureSocketOptions Security { get; init; } = SecureSocketOptions.StartTls;

    public string? Username { get; init; }

    public string? Password { get; init; }
}

internal static class EmailSetup
{
    public static IServiceCollection AddEmail(this IServiceCollection services)
    {
        services.AddOptions<EmailOptions>()
            .BindConfiguration(EmailOptions.Section)
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddScoped<HtmlRenderer>();
        services.AddScoped<IEmailRenderer, RazorEmailRenderer>();
        services.AddSingleton<IEmailSender, SmtpEmailSender>();
        return services;
    }
}

/// <summary>
/// Renders an email template (a Razor component that wraps itself in <c>EmailLayout</c>) to HTML,
/// and derives the plain-text alternative from the same markup.
/// </summary>
internal sealed partial class RazorEmailRenderer(HtmlRenderer renderer) : IEmailRenderer
{
    public async Task<EmailMessage> RenderAsync<TTemplate>(EmailAddress to, string subject, IReadOnlyDictionary<string, object?> parameters)
    {
        if (!typeof(IComponent).IsAssignableFrom(typeof(TTemplate)))
        {
            throw new ArgumentException($"{typeof(TTemplate).Name} is not a Razor component.", nameof(TTemplate));
        }

        var html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = await renderer.RenderComponentAsync(typeof(TTemplate), ParameterView.FromDictionary(parameters.ToDictionary()));
            return output.ToHtmlString();
        });

        return new EmailMessage(to, subject, "<!DOCTYPE html>" + html, ToText(html));
    }

    /// <summary>Readable plain text: block elements become line breaks, links keep their URL.</summary>
    internal static string ToText(string html)
    {
        var text = StyleOrHead().Replace(html, string.Empty);
        text = Link().Replace(text, m => $"{m.Groups["text"].Value} ({m.Groups["href"].Value})");
        text = LineBreak().Replace(text, "\n");
        text = BlockEnd().Replace(text, "\n\n");
        text = Tag().Replace(text, string.Empty);
        text = WebUtility.HtmlDecode(text);
        text = SpacesAndTabs().Replace(text, " ");
        text = string.Join('\n', text.Split('\n').Select(l => l.Trim()));
        return ManyNewlines().Replace(text, "\n\n").Trim() + "\n";
    }

    [GeneratedRegex(@"<(style|head)[^>]*>.*?</\1>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex StyleOrHead();

    [GeneratedRegex("""<a\s[^>]*href="(?<href>[^"]+)"[^>]*>(?<text>.*?)</a>""", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex Link();

    [GeneratedRegex(@"<br\s*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex LineBreak();

    [GeneratedRegex(@"</(p|h[1-6]|tr|li|div|table)>", RegexOptions.IgnoreCase)]
    private static partial Regex BlockEnd();

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex Tag();

    [GeneratedRegex(@"[ \t\r]+")]
    private static partial Regex SpacesAndTabs();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex ManyNewlines();
}

internal sealed partial class SmtpEmailSender(IOptions<EmailOptions> options, ILogger<SmtpEmailSender> logger) : IEmailSender
{
    public async Task SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (Domain.Identity.User.IsErasedAddress(message.To.Address))
        {
            // The account was deleted after this was queued.
            return;
        }

        var o = options.Value;

        using var mime = new MimeMessage();
        mime.From.Add(new MailboxAddress(o.FromName, o.FromAddress));
        mime.To.Add(new MailboxAddress(message.To.DisplayName ?? string.Empty, message.To.Address));
        mime.Subject = message.Subject;
        mime.Body = new BodyBuilder { HtmlBody = message.HtmlBody, TextBody = message.TextBody }.ToMessageBody();

        using var client = new SmtpClient();
        await client.ConnectAsync(o.SmtpHost, o.SmtpPort, o.Security, cancellationToken);
        if (!string.IsNullOrEmpty(o.Username))
        {
            await client.AuthenticateAsync(o.Username, o.Password ?? string.Empty, cancellationToken);
        }

        await client.SendAsync(mime, cancellationToken);
        await client.DisconnectAsync(quit: true, cancellationToken);

        // The recipient is personal data: log the message ID only.
        LogSent(logger, mime.MessageId ?? "unknown");
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Email {MessageId} sent")]
    private static partial void LogSent(ILogger logger, string messageId);
}
