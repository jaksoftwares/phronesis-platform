using Phronesis.Api.Authorization;
using Phronesis.Api.Errors;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Classes;
using Phronesis.Application.Features;
using Phronesis.Domain.Classes;

namespace Phronesis.Api.Endpoints.Classes;

/// <param name="Kind">One-to-one (a learner with this teacher) or group (2 to 25 learners).</param>
/// <param name="SubjectCode">A subject offered in the grade.</param>
/// <param name="TopicIds">Up to 5 sub-strands of the grade and subject; none for the whole subject.</param>
/// <param name="Capacity">Learners per session: 1 for a one-to-one class, 2 to 25 for a group class.</param>
/// <param name="DurationMinutes">30 to 180 minutes, in steps of 15.</param>
/// <param name="MaterialIds">Up to 20 published library resources (not marking schemes or teachers' resources).</param>
/// <param name="TeacherUserId">An active teacher approved for the grade and subject. Required for one-to-one classes; a group class needs one before it is published.</param>
public sealed record SaveClassOfferingRequest(
    ClassKind Kind, string Title, string? Description, int Grade, string SubjectCode, IReadOnlyList<Guid>? TopicIds, int Capacity, int DurationMinutes,
    IReadOnlyList<Guid>? MaterialIds, Guid? TeacherUserId);

/// <param name="TopicIds">Up to 5 sub-strands of the grade and subject; none for the whole subject.</param>
/// <param name="DurationMinutes">30 to 180 minutes, in steps of 15.</param>
/// <param name="MaterialIds">Up to 20 published library resources (not marking schemes or teachers' resources).</param>
public sealed record SaveMyClassOfferingRequest(
    string Title, string? Description, int Grade, string SubjectCode, IReadOnlyList<Guid>? TopicIds, int DurationMinutes, IReadOnlyList<Guid>? MaterialIds);

/// <summary>
/// Class offerings (P8.1, O-05): staff set up one-to-one and group classes and assign approved teachers; active
/// teachers offer their own one-to-one classes in the grades and subjects they are approved for; signed-in learners
/// and guardians find published classes whose teacher may teach now. Booking follows in P8.3.
/// </summary>
internal sealed class ClassEndpoints : IEndpointModule
{
    private static readonly (string Path, ClassOfferingAction Action, string Summary)[] Actions =
    [
        ("publish", ClassOfferingAction.Publish, "Open a class for booking, once its teacher, curriculum and materials still hold"),
        ("unpublish", ClassOfferingAction.Unpublish, "Take a class out of discovery and booking, back to draft"),
        ("archive", ClassOfferingAction.Archive, "Stop offering a class for good"),
    ];

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        MapStaff(api);
        MapTeacher(api);

        var classes = api.MapGroup("/classes")
            .WithTags("Classes")
            .RequireAuthorization(Policies.Authenticated)
            .RequireFeature(Features.Classes);

        classes.MapGet("/", async (int? grade, string? subject, ClassKind? kind, Guid? teacherUserId, int? page, int? size,
                IQueryHandler<BrowseClasses, PagedResult<ClassOfferingSummary>> handler, CancellationToken ct) =>
                (await handler.Handle(new BrowseClasses(new ClassQuery(grade, subject, kind, teacherUserId), page ?? 1, size ?? PageRequest.DefaultSize), ct)).ToPage())
            .WithName("BrowseClasses")
            .WithSummary("Published classes whose teacher may teach now, newest first, by grade, subject, kind and teacher")
            .Produces<PageEnvelope<ClassOfferingSummary>>();

