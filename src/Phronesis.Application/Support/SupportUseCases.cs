using Phronesis.Application.Abstractions;
using Phronesis.Application.Administration;
using Phronesis.Application.Authorization;
using Phronesis.Domain.Common;
using Phronesis.Domain.Support;

namespace Phronesis.Application.Support;

/// <summary>A file sent with a ticket message.</summary>
public sealed record UploadedFile(Stream Content, string Name);

public sealed record TicketQueueFilter(
    TicketStatus? Status, TicketPriority? Priority, TicketCategory? Category, Guid? AssigneeUserId, bool Unassigned, bool EscalatedOnly, bool OverdueOnly,
    string? Search);

public interface ISupportTicketRepository
{
    void Add(SupportTicket ticket);

    Task<long> NextNumberAsync(CancellationToken cancellationToken);

    /// <summary>With its messages, tracked.</summary>
    Task<SupportTicket?> FindAsync(Guid id, CancellationToken cancellationToken);

    Task<PagedResult<SupportTicket>> MineAsync(Guid requesterUserId, PageRequest page, CancellationToken cancellationToken);

    Task<int> OpenCountAsync(Guid requesterUserId, CancellationToken cancellationToken);

    /// <summary>The help-desk queue: unfinished first, then by the first target due; <paramref name="filter"/> narrows it.</summary>
    Task<PagedResult<SupportTicket>> QueueAsync(TicketQueueFilter filter, DateTimeOffset now, PageRequest page, CancellationToken cancellationToken);

    /// <summary>Unfinished, unescalated tickets nobody has answered past their first-response target, tracked.</summary>
    Task<IReadOnlyList<SupportTicket>> UnansweredPastTargetAsync(DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Resolved tickets quiet for longer than the reopen window, tracked.</summary>
    Task<IReadOnlyList<SupportTicket>> QuietResolvedAsync(DateTimeOffset now, CancellationToken cancellationToken);
}

public sealed record SupportPerson(Guid Id, string Name, string Email);

/// <summary>People the help desk works with.</summary>
public interface ISupportDirectory
{
    Task<IReadOnlyDictionary<Guid, SupportPerson>> PeopleAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

    /// <summary>Active accounts holding any of <paramref name="roleKeys"/>.</summary>
    Task<IReadOnlyList<SupportPerson>> HoldersAsync(IReadOnlyCollection<string> roleKeys, CancellationToken cancellationToken);
}

public static class SupportTeam
{
    /// <summary>Roles that work the help desk.</summary>
    public static IReadOnlyList<string> RoleKeys { get; } =
        Roles.All.Where(r => r.Permissions.Contains(Permissions.Support.Tickets)).Select(r => r.Key).ToList();

    /// <summary>Who hears about new and waiting tickets: support agents, or the admins while there are none.</summary>
    public static async Task<IReadOnlyList<SupportPerson>> FirstLineAsync(ISupportDirectory directory, CancellationToken cancellationToken) =>
        await directory.HoldersAsync([Roles.SupportAgent.Key], cancellationToken) is { Count: > 0 } agents
            ? agents
            : await directory.HoldersAsync([Roles.Admin.Key, Roles.SuperAdmin.Key], cancellationToken);

