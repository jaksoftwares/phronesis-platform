using Microsoft.AspNetCore.Mvc;
using Phronesis.Api.Authorization;
using Phronesis.Api.Errors;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Features;
using Phronesis.Application.Support;
using Phronesis.Domain.Common;
using Phronesis.Domain.Support;

namespace Phronesis.Api.Endpoints.Support;

public sealed record RateTicketRequest(int Rating, string? Comment);

public sealed record AssignTicketRequest(Guid? AssigneeUserId);

public sealed record TriageTicketRequest(TicketCategory Category, TicketPriority Priority);

public sealed record EscalateTicketRequest(string Reason);

/// <summary>
/// The help desk (P9.3): anyone signed in asks for help from any screen and follows their requests; the help desk works
/// the queue. Messages may carry up to three files (PDF, PNG, JPEG or WebP, 5 MB each), checked by storage.
/// </summary>
internal sealed class SupportEndpoints : IEndpointModule
{
    private const long MaxUpload = (TicketMessage.MaxAttachments * 5 * 1024 * 1024) + (256 * 1024);

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        MapRequesters(api);
        MapHelpDesk(api);
    }

    private static List<UploadedFile> Files(IFormFileCollection? files) =>
        files?.Select(f => new UploadedFile(f.OpenReadStream(), f.FileName)).ToList() ?? [];

    private static async Task DisposeAsync(List<UploadedFile> files)
    {
        foreach (var f in files)
        {
            await f.Content.DisposeAsync();
        }
    }

    private static async Task<IResult> StreamAsync(Result<TicketFile> file, IFileStorage storage, HttpContext http, CancellationToken ct)
    {
        if (file.IsFailure)
        {
            return file.ToProblem();
        }

        if (await storage.OpenReadAsync(file.Value.Key, ct) is not { } stream)
        {
            return Result.Failure(SupportErrors.AttachmentNotFound).ToProblem();
        }

        http.Response.Headers.CacheControl = "no-store, private";
        http.Response.Headers["X-Content-Type-Options"] = "nosniff";
        return Results.File(stream, file.Value.ContentType, file.Value.FileName);
    }

    private static void MapRequesters(IEndpointRouteBuilder api)
    {
        var mine = api.MapGroup("/me/support-tickets")
            .WithTags("Support")
            .RequireAuthorization(Policies.Authenticated)
            .RequireFeature(Features.Support);

        // Bearer-token API (no cookies), so antiforgery tokens add nothing; each file's size and contents are checked by storage.
        mine.MapPost("/", async (
                [FromForm] TicketCategory category,
                [FromForm] string subject,
                [FromForm] string body,
                [FromForm] string? pagePath,
                IFormFileCollection? files,
                ICommandHandler<SubmitTicket, MyTicketView> handler,
                CancellationToken ct) =>
            {
                var uploads = Files(files);
                try
                {
                    return (await handler.Handle(new SubmitTicket(category, subject, body, pagePath, uploads), ct)).ToOk();
                }
                finally
                {
                    await DisposeAsync(uploads);
                }
            })
            .DisableAntiforgery()
            .WithMetadata(new RequestSizeLimitAttribute(MaxUpload))
            .WithName("SubmitTicket")
            .WithSummary("Ask for help: what it is about, a subject, your message, the page you were on, and up to three files")
            .Produces<MyTicketView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict);

        mine.MapGet("/", async (int? page, int? size, IQueryHandler<ListMyTickets, PagedResult<MyTicketSummary>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListMyTickets(page ?? 1, size ?? PageRequest.DefaultSize), ct)).ToPage())
            .WithName("ListMyTickets")
            .WithSummary("Your support requests, most recently active first")
            .Produces<PageEnvelope<MyTicketSummary>>();

        mine.MapGet("/{id:guid}", async (Guid id, IQueryHandler<GetMyTicket, MyTicketView> handler, CancellationToken ct) =>
                (await handler.Handle(new GetMyTicket(id), ct)).ToOk())
            .WithName("GetMyTicket")
            .WithSummary("One of your support requests with its conversation")
            .Produces<MyTicketView>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        mine.MapPost("/{id:guid}/messages", async (
                Guid id, [FromForm] string body, IFormFileCollection? files, ICommandHandler<ReplyToMyTicket, MyTicketView> handler, CancellationToken ct) =>
            {
                var uploads = Files(files);
                try
                {
                    return (await handler.Handle(new ReplyToMyTicket(id, body, uploads), ct)).ToOk();
                }
                finally
                {
                    await DisposeAsync(uploads);
                }
            })
            .DisableAntiforgery()
            .WithMetadata(new RequestSizeLimitAttribute(MaxUpload))
            .WithName("ReplyToMyTicket")
            .WithSummary("Reply on your request, with up to three files; a resolved request reopens")
            .Produces<MyTicketView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        mine.MapPost("/{id:guid}/close", async (Guid id, ICommandHandler<CloseMyTicket, MyTicketView> handler, CancellationToken ct) =>
                (await handler.Handle(new CloseMyTicket(id), ct)).ToOk())
            .WithName("CloseMyTicket")
            .WithSummary("Close your request when you no longer need help")
            .Produces<MyTicketView>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        mine.MapPost("/{id:guid}/rating", async (Guid id, RateTicketRequest body, ICommandHandler<RateMyTicket, MyTicketView> handler, CancellationToken ct) =>
                (await handler.Handle(new RateMyTicket(id, body.Rating, body.Comment), ct)).ToOk())
            .WithName("RateMyTicket")
            .WithSummary("Rate the help you got, 1 to 5, once your request is resolved")
            .Produces<MyTicketView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        mine.MapGet("/{id:guid}/attachments/{attachmentId:guid}", async (
                Guid id, Guid attachmentId, IQueryHandler<OpenMyTicketAttachment, TicketFile> handler, IFileStorage storage, HttpContext http, CancellationToken ct) =>
                await StreamAsync(await handler.Handle(new OpenMyTicketAttachment(id, attachmentId), ct), storage, http, ct))
            .WithName("OpenMyTicketAttachment")
            .WithSummary("Open a file on your request")
            .ProducesProblem(StatusCodes.Status404NotFound);
    }

    private static void MapHelpDesk(IEndpointRouteBuilder api)
    {
        var desk = api.MapGroup("/admin/support-tickets")
            .WithTags("Staff Console: support")
            .RequireFeature(Features.Support)
            .RequirePermission(Permissions.Support.Tickets);

        desk.MapGet("/", async (
                TicketStatus? status, TicketPriority? priority, TicketCategory? category, string? assignee, bool? escalated, bool? overdue, string? search,
                int? page, int? size, ICurrentUser user, IQueryHandler<ListTickets, PagedResult<TicketSummary>> handler, CancellationToken ct) =>
            {
                Guid? assigneeId = assignee switch
                {
                    "me" => user.RequiredUserId,
                    _ when Guid.TryParse(assignee, out var id) => id,
                    _ => null,
                };
                return (await handler.Handle(new ListTickets(
                    status, priority, category, assigneeId, assignee == "none", escalated ?? false, overdue ?? false, search, page ?? 1,
                    size ?? PageRequest.DefaultSize), ct)).ToPage();
            })
            .WithName("ListTickets")
            .WithSummary("The support queue: open requests first, escalated ones on top, then by the next target due. assignee=me|none|<id>")
            .Produces<PageEnvelope<TicketSummary>>();

        desk.MapGet("/agents", async (IQueryHandler<ListSupportAgents, IReadOnlyList<SupportAgentView>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListSupportAgents(), ct)).ToOk())
            .WithName("ListSupportAgents")
            .WithSummary("People who work the help desk, to assign requests to")
            .Produces<IReadOnlyList<SupportAgentView>>();

        desk.MapGet("/{id:guid}", async (Guid id, IQueryHandler<GetTicket, TicketView> handler, CancellationToken ct) =>
                (await handler.Handle(new GetTicket(id), ct)).ToOk())
            .WithName("GetTicket")
            .WithSummary("A request with its requester, targets and whole conversation, internal notes included")
            .Produces<TicketView>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        desk.MapPost("/{id:guid}/messages", async (
                Guid id, [FromForm] string body, [FromForm] bool? @internal, IFormFileCollection? files, ICommandHandler<ReplyToTicket, TicketView> handler,
                CancellationToken ct) =>
            {
                var uploads = Files(files);
                try
                {
                    return (await handler.Handle(new ReplyToTicket(id, body, @internal ?? false, uploads), ct)).ToOk();
                }
                finally
                {
                    await DisposeAsync(uploads);
                }
            })
            .DisableAntiforgery()
            .WithMetadata(new RequestSizeLimitAttribute(MaxUpload))
            .WithName("ReplyToTicket")
            .WithSummary("Reply to the requester (they are told), or add an internal note (internal=true; only staff see it), with up to three files")
            .Produces<TicketView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        desk.MapPost("/{id:guid}/assign", async (Guid id, AssignTicketRequest body, ICommandHandler<AssignTicket, TicketView> handler, CancellationToken ct) =>
                (await handler.Handle(new AssignTicket(id, body.AssigneeUserId), ct)).ToOk())
            .WithName("AssignTicket")
            .WithSummary("Give the request to someone on the help desk (they are told), or unassign it")
            .Produces<TicketView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        desk.MapPut("/{id:guid}/triage", async (Guid id, TriageTicketRequest body, ICommandHandler<TriageTicket, TicketView> handler, CancellationToken ct) =>
                (await handler.Handle(new TriageTicket(id, body.Category, body.Priority), ct)).ToOk())
            .WithName("TriageTicket")
            .WithSummary("Set the category and priority; a new priority moves the targets, counted from when the request was made")
            .Produces<TicketView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        desk.MapPost("/{id:guid}/escalate", async (Guid id, EscalateTicketRequest body, ICommandHandler<EscalateTicket, TicketView> handler, CancellationToken ct) =>
                (await handler.Handle(new EscalateTicket(id, body.Reason), ct)).ToOk())
            .WithName("EscalateTicket")
            .WithSummary("Escalate the request to the admins, saying why")
            .Produces<TicketView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        foreach (var (path, action, summary) in new[]
                 {
                     ("resolve", TicketAction.Resolve, "Mark the request resolved; the requester is told and can reply within 7 days to reopen it"),
                     ("reopen", TicketAction.Reopen, "Take a resolved request back up"),
                 })
        {
            desk.MapPost($"/{{id:guid}}/{path}", async (Guid id, ICommandHandler<ChangeTicketStatus, TicketView> handler, CancellationToken ct) =>
                    (await handler.Handle(new ChangeTicketStatus(id, action), ct)).ToOk())
                .WithName($"{char.ToUpperInvariant(path[0])}{path[1..]}Ticket")
                .WithSummary(summary)
                .Produces<TicketView>()
                .ProducesProblem(StatusCodes.Status404NotFound)
                .ProducesProblem(StatusCodes.Status409Conflict);
        }

        desk.MapGet("/{id:guid}/attachments/{attachmentId:guid}", async (
                Guid id, Guid attachmentId, ICommandHandler<OpenTicketAttachment, TicketFile> handler, IFileStorage storage, HttpContext http, CancellationToken ct) =>
                await StreamAsync(await handler.Handle(new OpenTicketAttachment(id, attachmentId), ct), storage, http, ct))
            .WithName("OpenTicketAttachment")
            .WithSummary("Open a file on a request, internal notes included (each opening is audited)")
            .ProducesProblem(StatusCodes.Status404NotFound);
    }
}
