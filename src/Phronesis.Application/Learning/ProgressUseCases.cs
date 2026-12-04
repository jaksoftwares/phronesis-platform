using Phronesis.Application.Abstractions;
using Phronesis.Application.Academic;
using Phronesis.Application.Authorization;
using Phronesis.Application.Identity;
using Phronesis.Application.People;
using Phronesis.Domain.Common;
using Phronesis.Domain.Learning;
using Phronesis.Domain.People;

namespace Phronesis.Application.Learning;

// ---------------------------------------------------------------- ports

public interface ITeacherAssignmentRepository
{
    void Add(TeacherAssignment assignment);

    Task<TeacherAssignment?> FindAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Active assignments, optionally for one teacher and/or one learner.</summary>
    Task<IReadOnlyList<TeacherAssignment>> ActiveAsync(Guid? teacherUserId, Guid? learnerId, CancellationToken cancellationToken);
}

public interface IProgressReader
{
    /// <summary>A learner's progress, limited to <paramref name="subjectCodes"/> when given (an assigned teacher's view).</summary>
    Task<LearnerProgressReport> ReportAsync(LearnerProfile learner, string learnerName, IReadOnlyCollection<string>? subjectCodes, CancellationToken cancellationToken);
}

// ---------------------------------------------------------------- read models

/// <param name="MasteryPercent">The average, over the subject's sub-strands with a completed assessment, of the best score in each.</param>
public sealed record SubjectMastery(
    string Code, string Name, int ResourcesAvailable, int ResourcesCompleted, int TopicsAssessed, decimal? MasteryPercent, int AssessmentsCompleted, decimal? AverageScorePercent);

public sealed record AssessmentResult(Guid AttemptId, Guid ResourceId, string Title, IReadOnlyList<string> SubjectCodes, decimal ScorePercent, DateTimeOffset CompletedAt);

public enum TimelineKind
{
    ResourceCompleted,
    AssessmentCompleted,
}

public sealed record TimelineEntry(DateTimeOffset At, TimelineKind Kind, Guid ResourceId, string Title, decimal? ScorePercent);

/// <summary>What a viewer may see of a learner's progress (P6.6). An assigned teacher's view covers only their subjects.</summary>
public sealed record LearnerProgressReport(
    Guid LearnerId, string Name, int Grade, IReadOnlyList<SubjectMastery> Subjects, IReadOnlyList<AssessmentResult> Assessments, IReadOnlyList<TimelineEntry> Timeline);

public sealed record AssignmentView(Guid Id, Guid TeacherUserId, string TeacherName, Guid LearnerId, string LearnerName, int Grade, string SubjectCode, string SubjectName, DateTimeOffset AssignedAt);

public static class ProgressErrors
{
    public static readonly Error NotFound = Error.NotFound("learning.learner_not_found", "There is no such learner, or you can't see their progress.");

    public static readonly Error TeacherNotActive = Error.Conflict("learning.teacher_not_active", "Only active teachers can be assigned to learners (D-030).");

    public static readonly Error TeacherNotQualified = Error.Conflict("learning.teacher_not_qualified", "This teacher doesn't teach that subject in the learner's grade.");

    public static readonly Error SubjectNotOffered = Error.Conflict("learning.subject_not_offered", "That subject isn't offered in the learner's grade.");

    public static readonly Error AlreadyAssigned = Error.Conflict("learning.already_assigned", "This teacher is already assigned to this learner for that subject.");
}

// ---------------------------------------------------------------- who may see what

/// <summary>
/// Decides how much of a learner's progress the caller may see: the learner everything; a guardian with an active
/// link that allows progress, everything (D-020); staff with learners.view_progress, everything; an assigned
/// teacher, only their assigned subjects (D-033). Anyone else: nothing.
/// </summary>
internal sealed class ProgressAccess(ICurrentUser user, IGuardianLinkRepository links, ITeacherAssignmentRepository assignments)
{
    /// <summary>Null when the caller may see nothing; an empty set means "every subject".</summary>
    public async Task<IReadOnlySet<string>?> ScopeAsync(LearnerProfile learner, CancellationToken ct)
    {
        var me = user.RequiredUserId;
        var everything = new HashSet<string>();
        if (learner.UserId == me || user.HasPermission(Permissions.Learners.ViewProgress))
        {
            return everything;
        }

        if (user.HasPermission(Permissions.Guardian.Progress)
            && (await links.ActiveForLearnerAsync(learner.Id, ct)).Any(l => l.GuardianUserId == me && l.CanSeeProgress))
        {
            return everything;
        }

        if (user.HasPermission(Permissions.Teaching.Learners))
        {
            var subjects = (await assignments.ActiveAsync(me, learner.Id, ct)).Select(a => a.SubjectCode).ToHashSet(StringComparer.Ordinal);
            if (subjects.Count > 0)
            {
                return subjects;
            }
        }

        return null;
    }
}

