using Phronesis.Application.Abstractions;
using Phronesis.Application.Identity;
using Phronesis.Domain.Common;
using Phronesis.Domain.Content;

namespace Phronesis.Application.Content;

// ---------------------------------------------------------------- ports

/// <summary>
/// What a signed file link allows: one version of one resource's document, in one mode, for one viewer (or
/// nobody signed in), until it expires. The link is the permission; it is checked again by its signature only.
/// </summary>
public sealed record FileTicket(Guid ResourceId, int Version, Guid? UserId, FileAccessMode Mode, int? Pages, DateTimeOffset ExpiresAt);

/// <summary>Signs and verifies file links, so files are reachable only through a link the API issued moments ago.</summary>
public interface IFileLinkSigner
{
    string Sign(FileTicket ticket);

    /// <summary>The ticket, or null if the token was tampered with, malformed or has expired.</summary>
    FileTicket? Verify(string token, DateTimeOffset now);
}

/// <summary>PDF work: checking uploads and producing the watermarked copies people receive.</summary>
public interface IPdfDocuments
{
    /// <summary>The number of pages, or a failure if the file isn't a PDF that can be read (damaged, or locked with a password).</summary>
    Result<int> CountPages(Stream pdf);

    /// <summary>A copy of the document, cut to its first <paramref name="pages"/> pages if given, with <paramref name="watermark"/> on every page.</summary>
    byte[] Watermark(Stream pdf, int? pages, string watermark);
}

public sealed record FileLink(string Url, DateTimeOffset ExpiresAt, FileAccessMode Mode, int? Pages);

/// <summary>A file ready to send: its bytes, type, the name to save it under, and whether to download or show it.</summary>
public sealed record OpenedFile(byte[] Content, string ContentType, string FileName, bool AsAttachment);

public static class ResourceFileErrors
{
    public static readonly Error NoFile = Error.NotFound("content.no_file", "This version has no document yet.");

    public static readonly Error Locked = Error.Forbidden("content.locked", "This resource is premium. Sign in with a plan that includes it to open it.");

    public static readonly Error LinkExpired = Error.NotFound("content.link_expired", "This link has expired. Open the resource again.");

    public static readonly Error Unreadable = Error.Failure(
        "content.pdf_unreadable", "This PDF can't be read. If it has a password, remove it and upload it again.");
}

/// <summary>Issues short-lived file links (5 minutes) and names the policy every resource document is stored under.</summary>
public sealed class FileLinks(IFileLinkSigner signer, IClock clock)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    /// <summary>Learning resource documents are PDFs, so every copy can carry a watermark and previews can be cut to pages.</summary>
    public static readonly UploadPolicy ResourceDocument = new("resources", 50 * 1024 * 1024, [UploadPolicy.Pdf]);

    public const string Route = "/api/v1/files/resources/";

    public FileLink Issue(Guid resourceId, int version, Guid? userId, FileAccessMode mode, int? pages)
    {
        var ticket = new FileTicket(resourceId, version, userId, mode, pages, clock.UtcNow.Add(Lifetime));
        return new FileLink(Route + signer.Sign(ticket), ticket.ExpiresAt, mode, pages);
    }
}

// ---------------------------------------------------------------- upload (author or content staff)

[Audited("content.file_upload")]
public sealed record UploadResourceFile(Guid Id, Stream Content, string FileName) : ICommand<ResourceDetail>;

internal sealed class UploadResourceFileHandler(ResourceEditing editing, IFileStorage storage, IPdfDocuments pdfs, IClock clock)
    : ICommandHandler<UploadResourceFile, ResourceDetail>
{
    public async Task<Result<ResourceDetail>> Handle(UploadResourceFile command, CancellationToken ct)
    {
        var found = await editing.Access.EditableAsync(editing.Repository, command.Id, ct);
        if (found.IsFailure)
        {
            return found.Error;
        }

        var resource = found.Value;
        if (!resource.IsEditable)
        {
            return ResourceErrors.NotEditable;
        }

        // Read once into memory (at most 50 MB): the page count needs a seekable copy, and storage checks type and size.
        using var buffer = new MemoryStream();
        await command.Content.CopyToAsync(buffer, ct);
        buffer.Position = 0;
        var stored = await storage.SaveAsync(buffer, command.FileName, FileLinks.ResourceDocument, ct);
        if (stored.IsFailure)
        {
            return stored.Error;
        }

        buffer.Position = 0;
        var pages = pdfs.CountPages(buffer);
        if (pages.IsFailure)
        {
            await storage.DeleteAsync(stored.Value.Key, ct);
            return pages.Error;
        }

        var name = Path.GetFileName(command.FileName ?? "document.pdf");
        name = name.Length > ResourceFile.MaxNameLength ? name[..ResourceFile.MaxNameLength] : name;
        var attached = resource.AttachFile(new ResourceFile(stored.Value.Key, name, stored.Value.SizeBytes, stored.Value.Sha256, pages.Value), clock.UtcNow);
        if (attached.IsFailure)
        {
            await storage.DeleteAsync(stored.Value.Key, ct);
            return attached.Error;
        }

        return await editing.SavedAsync("content.file_upload", resource, null,
            new { Version = resource.Working.Number, File = name, Pages = pages.Value, stored.Value.Sha256 }, ct);
    }
}

