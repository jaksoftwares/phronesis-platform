using Phronesis.Domain.Common;

namespace Phronesis.Domain.Commerce;

/// <summary>Where a marking-scheme request stands (decisions §7).</summary>
public enum MarkingSchemeRequestStatus
{
    /// <summary>Waiting for an academic reviewer or content manager; not before <see cref="MarkingSchemeRequest.ReviewableFrom"/>.</summary>
    UnderReview,

    /// <summary>Approved and priced: the invoice is open.</summary>
    AwaitingPayment,

    /// <summary>The scheme is in the requester's purchases.</summary>
    Fulfilled,

    Declined,

    Cancelled,
}

/// <summary>How a request was approved.</summary>
public enum MarkingSchemeApproval
{
    /// <summary>The product includes its marking schemes.</summary>
    Bundled,

    /// <summary>A guardian or verified teacher (O-16).</summary>
    Role,

    /// <summary>A reviewer approved it.</summary>
    Reviewed,
}

/// <summary>Raised on every change, so the requester is told (decisions §7.6).</summary>
public sealed record MarkingSchemeRequestChanged(Guid RequestId, MarkingSchemeRequestStatus Status, DateTimeOffset At) : DomainEvent(At);

/// <summary>
/// A buyer asking for the marking scheme of a paper they hold (P7.16). The policy (O-16) decides the path: approved at
/// once when the product includes schemes or the requester is a guardian or verified teacher, otherwise reviewed by
/// staff, not before a release delay so learners attempt the paper first. Approved requests for priced schemes wait
/// for the invoice to be paid. Fulfilled requests put the scheme in the requester's purchases.
/// </summary>
public sealed class MarkingSchemeRequest : AggregateRoot
{
    public const int MaxReasonLength = 500;

    /// <summary>How long after buying a paper a reviewed request may be approved (O-16).</summary>
    public static readonly TimeSpan ReleaseDelay = TimeSpan.FromHours(24);

    private MarkingSchemeRequest()
    {
    }

    /// <summary>Who asked; the scheme goes to them.</summary>
    public Guid RequesterId { get; private set; }

    /// <summary>The role they asked as (e.g. <c>guardian</c>, <c>learner</c>), for the record and the reports.</summary>
    public string Role { get; private set; } = string.Empty;

    /// <summary>The paper bought.</summary>
    public Guid PaperId { get; private set; }

    /// <summary>Its marking scheme (a resource).</summary>
    public Guid MarkingSchemeId { get; private set; }

    /// <summary>The store product the paper was bought in, whose policy applies.</summary>
    public Guid? ProductId { get; private set; }

    /// <summary>The learner whose paper it is, when a guardian asked for a linked learner's paper.</summary>
    public Guid? ForLearnerUserId { get; private set; }

    public string? Reason { get; private set; }

    public MarkingSchemeRequestStatus Status { get; private set; }

    public DateTimeOffset RequestedAt { get; private set; }

    /// <summary>The earliest a reviewer may approve it.</summary>
    public DateTimeOffset? ReviewableFrom { get; private set; }

    public MarkingSchemeApproval? Approval { get; private set; }

    public Guid? DecidedBy { get; private set; }

    public DateTimeOffset? DecidedAt { get; private set; }

    /// <summary>Why it was declined, and what to do next.</summary>
    public string? DeclineReason { get; private set; }

    public decimal? Price { get; private set; }

    /// <summary>The invoice for a priced scheme.</summary>
    public Guid? OrderId { get; private set; }

    public DateTimeOffset? FulfilledAt { get; private set; }

    public DateTimeOffset? CancelledAt { get; private set; }

    public bool IsOpen => Status is MarkingSchemeRequestStatus.UnderReview or MarkingSchemeRequestStatus.AwaitingPayment;

    public static readonly Error NotOpen = Error.Conflict("store.scheme_request_closed", "This request has already been decided.");

    public static readonly Error NotYet = Error.Conflict(
        "store.scheme_not_yet", "Marking schemes for learners are released a day after the paper is bought, so the paper is attempted first.");

