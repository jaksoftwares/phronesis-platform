using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Support;
using Phronesis.Domain.Common;
using Phronesis.Domain.Safeguarding;

namespace Phronesis.Application.Safeguarding;

// ---------------------------------------------------------------- ports

/// <param name="AssigneeUserId">Only those this person has.</param>
/// <param name="AboutUserId">Only those about this person.</param>
public sealed record ConcernFilter(
    ConcernStatus? Status, ConcernSeverity? Severity, ConcernSubject? Subject, Guid? AssigneeUserId, bool Unassigned, bool EscalatedOnly, bool OverdueOnly,
    Guid? AboutUserId, string? Search);

public interface ISafeguardingRepository
{
    void Add(Concern concern);

    void Add(Restriction restriction);

    void Add(TeacherBlock block);

    void Remove(TeacherBlock block);

    Task<long> NextNumberAsync(CancellationToken cancellationToken);

    /// <summary>With its record, tracked.</summary>
    Task<Concern?> FindConcernAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The concern made from a class incident, with its record, tracked.</summary>
    Task<Concern?> FindByIncidentAsync(Guid incidentId, CancellationToken cancellationToken);

    /// <summary>Open ones first, escalated and most serious on top, then by when they were to be taken on. Never any about <paramref name="viewer"/>.</summary>
    Task<PagedResult<Concern>> ConcernsAsync(ConcernFilter filter, Guid viewer, DateTimeOffset now, PageRequest page, CancellationToken cancellationToken);

    Task<PagedResult<Concern>> RaisedByAsync(Guid userId, PageRequest page, CancellationToken cancellationToken);

    /// <summary>New, unescalated concerns nobody took on in time, tracked.</summary>
    Task<IReadOnlyList<Concern>> NotTakenOnAsync(DateTimeOffset now, CancellationToken cancellationToken);

    Task<Restriction?> FindRestrictionAsync(Guid id, CancellationToken cancellationToken);

    Task<IReadOnlyList<Restriction>> ActiveRestrictionsAsync(Guid userId, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Newest first; never any on <paramref name="viewer"/>.</summary>
    Task<PagedResult<Restriction>> RestrictionsAsync(Guid? userId, bool activeOnly, Guid viewer, DateTimeOffset now, PageRequest page, CancellationToken cancellationToken);

    Task<TeacherBlock?> FindBlockAsync(Guid id, CancellationToken cancellationToken);

    Task<TeacherBlock?> FindBlockAsync(Guid learnerUserId, Guid teacherUserId, CancellationToken cancellationToken);

    /// <summary>Blocks for the person as a learner, and for learners they are an active guardian of.</summary>
    Task<IReadOnlyList<TeacherBlock>> BlocksSeenByAsync(Guid userId, CancellationToken cancellationToken);
}

/// <param name="OwnerUserId">Who it is about: the person, or whoever wrote it.</param>
/// <param name="ClassId">The class a question or answer belongs to: only its members may report it.</param>
public sealed record ConcernTarget(Guid? OwnerUserId, string? Excerpt, Guid? ClassId);

/// <summary>Looks up what a concern is about.</summary>
public interface IConcernTargets
{
    /// <summary>Null when there is no such person, published resource, question or answer.</summary>
    Task<ConcernTarget?> FindAsync(ConcernSubject subject, Guid id, CancellationToken cancellationToken);
}

// ---------------------------------------------------------------- shared steps

/// <summary>Restrictions and blocks, as checked by booking, teaching, class questions and publishing.</summary>
internal sealed class SafeguardingGate(ISafeguardingRepository repository, IClock clock)
{
    public async Task<bool> IsRestrictedAsync(Guid userId, RestrictionKind kind, CancellationToken ct) =>
        (await repository.ActiveRestrictionsAsync(userId, clock.UtcNow, ct)).Any(r => r.Kind == kind);

    /// <summary>The refusal when the caller may not do <paramref name="kind"/> for now; null when they may.</summary>
    public async Task<Error?> RefusalAsync(Guid userId, RestrictionKind kind, CancellationToken ct) =>
        await IsRestrictedAsync(userId, kind, ct)
            ? Error.Forbidden("safeguarding.restricted", $"You can't {RestrictionWords.Of(kind)} for now. Your account says why.")
            : null;

    public async Task<bool> IsBlockedAsync(Guid learnerUserId, Guid teacherUserId, CancellationToken ct) =>
        await repository.FindBlockAsync(learnerUserId, teacherUserId, ct) is not null;
}

public static class RestrictionWords
{
    /// <summary>What the person can't do, to follow "You can't".</summary>
    public static string Of(RestrictionKind kind) => kind switch
    {
        RestrictionKind.Booking => "book live classes",
        RestrictionKind.Teaching => "teach live classes",
        RestrictionKind.Questions => "ask or answer questions in classes",
        _ => "write or change lessons, papers and questions",
    };
}

/// <summary>Who hears about concerns. Never the person a concern is about.</summary>
public static class SafeguardingTeam
{
    /// <summary>Roles that may handle concerns.</summary>
    public static IReadOnlyList<string> RoleKeys { get; } =
        Roles.All.Where(r => r.Permissions.Contains(Permissions.Safeguarding.Concerns)).Select(r => r.Key).ToList();

    /// <summary>Safeguarding leads, or the admins while there are none to tell.</summary>
    public static async Task<IReadOnlyList<SupportPerson>> LeadsAsync(ISupportDirectory directory, Guid? about, CancellationToken ct) =>
        await HoldersAsync(directory, about, [Roles.SafeguardingLead.Key], ct) is { Count: > 0 } leads ? leads : await AdminsAsync(directory, about, ct);

    public static Task<IReadOnlyList<SupportPerson>> AdminsAsync(ISupportDirectory directory, Guid? about, CancellationToken ct) =>
        HoldersAsync(directory, about, [Roles.Admin.Key, Roles.SuperAdmin.Key], ct);

    private static async Task<IReadOnlyList<SupportPerson>> HoldersAsync(ISupportDirectory directory, Guid? about, string[] roles, CancellationToken ct) =>
        (await directory.HoldersAsync(roles, ct)).Where(p => p.Id != about).ToList();
}

public static class SafeguardingPaths
{
    /// <summary>The concerns the person raised.</summary>
    public const string MyConcerns = "/account/concerns";

    /// <summary>What the person can't do for now, and why.</summary>
    public const string MyRestrictions = "/account/restrictions";

    public static string Staff(Guid concernId) => $"/staff/concerns/{concernId}";
}