    /// <summary>Who escalations go to.</summary>
    public static async Task<IReadOnlyList<SupportPerson>> EscalationAsync(ISupportDirectory directory, CancellationToken cancellationToken) =>
        await directory.HoldersAsync([Roles.Admin.Key], cancellationToken) is { Count: > 0 } admins
            ? admins
            : await directory.HoldersAsync([Roles.SuperAdmin.Key], cancellationToken);
}

// ---------------------------------------------------------------- views

public sealed record TicketAttachmentView(Guid Id, string FileName, string ContentType, long SizeBytes);

/// <param name="ByStaff">From the help desk.</param>
/// <param name="Internal">An internal note; only staff see these.</param>
public sealed record TicketMessageView(
    Guid Id, string AuthorName, bool ByStaff, bool Internal, string Body, IReadOnlyList<TicketAttachmentView> Attachments, DateTimeOffset CreatedAt);

/// <param name="AwaitingYou">The help desk answered and is waiting for you.</param>
public sealed record MyTicketSummary(
    Guid Id, string Reference, string Subject, TicketCategory Category, TicketStatus Status, bool AwaitingYou, DateTimeOffset CreatedAt, DateTimeOffset LastActivityAt);

/// <param name="CanReply">False once closed.</param>
/// <param name="CanRate">Resolved or closed and not yet rated.</param>
public sealed record MyTicketView(
    Guid Id, string Reference, string Subject, TicketCategory Category, TicketStatus Status, string? PagePath, DateTimeOffset CreatedAt,
    DateTimeOffset? ResolvedAt, DateTimeOffset? ClosedAt, int? Rating, string? RatingComment, bool CanReply, bool CanRate,
    IReadOnlyList<TicketMessageView> Messages);

public sealed record TicketSummary(
    Guid Id, string Reference, string Subject, TicketCategory Category, TicketPriority Priority, TicketStatus Status, string RequesterName,
    Guid? AssigneeUserId, string? AssigneeName, bool Escalated, DateTimeOffset FirstResponseDue, DateTimeOffset ResolveDue, bool ResponseOverdue,
    bool ResolutionOverdue, DateTimeOffset CreatedAt, DateTimeOffset LastActivityAt);

public sealed record TicketView(
    Guid Id, string Reference, string Subject, TicketCategory Category, TicketPriority Priority, TicketStatus Status, string? PagePath,
    SupportPerson Requester, Guid? AssigneeUserId, string? AssigneeName, bool Escalated, DateTimeOffset? EscalatedAt, string? EscalationReason,
    DateTimeOffset FirstResponseDue, DateTimeOffset? FirstRespondedAt, DateTimeOffset ResolveDue, DateTimeOffset? ResolvedAt, DateTimeOffset? ClosedAt,
    bool ResponseOverdue, bool ResolutionOverdue, int? Rating, string? RatingComment, DateTimeOffset CreatedAt, DateTimeOffset LastActivityAt,
    IReadOnlyList<TicketMessageView> Messages);

public sealed record SupportAgentView(Guid Id, string Name);

public sealed record TicketFile(string Key, string ContentType, string FileName);

public static class SupportErrors
{
    public static readonly Error NotFound = Error.NotFound("support.not_found", "There is no such support request.");

    public static readonly Error AttachmentNotFound = Error.NotFound("support.attachment_not_found", "There is no such attachment.");

    public static Error TooManyOpen(int limit) => Error.Conflict(
        "support.too_many_open", $"You have {limit} {(limit == 1 ? "request" : "requests")} still open. Close any you no longer need, or reply on an existing one.");

    public static readonly Error NotAgent = new ValidationError(new Dictionary<string, string[]>
    {
        ["assigneeUserId"] = ["Choose someone who works the help desk."],
    });

    public static string RequesterPath(Guid id) => $"/support/{id}";

    public static string StaffPath(Guid id) => $"/staff/support/{id}";
}

internal static class TicketViews
{
    public static async Task<IReadOnlyDictionary<Guid, SupportPerson>> PeopleAsync(
        IEnumerable<SupportTicket> tickets, ISupportDirectory directory, CancellationToken cancellationToken)
    {
        var ids = tickets.SelectMany(t => t.Messages.Select(m => m.AuthorUserId).Append(t.RequesterUserId))
            .Concat(tickets.Select(t => t.AssigneeUserId).OfType<Guid>())
            .Distinct().ToList();
        return await directory.PeopleAsync(ids, cancellationToken);
    }

    private static string Name(IReadOnlyDictionary<Guid, SupportPerson> people, Guid id) => people.TryGetValue(id, out var p) ? p.Name : "Former user";

    private static List<TicketMessageView> Messages(SupportTicket t, IReadOnlyDictionary<Guid, SupportPerson> people, bool withInternal) =>
        t.Messages.Where(m => withInternal || !m.IsInternal).OrderBy(m => m.CreatedAt)
            .Select(m => new TicketMessageView(
                m.Id, Name(people, m.AuthorUserId), m.ByStaff, m.IsInternal, m.Body,
                m.Attachments.Select(a => new TicketAttachmentView(a.Id, a.FileName, a.ContentType, a.SizeBytes)).ToList(), m.CreatedAt))
            .ToList();

    public static MyTicketSummary Mine(SupportTicket t) =>
        new(t.Id, t.Reference, t.Subject, t.Category, t.Status, t.Status == TicketStatus.WaitingOnRequester, t.CreatedAt, t.LastActivityAt);