    /// <summary>
    /// A new request. <paramref name="autoApproval"/> is how it is approved at once, or null for review (not before
    /// <paramref name="heldSince"/> plus the release delay). Call <see cref="Approved"/> next when approved at once.
    /// </summary>
    public static Result<MarkingSchemeRequest> Create(
        Guid requesterId, string role, Guid paperId, Guid markingSchemeId, Guid? productId, Guid? forLearnerUserId, string? reason,
        MarkingSchemeApproval? autoApproval, DateTimeOffset heldSince, DateTimeOffset at)
    {
        var text = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        if (text is { Length: > MaxReasonLength })
        {
            return Result.Failure<MarkingSchemeRequest>(new ValidationError(new Dictionary<string, string[]>
            {
                ["reason"] = [$"Keep the reason to {MaxReasonLength} characters."],
            }));
        }

        var request = new MarkingSchemeRequest
        {
            RequesterId = requesterId,
            Role = role,
            PaperId = paperId,
            MarkingSchemeId = markingSchemeId,
            ProductId = productId,
            ForLearnerUserId = forLearnerUserId,
            Reason = text,
            Status = MarkingSchemeRequestStatus.UnderReview,
            RequestedAt = at,
            Approval = autoApproval,
            ReviewableFrom = autoApproval is null ? Max(heldSince + ReleaseDelay, at) : null,
        };
        if (autoApproval is null)
        {
            request.Raise(new MarkingSchemeRequestChanged(request.Id, request.Status, at));
        }

        return request;
    }

    private static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    /// <summary>A reviewer approves it, once the release delay has passed. Call <see cref="Approved"/> next.</summary>
    public Result Approve(Guid by, DateTimeOffset at)
    {
        if (Status != MarkingSchemeRequestStatus.UnderReview || Approval is not null)
        {
            return Result.Failure(NotOpen);
        }

        if (ReviewableFrom is { } from && at < from)
        {
            return Result.Failure(NotYet);
        }

        Approval = MarkingSchemeApproval.Reviewed;
        DecidedBy = by;
        DecidedAt = at;
        return Result.Success();
    }

    /// <summary>After approval: with nothing to pay it is fulfilled; with a price it waits for <paramref name="orderId"/> to be paid.</summary>
    public void Approved(decimal? price, Guid? orderId, DateTimeOffset at)
    {
        if (Approval is null || Status != MarkingSchemeRequestStatus.UnderReview)
        {
            throw new InvalidOperationException("Only an approved request moves on.");
        }

        DecidedAt ??= at;
        if (price is > 0 && orderId is { } order)
        {
            Price = price;
            OrderId = order;
            Status = MarkingSchemeRequestStatus.AwaitingPayment;
        }
        else
        {
            Status = MarkingSchemeRequestStatus.Fulfilled;
            FulfilledAt = at;
        }

        Raise(new MarkingSchemeRequestChanged(Id, Status, at));
    }

    /// <summary>The invoice was paid: the scheme is released.</summary>
    public void Paid(DateTimeOffset at)
    {
        if (Status != MarkingSchemeRequestStatus.AwaitingPayment)
        {
            return;
        }

        Status = MarkingSchemeRequestStatus.Fulfilled;
        FulfilledAt = at;
        Raise(new MarkingSchemeRequestChanged(Id, Status, at));
    }

    /// <summary>A reviewer declines it, saying why and what to do next.</summary>
    public Result Decline(string reason, Guid by, DateTimeOffset at)
    {
        if (Status != MarkingSchemeRequestStatus.UnderReview)
        {
            return Result.Failure(NotOpen);
        }

        var text = reason?.Trim() ?? string.Empty;
        if (text.Length is 0 or > MaxReasonLength)
        {
            return Result.Failure(new ValidationError(new Dictionary<string, string[]>
            {
                ["reason"] = [$"Say why, and what the requester can do next, in up to {MaxReasonLength} characters."],
            }));
        }

        Status = MarkingSchemeRequestStatus.Declined;
        DeclineReason = text;
        DecidedBy = by;
        DecidedAt = at;
        Raise(new MarkingSchemeRequestChanged(Id, Status, at));
        return Result.Success();
    }

    /// <summary>The requester withdraws it before it is fulfilled.</summary>
    public Result Cancel(DateTimeOffset at)
    {
        if (!IsOpen)
        {
            return Result.Failure(NotOpen);
        }

        Status = MarkingSchemeRequestStatus.Cancelled;
        CancelledAt = at;
        Raise(new MarkingSchemeRequestChanged(Id, Status, at));
        return Result.Success();
    }
}
