using Phronesis.Application.Abstractions;
using Phronesis.Domain.Common;
using Phronesis.Domain.Notifications;

namespace Phronesis.Application.Notifications;

public interface IAnnouncementRepository
{
    void Add(Announcement announcement);

    Task<Announcement?> FindAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Newest first by when it was last changed.</summary>
    Task<PagedResult<Announcement>> ListAsync(AnnouncementStatus? status, PageRequest page, CancellationToken cancellationToken);

    /// <summary>Scheduled announcements whose time has come, tracked so they can be published.</summary>
    Task<IReadOnlyList<Announcement>> DueAsync(DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>How many each announcement went to and how many of them have read it.</summary>
    Task<IReadOnlyDictionary<Guid, AnnouncementReach>> ReachAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

    /// <summary>Announcements the person received that are showing now, newest first.</summary>
    Task<PagedResult<(Announcement Announcement, DateTimeOffset? ReadAt)>> MineAsync(Guid userId, DateTimeOffset now, PageRequest page, CancellationToken cancellationToken);

    /// <summary>The person's receipt of a showing announcement, tracked so it can be marked read.</summary>
    Task<(Announcement Announcement, AnnouncementRecipient Recipient)?> FindMineAsync(Guid userId, Guid id, DateTimeOffset now, CancellationToken cancellationToken);
}

/// <summary>Works out who is in an announcement's audience.</summary>
public interface IAnnouncementAudience
{
    /// <summary>How many active accounts are in the audience now.</summary>
    Task<int> CountAsync(AnnouncementAudience audience, CancellationToken cancellationToken);

    /// <summary>The title of the class an announcement can be about; null if there is no such class.</summary>
    Task<string?> ClassTitleAsync(Guid classId, CancellationToken cancellationToken);

    /// <summary>
    /// Records everyone in the audience as a recipient (once, however often it is called) and returns all its recipients.
    /// </summary>
    Task<IReadOnlyList<(Guid UserId, EmailAddress Email)>> RecordRecipientsAsync(Announcement announcement, CancellationToken cancellationToken);
}

public interface IAnnouncementEmails
{
    Task SendAsync(EmailAddress to, Announcement announcement, CancellationToken cancellationToken);
}

public sealed record AnnouncementReach(int Recipients, int Read);

/// <param name="Recipients">How many it went to; 0 until it is published.</param>
/// <param name="Read">How many of them have opened it.</param>
public sealed record AnnouncementView(
    Guid Id, string Title, string Body, IReadOnlyList<AnnouncementGroup> Groups, IReadOnlyList<int> Grades, Guid? ClassId, string? ClassTitle,
    AnnouncementStatus Status, DateTimeOffset? PublishAt, DateTimeOffset? PublishedAt, DateTimeOffset? ShowUntil, DateTimeOffset? WithdrawnAt,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, int Recipients, int Read);

public sealed record MyAnnouncementView(Guid Id, string Title, string Body, DateTimeOffset PublishedAt, DateTimeOffset? ReadAt);

public sealed record AudienceSize(int Count);

public static class AnnouncementErrors
{
    public static readonly Error NotFound = Error.NotFound("announcements.not_found", "There is no such announcement.");

    public static readonly Error NoSuchClass = new ValidationError(new Dictionary<string, string[]>
    {
        ["classId"] = ["There is no such class."],
    });

    /// <summary>The page an announcement opens in the web app.</summary>
    public static string PathOf(Guid id) => $"/announcements/{id}";
}

internal static class AnnouncementViews
{
    public static async Task<AnnouncementView> OfAsync(Announcement a, IAnnouncementRepository repository, IAnnouncementAudience audience, CancellationToken cancellationToken)
    {
        var reach = (await repository.ReachAsync([a.Id], cancellationToken)).GetValueOrDefault(a.Id) ?? new AnnouncementReach(0, 0);
        var classTitle = a.ClassId is { } classId ? await audience.ClassTitleAsync(classId, cancellationToken) : null;
        return Of(a, reach, classTitle);
    }

    public static AnnouncementView Of(Announcement a, AnnouncementReach reach, string? classTitle) =>
        new(a.Id, a.Title, a.Body, a.Groups, a.Grades, a.ClassId, classTitle, a.Status, a.PublishAt, a.PublishedAt, a.ShowUntil, a.WithdrawnAt,
            a.CreatedAt, a.UpdatedAt, reach.Recipients, reach.Read);

