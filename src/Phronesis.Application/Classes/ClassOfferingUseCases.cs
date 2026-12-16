using Phronesis.Application.Abstractions;
using Phronesis.Application.Academic;
using Phronesis.Application.Authorization;
using Phronesis.Application.Commerce;
using Phronesis.Application.Content;
using Phronesis.Application.People;
using Phronesis.Domain.Classes;
using Phronesis.Domain.Common;
using Phronesis.Domain.Content;

namespace Phronesis.Application.Classes;

// ---------------------------------------------------------------- ports

public interface IClassOfferingRepository
{
    void Add(ClassOffering offering);

    Task<ClassOffering?> FindAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Offerings for staff or a teacher: newest first, by the filter.</summary>
    Task<IReadOnlyList<ClassOffering>> ListAsync(ClassOfferingFilter filter, CancellationToken cancellationToken);

    /// <summary>The offerings with these ids that exist.</summary>
    Task<IReadOnlyList<ClassOffering>> FindManyAsync(IEnumerable<Guid> ids, CancellationToken cancellationToken);

    /// <summary>
    /// Published offerings whose teacher may teach at <paramref name="at"/> (active, with a current Teacher Arena
    /// licence), matching the query: newest published first.
    /// </summary>
    Task<PagedResult<ClassOffering>> BrowseAsync(ClassQuery query, PageRequest page, DateTimeOffset at, CancellationToken cancellationToken);

    /// <summary>A published offering whose teacher may teach at <paramref name="at"/>; null otherwise.</summary>
    Task<ClassOffering?> FindOfferedAsync(Guid id, DateTimeOffset at, CancellationToken cancellationToken);
}

/// <param name="TeacherUserId">Only this teacher's classes.</param>
/// <param name="Search">Words in the title.</param>
public sealed record ClassOfferingFilter(ClassOfferingStatus? Status, ClassKind? Kind, Guid? TeacherUserId, string? Search);

/// <summary>What learners and guardians look for classes by.</summary>
public sealed record ClassQuery(int? Grade, string? Subject, ClassKind? Kind, Guid? TeacherUserId)
{
    public ClassQuery Normalised() => this with { Subject = string.IsNullOrWhiteSpace(Subject) ? null : Subject.Trim().ToLowerInvariant() };
}

/// <summary>Library resources classes can link as materials (the content module, P5).</summary>
public interface IClassMaterials
{
    Task<IReadOnlyList<Resource>> FindAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

    /// <summary>Published resources learners may use (not marking schemes or teachers' resources), by words in the title or reference, newest first.</summary>
    Task<IReadOnlyList<Resource>> SearchAsync(string? search, int limit, CancellationToken cancellationToken);
}

/// <summary>Teachers who could take a class: the people module's teachers, with their Teacher Arena licence.</summary>
public interface IClassTeachers
{
    /// <summary>Active teachers approved for the grade and subject who hold a Teacher Arena licence at <paramref name="at"/>, by name.</summary>
    Task<IReadOnlyList<ClassTeacher>> QualifiedAsync(int grade, string subjectCode, DateTimeOffset at, CancellationToken cancellationToken);
}

// ---------------------------------------------------------------- views

/// <summary>Marking schemes and teachers' own resources aren't for learners, so classes don't link them.</summary>
public static class ClassMaterialTypes
{
    public static readonly IReadOnlyList<ResourceType> Linkable = Enum.GetValues<ResourceType>()
        .Except([ResourceType.MarkingScheme, ResourceType.TeacherResource]).ToList();
}

/// <summary>Who teaches a class: the name only, never contact details.</summary>
public sealed record ClassTeacher(Guid UserId, string Name);

/// <summary>A linked resource and whether it is still published (a withdrawn one is kept but not shown to learners).</summary>
public sealed record ClassMaterial(Guid Id, string Reference, string Title, ResourceType Type, bool Available);

public sealed record ClassOfferingSummary(
    Guid Id, ClassKind Kind, string Title, int Grade, ClassifiedSubject Subject, int Capacity, int DurationMinutes, ClassTeacher? Teacher,
    ClassOfferingStatus Status, DateTimeOffset? PublishedAt);

