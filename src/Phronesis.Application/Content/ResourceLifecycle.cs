using Phronesis.Application.Abstractions;
using Phronesis.Domain.Common;
using Phronesis.Domain.Content;

namespace Phronesis.Application.Content;

// ---------------------------------------------------------------- author

/// <summary>The author sends the working version for review. The version keeps a copy of what was sent.</summary>
[Audited("content.resource_submit")]
public sealed record SubmitResource(Guid Id, string? ChangeNote) : ICommand<ResourceDetail>;

internal sealed class SubmitResourceHandler(ResourceEditing editing, Assessments.AssessmentFreezer assessments, IClock clock)
    : ICommandHandler<SubmitResource, ResourceDetail>
{
    public async Task<Result<ResourceDetail>> Handle(SubmitResource command, CancellationToken ct)
    {
        var found = await editing.Access.EditableAsync(editing.Repository, command.Id, ct);
        if (found.IsFailure)
        {
            return found.Error;
        }

        var resource = found.Value;
        int? assessmentVersion = null;
        if (resource.AssessmentId is { } assessmentId && resource.IsEditable && resource.AuthorUserId == editing.Access.UserId)
        {
            // An online assessment is reviewed exactly as learners will take it: its questions and settings are frozen now.
            var frozen = await assessments.FreezeAsync(assessmentId, clock.UtcNow, ct);
            if (frozen.IsFailure)
            {
                return frozen.Error;
            }

            assessmentVersion = frozen.Value;
        }

        var submitted = resource.Submit(editing.Access.UserId, command.ChangeNote, clock.UtcNow, assessmentVersion);
        return submitted.IsFailure
            ? submitted.Error
            : await editing.SavedAsync("content.resource_submit", resource, null, new { resource.Working.Number, resource.Working.ChangeNote }, ct);
    }
}

/// <summary>Starts the next version of a published resource; the live version stays live until the new one is published.</summary>
[Audited("content.version_start")]
public sealed record StartResourceVersion(Guid Id) : ICommand<ResourceDetail>;

internal sealed class StartResourceVersionHandler(ResourceEditing editing, IClock clock) : ICommandHandler<StartResourceVersion, ResourceDetail>
{
    public async Task<Result<ResourceDetail>> Handle(StartResourceVersion command, CancellationToken ct)
    {
        var found = await editing.Access.EditableAsync(editing.Repository, command.Id, ct);
        if (found.IsFailure)
        {
            return found.Error;
        }

        var resource = found.Value;
        if (!editing.Access.Leads(resource))
        {
            return ResourceErrors.NotLead;
        }

        var started = resource.StartNewVersion(editing.Access.UserId, clock.UtcNow);
        return started.IsFailure
            ? started.Error
            : await editing.SavedAsync("content.version_start", resource, null, new { resource.Working.Number }, ct);
    }
}

/// <summary>A message in the review conversation, from the author, a co-author, content staff or a reviewer.</summary>
[Audited("content.comment")]
public sealed record CommentOnResource(Guid Id, string Body, Guid? ReplyTo) : ICommand<ResourceDetail>;

internal sealed class CommentOnResourceHandler(ResourceEditing editing, IClock clock) : ICommandHandler<CommentOnResource, ResourceDetail>
{
    public async Task<Result<ResourceDetail>> Handle(CommentOnResource command, CancellationToken ct)
    {
        var access = editing.Access;
        var resource = await editing.Repository.FindAsync(command.Id, ct);
        var reviewer = access.IsReviewer && resource?.Versions.Any(v => v.SubmittedAt is not null) == true;
        if (resource is null || !(access.IsStaff || reviewer || resource.IsWorkedOnBy(access.UserId)))
        {
            return ContentErrors.NotFound;
        }

        if (!access.IsStaff && !reviewer)
        {
            var allowed = await access.CanContributeAsync(ct);
            if (allowed.IsFailure)
            {
                return allowed.Error;
            }
        }

        var commented = resource.Comment(access.UserId, command.Body, command.ReplyTo, clock.UtcNow);
        return commented.IsFailure
            ? commented.Error
            : await editing.SavedAsync("content.comment", resource, null, new { Version = resource.Working.Number, command.ReplyTo }, ct);
    }
}

// ---------------------------------------------------------------- reviewer

