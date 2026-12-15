using FluentValidation;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Identity;
using Phronesis.Application.Notifications;
using Phronesis.Application.People;
using Phronesis.Domain.Commerce;
using Phronesis.Domain.Common;
using Phronesis.Domain.Content;
using Phronesis.Domain.Notifications;

namespace Phronesis.Application.Commerce;

public interface IMarkingSchemeRequestRepository
{
    void Add(MarkingSchemeRequest request);

    Task<MarkingSchemeRequest?> FindAsync(Guid id, CancellationToken cancellationToken);

    Task<MarkingSchemeRequest?> FindByOrderAsync(Guid orderId, CancellationToken cancellationToken);

    /// <summary>The requester's open request (under review or awaiting payment) for this paper, if any.</summary>
    Task<MarkingSchemeRequest?> OpenAsync(Guid requesterId, Guid paperId, CancellationToken cancellationToken);

    /// <summary>Someone's requests, newest first.</summary>
    Task<IReadOnlyList<MarkingSchemeRequest>> ForRequesterAsync(Guid requesterId, CancellationToken cancellationToken);

    /// <summary>For staff: by status (all when not given), oldest first so the queue is worked in order.</summary>
    Task<PagedResult<MarkingSchemeRequest>> QueueAsync(MarkingSchemeRequestStatus? status, PageRequest page, CancellationToken cancellationToken);
}

/// <summary>A marking-scheme request, with the paper, the people and the invoice when priced.</summary>
public sealed record MarkingSchemeRequestView(
    Guid Id, Guid PaperId, string PaperReference, string PaperTitle, MarkingSchemeRequestStatus Status, string Role, string? Reason,
    DateTimeOffset RequestedAt, DateTimeOffset? ReviewableFrom, MarkingSchemeApproval? Approval, DateTimeOffset? DecidedAt, string? DeclineReason,
    decimal? Price, Guid? OrderId, string? OrderReference, DateTimeOffset? FulfilledAt, Guid RequesterId, string RequesterName, string? ForLearnerName);

public static class MarkingSchemeErrors
{
    public static readonly Error NotFound = Error.NotFound("store.scheme_request_not_found", "There is no such request.");

    public static readonly Error NoScheme = Error.NotFound("store.no_marking_scheme", "This paper has no marking scheme to release.");

    public static readonly Error AlreadyHeld = Error.Conflict("store.scheme_already_held", "You already have this marking scheme in your purchases.");
}

/// <summary>
/// Releasing marking schemes (P7.16, O-16): who is approved at once, and what happens on approval: an invoice when the
/// product prices schemes, otherwise the scheme goes straight into the requester's purchases.
/// </summary>
public sealed class MarkingSchemeRelease(
    IOrderRepository orders, IPaybillSettings paybill, IPaymentProvider provider, EntitlementLedger ledger)
{
    /// <summary>Guardians and verified teachers are approved at once; others are reviewed (O-16). Products that include schemes release them to everyone.</summary>
    public static MarkingSchemeApproval? AutoApproval(StoreProduct? product, IReadOnlySet<string> roles, bool verifiedTeacher) =>
        product?.MarkingSchemesIncluded == true ? MarkingSchemeApproval.Bundled
        : roles.Contains(Roles.Guardian.Key) || verifiedTeacher ? MarkingSchemeApproval.Role
        : null;

    /// <summary>The role recorded on the request: the one that decided the path, else the person's member role.</summary>
    public static string RoleOf(IReadOnlySet<string> roles, bool verifiedTeacher) =>
        roles.Contains(Roles.Guardian.Key) ? Roles.Guardian.Key
        : verifiedTeacher ? Roles.Teacher.Key
        : new[] { Roles.Learner.Key, Roles.Buyer.Key, Roles.Teacher.Key }.FirstOrDefault(roles.Contains) ?? roles.OrderBy(r => r, StringComparer.Ordinal).FirstOrDefault() ?? "member";

    /// <summary>Moves an approved request on: an invoice for a priced scheme, otherwise the scheme into the requester's purchases.</summary>
    public async Task<Result> ReleaseAsync(MarkingSchemeRequest request, StoreProduct? product, string schemeTitle, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var price = product is { MarkingSchemesIncluded: false, MarkingSchemePrice: { } p } ? p : (decimal?)null;
        if (price is { } amount)
        {
            if (!provider.IsAvailable)
            {
                return Result.Failure(OrderErrors.PaybillNotSet);
            }

            var order = Order.ForMarkingScheme(
                request.Id, request.MarkingSchemeId, $"Marking scheme: {schemeTitle}", amount, request.RequesterId,
                await orders.NextInvoiceNumberAsync(cancellationToken), now, paybill.InvoiceValidity);
            orders.Add(order);
            request.Approved(amount, order.Id, now);
            return Result.Success();
        }

        var granted = ledger.Grant(
            request.RequesterId, EntitlementCatalogue.StorePaper(request.MarkingSchemeId), null, null, now, null, EntitlementSource.Purchase, request.Id, null, null);
        if (granted.IsFailure)
        {
            return Result.Failure(granted.Error);
        }

        request.Approved(null, null, now);
        return Result.Success();
    }
}

