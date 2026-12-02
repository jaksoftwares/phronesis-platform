using Phronesis.Api.Authorization;
using Phronesis.Api.Errors;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Content;
using Phronesis.Application.Features;
using Phronesis.Domain.Content;

namespace Phronesis.Api.Endpoints.Content;

public sealed record CreateResourceRequest(ResourceType Type, string Title, string? Description);

public sealed record UpdateResourceRequest(ResourceType Type, string Title, string? Description);

/// <param name="Subjects">Subject codes, e.g. <c>mathematics</c>.</param>
/// <param name="Topics">Sub-strand IDs.</param>
/// <param name="Objectives">Learning-outcome IDs.</param>
public sealed record ClassifyResourceRequest(
    IReadOnlyList<int>? Grades, IReadOnlyList<string>? Subjects, IReadOnlyList<Guid>? Topics, IReadOnlyList<Guid>? Objectives, IReadOnlyList<string>? Tags);

public sealed record SetLicenceRequest(LicenceType Type, string RightsHolder, string? Reference, DateOnly? ExpiresOn);

/// <summary>
/// Learning resources. Teachers work on their own drafts under <c>/me/resources</c> (released with the
/// <c>contributions</c> module); content staff see and manage every resource under <c>/admin/resources</c>.
/// Both share the same rules; every change is audited.
/// </summary>
internal sealed class ResourceEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        var mine = api.MapGroup("/me/resources")
            .WithTags("Teacher Arena: my resources")
            .RequireFeature(Features.Contributions)
            .RequirePermission(Permissions.Content.Contribute);

        mine.MapGet("/", async (ResourceStatus? status, int? page, int? size, IQueryHandler<ListMyResources, PagedResult<ResourceSummary>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListMyResources(status, page ?? 1, size ?? PageRequest.DefaultSize), ct)).ToPage())
            .WithName("ListMyResources")
            .WithSummary("Your resources, most recently changed first")
            .Produces<PageEnvelope<ResourceSummary>>();

        MapShared(mine, "My");

        var admin = api.MapGroup("/admin/resources")
            .WithTags("Staff Console: resources")
            .RequirePermission(Permissions.Content.Manage);

        admin.MapGet("/", async (ResourceStatus? status, ResourceType? type, int? grade, string? subject, string? search, int? page, int? size,
                IQueryHandler<ListResources, PagedResult<ResourceSummary>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListResources(status, type, grade, subject, search, page ?? 1, size ?? PageRequest.DefaultSize), ct)).ToPage())
            .WithName("ListResources")
            .WithSummary("Every resource, most recently changed first; filter by status, type, grade or subject, or search titles and references")
            .Produces<PageEnvelope<ResourceSummary>>();

        MapShared(admin, string.Empty);

        admin.MapPut("/{id:guid}/licence", async (Guid id, SetLicenceRequest body, ICommandHandler<SetResourceLicence, ResourceDetail> handler, CancellationToken ct) =>
                (await handler.Handle(new SetResourceLicence(id, body.Type, body.RightsHolder, body.Reference, body.ExpiresOn), ct)).ToOk())
            .WithName("SetResourceLicence")
            .WithSummary("Record who holds the rights and on what terms Phronesis uses the resource")
            .Produces<ResourceDetail>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
    }

    /// <summary>The endpoints teachers and staff share; <paramref name="prefix"/> keeps operation names unique.</summary>
    private static void MapShared(RouteGroupBuilder group, string prefix)
    {
        group.MapPost("/", async (CreateResourceRequest body, ICommandHandler<CreateResource, ResourceDetail> handler, HttpContext http, CancellationToken ct) =>
                (await handler.Handle(new CreateResource(body.Type, body.Title, body.Description), ct)).ToCreated(r => $"{http.Request.Path.Value!.TrimEnd('/')}/{r.Id}"))
            .WithName($"Create{prefix}Resource")
            .WithSummary("Start a resource as a draft (version 1)")
            .Produces<ResourceDetail>(StatusCodes.Status201Created)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapGet("/{id:guid}", async (Guid id, IQueryHandler<GetResource, ResourceDetail> handler, CancellationToken ct) =>
                (await handler.Handle(new GetResource(id), ct)).ToOk())
            .WithName($"Get{prefix}Resource")
            .WithSummary("A resource with its classification, licence and versions")
            .Produces<ResourceDetail>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPut("/{id:guid}", async (Guid id, UpdateResourceRequest body, ICommandHandler<UpdateResource, ResourceDetail> handler, CancellationToken ct) =>
                (await handler.Handle(new UpdateResource(id, body.Type, body.Title, body.Description), ct)).ToOk())
            .WithName($"Update{prefix}Resource")
            .WithSummary("Change a draft's type, title and description")
            .Produces<ResourceDetail>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPut("/{id:guid}/classification", async (Guid id, ClassifyResourceRequest body, ICommandHandler<ClassifyResource, ResourceDetail> handler, CancellationToken ct) =>
                (await handler.Handle(new ClassifyResource(id, body.Grades ?? [], body.Subjects ?? [], body.Topics ?? [], body.Objectives ?? [], body.Tags ?? []), ct)).ToOk())
            .WithName($"Classify{prefix}Resource")
            .WithSummary("Place a draft in the curriculum (grades, subjects, sub-strands, learning outcomes) and tag it")
            .Produces<ResourceDetail>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPost("/{id:guid}/archive", async (Guid id, ICommandHandler<ArchiveResource, ResourceDetail> handler, CancellationToken ct) =>
                (await handler.Handle(new ArchiveResource(id), ct)).ToOk())
            .WithName($"Archive{prefix}Resource")
            .WithSummary("Withdraw a draft. It is kept, never deleted")
            .Produces<ResourceDetail>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
    }
}
