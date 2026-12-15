using Phronesis.Domain.Common;

namespace Phronesis.Domain.Notifications;

/// <summary>What a notification is about. People choose how each topic reaches them by email (P9.1).</summary>
public enum NotificationTopic
{
    /// <summary>Sign-in, security and account changes. Always emailed at once.</summary>
    Account = 1,

    /// <summary>Guardian–learner links.</summary>
    Family = 2,

    /// <summary>Live classes: requests, confirmations, changes, links and reminders.</summary>
    Classes = 3,

    /// <summary>Payments, receipts, refunds and subscriptions. Always emailed at once.</summary>
    Payments = 4,

    /// <summary>Exam papers and marking schemes.</summary>
    Store = 5,

    /// <summary>A teacher's application, standing, earnings and payouts.</summary>
    Teaching = 6,

    /// <summary>Reviews of resources and questions a teacher contributed, and staff review queues.</summary>
    Content = 7,

    /// <summary>Help desk tickets.</summary>
    Support = 8,

    /// <summary>Announcements from Phronesis.</summary>
    Announcements = 9,

    /// <summary>Concerns and incidents for safeguarding staff. Always emailed at once.</summary>
    Safeguarding = 10,
}

/// <summary>How a topic reaches someone by email. Every notification is in the in-app inbox whatever the mode.</summary>
public enum EmailMode
{
    /// <summary>One email per notification, as it happens.</summary>
    Immediately = 1,

    /// <summary>One email a day listing what came in.</summary>
    DailyDigest = 2,

    /// <summary>In the inbox only.</summary>
    Off = 3,
}

/// <summary>Where a notification's email stands.</summary>
public enum EmailDelivery
{
    /// <summary>Sent on its own.</summary>
    Sent = 1,

    /// <summary>Waiting for the next daily digest.</summary>
    Digest = 2,

    /// <summary>Sent in a daily digest.</summary>
    Digested = 3,

    /// <summary>Not emailed (the person turned the topic's email off).</summary>
    None = 4,

    /// <summary>Waiting to be sent on its own: kept while the send is retried.</summary>
    Pending = 5,
}

/// <summary>Rules for topics: which can't be turned down, because missing them costs money or safety.</summary>
public static class NotificationTopics
{
    public static readonly IReadOnlySet<NotificationTopic> AlwaysImmediate =
        new HashSet<NotificationTopic> { NotificationTopic.Account, NotificationTopic.Payments, NotificationTopic.Safeguarding };

    /// <summary>The mode that applies: the person's choice, unless the topic is always emailed at once.</summary>
    public static EmailMode Effective(NotificationTopic topic, EmailMode? chosen) =>
        AlwaysImmediate.Contains(topic) ? EmailMode.Immediately : chosen ?? EmailMode.Immediately;
}

/// <summary>
/// One thing someone was told, in their in-app inbox: a short title and message and the page it is about. Made once
/// per event and person (<see cref="Key"/>), so a retried event doesn't tell them twice.
/// </summary>
public sealed class Notification : Entity
{
    public const int MaxEventLength = 80;
    public const int MaxKeyLength = 200;
    public const int MaxTitleLength = 200;
    public const int MaxMessageLength = 1000;
    public const int MaxPathLength = 300;

    private Notification()
    {
    }

    public Guid UserId { get; private set; }

    public NotificationTopic Topic { get; private set; }

    /// <summary>What happened, e.g. <c>classes.booking_confirmed</c>; the notification matrix lists them.</summary>
    public string Event { get; private set; } = string.Empty;

    /// <summary>Unique per person: the event that caused it and what it is about.</summary>
    public string Key { get; private set; } = string.Empty;

    public string Title { get; private set; } = string.Empty;

    public string Message { get; private set; } = string.Empty;

    /// <summary>The page in the web app it opens, e.g. <c>/learn/classes/bookings/…</c>.</summary>
    public string? Path { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset? ReadAt { get; private set; }

    public EmailDelivery Email { get; private set; }

    public DateTimeOffset? EmailedAt { get; private set; }

    public bool IsRead => ReadAt is not null;

    public static Notification Create(
        Guid userId, NotificationTopic topic, string eventName, string key, string title, string message, string? path, EmailMode mode, DateTimeOffset at)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventName);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        if (path is not null && (!path.StartsWith('/') || path.StartsWith("//", StringComparison.Ordinal)))
        {
            throw new ArgumentException("A notification opens a page in the app, so its path starts with one '/'.", nameof(path));
        }

        return new Notification
        {
            UserId = userId,
            Topic = topic,
            Event = Clip(eventName, MaxEventLength),
            Key = Clip(key, MaxKeyLength),
            Title = Clip(title.Trim(), MaxTitleLength),
            Message = Clip(message.Trim(), MaxMessageLength),
            Path = path is null ? null : Clip(path, MaxPathLength),
            CreatedAt = at,
            Email = mode switch
            {
                EmailMode.Immediately => EmailDelivery.Pending,
                EmailMode.DailyDigest => EmailDelivery.Digest,
                _ => EmailDelivery.None,
            },
        };
    }

    public void MarkRead(DateTimeOffset at) => ReadAt ??= at;

    /// <summary>The email went on its own.</summary>
    public void MarkEmailed(DateTimeOffset at)
    {
        if (Email == EmailDelivery.Pending)
        {
            Email = EmailDelivery.Sent;
            EmailedAt = at;
        }
    }

    /// <summary>The email went in a digest.</summary>
    public void MarkDigested(DateTimeOffset at)
    {
        if (Email == EmailDelivery.Digest)
        {
            Email = EmailDelivery.Digested;
            EmailedAt = at;
        }
    }

    private static string Clip(string value, int max) => value.Length <= max ? value : value[..(max - 1)] + "…";
}

/// <summary>Someone's email choice for one topic. Topics without a row are emailed at once.</summary>
public sealed class NotificationPreference
{
    private NotificationPreference()
    {
    }

    public NotificationPreference(Guid userId, NotificationTopic topic, EmailMode mode)
    {
        UserId = userId;
        Topic = topic;
        Mode = mode;
    }

    public Guid UserId { get; private set; }

    public NotificationTopic Topic { get; private set; }

    public EmailMode Mode { get; private set; }

    public void Set(EmailMode mode) => Mode = mode;
}
