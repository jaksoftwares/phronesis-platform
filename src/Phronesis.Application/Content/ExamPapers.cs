using Phronesis.Application.Abstractions;
using Phronesis.Domain.Common;
using Phronesis.Domain.Content;

namespace Phronesis.Application.Content;

/// <summary>A paper's marking scheme, as shown on the paper.</summary>
public sealed record MarkingSchemeLink(Guid Id, string Reference, string Title);

/// <summary>The rights evidence on file: its name and when it was added. Opened only by content staff.</summary>
public sealed record RightsEvidenceView(string Name, DateTimeOffset UploadedAt);

/// <summary>A stored file to stream as it is (rights evidence is never watermarked or shown to learners).</summary>
public sealed record StoredDocument(string Key, string ContentType, string FileName);

public static class ExamPaperPolicies
{
    /// <summary>Permission letters and licences: PDFs or photos of them.</summary>
    public static readonly UploadPolicy RightsEvidence = new("rights", 10 * 1024 * 1024, [UploadPolicy.Pdf, UploadPolicy.Png, UploadPolicy.Jpeg]);
}

/// <summary>Records a past paper's or exam's details (P5.7). The author or content staff, while the paper can be edited.</summary>
[Audited("content.exam_set")]
public sealed record SetResourceExam(Guid Id, ExamKind Kind, int Year, int? Term, int? PaperNumber, int DurationMinutes, int TotalMarks, string? Source)
    : ICommand<ResourceDetail>;

internal sealed class SetResourceExamHandler(ResourceEditing editing, IClock clock) : ICommandHandler<SetResourceExam, ResourceDetail>
{
    public async Task<Result<ResourceDetail>> Handle(SetResourceExam command, CancellationToken ct)
    {
        var found = await editing.Access.EditableAsync(editing.Repository, command.Id, ct);
        if (found.IsFailure)
        {
            return found.Error;
        }

        var exam = ExamDetails.Create(command.Kind, command.Year, command.Term, command.PaperNumber, command.DurationMinutes, command.TotalMarks, command.Source, clock.UtcNow);
        if (exam.IsFailure)
        {
            return exam.Error;
        }

        var resource = found.Value;
        var before = resource.Exam;
        var set = resource.SetExam(exam.Value);
        return set.IsFailure ? set.Error : await editing.SavedAsync("content.exam_set", resource, before, resource.Exam, ct);
    }
}

/// <summary>Links a paper to its marking scheme (a marking scheme resource), or unlinks it. Content staff.</summary>
[Audited("content.marking_scheme_link")]
public sealed record LinkMarkingScheme(Guid Id, Guid? MarkingSchemeId) : ICommand<ResourceDetail>;

internal sealed class LinkMarkingSchemeHandler(ResourceEditing editing) : ICommandHandler<LinkMarkingScheme, ResourceDetail>
{
    public async Task<Result<ResourceDetail>> Handle(LinkMarkingScheme command, CancellationToken ct)
    {
        var resource = await editing.Repository.FindAsync(command.Id, ct);
        if (resource is null || !editing.Access.IsStaff)
        {
            return ContentErrors.NotFound;
        }

        if (command.MarkingSchemeId is { } schemeId)
        {
            var scheme = await editing.Repository.FindAsync(schemeId, ct);
            if (scheme is null || scheme.Type != ResourceType.MarkingScheme || scheme.Status == ResourceStatus.Archived)
            {
                return ContentErrors.Invalid("markingSchemeId", "Choose a marking scheme resource that hasn't been withdrawn.");
            }
        }

        var before = resource.MarkingSchemeId;
        var linked = resource.LinkMarkingScheme(command.MarkingSchemeId);
        return linked.IsFailure
            ? linked.Error
            : await editing.SavedAsync("content.marking_scheme_link", resource, new { MarkingSchemeId = before }, new { resource.MarkingSchemeId }, ct);
    }
}

/// <summary>Attaches proof of the right to use a resource, e.g. a signed permission letter (O-18). Content staff.</summary>
[Audited("content.rights_evidence")]
public sealed record UploadRightsEvidence(Guid Id, Stream Content, string FileName) : ICommand<ResourceDetail>;

internal sealed class UploadRightsEvidenceHandler(ResourceEditing editing, IFileStorage storage, IClock clock) : ICommandHandler<UploadRightsEvidence, ResourceDetail>
{
    public async Task<Result<ResourceDetail>> Handle(UploadRightsEvidence command, CancellationToken ct)
    {
        var resource = await editing.Repository.FindAsync(command.Id, ct);
        if (resource is null || !editing.Access.IsStaff)
        {
            return ContentErrors.NotFound;
        }

        var stored = await storage.SaveAsync(command.Content, command.FileName, ExamPaperPolicies.RightsEvidence, ct);
        if (stored.IsFailure)
        {
            return stored.Error;
        }

        var name = Path.GetFileName(command.FileName ?? "evidence");
        name = name.Length > ResourceFile.MaxNameLength ? name[..ResourceFile.MaxNameLength] : name;
        resource.AttachRightsEvidence(new RightsEvidence(stored.Value.Key, name, stored.Value.ContentType, clock.UtcNow, editing.Access.UserId));
        return await editing.SavedAsync("content.rights_evidence", resource, null, new { File = name, stored.Value.Sha256 }, ct);
    }
}

/// <summary>Opens the rights evidence. Content staff; every opening is audited.</summary>
[Audited("content.rights_evidence_open")]
public sealed record OpenRightsEvidence(Guid Id) : ICommand<StoredDocument>;

internal sealed class OpenRightsEvidenceHandler(IResourceRepository repository, ContentAccess access, IAuditTrail audit) : ICommandHandler<OpenRightsEvidence, StoredDocument>
{
    public async Task<Result<StoredDocument>> Handle(OpenRightsEvidence command, CancellationToken ct)
    {
        var resource = await repository.FindAsync(command.Id, ct);
        if (resource is null || !access.IsStaff)
        {
            return ContentErrors.NotFound;
        }

        if (resource.Evidence is not { } evidence)
        {
            return Error.NotFound("content.no_rights_evidence", "No rights evidence has been added for this resource.");
        }

        audit.Record("content.rights_evidence_open", "Resource", resource.Id.ToString(), null, new { evidence.Name });
        return new StoredDocument(evidence.Key, evidence.ContentType, evidence.Name);
    }
}