internal static class MarkingSchemeViews
{
    public static async Task<MarkingSchemeRequestView> OfAsync(
        MarkingSchemeRequest r, IStorePapers papers, IOrderRepository orders, IIdentityRepository identity, CancellationToken cancellationToken)
    {
        var paper = (await papers.FindAsync([r.PaperId], cancellationToken)).SingleOrDefault();
        var order = r.OrderId is { } id ? await orders.FindAsync(id, cancellationToken) : null;
        var requester = await identity.FindUserAsync(r.RequesterId, cancellationToken);
        var learner = r.ForLearnerUserId is { } l ? await identity.FindUserAsync(l, cancellationToken) : null;
        return new MarkingSchemeRequestView(
            r.Id, r.PaperId, paper?.Reference ?? string.Empty, paper is null ? "Unknown paper" : StoreCatalogue.Live(paper).Title, r.Status, r.Role, r.Reason,
            r.RequestedAt, r.ReviewableFrom, r.Approval, r.DecidedAt, r.DeclineReason, r.Price, r.OrderId, order?.Reference, r.FulfilledAt,
            r.RequesterId, requester?.DisplayName ?? string.Empty, learner?.DisplayName);
    }
}

// ---------------------------------------------------------------- the requester

/// <summary>
/// Ask for the marking scheme of a paper you bought, or (as a guardian) of a paper a linked learner holds. The policy
/// decides the path (O-16); asking again while a request is open returns it.
/// </summary>
[Audited("store.scheme_request")]
public sealed record RequestMarkingScheme(Guid PaperId, Guid? ForLearnerId, string? Reason) : ICommand<MarkingSchemeRequestView>;

internal sealed class RequestMarkingSchemeValidator : AbstractValidator<RequestMarkingScheme>
{
    public RequestMarkingSchemeValidator() =>
        RuleFor(c => c.Reason).MaximumLength(MarkingSchemeRequest.MaxReasonLength).WithMessage($"Keep the reason to {MarkingSchemeRequest.MaxReasonLength} characters.");
}

