namespace Phronesis.Application.Abstractions;

public sealed record EmailAddress(string Address, string? DisplayName = null);

/// <summary>A rendered message ready to send. Always has both HTML and plain-text bodies.</summary>
public sealed record EmailMessage(EmailAddress To, string Subject, string HtmlBody, string TextBody);

/// <summary>
/// Delivers email through the configured provider (SMTP; Mailpit in development).
/// Call it from outbox event handlers, not from request handlers, so a failed send is retried
/// and never rolls back or slows the user's request.
/// </summary>
public interface IEmailSender
{
    Task SendAsync(EmailMessage message, CancellationToken cancellationToken);
}

/// <summary>
/// Renders a typed email template (a Razor component in Infrastructure/Email/Templates) into a branded message.
/// <typeparamref name="TTemplate"/> is the component type; <paramref name="parameters"/> are its parameters.
/// </summary>
public interface IEmailRenderer
{
    Task<EmailMessage> RenderAsync<TTemplate>(EmailAddress to, string subject, IReadOnlyDictionary<string, object?> parameters);
}