    public static async Task<Result> CheckClassAsync(Guid? classId, IAnnouncementAudience audience, CancellationToken cancellationToken) =>
        classId is { } id && await audience.ClassTitleAsync(id, cancellationToken) is null ? Result.Failure(AnnouncementErrors.NoSuchClass) : Result.Success();
}

// ---------------------------------------------------------------- staff

public sealed record ListAnnouncements(AnnouncementStatus? Status, int Page, int Size) : IQuery<PagedResult<AnnouncementView>>;

internal sealed class ListAnnouncementsHandler(IAnnouncementRepository announcements, IAnnouncementAudience audience)
    : IQueryHandler<ListAnnouncements, PagedResult<AnnouncementView>>
{
    public async Task<Result<PagedResult<AnnouncementView>>> Handle(ListAnnouncements query, CancellationToken cancellationToken)
    {
        var page = await announcements.ListAsync(query.Status, new PageRequest(query.Page, query.Size), cancellationToken);
        var reach = await announcements.ReachAsync(page.Items.Select(a => a.Id).ToList(), cancellationToken);
        var titles = new Dictionary<Guid, string?>();
        foreach (var classId in page.Items.Select(a => a.ClassId).OfType<Guid>().Distinct())
        {
            titles[classId] = await audience.ClassTitleAsync(classId, cancellationToken);
        }

        return new PagedResult<AnnouncementView>(
            page.Items.Select(a => AnnouncementViews.Of(
                a, reach.GetValueOrDefault(a.Id) ?? new AnnouncementReach(0, 0), a.ClassId is { } c ? titles.GetValueOrDefault(c) : null)).ToList(),
            page.Page, page.Size, page.TotalItems);
    }
}

public sealed record GetAnnouncement(Guid Id) : IQuery<AnnouncementView>;

internal sealed class GetAnnouncementHandler(IAnnouncementRepository announcements, IAnnouncementAudience audience)
    : IQueryHandler<GetAnnouncement, AnnouncementView>
{
    public async Task<Result<AnnouncementView>> Handle(GetAnnouncement query, CancellationToken cancellationToken) =>
        await announcements.FindAsync(query.Id, cancellationToken) is { } a
            ? await AnnouncementViews.OfAsync(a, announcements, audience, cancellationToken)
            : AnnouncementErrors.NotFound;
}

/// <summary>How many people an audience reaches now, to check before publishing.</summary>
public sealed record CountAnnouncementAudience(IReadOnlyList<AnnouncementGroup>? Groups, IReadOnlyList<int>? Grades, Guid? ClassId) : IQuery<AudienceSize>;

internal sealed class CountAnnouncementAudienceHandler(IAnnouncementAudience audience, IClock clock) : IQueryHandler<CountAnnouncementAudience, AudienceSize>
{
    public async Task<Result<AudienceSize>> Handle(CountAnnouncementAudience query, CancellationToken cancellationToken)
    {
        var target = new AnnouncementAudience(query.Groups ?? [], query.Grades ?? [], query.ClassId);

        // The same rules as saving one, with a stand-in title and body.
        var check = Announcement.Create("-", "-", target, null, Guid.Empty, clock.UtcNow);
        if (check.IsFailure)
        {
            return check.Error!;
        }

        var classCheck = await AnnouncementViews.CheckClassAsync(query.ClassId, audience, cancellationToken);
        return classCheck.IsFailure ? classCheck.Error! : new AudienceSize(await audience.CountAsync(target, cancellationToken));
    }
}

[Audited("announcements.create")]
public sealed record CreateAnnouncement(
    string Title, string Body, IReadOnlyList<AnnouncementGroup>? Groups, IReadOnlyList<int>? Grades, Guid? ClassId, DateTimeOffset? ShowUntil)
    : ICommand<AnnouncementView>;

internal sealed class CreateAnnouncementHandler(
    IAnnouncementRepository announcements, IAnnouncementAudience audience, ICurrentUser user, IAuditTrail audit, IClock clock)
    : ICommandHandler<CreateAnnouncement, AnnouncementView>
{
    public async Task<Result<AnnouncementView>> Handle(CreateAnnouncement command, CancellationToken cancellationToken)
    {
        var created = Announcement.Create(
            command.Title, command.Body, new AnnouncementAudience(command.Groups ?? [], command.Grades ?? [], command.ClassId), command.ShowUntil,
            user.RequiredUserId, clock.UtcNow);
        if (created.IsFailure)
        {
            return created.Error!;
        }

        var classCheck = await AnnouncementViews.CheckClassAsync(command.ClassId, audience, cancellationToken);
        if (classCheck.IsFailure)
        {
            return classCheck.Error!;
        }

        var announcement = created.Value;
        announcements.Add(announcement);
        audit.Record("announcements.create", nameof(Announcement), announcement.Id.ToString(), after: new { announcement.Title, announcement.Audience });
        return AnnouncementViews.Of(announcement, new AnnouncementReach(0, 0), command.ClassId is { } c ? await audience.ClassTitleAsync(c, cancellationToken) : null);
    }
}

[Audited("announcements.update")]
public sealed record UpdateAnnouncement(
    Guid Id, string Title, string Body, IReadOnlyList<AnnouncementGroup>? Groups, IReadOnlyList<int>? Grades, Guid? ClassId, DateTimeOffset? ShowUntil)
    : ICommand<AnnouncementView>;

internal sealed class UpdateAnnouncementHandler(IAnnouncementRepository announcements, IAnnouncementAudience audience, IAuditTrail audit, IClock clock)
    : ICommandHandler<UpdateAnnouncement, AnnouncementView>
{
    public async Task<Result<AnnouncementView>> Handle(UpdateAnnouncement command, CancellationToken cancellationToken)
    {
        if (await announcements.FindAsync(command.Id, cancellationToken) is not { } announcement)
        {
            return AnnouncementErrors.NotFound;
        }

        var classCheck = await AnnouncementViews.CheckClassAsync(command.ClassId, audience, cancellationToken);
        if (classCheck.IsFailure)
        {
            return classCheck.Error!;
        }

        var before = new { announcement.Title, announcement.Audience, announcement.ShowUntil };
        var updated = announcement.Update(
            command.Title, command.Body, new AnnouncementAudience(command.Groups ?? [], command.Grades ?? [], command.ClassId), command.ShowUntil, clock.UtcNow);
        if (updated.IsFailure)
        {
            return updated.Error!;
        }

        audit.Record("announcements.update", nameof(Announcement), announcement.Id.ToString(), before, new { announcement.Title, announcement.Audience, announcement.ShowUntil });
        return await AnnouncementViews.OfAsync(announcement, announcements, audience, cancellationToken);
    }
}

/// <param name="PublishAt">When to publish it; null or a past time publishes it now.</param>
[Audited("announcements.publish")]
public sealed record PublishAnnouncement(Guid Id, DateTimeOffset? PublishAt) : ICommand<AnnouncementView>;

internal sealed class PublishAnnouncementHandler(IAnnouncementRepository announcements, IAnnouncementAudience audience, IAuditTrail audit, IClock clock)
    : ICommandHandler<PublishAnnouncement, AnnouncementView>
{
    public async Task<Result<AnnouncementView>> Handle(PublishAnnouncement command, CancellationToken cancellationToken)
    {
        if (await announcements.FindAsync(command.Id, cancellationToken) is not { } announcement)
        {
            return AnnouncementErrors.NotFound;
        }

        var published = announcement.Publish(command.PublishAt, clock.UtcNow);
        if (published.IsFailure)
        {
            return published.Error!;
        }

        audit.Record("announcements.publish", nameof(Announcement), announcement.Id.ToString(), after: new { announcement.Status, announcement.PublishAt });
        return await AnnouncementViews.OfAsync(announcement, announcements, audience, cancellationToken);
    }
}

/// <summary>A scheduled announcement goes back to draft; a published one is taken down for everyone.</summary>
[Audited("announcements.withdraw")]
public sealed record WithdrawAnnouncement(Guid Id) : ICommand<AnnouncementView>;

internal sealed class WithdrawAnnouncementHandler(IAnnouncementRepository announcements, IAnnouncementAudience audience, IAuditTrail audit, IClock clock)
    : ICommandHandler<WithdrawAnnouncement, AnnouncementView>
{
    public async Task<Result<AnnouncementView>> Handle(WithdrawAnnouncement command, CancellationToken cancellationToken)
    {
        if (await announcements.FindAsync(command.Id, cancellationToken) is not { } announcement)
        {
            return AnnouncementErrors.NotFound;
        }

        var before = announcement.Status;
        var withdrawn = announcement.Withdraw(clock.UtcNow);
        if (withdrawn.IsFailure)
        {
            return withdrawn.Error!;
        }

        audit.Record("announcements.withdraw", nameof(Announcement), announcement.Id.ToString(), new { Status = before }, new { announcement.Status });
        return await AnnouncementViews.OfAsync(announcement, announcements, audience, cancellationToken);
    }
}

/// <summary>Publishes scheduled announcements whose time has come; run every minute.</summary>
public sealed record PublishDueAnnouncements : ICommand<int>;

internal sealed class PublishDueAnnouncementsHandler(IAnnouncementRepository announcements, IClock clock) : ICommandHandler<PublishDueAnnouncements, int>
{
    public async Task<Result<int>> Handle(PublishDueAnnouncements command, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        return (await announcements.DueAsync(now, cancellationToken)).Count(a => a.PublishIfDue(now));
    }
}

// ---------------------------------------------------------------- everyone

public sealed record ListMyAnnouncements(int Page, int Size) : IQuery<PagedResult<MyAnnouncementView>>;

internal sealed class ListMyAnnouncementsHandler(IAnnouncementRepository announcements, ICurrentUser user, IClock clock)
    : IQueryHandler<ListMyAnnouncements, PagedResult<MyAnnouncementView>>
{
    public async Task<Result<PagedResult<MyAnnouncementView>>> Handle(ListMyAnnouncements query, CancellationToken cancellationToken)
    {
        var page = await announcements.MineAsync(user.RequiredUserId, clock.UtcNow, new PageRequest(query.Page, query.Size), cancellationToken);
        return new PagedResult<MyAnnouncementView>(
            page.Items.Select(i => new MyAnnouncementView(i.Announcement.Id, i.Announcement.Title, i.Announcement.Body, i.Announcement.PublishedAt!.Value, i.ReadAt)).ToList(),
            page.Page, page.Size, page.TotalItems);
    }
}

/// <summary>Opens an announcement the person received: marks it, and its inbox notice, read.</summary>
public sealed record ReadMyAnnouncement(Guid Id) : ICommand<MyAnnouncementView>;

internal sealed class ReadMyAnnouncementHandler(IAnnouncementRepository announcements, INotificationRepository notifications, ICurrentUser user, IClock clock)
    : ICommandHandler<ReadMyAnnouncement, MyAnnouncementView>
{
    public async Task<Result<MyAnnouncementView>> Handle(ReadMyAnnouncement command, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        if (await announcements.FindMineAsync(user.RequiredUserId, command.Id, now, cancellationToken) is not ({ } announcement, { } recipient))
        {
            return AnnouncementErrors.NotFound;
        }

        recipient.MarkRead(now);
        await notifications.MarkReadAtPathAsync(user.RequiredUserId, AnnouncementErrors.PathOf(announcement.Id), now, cancellationToken);
        return new MyAnnouncementView(announcement.Id, announcement.Title, announcement.Body, announcement.PublishedAt!.Value, recipient.ReadAt);
    }
}

// ---------------------------------------------------------------- after commit: deliver

/// <summary>
/// When an announcement is published, records its recipients and tells each of them. Retries are safe: recipients and
/// notices are recorded once.
/// </summary>
internal sealed class DeliverAnnouncement(IAnnouncementRepository announcements, IAnnouncementAudience audience, IAnnouncementEmails emails, INotifier notifier)
    : IDomainEventHandler<AnnouncementPublished>
{
    public async Task Handle(AnnouncementPublished domainEvent, CancellationToken cancellationToken)
    {
        if (await announcements.FindAsync(domainEvent.AnnouncementId, cancellationToken) is not { Status: AnnouncementStatus.Published } announcement)
        {
            return;
        }

        var preview = announcement.Body.Length <= 200 ? announcement.Body : announcement.Body[..199].TrimEnd() + "…";
        foreach (var (userId, email) in await audience.RecordRecipientsAsync(announcement, cancellationToken))
        {
            await notifier.TellAsync(
                domainEvent, "announcements.published", userId, NotificationTopic.Announcements, announcement.Title, preview, AnnouncementErrors.PathOf(announcement.Id),
                ct => emails.SendAsync(email, announcement, ct), cancellationToken);
        }
    }
}
