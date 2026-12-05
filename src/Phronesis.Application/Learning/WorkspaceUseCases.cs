using Phronesis.Application.Abstractions;
using Phronesis.Application.Assessments;
using Phronesis.Application.Content;
using Phronesis.Application.People;
using Phronesis.Domain.Assessments;
using Phronesis.Domain.Common;
using Phronesis.Domain.Content;
using Phronesis.Domain.Learning;

namespace Phronesis.Application.Learning;

// ---------------------------------------------------------------- ports

public interface ILearningRepository
{
    Task<ResourceProgress?> FindProgressAsync(Guid learnerUserId, Guid resourceId, CancellationToken cancellationToken);

    void Add(ResourceProgress progress);

    Task<Bookmark?> FindBookmarkAsync(Guid learnerUserId, Guid resourceId, CancellationToken cancellationToken);

    void Add(Bookmark bookmark);

    void Remove(Bookmark bookmark);
}

public interface IWorkspaceReader
{
    Task<WorkspaceDashboard> DashboardAsync(Guid learnerUserId, int? grade, IReadOnlyList<string> subjectCodes, CancellationToken cancellationToken);

    Task<PagedResult<WorkspaceResource>> HistoryAsync(Guid learnerUserId, PageRequest page, CancellationToken cancellationToken);

    Task<PagedResult<WorkspaceResource>> BookmarksAsync(Guid learnerUserId, PageRequest page, CancellationToken cancellationToken);

    /// <summary>Progress in each sub-strand of a subject in a grade: resources finished of those available, and the best assessment score.</summary>
    Task<SubjectProgress?> SubjectProgressAsync(Guid learnerUserId, int grade, string subjectCode, CancellationToken cancellationToken);
}

// ---------------------------------------------------------------- read models

/// <summary>A resource in the learner's workspace, with what they have done with it.</summary>
public sealed record WorkspaceResource(
    Guid ResourceId, string Reference, ResourceType Type, string Title, DateTimeOffset? LastOpenedAt, int SecondsSpent, DateTimeOffset? CompletedAt, bool Bookmarked);

public sealed record RecentAttempt(Guid AttemptId, Guid ResourceId, string Title, AttemptStatus Status, decimal? Score, int TotalMarks, DateTimeOffset StartedAt);

/// <summary>A subject the learner takes, with how much of it they have finished.</summary>
public sealed record SubjectSummary(string Code, string Name, int ResourcesAvailable, int ResourcesCompleted);

/// <summary>The learner's home in the workspace (P6.1). Classes and assigned work join it when they exist.</summary>
public sealed record WorkspaceDashboard(
    IReadOnlyList<WorkspaceResource> ContinueLearning,
    IReadOnlyList<WorkspaceResource> RecentlyViewed,
    IReadOnlyList<RecentAttempt> RecentAttempts,
    IReadOnlyList<SubjectSummary> Subjects,
    int Bookmarks);

/// <param name="BestScorePercent">Best completed assessment score in the sub-strand, as a percentage; null if none taken.</param>
public sealed record TopicProgress(Guid SubStrandId, string Number, string Name, int ResourcesAvailable, int ResourcesCompleted, decimal? BestScorePercent);

public sealed record SubjectProgress(int Grade, string SubjectCode, string SubjectName, IReadOnlyList<TopicProgress> Topics);

public static class LearningErrors
{
    public static readonly Error NotAvailable = Error.NotFound("learning.not_available", "There is no such resource to learn from.");

    public static readonly Error NoProfile = Error.Conflict("learning.no_profile", "Finish your learner profile (grade and subjects) first.");
}

// ---------------------------------------------------------------- recording activity (P6.2)

/// <summary>What the learning screens report about a resource.</summary>
public enum ActivityKind
{
    Opened,

    /// <summary>Time spent with the resource open, in short chunks.</summary>
    TimeSpent,

    Completed,
}

/// <summary>
/// Records a learner's activity on a resource they can see in the library. Only the totals are kept: opens, time
/// and completion (privacy-aware, P6.2).
/// </summary>
public sealed record RecordActivity(Guid ResourceId, ActivityKind Kind, int? Seconds) : ICommand<WorkspaceResource>;

internal sealed class RecordActivityHandler(
    ILearningRepository learning, IResourceReader resources, ResourceAccessPolicy policy, ICurrentUser user, IUnitOfWork unitOfWork, IClock clock)
    : ICommandHandler<RecordActivity, WorkspaceResource>
{
    public async Task<Result<WorkspaceResource>> Handle(RecordActivity command, CancellationToken ct)
    {
        var published = await resources.GetPublishedAsync(command.ResourceId, ct);
        if (published is null || await policy.DecideAsync(published.Access, published.Author.Id, published.Classification.Grades, null, null, ct) is null)
        {
            return LearningErrors.NotAvailable;
        }

        var now = clock.UtcNow;
        var learner = user.RequiredUserId;
        var progress = await learning.FindProgressAsync(learner, published.Id, ct);
        if (progress is null)
        {
            progress = ResourceProgress.Begin(learner, published.Id, now);
            learning.Add(progress);
        }

        switch (command.Kind)
        {
            case ActivityKind.Opened:
                progress.Open(now);
                break;
            case ActivityKind.TimeSpent:
                var spent = progress.Spend(command.Seconds ?? 0, now);
                if (spent.IsFailure)
                {
                    return spent.Error;
                }

                break;
            case ActivityKind.Completed:
                progress.Complete(now);
                break;
            default:
                return ContentErrors.Invalid("kind", "Report opened, time spent or completed.");
        }

        await unitOfWork.FlushAsync(ct);
        var bookmarked = await learning.FindBookmarkAsync(learner, published.Id, ct) is not null;
        return new WorkspaceResource(published.Id, published.Reference, published.Type, published.Title, progress.LastOpenedAt, progress.SecondsSpent, progress.CompletedAt, bookmarked);
    }
}

