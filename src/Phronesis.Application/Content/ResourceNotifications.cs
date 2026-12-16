using Phronesis.Application.Abstractions;
using Phronesis.Application.Administration;
using Phronesis.Application.Authorization;
using Phronesis.Application.Identity;
using Phronesis.Application.Notifications;
using Phronesis.Domain.Common;
using Phronesis.Domain.Content;
using Phronesis.Domain.Notifications;

namespace Phronesis.Application.Content;

/// <summary>Emails about a resource to its author.</summary>
public interface IContentEmails
{
    /// <param name="note">The reviewer's words (changes needed, reason for rejecting, approval note), quoted in the email.</param>
    /// <param name="forStaff">The author works in the Staff Console rather than the Teacher Arena; decides where the button leads.</param>
    Task SendResourceUpdateAsync(EmailAddress to, string subject, string message, string? note, Guid resourceId, bool forStaff, CancellationToken cancellationToken);
}

/// <summary>
/// After commit (P5.6): tells a resource's author and co-authors when a reviewer decides on it and when it goes live. Learners
/// hear about new resources through announcements and notifications (Phase 9); the library reads live data, so
/// there is nothing else to bring up to date when a resource is published.
/// </summary>
internal sealed class TellAuthorAboutResource(
    IResourceRepository resources, IIdentityRepository identity, IAccessGrantsReader grants, IContentEmails emails, INotifier notifier, IPlatformConfiguration platform)
    : IDomainEventHandler<ResourceReviewDecided>, IDomainEventHandler<ResourcePublished>, IDomainEventHandler<ResourceCoAuthorAdded>,
      IDomainEventHandler<ResourceTakedownChanged>
{
    public async Task Handle(ResourceTakedownChanged domainEvent, CancellationToken cancellationToken)
    {
        if (await resources.FindAsync(domainEvent.ResourceId, cancellationToken) is not { } resource)
        {
            return;
        }

        var (name, template) = domainEvent.Stage switch
        {
            TakedownStage.TakenDown => ("content.taken_down", NoticeTemplates.TakenDown),
            TakedownStage.Restored => ("content.takedown_restored", NoticeTemplates.TakedownRestored),
            _ => ("content.takedown_withdrawn", NoticeTemplates.TakedownWithdrawn),
        };
        var text = (await platform.WordingsAsync(cancellationToken)).Of(template, ("resource", resource.Title), ("reference", resource.Reference));
        await SendAsync(domainEvent, name, resource, text, resource.TakedownDetails?.Reason, cancellationToken);
    }

    public async Task Handle(ResourceCoAuthorAdded domainEvent, CancellationToken cancellationToken)
    {
        var resource = await resources.FindAsync(domainEvent.ResourceId, cancellationToken);
        var inviter = await identity.FindUserAsync(domainEvent.AddedBy, cancellationToken);
        if (resource is null || !resource.IsCoAuthor(domainEvent.UserId))
        {
            return;
        }

        var text = (await platform.WordingsAsync(cancellationToken)).Of(
            NoticeTemplates.CoAuthorAdded, ("by", inviter?.DisplayName ?? "The lead author"), ("resource", resource.Title), ("reference", resource.Reference));
        await SendToAsync(
            domainEvent, "content.co_author_added", domainEvent.UserId, resource, text,
            null, cancellationToken);
    }

    public async Task Handle(ResourceReviewDecided domainEvent, CancellationToken cancellationToken)
    {
        var resource = await resources.FindAsync(domainEvent.ResourceId, cancellationToken);
        if (resource is null)
        {
            return;
        }

        var kind = domainEvent.Outcome switch
        {
            VersionStatus.ChangesRequested => CommentKind.ChangesRequested,
            VersionStatus.Rejected => CommentKind.Rejected,
            _ => CommentKind.Approved,
        };
        var note = resource.Comments.LastOrDefault(c => c.VersionNumber == domainEvent.Version && c.Kind == kind)?.Body;
        var words = await platform.WordingsAsync(cancellationToken);
        var text = domainEvent.Outcome switch
        {
            VersionStatus.ChangesRequested => words.Of(NoticeTemplates.ReviewChangesRequested, ("resource", resource.Title), ("reference", resource.Reference)),
            VersionStatus.Rejected when domainEvent.Version > 1 => words.Of(
                NoticeTemplates.ReviewRejectedUpdate, ("resource", resource.Title), ("reference", resource.Reference), ("version", Number(domainEvent.Version))),
            VersionStatus.Rejected => words.Of(NoticeTemplates.ReviewRejected, ("resource", resource.Title), ("reference", resource.Reference)),
            _ => words.Of(NoticeTemplates.ReviewApproved, ("resource", resource.Title), ("reference", resource.Reference)),
        };

        await SendAsync(domainEvent, "content.review_" + domainEvent.Outcome.ToString().ToLowerInvariant(), resource, text, note, cancellationToken);
    }

    public async Task Handle(ResourcePublished domainEvent, CancellationToken cancellationToken)
    {
        var resource = await resources.FindAsync(domainEvent.ResourceId, cancellationToken);

        if (resource is null)
        {
            return;
        }

        var words = await platform.WordingsAsync(cancellationToken);
        var text = domainEvent.Version > 1
            ? words.Of(NoticeTemplates.PublishedUpdate, ("resource", resource.Title), ("reference", resource.Reference), ("version", Number(domainEvent.Version)))
            : words.Of(NoticeTemplates.Published, ("resource", resource.Title), ("reference", resource.Reference));
        // Whoever published it doesn't need telling.
        await SendAsync(domainEvent, "content.published", resource, text, null, cancellationToken, skip: domainEvent.PublishedBy);
    }

    private static string Number(int version) => version.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Tells the lead author and every co-author.</summary>
    private async Task SendAsync(IDomainEvent cause, string eventName, Resource resource, NoticeText text, string? note, CancellationToken cancellationToken, Guid? skip = null)
    {
        foreach (var userId in resource.CoAuthors.Select(c => c.UserId).Prepend(resource.AuthorUserId).Where(u => u != skip))
        {
            await SendToAsync(cause, eventName, userId, resource, text, note, cancellationToken);
        }
    }

    private async Task SendToAsync(IDomainEvent cause, string eventName, Guid userId, Resource resource, NoticeText text, string? note, CancellationToken cancellationToken)
    {
        var author = await identity.FindUserAsync(userId, cancellationToken);
        if (author is null)
        {
            return;
        }

        var forStaff = (await grants.ForUserAsync(author.Id, includeStaffRoles: true, cancellationToken)).Permissions.Contains(Permissions.Content.Manage);
        await notifier.TellAsync(
            cause, eventName, author.Id, NotificationTopic.Content, text.Title, text.Message,
            forStaff ? $"/staff/content/{resource.Id}" : $"/teach/resources/{resource.Id}",
            ct => emails.SendResourceUpdateAsync(new EmailAddress(author.Email, author.DisplayName), text.Title, text.Email, note, resource.Id, forStaff, ct),
            cancellationToken);
    }
}
