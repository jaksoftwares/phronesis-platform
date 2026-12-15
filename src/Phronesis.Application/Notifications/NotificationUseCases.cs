using Phronesis.Application.Abstractions;
using Phronesis.Domain.Common;
using Phronesis.Domain.Notifications;

namespace Phronesis.Application.Notifications;

/// <summary>
/// Something to tell one person: what it's about, a short title and message for the inbox, and the page it opens.
/// <paramref name="Key"/> is unique per person and occurrence (usually the domain event's id and the event name), so a
/// retried event never tells them twice.
/// </summary>
public sealed record UserNotice(Guid UserId, NotificationTopic Topic, string Event, string Key, string Title, string Message, string? Path)
{
    /// <summary>A key from the domain event that caused the notice, so it is made once per person whatever the retries.</summary>
    public static string KeyFor(IDomainEvent domainEvent, string eventName) => $"{eventName}:{domainEvent.EventId:N}";
}

/// <summary>
/// The notification centre (P9.1): puts a notice in the person's inbox and emails it the way they chose for its topic
/// (at once, in a daily digest, or not at all). Account, payment and safeguarding topics are always emailed at once.
/// Call it from outbox handlers. It saves the notice before emailing, so a failed email is retried without a second notice.
/// </summary>
public interface INotifier
{
    /// <param name="email">Sends the notice's own email; called only when the person gets it at once.</param>
    Task NotifyAsync(UserNotice notice, Func<CancellationToken, Task> email, CancellationToken cancellationToken);
}

public static class NotifierExtensions
{
    /// <summary>
    /// Tells <paramref name="userId"/> about <paramref name="cause"/>: a notice in their inbox titled <paramref name="title"/>,
    /// and <paramref name="email"/> when they get this topic's emails at once. Made once per person and event.
    /// </summary>
    public static Task TellAsync(
        this INotifier notifier, IDomainEvent cause, string eventName, Guid userId, NotificationTopic topic, string title, string message, string? path,
        Func<CancellationToken, Task> email, CancellationToken cancellationToken) =>
        notifier.NotifyAsync(new UserNotice(userId, topic, eventName, UserNotice.KeyFor(cause, eventName), title, message, path), email, cancellationToken);
}

/// <summary>
/// A text-message channel. Off until an SMS provider is chosen (P9.1); nothing is sent while <see cref="IsEnabled"/> is false.
/// </summary>
public interface ISmsSender
{
    bool IsEnabled { get; }

    /// <param name="to">A Kenyan number in E.164 form, e.g. +254712345678.</param>
    Task SendAsync(string to, string text, CancellationToken cancellationToken);
}

public interface INotificationRepository
{
    Task<PagedResult<Notification>> MineAsync(Guid userId, bool unreadOnly, PageRequest page, CancellationToken cancellationToken);

    Task<int> UnreadCountAsync(Guid userId, CancellationToken cancellationToken);

    Task<Notification?> FindMineAsync(Guid userId, Guid id, CancellationToken cancellationToken);

    /// <summary>Marks every unread notification read in one statement.</summary>
    Task MarkAllReadAsync(Guid userId, DateTimeOffset at, CancellationToken cancellationToken);

    /// <summary>Marks the person's unread notifications that open <paramref name="path"/> read, in one statement.</summary>
    Task MarkReadAtPathAsync(Guid userId, string path, DateTimeOffset at, CancellationToken cancellationToken);

    Task<IReadOnlyList<NotificationPreference>> PreferencesAsync(Guid userId, CancellationToken cancellationToken);

    void Add(NotificationPreference preference);
}

// ---------------------------------------------------------------- views

public sealed record NotificationView(
    Guid Id, NotificationTopic Topic, string Event, string Title, string Message, string? Path, DateTimeOffset CreatedAt, DateTimeOffset? ReadAt)
{
    public static NotificationView Of(Notification n) => new(n.Id, n.Topic, n.Event, n.Title, n.Message, n.Path, n.CreatedAt, n.ReadAt);
}

public sealed record UnreadCount(int Count);

/// <param name="Locked">Always emailed at once; the person can't change it.</param>
public sealed record TopicPreferenceView(NotificationTopic Topic, EmailMode Email, bool Locked);

/// <param name="Sms">Whether text messages can be sent at all; false until an SMS provider is chosen.</param>
public sealed record NotificationPreferencesView(IReadOnlyList<TopicPreferenceView> Topics, bool Sms);

public sealed record TopicPreferenceChoice(NotificationTopic Topic, EmailMode Email);

// ---------------------------------------------------------------- inbox

/// <summary>The person's notifications, newest first; optionally only the unread ones.</summary>
public sealed record ListMyNotifications(bool UnreadOnly, int Page, int Size) : IQuery<PagedResult<NotificationView>>;

internal sealed class ListMyNotificationsHandler(INotificationRepository notifications, ICurrentUser user)
    : IQueryHandler<ListMyNotifications, PagedResult<NotificationView>>
{
    public async Task<Result<PagedResult<NotificationView>>> Handle(ListMyNotifications query, CancellationToken cancellationToken)
    {
        var page = await notifications.MineAsync(user.RequiredUserId, query.UnreadOnly, new PageRequest(query.Page, query.Size), cancellationToken);
        return new PagedResult<NotificationView>(page.Items.Select(NotificationView.Of).ToList(), page.Page, page.Size, page.TotalItems);
    }
}

