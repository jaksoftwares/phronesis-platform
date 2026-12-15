using Phronesis.Application.Abstractions;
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
internal sealed class TellAuthorAboutResource(IResourceRepository resources, IIdentityRepository identity, IAccessGrantsReader grants, IContentEmails emails, INotifier notifier)
    : IDomainEventHandler<ResourceReviewDecided>, IDomainEventHandler<ResourcePublished>, IDomainEventHandler<ResourceCoAuthorAdded>
{
    public async Task Handle(ResourceCoAuthorAdded domainEvent, CancellationToken cancellationToken)
    {
        var resource = await resources.FindAsync(domainEvent.ResourceId, cancellationToken);
        var inviter = await identity.FindUserAsync(domainEvent.AddedBy, cancellationToken);
        if (resource is null || !resource.IsCoAuthor(domainEvent.UserId))
        {
            return;
        }

        var who = inviter?.DisplayName ?? "The lead author";
        await SendToAsync(
            domainEvent, "content.co_author_added", domainEvent.UserId, resource, $"You're a co-author of {resource.Title}",
            $"{who} added you as a co-author of “{resource.Title}” ({resource.Reference}). You can edit its draft and join the review conversation; the lead author sends it for review.",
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
        var name = $"“{resource.Title}” ({resource.Reference})";
        var (subject, message) = domainEvent.Outcome switch
        {
            VersionStatus.ChangesRequested => (
                $"Changes requested: {resource.Title}",
                $"Our reviewer has asked for some changes to {name} before it can be published. Make them, then send it for review again."),
            VersionStatus.Rejected => (
                $"Not approved: {resource.Title}",
                domainEvent.Version > 1
                    ? $"Version {domainEvent.Version} of {name} was not approved. The version already published stays live."
                    : $"After review, {name} was not approved for publishing."),
            _ => (
                $"Approved: {resource.Title}",
                $"{name} has passed review. It will be published, or is being published now."),
        };

        await SendAsync(domainEvent, "content.review_" + domainEvent.Outcome.ToString().ToLowerInvariant(), resource, subject, message, note, cancellationToken);
    }

    public async Task Handle(ResourcePublished domainEvent, CancellationToken cancellationToken)
    {
        var resource = await resources.FindAsync(domainEvent.ResourceId, cancellationToken);

        if (resource is null)
        {
            return;
        }

        var message = domainEvent.Version > 1
            ? $"Version {domainEvent.Version} of “{resource.Title}” ({resource.Reference}) is now live in the Phronesis library, replacing the earlier version."
            : $"“{resource.Title}” ({resource.Reference}) is now live in the Phronesis library. Thank you for your work.";
        // Whoever published it doesn't need telling.
        await SendAsync(domainEvent, "content.published", resource, $"Published: {resource.Title}", message, null, cancellationToken, skip: domainEvent.PublishedBy);
    }

    /// <summary>Tells the lead author and every co-author.</summary>
    private async Task SendAsync(IDomainEvent cause, string eventName, Resource resource, string subject, string message, string? note, CancellationToken cancellationToken, Guid? skip = null)
    {
        foreach (var userId in resource.CoAuthors.Select(c => c.UserId).Prepend(resource.AuthorUserId).Where(u => u != skip))
        {
            await SendToAsync(cause, eventName, userId, resource, subject, message, note, cancellationToken);
        }
    }

    private async Task SendToAsync(IDomainEvent cause, string eventName, Guid userId, Resource resource, string subject, string message, string? note, CancellationToken cancellationToken)
    {
        var author = await identity.FindUserAsync(userId, cancellationToken);
        if (author is null)
        {
            return;
        }

        var forStaff = (await grants.ForUserAsync(author.Id, includeStaffRoles: true, cancellationToken)).Permissions.Contains(Permissions.Content.Manage);
        await notifier.TellAsync(
            cause, eventName, author.Id, NotificationTopic.Content, subject, message,
            forStaff ? $"/staff/content/{resource.Id}" : $"/teach/resources/{resource.Id}",
            ct => emails.SendResourceUpdateAsync(new EmailAddress(author.Email, author.DisplayName), subject, message, note, resource.Id, forStaff, ct),
            cancellationToken);
    }
}