// ---------------------------------------------------------------- queries

public sealed record GetMyProgress : IQuery<LearnerProgressReport>;

internal sealed class GetMyProgressHandler(IPeopleRepository people, IProgressReader reader, IIdentityRepository identity, ICurrentUser user)
    : IQueryHandler<GetMyProgress, LearnerProgressReport>
{
    public async Task<Result<LearnerProgressReport>> Handle(GetMyProgress query, CancellationToken cancellationToken)
    {
        var profile = await people.FindLearnerByUserAsync(user.RequiredUserId, cancellationToken);
        if (profile is null)
        {
            return LearningErrors.NoProfile;
        }

        var name = (await identity.FindUserAsync(profile.UserId, cancellationToken))?.DisplayName ?? string.Empty;
        return await reader.ReportAsync(profile, name, null, cancellationToken);
    }
}

/// <summary>A learner's progress for a guardian, an assigned teacher or staff, limited to what the caller may see.</summary>
public sealed record GetLearnerProgress(Guid LearnerId) : IQuery<LearnerProgressReport>;

internal sealed class GetLearnerProgressHandler(IGuardianLinkRepository links, ProgressAccess access, IProgressReader reader, IIdentityRepository identity)
    : IQueryHandler<GetLearnerProgress, LearnerProgressReport>
{
    public async Task<Result<LearnerProgressReport>> Handle(GetLearnerProgress query, CancellationToken cancellationToken)
    {
        var learner = await links.FindLearnerAsync(query.LearnerId, cancellationToken);
        var scope = learner is null ? null : await access.ScopeAsync(learner, cancellationToken);
        if (learner is null || scope is null)
        {
            return ProgressErrors.NotFound;
        }

        var name = (await identity.FindUserAsync(learner.UserId, cancellationToken))?.DisplayName ?? string.Empty;
        return await reader.ReportAsync(learner, name, scope.Count == 0 ? null : scope, cancellationToken);
    }
}

// ---------------------------------------------------------------- assignments (D-033)

[Audited("learning.teacher_assign")]
public sealed record AssignTeacher(Guid TeacherUserId, Guid LearnerId, string SubjectCode) : ICommand<AssignmentView>;

internal sealed class AssignTeacherHandler(
    ITeacherAssignmentRepository assignments, IGuardianLinkRepository links, ITeacherRepository teachers, ICurriculumCatalogue catalogue,
    AssignmentViews views, IAuditTrail audit, IUnitOfWork unitOfWork, ICurrentUser user, IClock clock)
    : ICommandHandler<AssignTeacher, AssignmentView>
{
    public async Task<Result<AssignmentView>> Handle(AssignTeacher command, CancellationToken ct)
    {
        var learner = await links.FindLearnerAsync(command.LearnerId, ct);
        if (learner is null)
        {
            return ProgressErrors.NotFound;
        }

        var code = command.SubjectCode?.Trim() ?? string.Empty;
        if (!(await catalogue.CurrentAsync(ct)).IsOffered(learner.Grade, code))
        {
            return ProgressErrors.SubjectNotOffered;
        }

        var teacher = await teachers.FindProfileByUserAsync(command.TeacherUserId, ct);
        if (teacher is not { CanTeach: true })
        {
            return ProgressErrors.TeacherNotActive;
        }

        if (!teacher.Competences.Any(c => c.Grade == learner.Grade && c.SubjectCode == code))
        {
            return ProgressErrors.TeacherNotQualified;
        }

        if ((await assignments.ActiveAsync(command.TeacherUserId, learner.Id, ct)).Any(a => a.SubjectCode == code))
        {
            return ProgressErrors.AlreadyAssigned;
        }

        var assignment = TeacherAssignment.Assign(command.TeacherUserId, learner.Id, code, user.RequiredUserId, clock.UtcNow);
        assignments.Add(assignment);
        audit.Record("learning.teacher_assign", "TeacherAssignment", assignment.Id.ToString(), null, new { command.TeacherUserId, command.LearnerId, SubjectCode = code });
        await unitOfWork.FlushAsync(ct);
        return await views.OneAsync(assignment, ct);
    }
}

