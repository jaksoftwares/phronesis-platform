using Phronesis.Domain.Common;

namespace Phronesis.Domain.Support;

/// <summary>What a help request is about; decides who picks it up and its starting priority.</summary>
public enum TicketCategory
{
    Account = 1,
    Payments = 2,
    Classes = 3,
    Learning = 4,
    Store = 5,
    Teaching = 6,
    Technical = 7,
    Other = 8,
}

public enum TicketPriority
{
    Low = 1,
    Normal = 2,
    High = 3,
    Urgent = 4,
}

/// <summary>
/// New: nobody on the help desk has answered yet. Open: the help desk owes the next step. WaitingOnRequester: the help
/// desk answered and is waiting for the requester. Resolved: the help desk considers it done; the requester can reply
/// to reopen it for <see cref="SupportTicket.ReopenWindow"/>, after which it closes. Closed: finished.
/// </summary>
public enum TicketStatus
{
    New = 1,
    Open = 2,
    WaitingOnRequester = 3,
    Resolved = 4,
    Closed = 5,
}

/// <summary>A file attached to a ticket message, kept in private storage.</summary>
public sealed record TicketAttachment(Guid Id, string Key, string FileName, string ContentType, long SizeBytes);

/// <summary>Service targets by priority, in working time (<see cref="WorkingHours"/>).</summary>
public static class SupportSla
{
    public static TimeSpan FirstResponse(TicketPriority priority) => priority switch
    {
        TicketPriority.Urgent => TimeSpan.FromHours(1),
        TicketPriority.High => TimeSpan.FromHours(2),
        TicketPriority.Normal => TimeSpan.FromHours(4),
        _ => WorkingHours.Day,
    };

    public static TimeSpan Resolution(TicketPriority priority) => priority switch
    {
        TicketPriority.Urgent => WorkingHours.Day,
        TicketPriority.High => 2 * WorkingHours.Day,
        TicketPriority.Normal => 3 * WorkingHours.Day,
        _ => 5 * WorkingHours.Day,
    };

    /// <summary>Payments problems start high (money and access are at stake); everything else normal.</summary>
    public static TicketPriority StartingPriority(TicketCategory category) =>
        category == TicketCategory.Payments ? TicketPriority.High : TicketPriority.Normal;
}

/// <summary>One message on a ticket: from the requester, a help-desk reply, or an internal note only staff see.</summary>
public sealed class TicketMessage : Entity
{
    public const int MaxBodyLength = 5000;
    public const int MaxAttachments = 3;

    private TicketMessage()
    {
    }

    internal TicketMessage(Guid ticketId, Guid authorUserId, bool byStaff, bool isInternal, string body, IReadOnlyList<TicketAttachment> attachments, DateTimeOffset at)
    {
        TicketId = ticketId;
        AuthorUserId = authorUserId;
        ByStaff = byStaff;
        IsInternal = isInternal;
        Body = body;
        Attachments = attachments;
        CreatedAt = at;
    }

    public Guid TicketId { get; private set; }

    public Guid AuthorUserId { get; private set; }

    public bool ByStaff { get; private set; }

    /// <summary>An internal note: never shown to the requester.</summary>
    public bool IsInternal { get; private set; }

    public string Body { get; private set; } = string.Empty;

    public IReadOnlyList<TicketAttachment> Attachments { get; private set; } = [];

    public DateTimeOffset CreatedAt { get; private set; }
}

/// <summary>
/// A request for help (P9.3). Anyone signed in can raise one from any screen; the page they were on is kept. The help
/// desk triages, assigns, answers (or writes internal notes), escalates and resolves it against service targets by
/// priority; the requester can reply, close it and rate the help they got.
/// </summary>
public sealed class SupportTicket : AggregateRoot
{
    public const int MaxSubjectLength = 150;
    public const int MaxPagePathLength = 300;
    public const int MaxReasonLength = 500;
    public const int MaxRatingCommentLength = 1000;

    /// <summary>How long after resolving the requester can reply to reopen it.</summary>
    public static readonly TimeSpan ReopenWindow = TimeSpan.FromDays(7);

    private readonly List<TicketMessage> _messages = [];

    private SupportTicket()
    {
    }

