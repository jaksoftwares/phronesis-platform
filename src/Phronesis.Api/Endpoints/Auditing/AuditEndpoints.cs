using Phronesis.Api.Authorization;
using Phronesis.Api.Errors;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Administration;
using Phronesis.Application.Auditing;
using Phronesis.Application.Authorization;

namespace Phronesis.Api.Endpoints.Auditing;

public sealed record SetRetentionRequest(bool Enabled);

/// <summary>The audit trail (P10.3): search, the history of one teacher, resource or payment, and the clean-up of old working records.</summary>
internal sealed class AuditEndpoints : IEndpointModule
{
    private const string Tag = "Staff Console: audit";

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        var log = api.MapGroup("/admin/audit-logs").WithTags(Tag).RequirePermission(Permissions.Audit.View);

        log.MapGet("/", async (Guid? actorId, string? area, string? action, string? targetType, string? targetId, DateOnly? from, DateOnly? to, int? page, int? size,
                IQueryHandler<SearchAuditLog, PagedResult<AuditEntryView>> handler, CancellationToken ct) =>
                (await handler.Handle(new SearchAuditLog(actorId, area, action, targetType, targetId, from, to, page ?? 1, size ?? PageRequest.DefaultSize), ct)).ToPage())
            .WithName("SearchAuditLog")
            .WithSummary("What was done, newest first; filter by who did it, area, action, the record it was about, and days in Nairobi")
            .Produces<PageEnvelope<AuditEntryView>>()
            .ProducesValidationProblem();

        log.MapGet("/filters", async (IQueryHandler<GetAuditFilterOptions, AuditFilterOptions> handler, CancellationToken ct) =>
                (await handler.Handle(new GetAuditFilterOptions(), ct)).ToOk())
            .WithName("GetAuditFilters")
            .WithSummary("The areas, actions and kinds of record in the audit trail")
            .Produces<AuditFilterOptions>();

        log.MapGet("/{id:guid}", async (Guid id, IQueryHandler<GetAuditEntry, AuditEntryDetail> handler, CancellationToken ct) =>
                (await handler.Handle(new GetAuditEntry(id), ct)).ToOk())
            .WithName("GetAuditEntry")
            .WithSummary("One entry, with the address it was done from and the id that finds it in the server logs")
            .Produces<AuditEntryDetail>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        api.MapGet("/admin/teachers/{userId:guid}/audit", async (Guid userId, int? page, int? size, IQueryHandler<GetTeacherHistory, PagedResult<AuditEntryView>> handler, CancellationToken ct) =>
                (await handler.Handle(new GetTeacherHistory(userId, page ?? 1, size ?? PageRequest.DefaultSize), ct)).ToPage())
            .WithTags(Tag)
            .RequirePermission(Permissions.Audit.Teachers)
            .WithName("GetTeacherHistory")
            .WithSummary("What was done about a teacher, newest first: application, documents, agreement and standing, and account changes for those who may see accounts")
            .Produces<PageEnvelope<AuditEntryView>>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        api.MapGet("/admin/resources/{id:guid}/audit", async (Guid id, int? page, int? size, IQueryHandler<GetResourceHistory, PagedResult<AuditEntryView>> handler, CancellationToken ct) =>
                (await handler.Handle(new GetResourceHistory(id, page ?? 1, size ?? PageRequest.DefaultSize), ct)).ToPage())
            .WithTags(Tag)
            .RequirePermission(Permissions.Audit.Content)
            .WithName("GetResourceHistory")
            .WithSummary("What was done to a resource, newest first: edits, reviews, rights and publishing")
            .Produces<PageEnvelope<AuditEntryView>>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        api.MapGet("/admin/payments/{id:guid}/audit", async (Guid id, int? page, int? size, IQueryHandler<GetPaymentHistory, PagedResult<AuditEntryView>> handler, CancellationToken ct) =>
                (await handler.Handle(new GetPaymentHistory(id, page ?? 1, size ?? PageRequest.DefaultSize), ct)).ToPage())
            .WithTags(Tag)
            .RequirePermission(Permissions.Audit.Payments)
            .WithName("GetPaymentHistory")
            .WithSummary("What was done about a payment and the order it is for, newest first: placed, submitted, checked, refunded or cancelled")
            .Produces<PageEnvelope<AuditEntryView>>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        var retention = api.MapGroup("/admin/retention").WithTags(Tag).RequirePermission(Permissions.Admin.Retention);

        retention.MapGet("/", async (IQueryHandler<GetRetention, RetentionView> handler, CancellationToken ct) =>
                (await handler.Handle(new GetRetention(), ct)).ToOk())
            .WithName("GetRetention")
            .WithSummary("Whether the nightly clean-up of old working records is on, when it last ran, and how many records are old enough to remove")
            .Produces<RetentionView>();

        retention.MapPut("/", async (SetRetentionRequest body, ICommandHandler<SetRetention, RetentionView> handler, CancellationToken ct) =>
                (await handler.Handle(new SetRetention(body.Enabled), ct)).ToOk())
            .WithName("SetRetention")
            .WithSummary("Turn the nightly clean-up on or off. Turned on, it first runs at 2 am the next night. What it removes can't be brought back (audited)")
            .Produces<RetentionView>();
    }
}