[Audited("learning.teacher_unassign")]
public sealed record EndTeacherAssignment(Guid Id) : ICommand<bool>;

internal sealed class EndTeacherAssignmentHandler(ITeacherAssignmentRepository assignments, IAuditTrail audit, ICurrentUser user, IClock clock)
    : ICommandHandler<EndTeacherAssignment, bool>
{
    public async Task<Result<bool>> Handle(EndTeacherAssignment command, CancellationToken ct)
    {
        var assignment = await assignments.FindAsync(command.Id, ct);
        if (assignment is null)
        {
            return ProgressErrors.NotFound;
        }

        var ended = assignment.End(user.RequiredUserId, clock.UtcNow);
        if (ended.IsFailure)
        {
            return ended.Error;
        }

        audit.Record("learning.teacher_unassign", "TeacherAssignment", assignment.Id.ToString(), null, new { assignment.TeacherUserId, assignment.LearnerId, assignment.SubjectCode });
        return true;
    }
}

/// <summary>Active assignments for staff, optionally for one learner or one teacher.</summary>
public sealed record ListTeacherAssignments(Guid? LearnerId, Guid? TeacherUserId) : IQuery<IReadOnlyList<AssignmentView>>;

internal sealed class ListTeacherAssignmentsHandler(ITeacherAssignmentRepository assignments, AssignmentViews views) : IQueryHandler<ListTeacherAssignments, IReadOnlyList<AssignmentView>>
{
    public async Task<Result<IReadOnlyList<AssignmentView>>> Handle(ListTeacherAssignments query, CancellationToken cancellationToken) =>
        Result.Success(await views.ManyAsync(await assignments.ActiveAsync(query.TeacherUserId, query.LearnerId, cancellationToken), cancellationToken));
}

/// <summary>The learners the calling teacher is assigned to, with the subjects.</summary>
public sealed record ListMyLearners : IQuery<IReadOnlyList<AssignmentView>>;

internal sealed class ListMyLearnersHandler(ITeacherAssignmentRepository assignments, AssignmentViews views, ICurrentUser user) : IQueryHandler<ListMyLearners, IReadOnlyList<AssignmentView>>
{
    public async Task<Result<IReadOnlyList<AssignmentView>>> Handle(ListMyLearners query, CancellationToken cancellationToken) =>
        Result.Success(await views.ManyAsync(await assignments.ActiveAsync(user.RequiredUserId, null, cancellationToken), cancellationToken));
}

/// <summary>Names the teachers, learners and subjects of assignments.</summary>
internal sealed class AssignmentViews(IGuardianLinkRepository links, IIdentityRepository identity, ICurriculumCatalogue catalogue)
{
    public async Task<AssignmentView> OneAsync(TeacherAssignment assignment, CancellationToken ct) => (await ManyAsync([assignment], ct))[0];

    public async Task<IReadOnlyList<AssignmentView>> ManyAsync(IReadOnlyList<TeacherAssignment> assignments, CancellationToken ct)
    {
        var snapshot = await catalogue.CurrentAsync(ct);
        var views = new List<AssignmentView>();
        foreach (var a in assignments)
        {
            var learner = await links.FindLearnerAsync(a.LearnerId, ct);
            var learnerName = learner is null ? string.Empty : (await identity.FindUserAsync(learner.UserId, ct))?.DisplayName ?? string.Empty;
            var teacherName = (await identity.FindUserAsync(a.TeacherUserId, ct))?.DisplayName ?? string.Empty;
            views.Add(new AssignmentView(a.Id, a.TeacherUserId, teacherName, a.LearnerId, learnerName, learner?.Grade ?? 0, a.SubjectCode,
                snapshot.FindSubject(a.SubjectCode)?.Name ?? a.SubjectCode, a.AssignedAt));
        }

        return views;
    }
}
