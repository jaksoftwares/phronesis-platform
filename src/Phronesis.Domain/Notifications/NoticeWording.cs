using Phronesis.Domain.Common;

namespace Phronesis.Domain.Notifications;

/// <summary>What a notice says, with placeholders such as <c>{class}</c>.</summary>
/// <param name="Title">The inbox title, and the email's subject and heading.</param>
/// <param name="Message">The inbox message.</param>
/// <param name="Email">The email's opening paragraph; null when it is the same as <paramref name="Message"/>.</param>
public sealed record NoticeWords(string Title, string Message, string? Email = null);

/// <summary>Staff changed what a notice says, or went back to its built-in wording.</summary>
public sealed record NoticeWordingChanged(string Code, Guid ChangedBy, DateTimeOffset At) : DomainEvent(At);

/// <summary>
/// Staff's own wording for one notice, used instead of the built-in wording. Put back to the built-in wording, the row
/// stays without words, so who did that and when is kept.
/// </summary>
public sealed class NoticeWording : AggregateRoot
{
    public const int MaxCodeLength = 100;
    public const int MaxTitleLength = 150;
    public const int MaxMessageLength = 600;

    private NoticeWording()
    {
    }

    /// <summary>The template in the catalogue, e.g. <c>classes.booking_confirmed</c>.</summary>
    public string Code { get; private set; } = string.Empty;

    public string? Title { get; private set; }

    public string? Message { get; private set; }

    public string? Email { get; private set; }

    public Guid? ChangedBy { get; private set; }

    public DateTimeOffset? ChangedAt { get; private set; }

    /// <summary>Staff's words, or null while the built-in wording applies.</summary>
    public NoticeWords? Words => Title is null || Message is null ? null : new NoticeWords(Title, Message, Email);

    public static NoticeWording Create(string code)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        return new NoticeWording { Code = code };
    }

    /// <param name="words">Null goes back to the built-in wording.</param>
    public bool Set(NoticeWords? words, Guid by, DateTimeOffset at)
    {
        if (Words == words)
        {
            return false;
        }

        (Title, Message, Email) = (words?.Title, words?.Message, words?.Email);
        (ChangedBy, ChangedAt) = (by, at);
        Raise(new NoticeWordingChanged(Code, by, at));
        return true;
    }
}