    /// <summary>Sequential, for people to quote: shown as <see cref="Reference"/>.</summary>
    public long Number { get; private set; }

    public string Reference => $"T-{Number:D5}";

    public Guid RequesterUserId { get; private set; }

    public TicketCategory Category { get; private set; }

    public TicketPriority Priority { get; private set; }

    public TicketStatus Status { get; private set; }

    public string Subject { get; private set; } = string.Empty;

    /// <summary>The page the requester was on when they asked for help.</summary>
    public string? PagePath { get; private set; }

    public Guid? AssigneeUserId { get; private set; }

    public bool Escalated { get; private set; }

    public DateTimeOffset? EscalatedAt { get; private set; }

    public string? EscalationReason { get; private set; }

    public DateTimeOffset FirstResponseDue { get; private set; }

    public DateTimeOffset? FirstRespondedAt { get; private set; }

    public DateTimeOffset ResolveDue { get; private set; }

    public DateTimeOffset? ResolvedAt { get; private set; }

    public DateTimeOffset? ClosedAt { get; private set; }

    /// <summary>1 to 5, from the requester once it is resolved.</summary>
    public int? Rating { get; private set; }

    public string? RatingComment { get; private set; }

    public DateTimeOffset? RatedAt { get; private set; }

    public DateTimeOffset LastActivityAt { get; private set; }

    public IReadOnlyList<TicketMessage> Messages => _messages.AsReadOnly();

    public bool IsFinished => Status is TicketStatus.Resolved or TicketStatus.Closed;

    public bool ResponseOverdue(DateTimeOffset now) => FirstRespondedAt is null && !IsFinished && FirstResponseDue <= now;

    public bool ResolutionOverdue(DateTimeOffset now) => !IsFinished && ResolveDue <= now;

    /// <param name="number">The next ticket number, reserved by the caller.</param>
    public static Result<SupportTicket> Submit(
        long number, Guid requesterUserId, TicketCategory category, string subject, string body, string? pagePath, IReadOnlyList<TicketAttachment> attachments, DateTimeOffset now)
    {
        var errors = new Dictionary<string, string[]>();
        subject = subject?.Trim() ?? string.Empty;
        if (!Enum.IsDefined(category))
        {
            errors["category"] = ["Choose what your request is about."];
        }

        if (subject.Length == 0 || subject.Length > MaxSubjectLength)
        {
            errors["subject"] = [$"Sum up your request in up to {MaxSubjectLength} characters."];
        }

        CheckMessage(body, attachments, errors);
        pagePath = string.IsNullOrWhiteSpace(pagePath) ? null : pagePath.Trim();
        if (pagePath is not null && (!pagePath.StartsWith('/') || pagePath.StartsWith("//", StringComparison.Ordinal) || pagePath.Length > MaxPagePathLength))
        {
            errors["pagePath"] = ["The page must be a path in the app, such as /learn/classes."];
        }

        if (errors.Count > 0)
        {
            return Result.Failure<SupportTicket>(new ValidationError(errors));
        }

        var priority = SupportSla.StartingPriority(category);
        var ticket = new SupportTicket
        {
            Number = number,
            RequesterUserId = requesterUserId,
            Category = category,
            Priority = priority,
            Status = TicketStatus.New,
            Subject = subject,
            PagePath = pagePath,
            LastActivityAt = now,
        };
        ticket.SetTargets(now, priority);
        ticket._messages.Add(new TicketMessage(ticket.Id, requesterUserId, false, false, body.Trim(), attachments, now));
        ticket.Raise(new TicketRaised(ticket.Id, now));
        return ticket;
    }

    /// <summary>The requester writes back. Reopens a resolved ticket; a closed one takes a new request.</summary>
    public Result<TicketMessage> ReplyAsRequester(string body, IReadOnlyList<TicketAttachment> attachments, DateTimeOffset now)
    {
        if (Status == TicketStatus.Closed)
        {
            return Result.Failure<TicketMessage>(Error.Conflict("support.ticket_closed", "This request is closed. Start a new one if you still need help."));
        }

        var checkedMessage = Checked(body, attachments);
        if (checkedMessage.IsFailure)
        {
            return Result.Failure<TicketMessage>(checkedMessage.Error!);
        }

        var message = Add(RequesterUserId, byStaff: false, isInternal: false, body, attachments, now);
        if (Status != TicketStatus.New)
        {
            Status = TicketStatus.Open;
        }

        ResolvedAt = null;
        return message;
    }