public sealed record CountMyUnreadNotifications : IQuery<UnreadCount>;

internal sealed class CountMyUnreadNotificationsHandler(INotificationRepository notifications, ICurrentUser user)
    : IQueryHandler<CountMyUnreadNotifications, UnreadCount>
{
    public async Task<Result<UnreadCount>> Handle(CountMyUnreadNotifications query, CancellationToken cancellationToken) =>
        new UnreadCount(await notifications.UnreadCountAsync(user.RequiredUserId, cancellationToken));
}

public sealed record MarkNotificationRead(Guid Id) : ICommand<NotificationView>;

internal sealed class MarkNotificationReadHandler(INotificationRepository notifications, ICurrentUser user, IClock clock)
    : ICommandHandler<MarkNotificationRead, NotificationView>
{
    public async Task<Result<NotificationView>> Handle(MarkNotificationRead command, CancellationToken cancellationToken)
    {
        if (await notifications.FindMineAsync(user.RequiredUserId, command.Id, cancellationToken) is not { } notification)
        {
            return Error.NotFound("notifications.not_found", "There is no such notification.");
        }

        notification.MarkRead(clock.UtcNow);
        return NotificationView.Of(notification);
    }
}

public sealed record MarkAllNotificationsRead : ICommand<UnreadCount>;

internal sealed class MarkAllNotificationsReadHandler(INotificationRepository notifications, ICurrentUser user, IClock clock)
    : ICommandHandler<MarkAllNotificationsRead, UnreadCount>
{
    public async Task<Result<UnreadCount>> Handle(MarkAllNotificationsRead command, CancellationToken cancellationToken)
    {
        await notifications.MarkAllReadAsync(user.RequiredUserId, clock.UtcNow, cancellationToken);
        return new UnreadCount(0);
    }
}

// ---------------------------------------------------------------- preferences

public sealed record GetMyNotificationPreferences : IQuery<NotificationPreferencesView>;

internal sealed class GetMyNotificationPreferencesHandler(INotificationRepository notifications, ISmsSender sms, ICurrentUser user)
    : IQueryHandler<GetMyNotificationPreferences, NotificationPreferencesView>
{
    public async Task<Result<NotificationPreferencesView>> Handle(GetMyNotificationPreferences query, CancellationToken cancellationToken) =>
        NotificationPreferenceViews.Of(await notifications.PreferencesAsync(user.RequiredUserId, cancellationToken), sms.IsEnabled);
}

/// <summary>Sets how topics reach the person by email. Topics left out keep their setting.</summary>
[Audited("notifications.preferences")]
public sealed record SetMyNotificationPreferences(IReadOnlyList<TopicPreferenceChoice> Topics) : ICommand<NotificationPreferencesView>;

internal sealed class SetMyNotificationPreferencesHandler(INotificationRepository notifications, ISmsSender sms, ICurrentUser user)
    : ICommandHandler<SetMyNotificationPreferences, NotificationPreferencesView>
{
    public async Task<Result<NotificationPreferencesView>> Handle(SetMyNotificationPreferences command, CancellationToken cancellationToken)
    {
        var choices = command.Topics ?? [];
        var problems = choices
            .Where(c => !Enum.IsDefined(c.Topic) || !Enum.IsDefined(c.Email)
                || (NotificationTopics.AlwaysImmediate.Contains(c.Topic) && c.Email != EmailMode.Immediately))
            .Select(c => Enum.IsDefined(c.Topic) && Enum.IsDefined(c.Email)
                ? $"{c.Topic} notices are always emailed at once."
                : "Choose a listed topic and email setting.")
            .Distinct()
            .ToArray();
        if (problems.Length > 0 || choices.Select(c => c.Topic).Distinct().Count() != choices.Count)
        {
            return new ValidationError(new Dictionary<string, string[]>
            {
                ["topics"] = problems.Length > 0 ? problems : ["Give each topic once."],
            });
        }

        var me = user.RequiredUserId;
        var current = (await notifications.PreferencesAsync(me, cancellationToken)).ToDictionary(p => p.Topic);
        foreach (var choice in choices.Where(c => !NotificationTopics.AlwaysImmediate.Contains(c.Topic)))
        {
            if (current.TryGetValue(choice.Topic, out var existing))
            {
                existing.Set(choice.Email);
            }
            else
            {
                var added = new NotificationPreference(me, choice.Topic, choice.Email);
                notifications.Add(added);
                current[choice.Topic] = added;
            }
        }

        return NotificationPreferenceViews.Of(current.Values.ToList(), sms.IsEnabled);
    }
}

internal static class NotificationPreferenceViews
{
    public static NotificationPreferencesView Of(IReadOnlyList<NotificationPreference> saved, bool sms)
    {
        var chosen = saved.ToDictionary(p => p.Topic, p => p.Mode);
        return new NotificationPreferencesView(
            Enum.GetValues<NotificationTopic>()
                .Select(t => new TopicPreferenceView(
                    t,
                    NotificationTopics.Effective(t, chosen.TryGetValue(t, out var mode) ? mode : null),
                    NotificationTopics.AlwaysImmediate.Contains(t)))
                .ToList(),
            sms);
    }
}
