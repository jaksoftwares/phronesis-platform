using Microsoft.AspNetCore.Mvc;
using Phronesis.Api.Authorization;
using Phronesis.Api.Errors;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Content;
using Phronesis.Application.Features;
using Phronesis.Domain.Common;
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

public sealed record SubmitResourceRequest(string? ChangeNote);

/// <param name="PreviewPages">Premium documents: opening pages anyone may see. Premium videos preview through their preview clip.</param>
public sealed record SetAccessRequest(AccessLevel Access, int? PreviewPages);

/// <param name="Kind">The lesson video, or the short preview clip of a premium one.</param>
public sealed record StartVideoUploadRequest(VideoKind Kind);

public sealed record FeaturedRequest(bool Featured);

/// <param name="Source">Who set the paper, e.g. Nakuru County; required for mocks and county or zonal papers.</param>
public sealed record ExamRequest(ExamKind Kind, int Year, int? Term, int? PaperNumber, int DurationMinutes, int TotalMarks, string? Source);

public sealed record MarkingSchemeRequest(Guid? MarkingSchemeId);

/// <param name="ReplyTo">The comment this answers, if any.</param>
public sealed record CommentRequest(string Body, Guid? ReplyTo);

/// <param name="Email">The email the teacher signs in with.</param>
public sealed record AddCoAuthorRequest(string Email);

/// <param name="PublishAt">When to publish; leave it out to publish now.</param>
public sealed record PublishResourceRequest(DateTimeOffset? PublishAt);

public sealed record ChecksRequest(IReadOnlyList<ContentCheck> Checks);

public sealed record RequestChangesRequest(string Message);

/// <param name="Publish">Publish it now as well.</param>
/// <param name="PublishAt">Or schedule it for this time.</param>
public sealed record ApproveResourceRequest(string? Note, bool Publish = false, DateTimeOffset? PublishAt = null);