/// <summary>Steps every review action shares: find a resource that has been sent for review, apply, save.</summary>
internal sealed class ReviewActions(ResourceEditing editing, IClock clock)
{
    public async Task<Result<ResourceDetail>> RunAsync(Guid id, string action, Func<Resource, Guid, DateTimeOffset, Result> act, CancellationToken ct)
    {
        var resource = await editing.Repository.FindAsync(id, ct);
        if (resource is null || !editing.Access.IsReviewer || resource.Versions.All(v => v.SubmittedAt is null))
        {
            return ContentErrors.NotFound;
        }

        var before = new { resource.Status };
        var done = act(resource, editing.Access.UserId, clock.UtcNow);
        return done.IsFailure
            ? done.Error
            : await editing.SavedAsync(action, resource, before, new { resource.Status, Version = resource.Working.Number }, ct);
    }
}

[Audited("content.review_start")]
public sealed record StartResourceReview(Guid Id) : ICommand<ResourceDetail>;

internal sealed class StartResourceReviewHandler(ReviewActions review) : ICommandHandler<StartResourceReview, ResourceDetail>
{
    public Task<Result<ResourceDetail>> Handle(StartResourceReview command, CancellationToken ct) =>
        review.RunAsync(command.Id, "content.review_start", (r, me, at) => r.StartReview(me, at), ct);
}

[Audited("content.review_checks")]
public sealed record SetResourceChecks(Guid Id, IReadOnlyList<ContentCheck> Checks) : ICommand<ResourceDetail>;

internal sealed class SetResourceChecksHandler(ReviewActions review) : ICommandHandler<SetResourceChecks, ResourceDetail>
{
    public Task<Result<ResourceDetail>> Handle(SetResourceChecks command, CancellationToken ct) =>
        review.RunAsync(command.Id, "content.review_checks", (r, me, _) => r.SetChecks(me, command.Checks ?? []), ct);
}

[Audited("content.review_request_changes")]
public sealed record RequestResourceChanges(Guid Id, string Message) : ICommand<ResourceDetail>;

internal sealed class RequestResourceChangesHandler(ReviewActions review) : ICommandHandler<RequestResourceChanges, ResourceDetail>
{
    public Task<Result<ResourceDetail>> Handle(RequestResourceChanges command, CancellationToken ct) =>
        review.RunAsync(command.Id, "content.review_request_changes", (r, me, at) => r.RequestChanges(me, command.Message, at), ct);
}

/// <summary>
/// Approves the version once every checklist item is confirmed. The reviewer may publish it in the same step, now
/// (<paramref name="Publish"/>) or at <paramref name="PublishAt"/> (D-031); otherwise content staff publish or schedule it.
/// </summary>
[Audited("content.review_approve")]
public sealed record ApproveResource(Guid Id, string? Note, bool Publish = false, DateTimeOffset? PublishAt = null) : ICommand<ResourceDetail>;

internal sealed class ApproveResourceHandler(ReviewActions review, IResourceRepository repository, FreeSamples samples, IAuditTrail audit)
    : ICommandHandler<ApproveResource, ResourceDetail>
{
    public async Task<Result<ResourceDetail>> Handle(ApproveResource command, CancellationToken ct)
    {
        if (command.Publish || command.PublishAt is not null)
        {
            // A free sample's version must still be the only free sample of the sub-strands it covers.
            var resource = await repository.FindAsync(command.Id, ct);
            if (resource is { Access: AccessLevel.Free })
            {
                var sample = await samples.CheckAsync(resource.Id, resource.Working.TopicIds, ct);
                if (sample.IsFailure)
                {
                    return sample.Error;
                }
            }
        }

        return await review.RunAsync(command.Id, "content.review_approve", (r, me, at) =>
        {
            var approved = r.Approve(me, command.Note, at);
            if (approved.IsFailure || (!command.Publish && command.PublishAt is null))
            {
                return approved;
            }

            var published = command.PublishAt is { } when ? r.Schedule(me, when, at) : r.Publish(me, at);
            if (published.IsSuccess)
            {
                audit.Record(command.PublishAt is null ? "content.resource_publish" : "content.resource_schedule", "Resource", r.Id.ToString(), null,
                    new { Version = r.Working.Number, r.Status, r.Working.ScheduledFor });
            }

            return published;
        }, ct);
    }
}

[Audited("content.review_reject")]
public sealed record RejectResource(Guid Id, string Reason) : ICommand<ResourceDetail>;

internal sealed class RejectResourceHandler(ReviewActions review) : ICommandHandler<RejectResource, ResourceDetail>
{
    public Task<Result<ResourceDetail>> Handle(RejectResource command, CancellationToken ct) =>
        review.RunAsync(command.Id, "content.review_reject", (r, me, at) => r.Reject(me, command.Reason, at), ct);
}