        classes.MapGet("/{id:guid}", async (Guid id, IQueryHandler<GetClass, ClassOfferingView> handler, CancellationToken ct) =>
                (await handler.Handle(new GetClass(id), ct)).ToOk())
            .WithName("GetClass")
            .WithSummary("A published class: what it covers, how long it runs, its teacher and its materials")
            .Produces<ClassOfferingView>()
            .ProducesProblem(StatusCodes.Status404NotFound);
    }

    private static void MapStaff(IEndpointRouteBuilder api)
    {
        var admin = api.MapGroup("/admin/classes")
            .WithTags("Staff Console: classes")
            .RequireFeature(Features.Classes)
            .RequirePermission(Permissions.Classes.Manage);

        admin.MapGet("/", async (ClassOfferingStatus? status, ClassKind? kind, Guid? teacherUserId, string? search,
                IQueryHandler<ListClassOfferings, IReadOnlyList<ClassOfferingSummary>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListClassOfferings(ClassActor.Staff, status, kind, teacherUserId, search), ct)).ToOk())
            .WithName("ListClassOfferings")
            .WithSummary("Every class, newest first, by status, kind, teacher and words in the title")
            .Produces<IReadOnlyList<ClassOfferingSummary>>();

        admin.MapPost("/", async (SaveClassOfferingRequest body, ICommandHandler<CreateClassOffering, ClassOfferingView> handler, CancellationToken ct) =>
                (await handler.Handle(new CreateClassOffering(
                    ClassActor.Staff, body.Kind, body.Title, body.Description, body.Grade, body.SubjectCode, body.TopicIds, body.Capacity, body.DurationMinutes,
                    body.MaterialIds, body.TeacherUserId), ct)).ToOk())
            .WithName("CreateClassOffering")
            .WithSummary("Create a one-to-one or group class as a draft")
            .Produces<ClassOfferingView>()
            .ProducesValidationProblem();

        admin.MapGet("/materials", async (string? search, IQueryHandler<ListClassMaterials, IReadOnlyList<ClassMaterial>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListClassMaterials(search), ct)).ToOk())
            .WithName("ListClassMaterials")
            .WithSummary("Published library resources a class can link, by words in the title or reference")
            .Produces<IReadOnlyList<ClassMaterial>>();

        admin.MapGet("/teachers", async (int grade, string? subject, IQueryHandler<ListClassTeachers, IReadOnlyList<ClassTeacher>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListClassTeachers(grade, subject), ct)).ToOk())
            .WithName("ListClassTeachers")
            .WithSummary("Teachers who can take a group class in the grade and subject: active, approved for it, with a current Teacher Arena licence")
            .Produces<IReadOnlyList<ClassTeacher>>();

        admin.MapGet("/{id:guid}", async (Guid id, IQueryHandler<GetClassOffering, ClassOfferingView> handler, CancellationToken ct) =>
                (await handler.Handle(new GetClassOffering(ClassActor.Staff, id), ct)).ToOk())
            .WithName("GetClassOffering")
            .WithSummary("A class with its teacher, sub-strands and materials (withdrawn materials marked)")
            .Produces<ClassOfferingView>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        admin.MapPut("/{id:guid}", async (Guid id, SaveClassOfferingRequest body, ICommandHandler<UpdateClassOffering, ClassOfferingView> handler, CancellationToken ct) =>
                (await handler.Handle(new UpdateClassOffering(
                    ClassActor.Staff, id, body.Title, body.Description, body.Grade, body.SubjectCode, body.TopicIds, body.Capacity, body.DurationMinutes,
                    body.MaterialIds, body.TeacherUserId), ct)).ToOk())
            .WithName("UpdateClassOffering")
            .WithSummary("Change a class; for a group class, also its teacher (a published one keeps a teacher). Kind can't change.")
            .Produces<ClassOfferingView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        foreach (var (path, action, summary) in Actions)
        {
            admin.MapPost($"/{{id:guid}}/{path}", async (Guid id, ICommandHandler<ChangeClassOffering, ClassOfferingView> handler, CancellationToken ct) =>
                    (await handler.Handle(new ChangeClassOffering(ClassActor.Staff, id, action), ct)).ToOk())
                .WithName($"{char.ToUpperInvariant(path[0])}{path[1..]}ClassOffering")
                .WithSummary(summary)
                .Produces<ClassOfferingView>()
                .ProducesValidationProblem()
                .ProducesProblem(StatusCodes.Status404NotFound)
                .ProducesProblem(StatusCodes.Status409Conflict);
        }
    }

    private static void MapTeacher(IEndpointRouteBuilder api)
    {
        var mine = api.MapGroup("/teacher/classes")
            .WithTags("Teacher Arena: my classes")
            .RequireFeature(Features.Classes)
            .RequirePermission(Permissions.Teaching.Classes);

        mine.MapGet("/", async (ClassOfferingStatus? status, ClassKind? kind, string? search,
                IQueryHandler<ListClassOfferings, IReadOnlyList<ClassOfferingSummary>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListClassOfferings(ClassActor.Teacher, status, kind, null, search), ct)).ToOk())
            .WithName("ListMyClassOfferings")
            .WithSummary("The classes you teach: your one-to-one classes and group classes you are assigned to")
            .Produces<IReadOnlyList<ClassOfferingSummary>>();

        mine.MapPost("/", async (SaveMyClassOfferingRequest body, ICommandHandler<CreateClassOffering, ClassOfferingView> handler, CancellationToken ct) =>
                (await handler.Handle(new CreateClassOffering(
                    ClassActor.Teacher, ClassKind.OneToOne, body.Title, body.Description, body.Grade, body.SubjectCode, body.TopicIds, 1, body.DurationMinutes,
                    body.MaterialIds, null), ct)).ToOk())
            .WithName("CreateMyClassOffering")
            .WithSummary("Offer a one-to-one class in a grade and subject you are approved to teach, as a draft")
            .Produces<ClassOfferingView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict);

        mine.MapGet("/materials", async (string? search, IQueryHandler<ListClassMaterials, IReadOnlyList<ClassMaterial>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListClassMaterials(search), ct)).ToOk())
            .WithName("ListMyClassMaterials")
            .WithSummary("Published library resources your class can link, by words in the title or reference")
            .Produces<IReadOnlyList<ClassMaterial>>();

        mine.MapGet("/{id:guid}", async (Guid id, IQueryHandler<GetClassOffering, ClassOfferingView> handler, CancellationToken ct) =>
                (await handler.Handle(new GetClassOffering(ClassActor.Teacher, id), ct)).ToOk())
            .WithName("GetMyClassOffering")
            .WithSummary("A class you teach")
            .Produces<ClassOfferingView>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        mine.MapPut("/{id:guid}", async (Guid id, SaveMyClassOfferingRequest body, ICommandHandler<UpdateClassOffering, ClassOfferingView> handler, CancellationToken ct) =>
                (await handler.Handle(new UpdateClassOffering(
                    ClassActor.Teacher, id, body.Title, body.Description, body.Grade, body.SubjectCode, body.TopicIds, 1, body.DurationMinutes, body.MaterialIds, null), ct)).ToOk())
            .WithName("UpdateMyClassOffering")
            .WithSummary("Change one of your one-to-one classes")
            .Produces<ClassOfferingView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        foreach (var (path, action, summary) in Actions)
        {
            mine.MapPost($"/{{id:guid}}/{path}", async (Guid id, ICommandHandler<ChangeClassOffering, ClassOfferingView> handler, CancellationToken ct) =>
                    (await handler.Handle(new ChangeClassOffering(ClassActor.Teacher, id, action), ct)).ToOk())
                .WithName($"{char.ToUpperInvariant(path[0])}{path[1..]}MyClassOffering")
                .WithSummary(summary.Replace("a class", "your one-to-one class", StringComparison.Ordinal))
                .Produces<ClassOfferingView>()
                .ProducesValidationProblem()
                .ProducesProblem(StatusCodes.Status404NotFound)
                .ProducesProblem(StatusCodes.Status409Conflict);
        }
    }
}
