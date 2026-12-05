using Phronesis.Application.Abstractions;
using Phronesis.Application.Academic;
using Phronesis.Application.Identity;
using Phronesis.Application.People;
using Phronesis.Domain.Common;
using Phronesis.Domain.Content;
using Phronesis.Domain.Learning;

namespace Phronesis.Application.Learning;

// ---------------------------------------------------------------- ports

public interface IAssignedWorkRepository
{
    void Add(AssignedWork work);

    Task<AssignedWork?> FindAsync(Guid id, CancellationToken cancellationToken);
}

public interface IAssignedWorkReader
{
    /// <summary>Published resources learners can see, classified for the grade and subject, newest first.</summary>
    Task<PagedResult<WorkResource>> ResourcesAsync(int grade, string subjectCode, string? search, PageRequest page, CancellationToken cancellationToken);

    /// <summary>A published resource learners can see, or null.</summary>
    Task<WorkResource?> FindResourceAsync(Guid resourceId, CancellationToken cancellationToken);

    /// <summary>The teacher's work that isn't withdrawn, newest first, with each learner's state.</summary>
    Task<IReadOnlyList<TeacherWorkItem>> ForTeacherAsync(Guid teacherUserId, CancellationToken cancellationToken);

    /// <summary>Work set for the learner and not withdrawn: due soonest first, then newest.</summary>
    Task<IReadOnlyList<LearnerWorkItem>> ForLearnerAsync(Guid learnerId, Guid learnerUserId, CancellationToken cancellationToken);
}

// ---------------------------------------------------------------- read models

/// <param name="Grades">The grades the resource is classified for.</param>
/// <param name="SubjectCodes">The subjects the resource is classified for.</param>
public sealed record WorkResource(
    Guid Id, string Reference, ResourceType Type, string Title, AccessLevel Access, IReadOnlyList<int> Grades, IReadOnlyList<string> SubjectCodes);

/// <summary>How far a learner has got with a piece of work: from their own activity on the resource.</summary>
public enum WorkState
{
    NotStarted,
    Started,
    Done,
}

/// <param name="ScorePercent">The learner's best marked score on the resource's assessment, if it is one and they've done it.</param>
public sealed record WorkLearner(Guid LearnerId, string Name, WorkState State, decimal? ScorePercent);

public sealed record TeacherWorkItem(
    Guid Id, Guid ResourceId, string Reference, ResourceType Type, string Title, string SubjectCode, string SubjectName, int Grade,
    string? Note, DateTimeOffset? DueAt, DateTimeOffset SetAt, IReadOnlyList<WorkLearner> Learners);

public sealed record LearnerWorkItem(
    Guid Id, Guid ResourceId, string Reference, ResourceType Type, string Title, string SubjectCode, string SubjectName, string TeacherName,
    string? Note, DateTimeOffset? DueAt, DateTimeOffset SetAt, WorkState State, decimal? ScorePercent);

public static class AssignedWorkErrors
{
    public static readonly Error NotFound = Error.NotFound("learning.work_not_found", "There is no such work.");

    public static readonly Error ResourceNotFound = Error.NotFound("learning.work_resource_not_found", "That resource isn't published for learners.");

    public static readonly Error NotYourLearners = Error.Conflict(
        "learning.not_your_learners", "You can only set work for learners you're assigned to in that subject.");

    public static readonly Error NotSuitable = Error.Conflict(
        "learning.work_not_suitable", "That resource isn't classified for this subject in every chosen learner's grade.");
}

// ---------------------------------------------------------------- teacher

/// <summary>Resources a teacher could set for a grade and subject they teach their assigned learners.</summary>
public sealed record ListWorkResources(int Grade, string SubjectCode, string? Search, int Page = 1, int Size = PageRequest.DefaultSize)
    : IQuery<PagedResult<WorkResource>>;

internal sealed class ListWorkResourcesHandler(IAssignedWorkReader reader) : IQueryHandler<ListWorkResources, PagedResult<WorkResource>>
{
    public async Task<Result<PagedResult<WorkResource>>> Handle(ListWorkResources query, CancellationToken cancellationToken) =>
        Result.Success(await reader.ResourcesAsync(
            query.Grade, query.SubjectCode?.Trim() ?? string.Empty, string.IsNullOrWhiteSpace(query.Search) ? null : query.Search.Trim(),
            new PageRequest(query.Page, query.Size), cancellationToken));
}