public sealed record ClassOfferingView(
    Guid Id, ClassKind Kind, string Title, string? Description, int Grade, ClassifiedSubject Subject, IReadOnlyList<ClassifiedTopic> Topics,
    int Capacity, int DurationMinutes, ClassTeacher? Teacher, IReadOnlyList<ClassMaterial> Materials, ClassOfferingStatus Status,
    DateTimeOffset? PublishedAt, DateTimeOffset? ArchivedAt, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

/// <summary>Who is acting on classes: staff with <c>classes.manage</c>, or a teacher on their own one-to-one classes.</summary>
public enum ClassActor
{
    Staff,
    Teacher,
}

public enum ClassOfferingAction
{
    Publish,
    Unpublish,
    Archive,
}

public static class ClassErrors
{
    public static readonly Error NotFound = Error.NotFound("classes.offering_not_found", "There is no such class.");

    public static readonly Error TeacherGroup = Error.Conflict("classes.teacher_group", "Teachers offer one-to-one classes. Group classes are scheduled by Phronesis staff.");

    public static readonly Error NotActiveTeacher = Error.Conflict("classes.teacher_not_active", "You can offer classes once you are an active teacher.");

    public static readonly Error TeacherCannotTeach = Error.Conflict(
        "classes.teacher_cannot_teach", "The teacher can't take classes now: they need to be active with a current Teacher Arena licence.");

    public static ValidationError Invalid(string field, string message) => new(new Dictionary<string, string[]> { [field] = [message] });
}

// ---------------------------------------------------------------- rules and views

/// <summary>
/// Checks an offering against the rest of the platform (O-05): the grade and subject are in the curriculum and the
/// sub-strands belong to them; the teacher is active and approved for that grade and subject; materials are published
/// library resources. Builds the views, with subject, sub-strand, teacher and material names.
/// </summary>
internal sealed class ClassCatalogue(
    ICurriculumCatalogue curriculum, IClassificationLookup lookup, ITeacherRepository teachers, ITeacherReviewDirectory directory, IClassMaterials materials,
    IEntitlements entitlements, Safeguarding.SafeguardingGate gate)
{
    /// <summary>Whether the teacher may take classes now: active and unrestricted, with a current Teacher Arena licence (decisions §3.3).</summary>
    public async Task<bool> TeachesNowAsync(Guid teacherUserId, CancellationToken cancellationToken) =>
        await teachers.FindProfileByUserAsync(teacherUserId, cancellationToken) is { CanTeach: true }
        && await entitlements.HoldsAsync(teacherUserId, Domain.Commerce.EntitlementCatalogue.TeacherArena, null, cancellationToken)
        && !await gate.IsRestrictedAsync(teacherUserId, Domain.Safeguarding.RestrictionKind.Teaching, cancellationToken);

    public async Task<Result> CheckAsync(ClassOffering offering, CancellationToken cancellationToken)
    {
        var snapshot = await curriculum.CurrentAsync(cancellationToken);
        if (!snapshot.IsOpenGrade(offering.Grade))
        {
            return Result.Failure(ClassErrors.Invalid("grade", $"Grade {offering.Grade} isn't in the curriculum."));
        }

        if (!snapshot.IsOffered(offering.Grade, offering.SubjectCode))
        {
            return Result.Failure(ClassErrors.Invalid("subjectCode", $"{snapshot.FindSubject(offering.SubjectCode)?.Name ?? offering.SubjectCode} isn't offered in Grade {offering.Grade}."));
        }

        if (offering.TopicIds.Count > 0)
        {
            var places = (await lookup.TopicsAsync(offering.TopicIds.ToList(), cancellationToken)).ToDictionary(t => t.Id);
            if (offering.TopicIds.Any(id => !places.TryGetValue(id, out var p) || p.IsArchived || p.Grade != offering.Grade || p.SubjectCode != offering.SubjectCode))
            {
                return Result.Failure(ClassErrors.Invalid("topicIds", "Choose sub-strands of the class's grade and subject."));
            }
        }

        if (offering.TeacherUserId is { } teacher)
        {
            var checkedTeacher = await CheckTeacherAsync(teacher, offering.Grade, offering.SubjectCode, cancellationToken);
            if (checkedTeacher.IsFailure)
            {
                return checkedTeacher;
            }
        }

        if (offering.MaterialIds.Count > 0)
        {
            var found = (await materials.FindAsync(offering.MaterialIds.ToList(), cancellationToken)).ToDictionary(r => r.Id);
            var missing = offering.MaterialIds.Where(id => !found.TryGetValue(id, out var r) || !IsAvailable(r)).ToList();
            if (missing.Count > 0)
            {
                var named = missing.Select(id => found.TryGetValue(id, out var r) ? r.Reference : "An unknown resource");
                return Result.Failure(ClassErrors.Invalid("materialIds", $"Link published library resources only: {string.Join(", ", named)} isn't published or isn't for learners."));
            }
        }

        return Result.Success();
    }

    /// <summary>The teacher is active and approved for the grade and subject.</summary>
    public async Task<Result> CheckTeacherAsync(Guid teacherUserId, int grade, string subjectCode, CancellationToken cancellationToken)
    {
        var profile = await teachers.FindProfileByUserAsync(teacherUserId, cancellationToken);
        if (profile is not { CanTeach: true })
        {
            return Result.Failure(ClassErrors.Invalid("teacherUserId", "Choose an active teacher: verified and onboarded, not suspended."));
        }

        return profile.Competences.Any(c => c.Grade == grade && c.SubjectCode == subjectCode)
            ? Result.Success()
            : Result.Failure(ClassErrors.Invalid("teacherUserId", $"The teacher isn't approved to teach this subject in Grade {grade}."));
    }

    public static bool IsAvailable(Resource resource) =>
        ClassMaterialTypes.Linkable.Contains(resource.Type) && resource.PublishedVersion is not null && resource.Status != ResourceStatus.Archived;

    public async Task<IReadOnlyList<ClassOfferingSummary>> SummariesAsync(IReadOnlyList<ClassOffering> offerings, CancellationToken cancellationToken)
    {
        var snapshot = await curriculum.CurrentAsync(cancellationToken);
        var names = await NamesAsync(offerings, cancellationToken);
        return offerings.Select(o => new ClassOfferingSummary(
            o.Id, o.Kind, o.Title, o.Grade, new ClassifiedSubject(o.SubjectCode, snapshot.FindSubject(o.SubjectCode)?.Name ?? o.SubjectCode),
            o.Capacity, o.DurationMinutes, Teacher(o, names), o.Status, o.PublishedAt)).ToList();
    }

    /// <param name="forLearners">Leave out withdrawn materials.</param>
    public async Task<ClassOfferingView> ViewAsync(ClassOffering o, bool forLearners, CancellationToken cancellationToken)
    {
        var snapshot = await curriculum.CurrentAsync(cancellationToken);
        var names = await NamesAsync([o], cancellationToken);
        var topics = o.TopicIds.Count == 0 ? [] : (await lookup.TopicNamesAsync(o.TopicIds.ToList(), cancellationToken))
            .OrderBy(t => o.TopicIds.ToList().IndexOf(t.Id)).ToList();
        var found = o.MaterialIds.Count == 0 ? [] : (await materials.FindAsync(o.MaterialIds.ToList(), cancellationToken)).ToDictionary(r => r.Id);
        var linked = o.MaterialIds
            .Select(id => found.TryGetValue(id, out var r)
                ? new ClassMaterial(r.Id, r.Reference, StoreCatalogue.Live(r).Title, r.Type, IsAvailable(r))
                : new ClassMaterial(id, string.Empty, "Removed resource", ResourceType.Notes, false))
            .Where(m => !forLearners || m.Available)
            .ToList();
        return new ClassOfferingView(
            o.Id, o.Kind, o.Title, o.Description, o.Grade, new ClassifiedSubject(o.SubjectCode, snapshot.FindSubject(o.SubjectCode)?.Name ?? o.SubjectCode),
            topics, o.Capacity, o.DurationMinutes, Teacher(o, names), linked, o.Status, o.PublishedAt, o.ArchivedAt, o.CreatedAt, o.UpdatedAt);
    }

    private async Task<IReadOnlyDictionary<Guid, PersonName>> NamesAsync(IEnumerable<ClassOffering> offerings, CancellationToken cancellationToken)
    {
        var ids = offerings.Where(o => o.TeacherUserId is not null).Select(o => o.TeacherUserId!.Value).Distinct().ToList();
        return ids.Count == 0 ? new Dictionary<Guid, PersonName>() : await directory.NamesAsync(ids, cancellationToken);
    }

    private static ClassTeacher? Teacher(ClassOffering o, IReadOnlyDictionary<Guid, PersonName> names) =>
        o.TeacherUserId is { } id ? new ClassTeacher(id, names.TryGetValue(id, out var n) ? n.Name : "Teacher") : null;

    internal static object Terms(ClassOffering o) =>
        new { o.Kind, o.Title, o.Grade, o.SubjectCode, o.TopicIds, o.Capacity, o.DurationMinutes, o.TeacherUserId, o.MaterialIds, o.Status };
}

/// <summary>Which classes the actor may see and change: staff any; a teacher sees classes they teach and changes their own one-to-one classes.</summary>
internal sealed class ClassAccess(IClassOfferingRepository offerings, ICurrentUser user)
{
    public Guid Me => user.RequiredUserId;

    public Result Allowed(ClassActor actor) =>
        user.HasPermission(actor == ClassActor.Staff ? Permissions.Classes.Manage : Permissions.Teaching.Classes)
            ? Result.Success()
            : Result.Failure(Error.Forbidden("auth.forbidden", "You don't have permission to do this."));

    public async Task<Result<ClassOffering>> FindAsync(ClassActor actor, Guid id, bool toChange, CancellationToken cancellationToken)
    {
        var allowed = Allowed(actor);
        if (allowed.IsFailure)
        {
            return allowed.Error!;
        }

        if (await offerings.FindAsync(id, cancellationToken) is not { } offering)
        {
            return ClassErrors.NotFound;
        }

        if (actor == ClassActor.Staff)
        {
            return offering;
        }

        if (offering.TeacherUserId != Me)
        {
            return ClassErrors.NotFound;
        }

        return toChange && offering.Kind == ClassKind.Group ? ClassErrors.TeacherGroup : offering;
    }
}

// ---------------------------------------------------------------- staff and teachers

/// <param name="TeacherUserId">For staff, the teacher to assign (required for one-to-one classes). A teacher always teaches their own classes.</param>
[Audited("classes.offering_create")]
public sealed record CreateClassOffering(
    ClassActor As, ClassKind Kind, string Title, string? Description, int Grade, string SubjectCode, IReadOnlyList<Guid>? TopicIds, int Capacity,
    int DurationMinutes, IReadOnlyList<Guid>? MaterialIds, Guid? TeacherUserId) : ICommand<ClassOfferingView>;

internal sealed class CreateClassOfferingHandler(
    IClassOfferingRepository offerings, ClassAccess access, ClassCatalogue catalogue, ITeacherRepository teachers, IAuditTrail audit)
    : ICommandHandler<CreateClassOffering, ClassOfferingView>
{
    public async Task<Result<ClassOfferingView>> Handle(CreateClassOffering command, CancellationToken cancellationToken)
    {
        var allowed = access.Allowed(command.As);
        if (allowed.IsFailure)
        {
            return allowed.Error!;
        }

        var teacher = command.TeacherUserId;
        if (command.As == ClassActor.Teacher)
        {
            if (command.Kind != ClassKind.OneToOne)
            {
                return ClassErrors.TeacherGroup;
            }

            if (await teachers.FindProfileByUserAsync(access.Me, cancellationToken) is not { CanTeach: true })
            {
                return ClassErrors.NotActiveTeacher;
            }

            teacher = access.Me;
        }

        var created = ClassOffering.Create(
            command.Kind,
            new ClassTerms(command.Title, command.Description, command.Grade, command.SubjectCode, command.TopicIds ?? [], command.Capacity, command.DurationMinutes, command.MaterialIds ?? []),
            teacher,
            access.Me);
        if (created.IsFailure)
        {
            return created.Error!;
        }

        var offering = created.Value;
        var checkedOffering = await catalogue.CheckAsync(offering, cancellationToken);
        if (checkedOffering.IsFailure)
        {
            return checkedOffering.Error!;
        }

        offerings.Add(offering);
        audit.Record("classes.offering_create", nameof(ClassOffering), offering.Id.ToString(), after: ClassCatalogue.Terms(offering));
        return await catalogue.ViewAsync(offering, false, cancellationToken);
    }
}

/// <param name="TeacherUserId">Staff only: the teacher of a group class. Ignored for teachers and one-to-one classes keep their teacher.</param>
[Audited("classes.offering_update")]
public sealed record UpdateClassOffering(
    ClassActor As, Guid Id, string Title, string? Description, int Grade, string SubjectCode, IReadOnlyList<Guid>? TopicIds, int Capacity,
    int DurationMinutes, IReadOnlyList<Guid>? MaterialIds, Guid? TeacherUserId) : ICommand<ClassOfferingView>;

internal sealed class UpdateClassOfferingHandler(ClassAccess access, ClassCatalogue catalogue, IAuditTrail audit, IClock clock)
    : ICommandHandler<UpdateClassOffering, ClassOfferingView>
{
    public async Task<Result<ClassOfferingView>> Handle(UpdateClassOffering command, CancellationToken cancellationToken)
    {
        var found = await access.FindAsync(command.As, command.Id, toChange: true, cancellationToken);
        if (found.IsFailure)
        {
            return found.Error!;
        }

        var offering = found.Value;
        var before = ClassCatalogue.Terms(offering);
        var now = clock.UtcNow;
        var updated = offering.Update(
            new ClassTerms(command.Title, command.Description, command.Grade, command.SubjectCode, command.TopicIds ?? [], command.Capacity, command.DurationMinutes, command.MaterialIds ?? []),
            now);
        if (updated.IsFailure)
        {
            return updated.Error!;
        }

        if (command.As == ClassActor.Staff && offering.Kind == ClassKind.Group)
        {
            var assigned = offering.AssignTeacher(command.TeacherUserId, now);
            if (assigned.IsFailure)
            {
                return assigned.Error!;
            }
        }

        var checkedOffering = await catalogue.CheckAsync(offering, cancellationToken);
        if (checkedOffering.IsFailure)
        {
            return checkedOffering.Error!;
        }

        audit.Record("classes.offering_update", nameof(ClassOffering), offering.Id.ToString(), before, ClassCatalogue.Terms(offering));
        return await catalogue.ViewAsync(offering, false, cancellationToken);
    }
}

/// <summary>Publishes (once the teacher, curriculum and materials still hold), unpublishes or archives a class.</summary>
[Audited("classes.offering_change")]
public sealed record ChangeClassOffering(ClassActor As, Guid Id, ClassOfferingAction Action) : ICommand<ClassOfferingView>;

internal sealed class ChangeClassOfferingHandler(ClassAccess access, ClassCatalogue catalogue, IAuditTrail audit, IClock clock)
    : ICommandHandler<ChangeClassOffering, ClassOfferingView>
{
    public async Task<Result<ClassOfferingView>> Handle(ChangeClassOffering command, CancellationToken cancellationToken)
    {
        var found = await access.FindAsync(command.As, command.Id, toChange: true, cancellationToken);
        if (found.IsFailure)
        {
            return found.Error!;
        }

        var offering = found.Value;
        var now = clock.UtcNow;
        var before = offering.Status;
        if (command.Action == ClassOfferingAction.Publish && offering.Status == ClassOfferingStatus.Draft)
        {
            var ready = await catalogue.CheckAsync(offering, cancellationToken);
            if (ready.IsFailure)
            {
                return ready.Error!;
            }

            if (offering.TeacherUserId is { } teacher && !await catalogue.TeachesNowAsync(teacher, cancellationToken))
            {
                return ClassErrors.TeacherCannotTeach;
            }
        }

        var changed = command.Action switch
        {
            ClassOfferingAction.Publish => offering.Publish(now),
            ClassOfferingAction.Unpublish => offering.Unpublish(now),
            _ => offering.Archive(now),
        };
        if (changed.IsFailure)
        {
            return changed.Error!;
        }

        audit.Record("classes.offering_change", nameof(ClassOffering), offering.Id.ToString(), new { Status = before }, new { offering.Status });
        return await catalogue.ViewAsync(offering, false, cancellationToken);
    }
}

public sealed record ListClassOfferings(ClassActor As, ClassOfferingStatus? Status, ClassKind? Kind, Guid? TeacherUserId, string? Search)
    : IQuery<IReadOnlyList<ClassOfferingSummary>>;

internal sealed class ListClassOfferingsHandler(IClassOfferingRepository offerings, ClassAccess access, ClassCatalogue catalogue)
    : IQueryHandler<ListClassOfferings, IReadOnlyList<ClassOfferingSummary>>
{
    public async Task<Result<IReadOnlyList<ClassOfferingSummary>>> Handle(ListClassOfferings query, CancellationToken cancellationToken)
    {
        var allowed = access.Allowed(query.As);
        if (allowed.IsFailure)
        {
            return allowed.Error!;
        }

        var teacher = query.As == ClassActor.Teacher ? access.Me : query.TeacherUserId;
        var search = string.IsNullOrWhiteSpace(query.Search) ? null : query.Search.Trim();
        var found = await offerings.ListAsync(new ClassOfferingFilter(query.Status, query.Kind, teacher, search), cancellationToken);
        return Result.Success(await catalogue.SummariesAsync(found, cancellationToken));
    }
}

public sealed record GetClassOffering(ClassActor As, Guid Id) : IQuery<ClassOfferingView>;

internal sealed class GetClassOfferingHandler(ClassAccess access, ClassCatalogue catalogue) : IQueryHandler<GetClassOffering, ClassOfferingView>
{
    public async Task<Result<ClassOfferingView>> Handle(GetClassOffering query, CancellationToken cancellationToken)
    {
        var found = await access.FindAsync(query.As, query.Id, toChange: false, cancellationToken);
        return found.IsFailure ? found.Error! : await catalogue.ViewAsync(found.Value, false, cancellationToken);
    }
}

/// <summary>Published library resources a class can link as materials.</summary>
public sealed record ListClassMaterials(string? Search) : IQuery<IReadOnlyList<ClassMaterial>>;

internal sealed class ListClassMaterialsHandler(IClassMaterials materials) : IQueryHandler<ListClassMaterials, IReadOnlyList<ClassMaterial>>
{
    public async Task<Result<IReadOnlyList<ClassMaterial>>> Handle(ListClassMaterials query, CancellationToken cancellationToken) =>
        Result.Success<IReadOnlyList<ClassMaterial>>(
            (await materials.SearchAsync(string.IsNullOrWhiteSpace(query.Search) ? null : query.Search.Trim(), 50, cancellationToken))
                .Select(r => new ClassMaterial(r.Id, r.Reference, StoreCatalogue.Live(r).Title, r.Type, true)).ToList());
}

/// <summary>Who staff can put in front of a group class in the grade and subject.</summary>
public sealed record ListClassTeachers(int Grade, string? SubjectCode) : IQuery<IReadOnlyList<ClassTeacher>>;

internal sealed class ListClassTeachersHandler(IClassTeachers teachers, IClock clock) : IQueryHandler<ListClassTeachers, IReadOnlyList<ClassTeacher>>
{
    public async Task<Result<IReadOnlyList<ClassTeacher>>> Handle(ListClassTeachers query, CancellationToken cancellationToken) =>
        string.IsNullOrWhiteSpace(query.SubjectCode)
            ? Result.Success<IReadOnlyList<ClassTeacher>>([])
            : Result.Success(await teachers.QualifiedAsync(query.Grade, query.SubjectCode.Trim().ToLowerInvariant(), clock.UtcNow, cancellationToken));
}

// ---------------------------------------------------------------- learners and guardians

/// <summary>Classes open for booking: published, with a teacher who may teach now.</summary>
public sealed record BrowseClasses(ClassQuery Query, int Page, int Size) : IQuery<PagedResult<ClassOfferingSummary>>;

internal sealed class BrowseClassesHandler(IClassOfferingRepository offerings, ClassCatalogue catalogue, IClock clock) : IQueryHandler<BrowseClasses, PagedResult<ClassOfferingSummary>>
{
    public async Task<Result<PagedResult<ClassOfferingSummary>>> Handle(BrowseClasses query, CancellationToken cancellationToken)
    {
        var page = await offerings.BrowseAsync(query.Query.Normalised(), new PageRequest(query.Page, query.Size), clock.UtcNow, cancellationToken);
        var items = await catalogue.SummariesAsync(page.Items, cancellationToken);
        return new PagedResult<ClassOfferingSummary>(items, page.Page, page.Size, page.TotalItems);
    }
}

public sealed record GetClass(Guid Id) : IQuery<ClassOfferingView>;

internal sealed class GetClassHandler(IClassOfferingRepository offerings, ClassCatalogue catalogue, IClock clock) : IQueryHandler<GetClass, ClassOfferingView>
{
    public async Task<Result<ClassOfferingView>> Handle(GetClass query, CancellationToken cancellationToken) =>
        await offerings.FindOfferedAsync(query.Id, clock.UtcNow, cancellationToken) is { } offering
            ? await catalogue.ViewAsync(offering, true, cancellationToken)
            : ClassErrors.NotFound;
}