    public static MyTicketView MineInFull(SupportTicket t, IReadOnlyDictionary<Guid, SupportPerson> people) =>
        new(t.Id, t.Reference, t.Subject, t.Category, t.Status, t.PagePath, t.CreatedAt, t.ResolvedAt, t.ClosedAt, t.Rating, t.RatingComment,
            t.Status != TicketStatus.Closed, t.IsFinished && t.Rating is null, Messages(t, people, withInternal: false));

    public static TicketSummary Summary(SupportTicket t, IReadOnlyDictionary<Guid, SupportPerson> people, DateTimeOffset now) =>
        new(t.Id, t.Reference, t.Subject, t.Category, t.Priority, t.Status, Name(people, t.RequesterUserId), t.AssigneeUserId,
            t.AssigneeUserId is { } a ? Name(people, a) : null, t.Escalated, t.FirstResponseDue, t.ResolveDue, t.ResponseOverdue(now),
            t.ResolutionOverdue(now), t.CreatedAt, t.LastActivityAt);

    public static TicketView Full(SupportTicket t, IReadOnlyDictionary<Guid, SupportPerson> people, DateTimeOffset now) =>
        new(t.Id, t.Reference, t.Subject, t.Category, t.Priority, t.Status, t.PagePath,
            people.TryGetValue(t.RequesterUserId, out var requester) ? requester : new SupportPerson(t.RequesterUserId, "Former user", string.Empty),
            t.AssigneeUserId, t.AssigneeUserId is { } a ? Name(people, a) : null, t.Escalated, t.EscalatedAt, t.EscalationReason,
            t.FirstResponseDue, t.FirstRespondedAt, t.ResolveDue, t.ResolvedAt, t.ClosedAt, t.ResponseOverdue(now), t.ResolutionOverdue(now),
            t.Rating, t.RatingComment, t.CreatedAt, t.LastActivityAt, Messages(t, people, withInternal: true));

    public static async Task<MyTicketView> MineAsync(SupportTicket t, ISupportDirectory directory, CancellationToken cancellationToken) =>
        MineInFull(t, await PeopleAsync([t], directory, cancellationToken));

    public static async Task<TicketView> FullAsync(SupportTicket t, ISupportDirectory directory, DateTimeOffset now, CancellationToken cancellationToken) =>
        Full(t, await PeopleAsync([t], directory, cancellationToken), now);
}

/// <summary>Stores attachments under the support upload policy; on any failure, removes those already stored.</summary>
internal sealed class TicketFiles(IFileStorage storage)
{
    public static readonly UploadPolicy Policy = UploadPolicy.SupportAttachment;

    public async Task<Result<IReadOnlyList<TicketAttachment>>> SaveAsync(IReadOnlyList<UploadedFile>? files, CancellationToken cancellationToken)
    {
        files ??= [];
        if (files.Count > TicketMessage.MaxAttachments)
        {
            return new ValidationError(new Dictionary<string, string[]> { ["files"] = [$"Attach up to {TicketMessage.MaxAttachments} files."] });
        }

        var saved = new List<TicketAttachment>();
        foreach (var file in files)
        {
            var stored = await storage.SaveAsync(file.Content, file.Name, Policy, cancellationToken);
            if (stored.IsFailure)
            {
                await DeleteAsync(saved, cancellationToken);
                return new ValidationError(new Dictionary<string, string[]> { ["files"] = [$"{file.Name}: {stored.Error!.Message}"] });
            }

            saved.Add(new TicketAttachment(Guid.CreateVersion7(), stored.Value.Key, stored.Value.OriginalName, stored.Value.ContentType, stored.Value.SizeBytes));
        }

        return saved;
    }

    public async Task DeleteAsync(IEnumerable<TicketAttachment> attachments, CancellationToken cancellationToken)
    {
        foreach (var a in attachments)
        {
            await storage.DeleteAsync(a.Key, cancellationToken);
        }
    }