// ---------------------------------------------------------------- publishing (content staff)

/// <summary>Publishes an approved version now, or at <paramref name="PublishAt"/>. Rescheduling moves the time.</summary>
[Audited("content.resource_publish")]
public sealed record PublishResource(Guid Id, DateTimeOffset? PublishAt) : ICommand<ResourceDetail>;

internal sealed class PublishResourceHandler(ResourceEditing editing, FreeSamples samples, IClock clock) : ICommandHandler<PublishResource, ResourceDetail>
{
    public async Task<Result<ResourceDetail>> Handle(PublishResource command, CancellationToken ct)
    {
        var resource = await editing.Repository.FindAsync(command.Id, ct);
        if (resource is null || !editing.Access.IsStaff)
        {
            return ContentErrors.NotFound;
        }

        // A free sample's new version must still be the only free sample of the sub-strands it now covers.
        if (resource.Access == AccessLevel.Free)
        {
            var sample = await samples.CheckAsync(resource.Id, resource.Working.TopicIds, ct);
            if (sample.IsFailure)
            {
                return sample.Error;
            }
        }

        var now = clock.UtcNow;
        var me = editing.Access.UserId;
        var done = command.PublishAt is { } at ? resource.Schedule(me, at, now) : resource.Publish(me, now);
        return done.IsFailure
            ? done.Error
            : await editing.SavedAsync(command.PublishAt is null ? "content.resource_publish" : "content.resource_schedule", resource, null,
                new { Version = resource.Working.Number, resource.Status, resource.Working.ScheduledFor }, ct);
    }
}

/// <summary>Takes a scheduled version off the schedule; it goes back to approved.</summary>
[Audited("content.resource_unschedule")]
public sealed record UnscheduleResource(Guid Id) : ICommand<ResourceDetail>;

internal sealed class UnscheduleResourceHandler(ResourceEditing editing) : ICommandHandler<UnscheduleResource, ResourceDetail>
{
    public async Task<Result<ResourceDetail>> Handle(UnscheduleResource command, CancellationToken ct)
    {
        var resource = await editing.Repository.FindAsync(command.Id, ct);
        if (resource is null || !editing.Access.IsStaff)
        {
            return ContentErrors.NotFound;
        }

        var done = resource.Unschedule();
        return done.IsFailure ? done.Error : await editing.SavedAsync("content.resource_unschedule", resource, null, new { resource.Status }, ct);
    }
}

/// <summary>Run by the scheduler: publishes every scheduled version whose time has come. Answers how many went live.</summary>
public sealed record PublishDueResources : ICommand<int>;

internal sealed class PublishDueResourcesHandler(IResourceRepository repository, IAuditTrail audit, IClock clock) : ICommandHandler<PublishDueResources, int>
{
    public async Task<Result<int>> Handle(PublishDueResources command, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var published = 0;
        foreach (var resource in await repository.DueForPublishingAsync(now, ct))
        {
            if (resource.PublishIfDue(now))
            {
                published++;
                audit.Record("content.resource_publish", "Resource", resource.Id.ToString(), null, new { Version = resource.Working.Number, Scheduled = true });
            }
        }

        return published;
    }
}

// ---------------------------------------------------------------- reviewer queries

public sealed record GetResourceForReview(Guid Id) : IQuery<ResourceDetail>;

internal sealed class GetResourceForReviewHandler(IResourceReader reader, ContentAccess access) : IQueryHandler<GetResourceForReview, ResourceDetail>
{
    public async Task<Result<ResourceDetail>> Handle(GetResourceForReview query, CancellationToken cancellationToken) =>
        await reader.GetAsync(query.Id, cancellationToken) is { } detail && access.CanReview(detail) ? detail : ContentErrors.NotFound;
}

/// <summary>The review queue: waiting for a reviewer (oldest first) and in review; or only the caller's reviews.</summary>
public sealed record ListResourcesForReview(bool Mine, int Page = 1, int Size = PageRequest.DefaultSize) : IQuery<PagedResult<ReviewQueueItem>>;

internal sealed class ListResourcesForReviewHandler(IResourceReader reader, ContentAccess access) : IQueryHandler<ListResourcesForReview, PagedResult<ReviewQueueItem>>
{
    public async Task<Result<PagedResult<ReviewQueueItem>>> Handle(ListResourcesForReview q, CancellationToken cancellationToken) =>
        await reader.ReviewQueueAsync(q.Mine ? access.UserId : null, new PageRequest(q.Page, q.Size), cancellationToken);
}