internal sealed class RequestMarkingSchemeHandler(
    IMarkingSchemeRequestRepository requests, StorePurchases purchases, IStorePapers papers, IStoreProductRepository products, IGuardianLinkRepository links,
    ITeacherRepository teachers, MarkingSchemeRelease release, IOrderRepository orders, IIdentityRepository identity, IUnitOfWork unitOfWork,
    IAuditTrail audit, ICurrentUser user, IClock clock)
    : ICommandHandler<RequestMarkingScheme, MarkingSchemeRequestView>
{
    public async Task<Result<MarkingSchemeRequestView>> Handle(RequestMarkingScheme command, CancellationToken cancellationToken)
    {
        var me = user.RequiredUserId;
        var now = clock.UtcNow;
        var holder = me;
        if (command.ForLearnerId is { } learnerId)
        {
            if (await links.FindLearnerAsync(learnerId, cancellationToken) is not { } learner
                || (learner.UserId != me && !await links.ActiveLinkExistsAsync(learnerId, me, cancellationToken)))
            {
                return OrderErrors.NotYourLearner;
            }

            holder = learner.UserId;
        }

        if ((await purchases.HeldByAsync(holder, cancellationToken)).FirstOrDefault(h => h.PaperId == command.PaperId) is not { } held)
        {
            return PurchaseErrors.NotHeld;
        }

        if ((await papers.FindAsync([command.PaperId], cancellationToken)).SingleOrDefault() is not { MarkingSchemeId: { } schemeId } paper
            || (await papers.FindAsync([schemeId], cancellationToken)).SingleOrDefault() is not { } scheme
            || StorePurchases.LiveFile(scheme) is not { } live)
        {
            return MarkingSchemeErrors.NoScheme;
        }

        if ((await purchases.HeldByAsync(me, cancellationToken)).Any(h => h.PaperId == schemeId))
        {
            return MarkingSchemeErrors.AlreadyHeld;
        }

        if (await requests.OpenAsync(me, paper.Id, cancellationToken) is { } open)
        {
            // An invoice left to expire or cancelled ends that request; asking again starts afresh.
            var stale = open.OrderId is { } orderId && await orders.FindAsync(orderId, cancellationToken) is { } order && order.StatusAt(now) is OrderStatus.Expired or OrderStatus.Cancelled;
            if (!stale)
            {
                return await MarkingSchemeViews.OfAsync(open, papers, orders, identity, cancellationToken);
            }

            open.Cancel(now);
        }

        var product = held.ProductId is { } productId ? await products.FindAsync(productId, cancellationToken) : null;
        var verifiedTeacher = user.Roles.Contains(Roles.Teacher.Key) && await teachers.FindProfileByUserAsync(me, cancellationToken) is { CanTeach: true };
        var auto = MarkingSchemeRelease.AutoApproval(product, user.Roles, verifiedTeacher);
        var created = MarkingSchemeRequest.Create(
            me, MarkingSchemeRelease.RoleOf(user.Roles, verifiedTeacher), paper.Id, schemeId, product?.Id, holder == me ? null : holder, command.Reason,
            auto, held.Entitlement.StartsAt, now);
        if (created.IsFailure)
        {
            return created.Error;
        }

        var request = created.Value;
        requests.Add(request);
        if (auto is not null && await release.ReleaseAsync(request, product, live.Title, now, cancellationToken) is { IsFailure: true } failed)
        {
            return failed.Error;
        }

        audit.Record("store.scheme_request", nameof(MarkingSchemeRequest), request.Id.ToString(), after: new
        {
            Paper = paper.Reference, request.Role, request.Status, request.Approval, request.Price, request.OrderId, request.ReviewableFrom,
        });
        await unitOfWork.FlushAsync(cancellationToken);
        return await MarkingSchemeViews.OfAsync(request, papers, orders, identity, cancellationToken);
    }
}

public sealed record ListMyMarkingSchemeRequests : IQuery<IReadOnlyList<MarkingSchemeRequestView>>;

internal sealed class ListMyMarkingSchemeRequestsHandler(
    IMarkingSchemeRequestRepository requests, IStorePapers papers, IOrderRepository orders, IIdentityRepository identity, ICurrentUser user)
    : IQueryHandler<ListMyMarkingSchemeRequests, IReadOnlyList<MarkingSchemeRequestView>>
{
    public async Task<Result<IReadOnlyList<MarkingSchemeRequestView>>> Handle(ListMyMarkingSchemeRequests query, CancellationToken cancellationToken)
    {
        var views = new List<MarkingSchemeRequestView>();
        foreach (var r in await requests.ForRequesterAsync(user.RequiredUserId, cancellationToken))
        {
            views.Add(await MarkingSchemeViews.OfAsync(r, papers, orders, identity, cancellationToken));
        }

        return views;
    }
}

/// <summary>Withdraw a request before it is fulfilled; an open invoice for it is cancelled too.</summary>
[Audited("store.scheme_cancel")]
public sealed record CancelMarkingSchemeRequest(Guid Id) : ICommand<MarkingSchemeRequestView>;