    public static Result<TicketFile> Find(SupportTicket ticket, Guid attachmentId, bool withInternal) =>
        ticket.Messages.Where(m => withInternal || !m.IsInternal).SelectMany(m => m.Attachments).FirstOrDefault(a => a.Id == attachmentId) is { } found
            ? new TicketFile(found.Key, found.ContentType, found.FileName)
            : SupportErrors.AttachmentNotFound;
}

// ---------------------------------------------------------------- requesters

/// <param name="PagePath">The page they were on when they asked for help.</param>
public sealed record SubmitTicket(TicketCategory Category, string Subject, string Body, string? PagePath, IReadOnlyList<UploadedFile>? Files) : ICommand<MyTicketView>;

internal sealed class SubmitTicketHandler(
    ISupportTicketRepository tickets, ISupportDirectory directory, TicketFiles files, Administration.IPlatformConfiguration platform, ICurrentUser user, IClock clock)
    : ICommandHandler<SubmitTicket, MyTicketView>
{
    public async Task<Result<MyTicketView>> Handle(SubmitTicket command, CancellationToken cancellationToken)
    {
        var me = user.RequiredUserId;
        var limit = (await platform.CurrentAsync(cancellationToken))[Administration.SystemSettings.OpenSupportRequests];
        if (await tickets.OpenCountAsync(me, cancellationToken) >= limit)
        {
            return SupportErrors.TooManyOpen(limit);
        }

        var precheck = SupportTicket.Submit(0, me, command.Category, command.Subject, command.Body, command.PagePath, [], clock.UtcNow);
        if (precheck.IsFailure)
        {
            return precheck.Error!;
        }

        var saved = await files.SaveAsync(command.Files, cancellationToken);
        if (saved.IsFailure)
        {
            return saved.Error!;
        }

        var number = await tickets.NextNumberAsync(cancellationToken);
        var ticket = SupportTicket.Submit(number, me, command.Category, command.Subject, command.Body, command.PagePath, saved.Value, clock.UtcNow).Value;
        tickets.Add(ticket);
        return await TicketViews.MineAsync(ticket, directory, cancellationToken);
    }
}

public sealed record ListMyTickets(int Page, int Size) : IQuery<PagedResult<MyTicketSummary>>;

internal sealed class ListMyTicketsHandler(ISupportTicketRepository tickets, ICurrentUser user) : IQueryHandler<ListMyTickets, PagedResult<MyTicketSummary>>
{
    public async Task<Result<PagedResult<MyTicketSummary>>> Handle(ListMyTickets query, CancellationToken cancellationToken)
    {
        var page = await tickets.MineAsync(user.RequiredUserId, new PageRequest(query.Page, query.Size), cancellationToken);
        return new PagedResult<MyTicketSummary>(page.Items.Select(TicketViews.Mine).ToList(), page.Page, page.Size, page.TotalItems);
    }
}

internal static class MyTickets
{
    public static async Task<SupportTicket?> FindAsync(ISupportTicketRepository tickets, ICurrentUser user, Guid id, CancellationToken cancellationToken) =>
        await tickets.FindAsync(id, cancellationToken) is { } t && t.RequesterUserId == user.RequiredUserId ? t : null;
}

public sealed record GetMyTicket(Guid Id) : IQuery<MyTicketView>;

internal sealed class GetMyTicketHandler(ISupportTicketRepository tickets, ISupportDirectory directory, ICurrentUser user) : IQueryHandler<GetMyTicket, MyTicketView>
{
    public async Task<Result<MyTicketView>> Handle(GetMyTicket query, CancellationToken cancellationToken) =>
        await MyTickets.FindAsync(tickets, user, query.Id, cancellationToken) is { } t
            ? await TicketViews.MineAsync(t, directory, cancellationToken)
            : SupportErrors.NotFound;
}

public sealed record ReplyToMyTicket(Guid Id, string Body, IReadOnlyList<UploadedFile>? Files) : ICommand<MyTicketView>;

internal sealed class ReplyToMyTicketHandler(ISupportTicketRepository tickets, ISupportDirectory directory, TicketFiles files, ICurrentUser user, IClock clock)
    : ICommandHandler<ReplyToMyTicket, MyTicketView>
{
    public async Task<Result<MyTicketView>> Handle(ReplyToMyTicket command, CancellationToken cancellationToken)
    {
        if (await MyTickets.FindAsync(tickets, user, command.Id, cancellationToken) is not { } ticket)
        {
            return SupportErrors.NotFound;
        }

        var saved = await files.SaveAsync(command.Files, cancellationToken);
        if (saved.IsFailure)
        {
            return saved.Error!;
        }

        var replied = ticket.ReplyAsRequester(command.Body, saved.Value, clock.UtcNow);
        if (replied.IsFailure)
        {
            await files.DeleteAsync(saved.Value, cancellationToken);
            return replied.Error!;
        }

        return await TicketViews.MineAsync(ticket, directory, cancellationToken);
    }
}

public sealed record CloseMyTicket(Guid Id) : ICommand<MyTicketView>;

internal sealed class CloseMyTicketHandler(ISupportTicketRepository tickets, ISupportDirectory directory, ICurrentUser user, IClock clock)
    : ICommandHandler<CloseMyTicket, MyTicketView>
{
    public async Task<Result<MyTicketView>> Handle(CloseMyTicket command, CancellationToken cancellationToken)
    {
        if (await MyTickets.FindAsync(tickets, user, command.Id, cancellationToken) is not { } ticket)
        {
            return SupportErrors.NotFound;
        }

        var closed = ticket.Close(clock.UtcNow);
        return closed.IsFailure ? closed.Error! : await TicketViews.MineAsync(ticket, directory, cancellationToken);
    }
}

public sealed record RateMyTicket(Guid Id, int Rating, string? Comment) : ICommand<MyTicketView>;

internal sealed class RateMyTicketHandler(ISupportTicketRepository tickets, ISupportDirectory directory, ICurrentUser user, IClock clock)
    : ICommandHandler<RateMyTicket, MyTicketView>
{
    public async Task<Result<MyTicketView>> Handle(RateMyTicket command, CancellationToken cancellationToken)
    {
        if (await MyTickets.FindAsync(tickets, user, command.Id, cancellationToken) is not { } ticket)
        {
            return SupportErrors.NotFound;
        }

        var rated = ticket.Rate(command.Rating, command.Comment, clock.UtcNow);
        return rated.IsFailure ? rated.Error! : await TicketViews.MineAsync(ticket, directory, cancellationToken);
    }
}

/// <summary>A file on your request (not on internal notes).</summary>
public sealed record OpenMyTicketAttachment(Guid TicketId, Guid AttachmentId) : IQuery<TicketFile>;

internal sealed class OpenMyTicketAttachmentHandler(ISupportTicketRepository tickets, ICurrentUser user) : IQueryHandler<OpenMyTicketAttachment, TicketFile>
{
    public async Task<Result<TicketFile>> Handle(OpenMyTicketAttachment query, CancellationToken cancellationToken) =>
        await MyTickets.FindAsync(tickets, user, query.TicketId, cancellationToken) is { } t
            ? TicketFiles.Find(t, query.AttachmentId, withInternal: false)
            : SupportErrors.NotFound;
}

// ---------------------------------------------------------------- help desk

/// <param name="Assignee">"me" for yours, "none" for unassigned, or a person's id.</param>
public sealed record ListTickets(
    TicketStatus? Status, TicketPriority? Priority, TicketCategory? Category, Guid? AssigneeUserId, bool Unassigned, bool EscalatedOnly, bool OverdueOnly,
    string? Search, int Page, int Size) : IQuery<PagedResult<TicketSummary>>;

internal sealed class ListTicketsHandler(ISupportTicketRepository tickets, ISupportDirectory directory, IClock clock)
    : IQueryHandler<ListTickets, PagedResult<TicketSummary>>
{
    public async Task<Result<PagedResult<TicketSummary>>> Handle(ListTickets query, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var page = await tickets.QueueAsync(
            new TicketQueueFilter(query.Status, query.Priority, query.Category, query.AssigneeUserId, query.Unassigned, query.EscalatedOnly, query.OverdueOnly,
                string.IsNullOrWhiteSpace(query.Search) ? null : query.Search.Trim()),
            now, new PageRequest(query.Page, query.Size), cancellationToken);
        var people = await TicketViews.PeopleAsync(page.Items, directory, cancellationToken);
        return new PagedResult<TicketSummary>(page.Items.Select(t => TicketViews.Summary(t, people, now)).ToList(), page.Page, page.Size, page.TotalItems);
    }
}

public sealed record GetTicket(Guid Id) : IQuery<TicketView>;

internal sealed class GetTicketHandler(ISupportTicketRepository tickets, ISupportDirectory directory, IClock clock) : IQueryHandler<GetTicket, TicketView>
{
    public async Task<Result<TicketView>> Handle(GetTicket query, CancellationToken cancellationToken) =>
        await tickets.FindAsync(query.Id, cancellationToken) is { } t
            ? await TicketViews.FullAsync(t, directory, clock.UtcNow, cancellationToken)
            : SupportErrors.NotFound;
}

/// <param name="Internal">An internal note only staff see.</param>
[Audited("support.reply")]
public sealed record ReplyToTicket(Guid Id, string Body, bool Internal, IReadOnlyList<UploadedFile>? Files) : ICommand<TicketView>;

internal sealed class ReplyToTicketHandler(
    ISupportTicketRepository tickets, ISupportDirectory directory, TicketFiles files, ICurrentUser user, IAuditTrail audit, IClock clock)
    : ICommandHandler<ReplyToTicket, TicketView>
{
    public async Task<Result<TicketView>> Handle(ReplyToTicket command, CancellationToken cancellationToken)
    {
        if (await tickets.FindAsync(command.Id, cancellationToken) is not { } ticket)
        {
            return SupportErrors.NotFound;
        }

        var saved = await files.SaveAsync(command.Files, cancellationToken);
        if (saved.IsFailure)
        {
            return saved.Error!;
        }

        var now = clock.UtcNow;
        var replied = ticket.ReplyAsStaff(user.RequiredUserId, command.Body, command.Internal, saved.Value, now);
        if (replied.IsFailure)
        {
            await files.DeleteAsync(saved.Value, cancellationToken);
            return replied.Error!;
        }

        audit.Record("support.reply", nameof(SupportTicket), ticket.Id.ToString(), after: new { ticket.Reference, command.Internal, Attachments = saved.Value.Count });
        return await TicketViews.FullAsync(ticket, directory, now, cancellationToken);
    }
}

/// <param name="AssigneeUserId">Someone who works the help desk, or null to unassign.</param>
[Audited("support.assign")]
public sealed record AssignTicket(Guid Id, Guid? AssigneeUserId) : ICommand<TicketView>;

internal sealed class AssignTicketHandler(ISupportTicketRepository tickets, ISupportDirectory directory, ICurrentUser user, IAuditTrail audit, IClock clock)
    : ICommandHandler<AssignTicket, TicketView>
{
    public async Task<Result<TicketView>> Handle(AssignTicket command, CancellationToken cancellationToken)
    {
        if (await tickets.FindAsync(command.Id, cancellationToken) is not { } ticket)
        {
            return SupportErrors.NotFound;
        }

        if (command.AssigneeUserId is { } to && !(await directory.HoldersAsync(SupportTeam.RoleKeys, cancellationToken)).Any(p => p.Id == to))
        {
            return SupportErrors.NotAgent;
        }

        var before = ticket.AssigneeUserId;
        var assigned = ticket.Assign(command.AssigneeUserId, user.RequiredUserId, clock.UtcNow);
        if (assigned.IsFailure)
        {
            return assigned.Error!;
        }

        audit.Record("support.assign", nameof(SupportTicket), ticket.Id.ToString(), new { Assignee = before }, new { Assignee = ticket.AssigneeUserId });
        return await TicketViews.FullAsync(ticket, directory, clock.UtcNow, cancellationToken);
    }
}

[Audited("support.triage")]
public sealed record TriageTicket(Guid Id, TicketCategory Category, TicketPriority Priority) : ICommand<TicketView>;

internal sealed class TriageTicketHandler(ISupportTicketRepository tickets, ISupportDirectory directory, IAuditTrail audit, IClock clock)
    : ICommandHandler<TriageTicket, TicketView>
{
    public async Task<Result<TicketView>> Handle(TriageTicket command, CancellationToken cancellationToken)
    {
        if (await tickets.FindAsync(command.Id, cancellationToken) is not { } ticket)
        {
            return SupportErrors.NotFound;
        }

        var before = new { ticket.Category, ticket.Priority };
        var triaged = ticket.Triage(command.Category, command.Priority, clock.UtcNow);
        if (triaged.IsFailure)
        {
            return triaged.Error!;
        }

        audit.Record("support.triage", nameof(SupportTicket), ticket.Id.ToString(), before, new { ticket.Category, ticket.Priority });
        return await TicketViews.FullAsync(ticket, directory, clock.UtcNow, cancellationToken);
    }
}

[Audited("support.escalate")]
public sealed record EscalateTicket(Guid Id, string Reason) : ICommand<TicketView>;

internal sealed class EscalateTicketHandler(ISupportTicketRepository tickets, ISupportDirectory directory, IAuditTrail audit, IClock clock)
    : ICommandHandler<EscalateTicket, TicketView>
{
    public async Task<Result<TicketView>> Handle(EscalateTicket command, CancellationToken cancellationToken)
    {
        if (await tickets.FindAsync(command.Id, cancellationToken) is not { } ticket)
        {
            return SupportErrors.NotFound;
        }

        var escalated = ticket.Escalate(command.Reason, automatic: false, clock.UtcNow);
        if (escalated.IsFailure)
        {
            return escalated.Error!;
        }

        audit.Record("support.escalate", nameof(SupportTicket), ticket.Id.ToString(), after: new { ticket.EscalationReason });
        return await TicketViews.FullAsync(ticket, directory, clock.UtcNow, cancellationToken);
    }
}

public enum TicketAction
{
    Resolve,
    Reopen,
}

[Audited("support.status")]
public sealed record ChangeTicketStatus(Guid Id, TicketAction Action) : ICommand<TicketView>;

internal sealed class ChangeTicketStatusHandler(ISupportTicketRepository tickets, ISupportDirectory directory, IAuditTrail audit, IClock clock)
    : ICommandHandler<ChangeTicketStatus, TicketView>
{
    public async Task<Result<TicketView>> Handle(ChangeTicketStatus command, CancellationToken cancellationToken)
    {
        if (await tickets.FindAsync(command.Id, cancellationToken) is not { } ticket)
        {
            return SupportErrors.NotFound;
        }

        var before = ticket.Status;
        var now = clock.UtcNow;
        var changed = command.Action == TicketAction.Resolve ? ticket.Resolve(now) : ticket.Reopen(now);
        if (changed.IsFailure)
        {
            return changed.Error!;
        }

        audit.Record("support.status", nameof(SupportTicket), ticket.Id.ToString(), new { Status = before }, new { ticket.Status });
        return await TicketViews.FullAsync(ticket, directory, now, cancellationToken);
    }
}

/// <summary>Help-desk staff a ticket can be assigned to.</summary>
public sealed record ListSupportAgents : IQuery<IReadOnlyList<SupportAgentView>>;

internal sealed class ListSupportAgentsHandler(ISupportDirectory directory) : IQueryHandler<ListSupportAgents, IReadOnlyList<SupportAgentView>>
{
    public async Task<Result<IReadOnlyList<SupportAgentView>>> Handle(ListSupportAgents query, CancellationToken cancellationToken) =>
        Result.Success<IReadOnlyList<SupportAgentView>>(
            (await directory.HoldersAsync(SupportTeam.RoleKeys, cancellationToken)).OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .Select(p => new SupportAgentView(p.Id, p.Name)).ToList());
}

/// <summary>Staff open a file on a request, internal notes included. Each opening is audited.</summary>
[Audited("support.open_attachment")]
public sealed record OpenTicketAttachment(Guid TicketId, Guid AttachmentId) : ICommand<TicketFile>;

internal sealed class OpenTicketAttachmentHandler(ISupportTicketRepository tickets, IAuditTrail audit) : ICommandHandler<OpenTicketAttachment, TicketFile>
{
    public async Task<Result<TicketFile>> Handle(OpenTicketAttachment command, CancellationToken cancellationToken)
    {
        if (await tickets.FindAsync(command.TicketId, cancellationToken) is not { } ticket)
        {
            return SupportErrors.NotFound;
        }

        var found = TicketFiles.Find(ticket, command.AttachmentId, withInternal: true);
        if (found.IsSuccess)
        {
            audit.Record("support.open_attachment", nameof(SupportTicket), ticket.Id.ToString(), after: new { ticket.Reference, found.Value.FileName });
        }

        return found;
    }
}

/// <summary>
/// Runs the help desk's clocks (every few minutes): escalates requests nobody answered within the first-response
/// target, and closes resolved requests quiet for longer than the reopen window. Returns how many changed.
/// </summary>
public sealed record RunSupportTimers : ICommand<int>;

internal sealed class RunSupportTimersHandler(ISupportTicketRepository tickets, IClock clock) : ICommandHandler<RunSupportTimers, int>
{
    public async Task<Result<int>> Handle(RunSupportTimers command, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var changed = 0;
        foreach (var ticket in await tickets.UnansweredPastTargetAsync(now, cancellationToken))
        {
            if (ticket.Escalate($"No reply within the {ticket.Priority.ToString().ToLowerInvariant()}-priority first-response target.", automatic: true, now).IsSuccess)
            {
                changed++;
            }
        }

        changed += (await tickets.QuietResolvedAsync(now, cancellationToken)).Count(t => t.CloseIfQuiet(now));
        return changed;
    }
}