[Audited("learning.work_set")]
public sealed record SetWork(Guid ResourceId, string SubjectCode, IReadOnlyList<Guid> LearnerIds, string? Note, DateTimeOffset? DueAt) : ICommand<TeacherWorkItem>;

internal sealed class SetWorkHandler(
    IAssignedWorkRepository works, IAssignedWorkReader reader, ITeacherAssignmentRepository assignments, IGuardianLinkRepository links,
    IAuditTrail audit, IUnitOfWork unitOfWork, ICurrentUser user, IClock clock)
    : ICommandHandler<SetWork, TeacherWorkItem>
{
    public async Task<Result<TeacherWorkItem>> Handle(SetWork command, CancellationToken ct)
    {
        var teacher = user.RequiredUserId;
        var set = AssignedWork.Set(teacher, command.ResourceId, command.SubjectCode, command.LearnerIds ?? [], command.Note, command.DueAt, clock.UtcNow);
        if (set.IsFailure)
        {
            return set.Error;
        }

        var work = set.Value;
        var mine = (await assignments.ActiveAsync(teacher, null, ct))
            .Where(a => a.SubjectCode == work.SubjectCode).Select(a => a.LearnerId).ToHashSet();
        if (!work.LearnerIds.All(mine.Contains))
        {
            return AssignedWorkErrors.NotYourLearners;
        }

        if (await reader.FindResourceAsync(work.ResourceId, ct) is not { } resource)
        {
            return AssignedWorkErrors.ResourceNotFound;
        }

        foreach (var id in work.LearnerIds)
        {
            var learner = await links.FindLearnerAsync(id, ct);
            if (learner is null || !resource.SubjectCodes.Contains(work.SubjectCode) || !resource.Grades.Contains(learner.Grade))
            {
                return AssignedWorkErrors.NotSuitable;
            }
        }

        works.Add(work);
        audit.Record("learning.work_set", "AssignedWork", work.Id.ToString(), null, new { work.ResourceId, work.SubjectCode, Learners = work.LearnerIds.Count, work.DueAt });
        await unitOfWork.FlushAsync(ct);
        return (await reader.ForTeacherAsync(teacher, ct)).Single(w => w.Id == work.Id);
    }
}

public sealed record ListMyWork : IQuery<IReadOnlyList<TeacherWorkItem>>;

internal sealed class ListMyWorkHandler(IAssignedWorkReader reader, ICurrentUser user) : IQueryHandler<ListMyWork, IReadOnlyList<TeacherWorkItem>>
{
    public async Task<Result<IReadOnlyList<TeacherWorkItem>>> Handle(ListMyWork query, CancellationToken cancellationToken) =>
        Result.Success(await reader.ForTeacherAsync(user.RequiredUserId, cancellationToken));
}

[Audited("learning.work_withdraw")]
public sealed record WithdrawWork(Guid Id) : ICommand<bool>;

internal sealed class WithdrawWorkHandler(IAssignedWorkRepository works, IAuditTrail audit, ICurrentUser user, IClock clock) : ICommandHandler<WithdrawWork, bool>
{
    public async Task<Result<bool>> Handle(WithdrawWork command, CancellationToken ct)
    {
        var work = await works.FindAsync(command.Id, ct);
        if (work is null || work.TeacherUserId != user.RequiredUserId)
        {
            return AssignedWorkErrors.NotFound;
        }

        var withdrawn = work.Withdraw(clock.UtcNow);
        if (withdrawn.IsFailure)
        {
            return withdrawn.Error;
        }

        audit.Record("learning.work_withdraw", "AssignedWork", work.Id.ToString(), null, new { work.ResourceId });
        return true;
    }
}

// ---------------------------------------------------------------- learner

public sealed record GetMyAssignedWork : IQuery<IReadOnlyList<LearnerWorkItem>>;

internal sealed class GetMyAssignedWorkHandler(IPeopleRepository people, IAssignedWorkReader reader, ICurrentUser user)
    : IQueryHandler<GetMyAssignedWork, IReadOnlyList<LearnerWorkItem>>
{
    public async Task<Result<IReadOnlyList<LearnerWorkItem>>> Handle(GetMyAssignedWork query, CancellationToken cancellationToken)
    {
        var profile = await people.FindLearnerByUserAsync(user.RequiredUserId, cancellationToken);
        if (profile is null)
        {
            return LearningErrors.NoProfile;
        }

        return Result.Success(await reader.ForLearnerAsync(profile.Id, profile.UserId, cancellationToken));
    }
}