internal sealed class CancelMarkingSchemeRequestHandler(
    IMarkingSchemeRequestRepository requests, IStorePapers papers, IOrderRepository orders, IIdentityRepository identity, IAuditTrail audit, ICurrentUser user, IClock clock)
    : ICommandHandler<CancelMarkingSchemeRequest, MarkingSchemeRequestView>
{
    public async Task<Result<MarkingSchemeRequestView>> Handle(CancelMarkingSchemeRequest command, CancellationToken cancellationToken)
    {
        if (await requests.FindAsync(command.Id, cancellationToken) is not { } request || request.RequesterId != user.RequiredUserId)
        {
            return MarkingSchemeErrors.NotFound;
        }

        var now = clock.UtcNow;
        var cancelled = request.Cancel(now);
        if (cancelled.IsFailure)
        {
            return cancelled.Error;
        }

        if (request.OrderId is { } orderId && await orders.FindAsync(orderId, cancellationToken) is { } order && order.IsOpenAt(now))
        {
            order.Cancel(now);
        }

        audit.Record("store.scheme_cancel", nameof(MarkingSchemeRequest), request.Id.ToString(), after: new { request.Status });
        return await MarkingSchemeViews.OfAsync(request, papers, orders, identity, cancellationToken);
    }
}

// ---------------------------------------------------------------- staff

public sealed record ListMarkingSchemeRequests(MarkingSchemeRequestStatus? Status, int Page = 1, int Size = PageRequest.DefaultSize)
    : IQuery<PagedResult<MarkingSchemeRequestView>>;

internal sealed class ListMarkingSchemeRequestsHandler(
    IMarkingSchemeRequestRepository requests, IStorePapers papers, IOrderRepository orders, IIdentityRepository identity)
    : IQueryHandler<ListMarkingSchemeRequests, PagedResult<MarkingSchemeRequestView>>
{
    public async Task<Result<PagedResult<MarkingSchemeRequestView>>> Handle(ListMarkingSchemeRequests query, CancellationToken cancellationToken)
    {
        var page = await requests.QueueAsync(query.Status, new PageRequest(query.Page, query.Size), cancellationToken);
        var views = new List<MarkingSchemeRequestView>();
        foreach (var r in page.Items)
        {
            views.Add(await MarkingSchemeViews.OfAsync(r, papers, orders, identity, cancellationToken));
        }

        return new PagedResult<MarkingSchemeRequestView>(views, page.Page, page.Size, page.TotalItems);
    }
}

/// <summary>A reviewer approves a request once the release delay has passed; a priced scheme then waits for its invoice to be paid.</summary>
[Audited("store.scheme_approve")]
public sealed record ApproveMarkingSchemeRequest(Guid Id) : ICommand<MarkingSchemeRequestView>;

internal sealed class ApproveMarkingSchemeRequestHandler(
    IMarkingSchemeRequestRepository requests, IStoreProductRepository products, IStorePapers papers, MarkingSchemeRelease release, IOrderRepository orders,
    IIdentityRepository identity, IUnitOfWork unitOfWork, IAuditTrail audit, ICurrentUser user, IClock clock)
    : ICommandHandler<ApproveMarkingSchemeRequest, MarkingSchemeRequestView>
{
    public async Task<Result<MarkingSchemeRequestView>> Handle(ApproveMarkingSchemeRequest command, CancellationToken cancellationToken)
    {
        if (await requests.FindAsync(command.Id, cancellationToken) is not { } request)
        {
            return MarkingSchemeErrors.NotFound;
        }

        var now = clock.UtcNow;
        var approved = request.Approve(user.RequiredUserId, now);
        if (approved.IsFailure)
        {
            return approved.Error;
        }

        var product = request.ProductId is { } id ? await products.FindAsync(id, cancellationToken) : null;
        var scheme = (await papers.FindAsync([request.MarkingSchemeId], cancellationToken)).SingleOrDefault();
        if (scheme is null || StorePurchases.LiveFile(scheme) is not { } live)
        {
            return MarkingSchemeErrors.NoScheme;
        }

        var released = await release.ReleaseAsync(request, product, live.Title, now, cancellationToken);
        if (released.IsFailure)
        {
            return released.Error;
        }

        audit.Record("store.scheme_approve", nameof(MarkingSchemeRequest), request.Id.ToString(), after: new { request.Status, request.RequesterId, request.Price, request.OrderId });
        await unitOfWork.FlushAsync(cancellationToken);
        return await MarkingSchemeViews.OfAsync(request, papers, orders, identity, cancellationToken);
    }
}