    /// <summary>
    /// The help desk answers (the requester sees it and is asked to reply) or writes an internal note (staff only). The
    /// first person to answer takes the ticket if nobody has it.
    /// </summary>
    public Result<TicketMessage> ReplyAsStaff(Guid staffUserId, string body, bool isInternal, IReadOnlyList<TicketAttachment> attachments, DateTimeOffset now)
    {
        if (Status == TicketStatus.Closed && !isInternal)
        {
            return Result.Failure<TicketMessage>(Error.Conflict("support.ticket_closed", "This request is closed; only internal notes can be added."));
        }

        var checkedMessage = Checked(body, attachments);
        if (checkedMessage.IsFailure)
        {
            return Result.Failure<TicketMessage>(checkedMessage.Error!);
        }

        var message = Add(staffUserId, byStaff: true, isInternal, body, attachments, now);
        if (!isInternal)
        {
            FirstRespondedAt ??= now;
            Status = TicketStatus.WaitingOnRequester;
            ResolvedAt = null;
            AssigneeUserId ??= staffUserId;
        }

        return message;
    }

    public Result Assign(Guid? assigneeUserId, Guid byUserId, DateTimeOffset now)
    {
        if (Status == TicketStatus.Closed)
        {
            return Result.Failure(Error.Conflict("support.ticket_closed", "This request is closed."));
        }

        if (assigneeUserId == AssigneeUserId)
        {
            return Result.Success();
        }

        AssigneeUserId = assigneeUserId;
        if (Status == TicketStatus.New && assigneeUserId is not null)
        {
            Status = TicketStatus.Open;
        }

        LastActivityAt = now;
        if (assigneeUserId is { } to)
        {
            Raise(new TicketAssigned(Id, to, byUserId, now));
        }

        return Result.Success();
    }

    /// <summary>Changes the category or priority; a new priority moves the targets, counted from when it was raised.</summary>
    public Result Triage(TicketCategory category, TicketPriority priority, DateTimeOffset now)
    {
        if (!Enum.IsDefined(category) || !Enum.IsDefined(priority))
        {
            return Result.Failure(new ValidationError(new Dictionary<string, string[]> { ["priority"] = ["Choose a listed category and priority."] }));
        }

        if (Status == TicketStatus.Closed)
        {
            return Result.Failure(Error.Conflict("support.ticket_closed", "This request is closed."));
        }

        Category = category;
        if (priority != Priority)
        {
            Priority = priority;
            SetTargets(_messages.Count > 0 ? _messages[0].CreatedAt : now, priority);
        }

        LastActivityAt = now;
        return Result.Success();
    }

    /// <summary>Raises it to the admins: by a member of the help desk, or automatically when the first reply is late.</summary>
    public Result Escalate(string reason, bool automatic, DateTimeOffset now)
    {
        reason = reason?.Trim() ?? string.Empty;
        if (reason.Length == 0 || reason.Length > MaxReasonLength)
        {
            return Result.Failure(new ValidationError(new Dictionary<string, string[]> { ["reason"] = [$"Say why, in up to {MaxReasonLength} characters."] }));
        }

        if (IsFinished)
        {
            return Result.Failure(Error.Conflict("support.ticket_finished", "This request is already resolved."));
        }

        if (Escalated)
        {
            return Result.Failure(Error.Conflict("support.already_escalated", "This request has already been escalated."));
        }

        Escalated = true;
        EscalatedAt = now;
        EscalationReason = reason;
        LastActivityAt = now;
        Raise(new TicketEscalated(Id, automatic, now));
        return Result.Success();
    }

    public Result Resolve(DateTimeOffset now)
    {
        if (IsFinished)
        {
            return Result.Failure(Error.Conflict("support.ticket_finished", "This request is already resolved."));
        }

        Status = TicketStatus.Resolved;
        ResolvedAt = now;
        LastActivityAt = now;
        Raise(new TicketResolved(Id, now));
        return Result.Success();
    }

