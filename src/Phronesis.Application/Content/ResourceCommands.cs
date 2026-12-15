using Phronesis.Application.Abstractions;
using Phronesis.Application.Academic;
using Phronesis.Application.Identity;
using Phronesis.Domain.Common;
using Phronesis.Domain.Content;

namespace Phronesis.Application.Content;

/// <summary>Shared steps: record the audit entry and the contribution, and answer with the saved resource.</summary>
internal sealed class ResourceEditing(IResourceRepository repository, IResourceReader reader, ContentAccess access, IAuditTrail audit, IUnitOfWork unitOfWork, IClock clock)
{
    public IResourceRepository Repository => repository;

    public ContentAccess Access => access;

    public async Task<Result<ResourceDetail>> SavedAsync(string action, Resource resource, object? before, object? after, CancellationToken ct)
    {
        audit.Record(action, "Resource", resource.Id.ToString(), before, after);
        if (resource.IsWorkedOnBy(access.UserId))
        {
            // Attribution: who on the resource's team changed what, kept after co-authors leave.
            repository.Add(ResourceContribution.Record(resource.Id, access.UserId, action, resource.Working.Number, clock.UtcNow));
        }

        await unitOfWork.FlushAsync(ct);
        return await reader.GetAsync(resource.Id, ct) is { } detail ? detail : ContentErrors.NotFound;
    }
}

// ---------------------------------------------------------------- create and describe

[Audited("content.resource_create")]
public sealed record CreateResource(ResourceType Type, string Title, string? Description) : ICommand<ResourceDetail>;

internal sealed class CreateResourceHandler(ResourceEditing editing, IIdentityRepository identity, IClock clock) : ICommandHandler<CreateResource, ResourceDetail>
{
    public async Task<Result<ResourceDetail>> Handle(CreateResource command, CancellationToken ct)
    {
        var access = editing.Access;
        var allowed = await access.CanContributeAsync(ct);
        if (allowed.IsFailure)
        {
            return allowed.Error;
        }

        var licence = await AuthorLicence.ForAsync(access, identity, ct);
        if (licence.IsFailure)
        {
            return licence.Error;
        }

        var created = Resource.Draft(access.UserId, command.Type, command.Title, command.Description, licence.Value, clock.UtcNow);
        if (created.IsFailure)
        {
            return created.Error;
        }

        editing.Repository.Add(created.Value);
        return await editing.SavedAsync("content.resource_create", created.Value, null,
            new { created.Value.Type, created.Value.Title, Licence = created.Value.LicenceType }, ct);
    }
}

[Audited("content.resource_update")]
public sealed record UpdateResource(Guid Id, ResourceType Type, string Title, string? Description) : ICommand<ResourceDetail>;

internal sealed class UpdateResourceHandler(ResourceEditing editing) : ICommandHandler<UpdateResource, ResourceDetail>
{
    public async Task<Result<ResourceDetail>> Handle(UpdateResource command, CancellationToken ct)
    {
        var found = await editing.Access.EditableAsync(editing.Repository, command.Id, ct);
        if (found.IsFailure)
        {
            return found.Error;
        }

        var resource = found.Value;
        var before = new { resource.Type, resource.Title, resource.Description };
        var described = resource.Describe(command.Type, command.Title, command.Description);
        return described.IsFailure
            ? described.Error
            : await editing.SavedAsync("content.resource_update", resource, before, new { resource.Type, resource.Title, resource.Description }, ct);
    }
}

// ---------------------------------------------------------------- classification

/// <summary>
/// Places the resource in the curriculum. Each subject must be offered in at least one of the grades; each
/// sub-strand must belong to a chosen grade and subject; each learning outcome to a chosen sub-strand.
/// Archived curriculum items can't be chosen.
/// </summary>
[Audited("content.resource_classify")]
public sealed record ClassifyResource(
    Guid Id, IReadOnlyList<int> Grades, IReadOnlyList<string> Subjects, IReadOnlyList<Guid> Topics, IReadOnlyList<Guid> Objectives, IReadOnlyList<string> Tags)
    : ICommand<ResourceDetail>;

internal sealed class ClassifyResourceHandler(ResourceEditing editing, CurriculumPlacement curriculum) : ICommandHandler<ClassifyResource, ResourceDetail>
{
    public async Task<Result<ResourceDetail>> Handle(ClassifyResource command, CancellationToken ct)
    {
        var found = await editing.Access.EditableAsync(editing.Repository, command.Id, ct);
        if (found.IsFailure)
        {
            return found.Error;
        }

        var placement = CurriculumPlacement.Tidy(command.Grades, command.Subjects, command.Topics, command.Objectives);
        var checkedPlaces = await curriculum.CheckAsync(placement, ct);
        if (checkedPlaces.IsFailure)
        {
            return checkedPlaces.Error;
        }

        var resource = found.Value;
        var before = new { resource.Grades, resource.SubjectCodes, resource.TopicIds, resource.ObjectiveIds, resource.Tags };
        var classified = resource.Classify(placement.Grades, placement.Subjects, placement.Topics, placement.Objectives, command.Tags ?? []);
        return classified.IsFailure
            ? classified.Error
            : await editing.SavedAsync("content.resource_classify", resource, before,
                new { resource.Grades, resource.SubjectCodes, resource.TopicIds, resource.ObjectiveIds, resource.Tags }, ct);
    }
}

// ---------------------------------------------------------------- licence and archiving (content staff)

/// <summary>Records who holds the rights and on what terms Phronesis uses the resource. Content staff only.</summary>
[Audited("content.licence_set")]
public sealed record SetResourceLicence(Guid Id, LicenceType Type, string RightsHolder, string? Reference, DateOnly? ExpiresOn) : ICommand<ResourceDetail>;

internal sealed class SetResourceLicenceHandler(ResourceEditing editing) : ICommandHandler<SetResourceLicence, ResourceDetail>
{
    public async Task<Result<ResourceDetail>> Handle(SetResourceLicence command, CancellationToken ct)
    {
        if (!editing.Access.IsStaff)
        {
            return ContentErrors.NotFound;
        }

        var found = await editing.Access.EditableAsync(editing.Repository, command.Id, ct);
        if (found.IsFailure)
        {
            return found.Error;
        }

        var licence = ResourceLicence.Create(command.Type, command.RightsHolder, command.Reference, command.ExpiresOn);
        if (licence.IsFailure)
        {
            return licence.Error;
        }

        var resource = found.Value;
        var before = resource.Licence;
        var set = resource.SetLicence(licence.Value);
        return set.IsFailure ? set.Error : await editing.SavedAsync("content.licence_set", resource, before, resource.Licence, ct);
    }
}

/// <summary>
/// Withdraws a resource. Its author may withdraw it until it is first published; after that only content staff
/// can, which also takes it out of the library. Kept, never deleted.
/// </summary>
[Audited("content.resource_archive")]
public sealed record ArchiveResource(Guid Id) : ICommand<ResourceDetail>;

internal sealed class ArchiveResourceHandler(ResourceEditing editing, IClock clock) : ICommandHandler<ArchiveResource, ResourceDetail>
{
    public async Task<Result<ResourceDetail>> Handle(ArchiveResource command, CancellationToken ct)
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

        if (!editing.Access.IsStaff && resource.PublishedVersion is not null)
        {
            return ResourceErrors.WrongState("is published; ask a content manager to withdraw it");
        }

        var before = new { resource.Status };
        var archived = resource.Archive(clock.UtcNow);
        return archived.IsFailure
            ? archived.Error
            : await editing.SavedAsync("content.resource_archive", resource, before, new { resource.Status }, ct);
    }
}