/// <summary>A reviewer declines a request, saying why and what the requester can do next.</summary>
[Audited("store.scheme_decline")]
public sealed record DeclineMarkingSchemeRequest(Guid Id, string Reason) : ICommand<MarkingSchemeRequestView>;

internal sealed class DeclineMarkingSchemeRequestHandler(
    IMarkingSchemeRequestRepository requests, IStorePapers papers, IOrderRepository orders, IIdentityRepository identity, IAuditTrail audit, ICurrentUser user, IClock clock)
    : ICommandHandler<DeclineMarkingSchemeRequest, MarkingSchemeRequestView>
{
    public async Task<Result<MarkingSchemeRequestView>> Handle(DeclineMarkingSchemeRequest command, CancellationToken cancellationToken)
    {
        if (await requests.FindAsync(command.Id, cancellationToken) is not { } request)
        {
            return MarkingSchemeErrors.NotFound;
        }

        var declined = request.Decline(command.Reason, user.RequiredUserId, clock.UtcNow);
        if (declined.IsFailure)
        {
            return declined.Error;
        }

        audit.Record("store.scheme_decline", nameof(MarkingSchemeRequest), request.Id.ToString(), after: new { request.Status, request.DeclineReason, request.RequesterId });
        return await MarkingSchemeViews.OfAsync(request, papers, orders, identity, cancellationToken);
    }
}

// ---------------------------------------------------------------- after commit: tell the requester

/// <summary>Every change is told to the requester (decisions §7.6).</summary>
internal sealed class TellRequesterAboutMarkingScheme(
    IMarkingSchemeRequestRepository requests, IStorePapers papers, IIdentityRepository identity, ICommerceEmails emails, INotifier notifier)
    : IDomainEventHandler<MarkingSchemeRequestChanged>
{
    public async Task Handle(MarkingSchemeRequestChanged domainEvent, CancellationToken cancellationToken)
    {
        if (await requests.FindAsync(domainEvent.RequestId, cancellationToken) is not { } r
            || await identity.FindUserAsync(r.RequesterId, cancellationToken) is not { } requester)
        {
            return;
        }

        var paper = (await papers.FindAsync([r.PaperId], cancellationToken)).SingleOrDefault();
        var title = paper is null ? "your paper" : StoreCatalogue.Live(paper).Title;
        var (subject, message, note, button, path) = domainEvent.Status switch
        {
            MarkingSchemeRequestStatus.UnderReview => (
                "We've received your marking-scheme request",
                $"Your request for the marking scheme of {title} is with our academic team. We'll tell you as soon as it is decided.",
                (string?)null, "See your requests", "/account/purchases"),
            MarkingSchemeRequestStatus.AwaitingPayment => (
                "Your marking scheme is approved: pay to receive it",
                $"Your request for the marking scheme of {title} is approved. Pay the invoice on M-PESA and it will be in your purchases as soon as the payment is confirmed.",
                null, "See the invoice", r.OrderId is { } o ? $"/account/orders/{o}" : "/account/orders"),
            MarkingSchemeRequestStatus.Fulfilled => (
                "Your marking scheme is ready",
                $"The marking scheme of {title} is in your purchases. Each copy you open carries your name.",
                null, "Open your purchases", "/account/purchases"),
            MarkingSchemeRequestStatus.Declined => (
                "About your marking-scheme request",
                $"We couldn't release the marking scheme of {title} this time.",
                r.DeclineReason, "See your requests", "/account/purchases"),
            _ => (
                "Your marking-scheme request is cancelled",
                $"Your request for the marking scheme of {title} is cancelled. You can ask again at any time.",
                null, "See your purchases", "/account/purchases"),
        };
        await notifier.TellAsync(
            domainEvent, "store.marking_scheme_" + domainEvent.Status.ToString().ToLowerInvariant(), requester.Id, NotificationTopic.Store, subject,
            note is null ? message : $"{message} {note}", path,
            ct => emails.SendSubscriptionNoticeAsync(new EmailAddress(requester.Email, requester.DisplayName), subject, message, note, button, path, ct),
            cancellationToken);
    }
}