// ---------------------------------------------------------------- links

/// <summary>A link to a version's document for its author, content staff or a reviewer: the whole document, watermarked with their name.</summary>
public sealed record GetResourceFileLink(Guid Id, int? Version) : IQuery<FileLink>;

internal sealed class GetResourceFileLinkHandler(IResourceRepository repository, ContentAccess access, FileLinks links) : IQueryHandler<GetResourceFileLink, FileLink>
{
    public async Task<Result<FileLink>> Handle(GetResourceFileLink query, CancellationToken cancellationToken)
    {
        var resource = await repository.FindAsync(query.Id, cancellationToken);
        var reviewer = access.IsReviewer && resource?.Versions.Any(v => v.SubmittedAt is not null) == true;
        if (resource is null || !(access.IsStaff || reviewer || resource.AuthorUserId == access.UserId))
        {
            return ContentErrors.NotFound;
        }

        var version = query.Version is { } n ? resource.Versions.FirstOrDefault(v => v.Number == n) : resource.Working;
        if (version?.File is null)
        {
            return ResourceFileErrors.NoFile;
        }

        var mode = Resource.IsDownloadable(resource.Type) ? FileAccessMode.Download : FileAccessMode.View;
        return links.Issue(resource.Id, version.Number, access.UserId, mode, null);
    }
}

/// <summary>
/// A link to a published resource's document for whoever is looking: the whole document if they may open it
/// (downloadable for worksheets), its preview pages if that is all they may see, or nothing if it is locked.
/// </summary>
public sealed record GetLibraryFileLink(Guid Id) : IQuery<FileLink>;

internal sealed class GetLibraryFileLinkHandler(IResourceReader reader, ResourceAccessPolicy policy, FileLinks links, ICurrentUser user)
    : IQueryHandler<GetLibraryFileLink, FileLink>
{
    public async Task<Result<FileLink>> Handle(GetLibraryFileLink query, CancellationToken cancellationToken)
    {
        var published = await reader.GetPublishedAsync(query.Id, cancellationToken);
        if (published is null)
        {
            return ContentErrors.NotFound;
        }

        var decision = await policy.DecideAsync(published.Access, published.Author.Id, published.PreviewPages, published.PreviewSeconds, cancellationToken);
        if (decision is null)
        {
            return ContentErrors.NotFound;
        }

        if (Resource.IsVideo(published.Type))
        {
            return ResourceFileErrors.NoFile;
        }

        return decision.Mode switch
        {
            AccessMode.Full => links.Issue(published.Id, published.Version, user.UserId,
                Resource.IsDownloadable(published.Type) ? FileAccessMode.Download : FileAccessMode.View, null),
            AccessMode.Preview when decision.PreviewPages is { } pages => links.Issue(published.Id, published.Version, user.UserId, FileAccessMode.Preview, pages),
            _ => ResourceFileErrors.Locked,
        };
    }
}

// ---------------------------------------------------------------- opening a link

/// <summary>
/// Opens a signed link: produces the watermarked copy (cut to the preview pages if that is all the link allows)
/// and records the access. A command, because every opening is logged.
/// </summary>
public sealed record OpenResourceFile(string Token) : ICommand<OpenedFile>;

internal sealed class OpenResourceFileHandler(
    IFileLinkSigner signer,
    IResourceRepository repository,
    IFileStorage storage,
    IPdfDocuments pdfs,
    IIdentityRepository identity,
    IRequestContext request,
    IClock clock) : ICommandHandler<OpenResourceFile, OpenedFile>
{
    public async Task<Result<OpenedFile>> Handle(OpenResourceFile command, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var ticket = signer.Verify(command.Token, now);
        if (ticket is null)
        {
            return ResourceFileErrors.LinkExpired;
        }

        var resource = await repository.FindAsync(ticket.ResourceId, ct);
        var version = resource?.Versions.FirstOrDefault(v => v.Number == ticket.Version);
        if (resource is null || version?.File is not { } file)
        {
            return ResourceFileErrors.NoFile;
        }

        await using var original = await storage.OpenReadAsync(file.Key, ct);
        if (original is null)
        {
            return ResourceFileErrors.NoFile;
        }

        var viewer = ticket.UserId is { } id ? await identity.FindUserAsync(id, ct) : null;
        var mark = ticket.Mode == FileAccessMode.Preview || viewer is null
            ? $"Preview from Phronesis - {resource.Reference}"
            : $"Licensed to {viewer.DisplayName} ({viewer.Id.ToString()[..8]}) - {now:d MMM yyyy} - Phronesis {resource.Reference} - Do not share";
        var pages = ticket.Mode == FileAccessMode.Preview ? ticket.Pages : null;
        var content = pdfs.Watermark(original, pages, mark);

        repository.Add(ResourceFileAccess.Record(resource.Id, version.Number, ticket.UserId, ticket.Mode, pages, request.IpAddress, now));
        var baseName = Path.GetFileNameWithoutExtension(file.Name);
        var name = ticket.Mode == FileAccessMode.Preview ? $"{baseName} (preview).pdf" : $"{baseName}.pdf";
        return new OpenedFile(content, "application/pdf", name, ticket.Mode == FileAccessMode.Download);
    }
}