    /// <summary>The help desk takes a resolved ticket back up.</summary>
    public Result Reopen(DateTimeOffset now)
    {
        if (Status != TicketStatus.Resolved)
        {
            return Result.Failure(Error.Conflict("support.not_resolved", "Only a resolved request can be reopened."));
        }

        Status = TicketStatus.Open;
        ResolvedAt = null;
        LastActivityAt = now;
        return Result.Success();
    }

    /// <summary>The requester no longer needs help.</summary>
    public Result Close(DateTimeOffset now)
    {
        if (Status == TicketStatus.Closed)
        {
            return Result.Failure(Error.Conflict("support.ticket_closed", "This request is already closed."));
        }

        Status = TicketStatus.Closed;
        ClosedAt = now;
        LastActivityAt = now;
        return Result.Success();
    }

    /// <summary>Closes a resolved ticket nobody reopened within <see cref="ReopenWindow"/>; false if it isn't due.</summary>
    public bool CloseIfQuiet(DateTimeOffset now)
    {
        if (Status != TicketStatus.Resolved || ResolvedAt is not { } resolved || resolved + ReopenWindow > now)
        {
            return false;
        }

        Status = TicketStatus.Closed;
        ClosedAt = now;
        return true;
    }

    public Result Rate(int rating, string? comment, DateTimeOffset now)
    {
        if (!IsFinished)
        {
            return Result.Failure(Error.Conflict("support.not_resolved", "You can rate the help once your request is resolved."));
        }

        if (Rating is not null)
        {
            return Result.Failure(Error.Conflict("support.already_rated", "You have already rated this request."));
        }

        comment = string.IsNullOrWhiteSpace(comment) ? null : comment.Trim();
        if (rating is < 1 or > 5 || comment?.Length > MaxRatingCommentLength)
        {
            return Result.Failure(new ValidationError(new Dictionary<string, string[]>
            {
                ["rating"] = [$"Rate from 1 to 5, with an optional comment of up to {MaxRatingCommentLength} characters."],
            }));
        }

        Rating = rating;
        RatingComment = comment;
        RatedAt = now;
        return Result.Success();
    }

    private TicketMessage Add(Guid authorUserId, bool byStaff, bool isInternal, string body, IReadOnlyList<TicketAttachment> attachments, DateTimeOffset now)
    {
        var message = new TicketMessage(Id, authorUserId, byStaff, isInternal, body.Trim(), attachments, now);
        _messages.Add(message);
        LastActivityAt = now;
        Raise(new TicketReplied(Id, message.Id, byStaff, isInternal, now));
        return message;
    }

    private void SetTargets(DateTimeOffset from, TicketPriority priority)
    {
        FirstResponseDue = WorkingHours.Add(from, SupportSla.FirstResponse(priority));
        ResolveDue = WorkingHours.Add(from, SupportSla.Resolution(priority));
    }

    private static Result Checked(string body, IReadOnlyList<TicketAttachment> attachments)
    {
        var errors = new Dictionary<string, string[]>();
        CheckMessage(body, attachments, errors);
        return errors.Count > 0 ? Result.Failure(new ValidationError(errors)) : Result.Success();
    }

    private static void CheckMessage(string body, IReadOnlyList<TicketAttachment> attachments, Dictionary<string, string[]> errors)
    {
        var length = body?.Trim().Length ?? 0;
        if (length == 0 || length > TicketMessage.MaxBodyLength)
        {
            errors["body"] = [$"Write your message in up to {TicketMessage.MaxBodyLength} characters."];
        }

        if (attachments.Count > TicketMessage.MaxAttachments)
        {
            errors["files"] = [$"Attach up to {TicketMessage.MaxAttachments} files."];
        }
    }
}

public sealed record TicketRaised(Guid TicketId, DateTimeOffset At) : DomainEvent(At);

public sealed record TicketReplied(Guid TicketId, Guid MessageId, bool ByStaff, bool Internal, DateTimeOffset At) : DomainEvent(At);

public sealed record TicketAssigned(Guid TicketId, Guid AssigneeUserId, Guid ByUserId, DateTimeOffset At) : DomainEvent(At);

public sealed record TicketEscalated(Guid TicketId, bool Automatic, DateTimeOffset At) : DomainEvent(At);

public sealed record TicketResolved(Guid TicketId, DateTimeOffset At) : DomainEvent(At);