public sealed record RejectResourceRequest(string Reason);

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

        admin.MapPut("/{id:guid}/access", async (Guid id, SetAccessRequest body, ICommandHandler<SetResourceAccess, ResourceDetail> handler, CancellationToken ct) =>
                (await handler.Handle(new SetResourceAccess(id, body.Access, body.PreviewPages), ct)).ToOk())
            .WithName("SetResourceAccess")
            .WithSummary("Make a resource free (its sub-strands' one sample), premium with an optional preview, or staff only. Takes effect at once")
            .Produces<ResourceDetail>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        api.MapGet("/library/resources/{id:guid}", async (Guid id, IQueryHandler<GetLibraryResource, LibraryResource> handler, HttpContext http, CancellationToken ct) =>
            {
                // Access depends on who is asking; never cache it in shared caches.
                http.Response.Headers.CacheControl = "private, no-store";
                return (await handler.Handle(new GetLibraryResource(id), ct)).ToOk();
            })
            .AllowAnonymous()
            .RequireFeature(Features.Library)
            .WithTags("Library")
            .WithName("GetLibraryResource")
            .WithSummary("A published resource as learners see it, and how much of it you may open: in full, a preview, or locked")
            .Produces<LibraryResource>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        admin.MapPut("/{id:guid}/marking-scheme", async (Guid id, MarkingSchemeRequest body, ICommandHandler<LinkMarkingScheme, ResourceDetail> handler, CancellationToken ct) =>
                (await handler.Handle(new LinkMarkingScheme(id, body.MarkingSchemeId), ct)).ToOk())
            .WithName("LinkMarkingScheme")
            .WithSummary("Link a past paper or exam to its marking scheme (a marking scheme resource, always staff only), or unlink it")
            .Produces<ResourceDetail>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        admin.MapPost("/{id:guid}/rights-evidence", async (Guid id, IFormFile file, ICommandHandler<UploadRightsEvidence, ResourceDetail> handler, CancellationToken ct) =>
            {
                await using var content = file.OpenReadStream();
                return (await handler.Handle(new UploadRightsEvidence(id, content, file.FileName), ct)).ToOk();
            })
            .DisableAntiforgery()
            .WithMetadata(new RequestSizeLimitAttribute(ExamPaperPolicies.RightsEvidence.MaxBytes + (64 * 1024)))
            .WithName("UploadRightsEvidence")
            .WithSummary("Attach proof of the right to use the resource, e.g. a signed permission letter (PDF, PNG or JPEG, up to 10 MB)")
            .Produces<ResourceDetail>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound);

        admin.MapGet("/{id:guid}/rights-evidence", async (Guid id, ICommandHandler<OpenRightsEvidence, StoredDocument> handler, IFileStorage storage, HttpContext http, CancellationToken ct) =>
            {
                var opened = await handler.Handle(new OpenRightsEvidence(id), ct);
                if (opened.IsFailure)
                {
                    return opened.ToProblem();
                }

                var stream = await storage.OpenReadAsync(opened.Value.Key, ct);
                if (stream is null)
                {
                    return Result.Failure(Error.NotFound("content.no_rights_evidence", "The rights evidence file could not be found.")).ToProblem();
                }

                http.Response.Headers.CacheControl = "no-store, private";
                http.Response.Headers["X-Content-Type-Options"] = "nosniff";
                return Results.File(stream, opened.Value.ContentType, opened.Value.FileName);
            })
            .WithName("OpenRightsEvidence")
            .WithSummary("Open the rights evidence (each opening is audited)")
            .ProducesProblem(StatusCodes.Status404NotFound);

        admin.MapPut("/{id:guid}/featured", async (Guid id, FeaturedRequest body, ICommandHandler<SetResourceFeatured, ResourceDetail> handler, CancellationToken ct) =>
                (await handler.Handle(new SetResourceFeatured(id, body.Featured), ct)).ToOk())
            .WithName("SetResourceFeatured")
            .WithSummary("Feature a resource in the library (shown once published), or stop featuring it")
            .Produces<ResourceDetail>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        var library = api.MapGroup("/library").WithTags("Library").AllowAnonymous().RequireFeature(Features.Library);

        library.MapGet("/search", async (
                string? q, int? grade, string? subject, Guid? topic, ResourceType? type, AccessLevel? access, LibrarySort? sort, int? page, int? size,
                IQueryHandler<SearchLibrary, LibrarySearchResult> handler, HttpContext http, CancellationToken ct) =>
            {
                // Cards say what this viewer may open, so they are never shared between viewers.
                http.Response.Headers.CacheControl = "private, no-store";
                return (await handler.Handle(new SearchLibrary(q, grade, subject, topic, type, access, sort ?? LibrarySort.Relevance, page ?? 1, size ?? PageRequest.DefaultSize), ct)).ToOk();
            })
            .WithName("SearchLibrary")
            .WithSummary("Search published resources: words in titles, descriptions and tags (spelling mistakes tolerated), filters by grade, subject, sub-strand, type and access, sorting, and result counts per filter value")
            .Produces<LibrarySearchResult>()
            .ProducesValidationProblem();

        library.MapGet("/lists/{list}", async (LibraryList list, int? grade, string? subject, int? limit,
                IQueryHandler<GetLibraryList, IReadOnlyList<LibraryCard>> handler, HttpContext http, CancellationToken ct) =>
            {
                http.Response.Headers.CacheControl = "private, no-store";
                return (await handler.Handle(new GetLibraryList(list, grade, subject, limit ?? 12), ct)).ToOk();
            })
            .WithName("GetLibraryList")
            .WithSummary("Featured, recently published or popular resources (most opened in the last 30 days), optionally for a grade or subject")
            .Produces<IReadOnlyList<LibraryCard>>();

        admin.MapPost("/{id:guid}/publish", async (Guid id, PublishResourceRequest body, ICommandHandler<PublishResource, ResourceDetail> handler, CancellationToken ct) =>
                (await handler.Handle(new PublishResource(id, body.PublishAt), ct)).ToOk())
            .WithName("PublishResource")
            .WithSummary("Publish an approved version now, or schedule it; the version it replaces stops being live")
            .Produces<ResourceDetail>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        admin.MapPost("/{id:guid}/unschedule", async (Guid id, ICommandHandler<UnscheduleResource, ResourceDetail> handler, CancellationToken ct) =>
                (await handler.Handle(new UnscheduleResource(id), ct)).ToOk())
            .WithName("UnscheduleResource")
            .WithSummary("Take a scheduled version off the schedule; it stays approved")
            .Produces<ResourceDetail>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        var review = api.MapGroup("/admin/content-review")
            .WithTags("Staff Console: content review")
            .RequirePermission(Permissions.Content.Review);

        review.MapGet("/{id:guid}/file-link", async (Guid id, int? version, VideoKind? video, ICommandHandler<IssueResourceFileLink, FileLink> handler, CancellationToken ct) =>
                (await handler.Handle(new IssueResourceFileLink(id, version, video), ct)).ToOk())
            .WithName("GetResourceFileLinkForReview")
            .WithSummary("A short-lived link to a version's document (watermarked with your name) or video; ?video=Preview for its preview clip")
            .Produces<FileLink>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        api.MapGet("/library/resources/{id:guid}/file-link", async (Guid id, ICommandHandler<IssueLibraryFileLink, FileLink> handler, HttpContext http, CancellationToken ct) =>
            {
                http.Response.Headers.CacheControl = "private, no-store";
                return (await handler.Handle(new IssueLibraryFileLink(id), ct)).ToOk();
            })
            .AllowAnonymous()
            .RequireFeature(Features.Library)
            .WithTags("Library")
            .WithName("GetLibraryFileLink")
            .WithSummary("A short-lived link to the document or video: in full, its preview (opening pages or preview clip), or refused if it is locked")
            .Produces<FileLink>()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound);

        api.MapGet("/files/resources/{token}", async (string token, ICommandHandler<OpenResourceFile, OpenedFile> handler, HttpContext http, CancellationToken ct) =>
            {
                var opened = await handler.Handle(new OpenResourceFile(token), ct);
                if (opened.IsFailure)
                {
                    return opened.ToProblem();
                }

                // Every opening goes through the link check and the access log; nothing keeps a copy on the way.
                http.Response.Headers.CacheControl = "no-store, private";
                http.Response.Headers["X-Content-Type-Options"] = "nosniff";
                http.Response.Headers.ContentSecurityPolicy = "sandbox";
                return opened.Value.AsAttachment
                    ? Results.File(opened.Value.Content, opened.Value.ContentType, opened.Value.FileName)
                    : Results.File(opened.Value.Content, opened.Value.ContentType, fileDownloadName: null, enableRangeProcessing: false);
            })
            .AllowAnonymous()
            .WithTags("Library")
            .WithName("OpenResourceFile")
            .WithSummary("Open a document through a link the API issued: a watermarked copy, logged. Links last 5 minutes")
            .Produces(StatusCodes.Status200OK, contentType: "application/pdf")
            .ProducesProblem(StatusCodes.Status404NotFound);

        review.MapGet("/", async (bool? mine, int? page, int? size, IQueryHandler<ListResourcesForReview, PagedResult<ReviewQueueItem>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListResourcesForReview(mine ?? false, page ?? 1, size ?? PageRequest.DefaultSize), ct)).ToPage())
            .WithName("ListResourcesForReview")
            .WithSummary("The review queue: waiting for a reviewer (oldest first), then in review; or only your reviews")
            .Produces<PageEnvelope<ReviewQueueItem>>();

        review.MapGet("/{id:guid}", async (Guid id, IQueryHandler<GetResourceForReview, ResourceDetail> handler, CancellationToken ct) =>
                (await handler.Handle(new GetResourceForReview(id), ct)).ToOk())
            .WithName("GetResourceForReview")
            .WithSummary("A resource sent for review, with every version, the checklist and the conversation")
            .Produces<ResourceDetail>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        review.MapPost("/{id:guid}/start", async (Guid id, ICommandHandler<StartResourceReview, ResourceDetail> handler, CancellationToken ct) =>
                (await handler.Handle(new StartResourceReview(id), ct)).ToOk())
            .WithName("StartResourceReview")
            .WithSummary("Take a resource waiting for review. You can't take your own")
            .Produces<ResourceDetail>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        review.MapPut("/{id:guid}/checks", async (Guid id, ChecksRequest body, ICommandHandler<SetResourceChecks, ResourceDetail> handler, CancellationToken ct) =>
                (await handler.Handle(new SetResourceChecks(id, body.Checks ?? []), ct)).ToOk())
            .WithName("SetResourceChecks")
            .WithSummary("Record which checklist items you have confirmed")
            .Produces<ResourceDetail>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        review.MapPost("/{id:guid}/comments", async (Guid id, CommentRequest body, ICommandHandler<CommentOnResource, ResourceDetail> handler, CancellationToken ct) =>
                (await handler.Handle(new CommentOnResource(id, body.Body, body.ReplyTo), ct)).ToOk())
            .WithName("CommentOnResourceForReview")
            .WithSummary("Add to the review conversation")
            .Produces<ResourceDetail>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound);

        review.MapPost("/{id:guid}/request-changes", async (Guid id, RequestChangesRequest body, ICommandHandler<RequestResourceChanges, ResourceDetail> handler, CancellationToken ct) =>
                (await handler.Handle(new RequestResourceChanges(id, body.Message), ct)).ToOk())
            .WithName("RequestResourceChanges")
            .WithSummary("Send the version back to its author with what to change")
            .Produces<ResourceDetail>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        review.MapPost("/{id:guid}/approve", async (Guid id, ApproveResourceRequest body, ICommandHandler<ApproveResource, ResourceDetail> handler, CancellationToken ct) =>
                (await handler.Handle(new ApproveResource(id, body.Note, body.Publish, body.PublishAt), ct)).ToOk())
            .WithName("ApproveResource")
            .WithSummary("Approve the version once every checklist item is confirmed; content staff then publish or schedule it")
            .Produces<ResourceDetail>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        review.MapPost("/{id:guid}/reject", async (Guid id, RejectResourceRequest body, ICommandHandler<RejectResource, ResourceDetail> handler, CancellationToken ct) =>
                (await handler.Handle(new RejectResource(id, body.Reason), ct)).ToOk())
            .WithName("RejectResource")
            .WithSummary("Turn the version down, with the reason. A live earlier version stays live")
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
            .WithSummary("Withdraw a resource. Authors can until it is first published; after that, content staff. Kept, never deleted")
            .Produces<ResourceDetail>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        // Bearer-token API (no cookies), so antiforgery tokens add nothing; type, size and contents are checked on upload.
        group.MapPost("/{id:guid}/file", async (Guid id, IFormFile file, ICommandHandler<UploadResourceFile, ResourceDetail> handler, CancellationToken ct) =>
            {
                await using var content = file.OpenReadStream();
                return (await handler.Handle(new UploadResourceFile(id, content, file.FileName), ct)).ToOk();
            })
            .DisableAntiforgery()
            .WithMetadata(new RequestSizeLimitAttribute(FileLinks.ResourceDocument.MaxBytes + (64 * 1024)))
            .WithName($"Upload{prefix}ResourceFile")
            .WithSummary("Upload the working version's document: a PDF of up to 50 MB, without a password. Replaces this version's earlier upload")
            .Produces<ResourceDetail>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapGet("/{id:guid}/file-link", async (Guid id, int? version, VideoKind? video, ICommandHandler<IssueResourceFileLink, FileLink> handler, CancellationToken ct) =>
                (await handler.Handle(new IssueResourceFileLink(id, version, video), ct)).ToOk())
            .WithName($"Get{prefix}ResourceFileLink")
            .WithSummary("A short-lived link to a version's document (watermarked with your name) or video, the working version unless one is named; ?video=Preview for the preview clip")
            .Produces<FileLink>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPut("/{id:guid}/exam", async (Guid id, ExamRequest body, ICommandHandler<SetResourceExam, ResourceDetail> handler, CancellationToken ct) =>
                (await handler.Handle(new SetResourceExam(id, body.Kind, body.Year, body.Term, body.PaperNumber, body.DurationMinutes, body.TotalMarks, body.Source), ct)).ToOk())
            .WithName($"Set{prefix}ResourceExam")
            .WithSummary("A past paper's or exam's details: kind, year, term, paper number, duration, marks and who set it")
            .Produces<ResourceDetail>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPost("/{id:guid}/video-upload", async (Guid id, StartVideoUploadRequest body, ICommandHandler<StartResourceVideoUpload, VideoUpload> handler, CancellationToken ct) =>
                (await handler.Handle(new StartResourceVideoUpload(id, body.Kind), ct)).ToOk())
            .WithName($"Start{prefix}ResourceVideoUpload")
            .WithSummary("Start uploading the working version's video or preview clip: returns what your browser needs to send it straight to the video service (valid 2 hours)")
            .Produces<VideoUpload>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPost("/{id:guid}/videos/refresh", async (Guid id, ICommandHandler<RefreshResourceVideos, ResourceDetail> handler, CancellationToken ct) =>
                (await handler.Handle(new RefreshResourceVideos(id), ct)).ToOk())
            .WithName($"Refresh{prefix}ResourceVideos")
            .WithSummary("Check now how the resource's videos are doing at the video service (they are also checked every minute)")
            .Produces<ResourceDetail>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPost("/{id:guid}/submit", async (Guid id, SubmitResourceRequest body, ICommandHandler<SubmitResource, ResourceDetail> handler, CancellationToken ct) =>
                (await handler.Handle(new SubmitResource(id, body.ChangeNote), ct)).ToOk())
            .WithName($"Submit{prefix}Resource")
            .WithSummary("Send the working version for review. It must name at least one grade and subject")
            .Produces<ResourceDetail>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPost("/{id:guid}/versions", async (Guid id, ICommandHandler<StartResourceVersion, ResourceDetail> handler, CancellationToken ct) =>
                (await handler.Handle(new StartResourceVersion(id), ct)).ToOk())
            .WithName($"Start{prefix}ResourceVersion")
            .WithSummary("Start the next version of a published resource; the live version stays live until the new one is published")
            .Produces<ResourceDetail>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPost("/{id:guid}/comments", async (Guid id, CommentRequest body, ICommandHandler<CommentOnResource, ResourceDetail> handler, CancellationToken ct) =>
                (await handler.Handle(new CommentOnResource(id, body.Body, body.ReplyTo), ct)).ToOk())
            .WithName($"CommentOn{prefix}Resource")
            .WithSummary("Add to the review conversation")
            .Produces<ResourceDetail>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{id:guid}/co-authors", async (Guid id, AddCoAuthorRequest body, ICommandHandler<AddResourceCoAuthor, ResourceDetail> handler, CancellationToken ct) =>
                (await handler.Handle(new AddResourceCoAuthor(id, body.Email), ct)).ToOk())
            .WithName($"Add{prefix}ResourceCoAuthor")
            .WithSummary("Invite an active teacher, by the email they sign in with, to co-author the resource (lead author only)")
            .Produces<ResourceDetail>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapDelete("/{id:guid}/co-authors/{userId:guid}", async (Guid id, Guid userId, ICommandHandler<RemoveResourceCoAuthor, Unit> handler, CancellationToken ct) =>
                (await handler.Handle(new RemoveResourceCoAuthor(id, userId), ct)).ToNoContent())
            .WithName($"Remove{prefix}ResourceCoAuthor")
            .WithSummary("Remove a co-author (lead author), or leave as a co-author; their contributions stay attributed")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapGet("/{id:guid}/contributions", async (Guid id, IQueryHandler<ListResourceContributions, IReadOnlyList<ResourceContributionView>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListResourceContributions(id), ct)).ToOk())
            .WithName($"List{prefix}ResourceContributions")
            .WithSummary("Who on the resource's team changed what, newest first")
            .Produces<IReadOnlyList<ResourceContributionView>>()
            .ProducesProblem(StatusCodes.Status404NotFound);
    }
}