/// <summary>Finishing an assessment completes its resource in the learner's progress.</summary>
internal sealed class CompleteResourceOnAttempt(IAttemptRepository attempts, ILearningRepository learning, IUnitOfWork unitOfWork) : IDomainEventHandler<AttemptCompleted>
{
    public async Task Handle(AttemptCompleted domainEvent, CancellationToken cancellationToken) =>
        await unitOfWork.ExecuteInTransaction(async ct =>
        {
            var attempt = await attempts.FindAsync(domainEvent.AttemptId, ct);
            if (attempt is null)
            {
                return Result.Success(false);
            }

            var progress = await learning.FindProgressAsync(domainEvent.LearnerUserId, attempt.ResourceId, ct);
            if (progress is null)
            {
                progress = ResourceProgress.Begin(domainEvent.LearnerUserId, attempt.ResourceId, attempt.StartedAt);
                learning.Add(progress);
            }

            progress.Complete(domainEvent.At);
            return Result.Success(true);
        }, cancellationToken);
}

// ---------------------------------------------------------------- bookmarks

public sealed record SetBookmark(Guid ResourceId, bool Saved) : ICommand<bool>;

internal sealed class SetBookmarkHandler(ILearningRepository learning, IResourceReader resources, ResourceAccessPolicy policy, ICurrentUser user, IClock clock)
    : ICommandHandler<SetBookmark, bool>
{
    public async Task<Result<bool>> Handle(SetBookmark command, CancellationToken ct)
    {
        var learner = user.RequiredUserId;
        var existing = await learning.FindBookmarkAsync(learner, command.ResourceId, ct);
        if (!command.Saved)
        {
            if (existing is not null)
            {
                learning.Remove(existing);
            }

            return false;
        }

        var published = await resources.GetPublishedAsync(command.ResourceId, ct);
        if (published is null || await policy.DecideAsync(published.Access, published.Author.Id, published.Classification.Grades, null, null, ct) is null)
        {
            return LearningErrors.NotAvailable;
        }

        if (existing is null)
        {
            learning.Add(Bookmark.Save(learner, published.Id, clock.UtcNow));
        }

        return true;
    }
}

// ---------------------------------------------------------------- workspace queries (P6.1)

public sealed record GetWorkspace : IQuery<WorkspaceDashboard>;

internal sealed class GetWorkspaceHandler(IWorkspaceReader reader, IPeopleRepository people, ICurrentUser user) : IQueryHandler<GetWorkspace, WorkspaceDashboard>
{
    public async Task<Result<WorkspaceDashboard>> Handle(GetWorkspace query, CancellationToken cancellationToken)
    {
        var profile = await people.FindLearnerByUserAsync(user.RequiredUserId, cancellationToken);
        return await reader.DashboardAsync(user.RequiredUserId, profile?.Grade, profile?.SubjectCodes ?? [], cancellationToken);
    }
}

public sealed record GetLearningHistory(int Page = 1, int Size = PageRequest.DefaultSize) : IQuery<PagedResult<WorkspaceResource>>;

internal sealed class GetLearningHistoryHandler(IWorkspaceReader reader, ICurrentUser user) : IQueryHandler<GetLearningHistory, PagedResult<WorkspaceResource>>
{
    public async Task<Result<PagedResult<WorkspaceResource>>> Handle(GetLearningHistory q, CancellationToken cancellationToken) =>
        await reader.HistoryAsync(user.RequiredUserId, new PageRequest(q.Page, q.Size), cancellationToken);
}

public sealed record GetBookmarks(int Page = 1, int Size = PageRequest.DefaultSize) : IQuery<PagedResult<WorkspaceResource>>;

internal sealed class GetBookmarksHandler(IWorkspaceReader reader, ICurrentUser user) : IQueryHandler<GetBookmarks, PagedResult<WorkspaceResource>>
{
    public async Task<Result<PagedResult<WorkspaceResource>>> Handle(GetBookmarks q, CancellationToken cancellationToken) =>
        await reader.BookmarksAsync(user.RequiredUserId, new PageRequest(q.Page, q.Size), cancellationToken);
}

/// <summary>The learner's progress in one of their subjects, sub-strand by sub-strand, in their grade.</summary>
public sealed record GetMySubjectProgress(string SubjectCode) : IQuery<SubjectProgress>;

internal sealed class GetMySubjectProgressHandler(IWorkspaceReader reader, IPeopleRepository people, ICurrentUser user) : IQueryHandler<GetMySubjectProgress, SubjectProgress>
{
    public async Task<Result<SubjectProgress>> Handle(GetMySubjectProgress query, CancellationToken cancellationToken)
    {
        var profile = await people.FindLearnerByUserAsync(user.RequiredUserId, cancellationToken);
        if (profile is null || profile.Grade == 0)
        {
            return LearningErrors.NoProfile;
        }

        return await reader.SubjectProgressAsync(user.RequiredUserId, profile.Grade, query.SubjectCode, cancellationToken) is { } progress
            ? progress
            : LearningErrors.NotAvailable;
    }
}
