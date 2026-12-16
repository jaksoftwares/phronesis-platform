using Phronesis.Application.Abstractions;
using Phronesis.Application.Administration;
using Phronesis.Application.Content;
using Phronesis.Application.Identity;
using Phronesis.Application.Notifications;
using Phronesis.Domain.Commerce;
using Phronesis.Domain.Common;
using Phronesis.Domain.Content;
using Phronesis.Domain.Notifications;

namespace Phronesis.Application.Commerce;

public interface IStoreDownloadRepository
{
    void Add(StoreDownload download);

    /// <summary>How many times each of these purchases was downloaded (views aren't counted).</summary>
    Task<IReadOnlyDictionary<Guid, int>> DownloadsAsync(IReadOnlyCollection<Guid> purchaseIds, CancellationToken cancellationToken);

    /// <summary>The addresses a link (by its fingerprint) was opened from so far.</summary>
    Task<IReadOnlyList<string?>> AddressesAsync(string linkId, CancellationToken cancellationToken);

    /// <summary>How many bought papers the person opened since the given time.</summary>
    Task<int> OpenedSinceAsync(Guid userId, DateTimeOffset since, CancellationToken cancellationToken);
}

/// <summary>An opening of a bought paper, for staff (P7.17): who, which paper, from where, and any abuse flag.</summary>
public sealed record StoreDownloadView(
    Guid Id, DateTimeOffset At, StoreFileMode Mode, Guid PaperId, string PaperReference, string PaperTitle, int Version,
    Guid UserId, string Name, string Email, string? OrderReference, string? IpAddress, StoreDownloadConcern Concern);

public interface IStoreDownloadReader
{
    /// <summary>The downloads log, newest first, by paper, person or flag.</summary>
    Task<PagedResult<StoreDownloadView>> SearchAsync(Guid? paperId, Guid? userId, bool flaggedOnly, PageRequest page, CancellationToken cancellationToken);
}

/// <summary>
/// A paper the person holds from the store: what it is, how it was bought, and how many downloads are left.
/// <see cref="Available"/> is false while the paper has no published document (it is being revised).
/// </summary>
public sealed record PurchasedPaperView(
    Guid PaperId, string Reference, string Title, ExamDetails? Exam, IReadOnlyList<int> Grades, IReadOnlyList<ClassifiedSubject> Subjects, int Pages,
    bool HasMarkingScheme, string? Product, string? OrderReference, DateTimeOffset HeldSince, int DownloadLimit, int DownloadsUsed, bool Available)
{
    public int DownloadsLeft => Math.Max(0, DownloadLimit - DownloadsUsed);
}

public static class PurchaseErrors
{
    public static readonly Error NotHeld = Error.NotFound("store.paper_not_held", "You haven't bought this paper.");

    public static readonly Error NoFile = Error.NotFound("store.paper_unavailable", "This paper is being revised. Try again later.");

    public static readonly Error LimitReached = Error.Conflict(
        "store.download_limit", "You have used all the downloads for this paper. You can still view it here, or contact support.");

    public static readonly Error LinkExpired = Error.NotFound("store.link_expired", "This link has expired. Open the paper again from your purchases.");
}

/// <summary>
/// The rules for papers bought from the store (P7.15): which purchase of a paper a person holds, how many downloads
/// and how long a link the product they bought it in allows, and the personal mark printed on every copy.
/// </summary>
public sealed class StorePurchases(
    IEntitlementRepository entitlements, IOrderRepository orders, IStoreProductRepository products, IStoreDownloadRepository downloads, IClock clock)
{
    public const string Route = "/api/v1/files/purchases/";

    /// <summary>A purchase: the entitlement, the paper, the order it came from, and the product's download policy.</summary>
    public sealed record Held(
        Entitlement Entitlement, Guid PaperId, Order? Order, Guid? ProductId, string? Product, int DownloadLimit, int LinkMinutes, int DownloadsUsed)
    {
        public bool CanDownload => DownloadsUsed < DownloadLimit;
    }

    /// <summary>Every paper the person holds now; where they hold one twice (bought again), the purchase with the most downloads left.</summary>
    public async Task<IReadOnlyList<Held>> HeldByAsync(Guid userId, CancellationToken cancellationToken)
    {
        var current = (await entitlements.CurrentAsync(userId, null, clock.UtcNow, cancellationToken))
            .Where(e => e.IsActiveAt(clock.UtcNow) && EntitlementCatalogue.StorePaperOf(e.Key) is not null)
            .ToList();
        if (current.Count == 0)
        {
            return [];
        }

        var used = await downloads.DownloadsAsync(current.Select(e => e.Id).ToList(), cancellationToken);
        var held = new List<Held>();
        var ordersById = new Dictionary<Guid, Order?>();
        foreach (var e in current)
        {
            var paper = EntitlementCatalogue.StorePaperOf(e.Key)!.Value;
            Order? order = null;
            if (e.Source == EntitlementSource.Purchase && e.SourceId is { } orderId)
            {
                if (!ordersById.TryGetValue(orderId, out order))
                {
                    order = ordersById[orderId] = await orders.FindAsync(orderId, cancellationToken);
                }
            }

            var item = order?.Items.FirstOrDefault(i => i.Type == OrderItemType.StoreProduct && (i.PaperIds ?? []).Contains(paper));
            var product = item is null ? null : await products.FindAsync(item.ReferenceId, cancellationToken);
            held.Add(new Held(
                e, paper, order, product?.Id, item?.Description, product?.DownloadLimit ?? StoreProduct.DefaultDownloadLimit,
                product?.LinkMinutes ?? StoreProduct.DefaultLinkMinutes, used.GetValueOrDefault(e.Id)));
        }

        return held
            .GroupBy(h => h.PaperId)
            .Select(g => g.OrderByDescending(h => h.DownloadLimit - h.DownloadsUsed).ThenBy(h => h.Entitlement.StartsAt).First())
            .OrderByDescending(h => h.Entitlement.StartsAt)
            .ToList();
    }

    /// <summary>The published version's document of a paper, or null while there is none or staff took the paper down.</summary>
    public static (int Version, ResourceFile File, string Title)? LiveFile(Resource paper)
    {
        var live = paper is { PublishedVersion: { } n, TakenDownAt: null } ? paper.Versions.FirstOrDefault(v => v.Number == n) : null;
        return live?.File is { } file ? (live.Number, file, live.Title ?? paper.Title) : null;
    }

    /// <summary>
    /// The personal mark on every page: who it is licensed to and how to reach them, the order, the date and the
    /// paper. Shared copies lead back to the buyer.
    /// </summary>
    public static string Mark(string name, string email, string? phone, string? orderReference, DateTimeOffset at, string paperReference) =>
        string.Join(" - ", new[]
        {
            $"Licensed to {name}",
            phone is null ? email : $"{email}, {phone}",
            orderReference is null ? "Granted by Phronesis" : $"Order {orderReference}",
            at.ToString("d MMM yyyy", System.Globalization.CultureInfo.InvariantCulture),
            $"Phronesis {paperReference}",
            "Do not share",
        });
}

// ---------------------------------------------------------------- my purchases

/// <summary>The papers the signed-in person holds from the store, newest first.</summary>
public sealed record ListMyPurchases : IQuery<IReadOnlyList<PurchasedPaperView>>;

internal sealed class ListMyPurchasesHandler(StorePurchases purchases, IStorePapers papers, StoreCatalogue catalogue, ICurrentUser user)
    : IQueryHandler<ListMyPurchases, IReadOnlyList<PurchasedPaperView>>
{
    public async Task<Result<IReadOnlyList<PurchasedPaperView>>> Handle(ListMyPurchases query, CancellationToken cancellationToken)
    {
        var held = await purchases.HeldByAsync(user.RequiredUserId, cancellationToken);
        var found = (await papers.FindAsync(held.Select(h => h.PaperId).ToList(), cancellationToken)).ToDictionary(r => r.Id);
        var views = new List<PurchasedPaperView>();
        foreach (var h in held)
        {
            if (found.GetValueOrDefault(h.PaperId) is not { } paper)
            {
                continue;
            }

            var live = StorePurchases.LiveFile(paper);
            var (grades, subjects, title, _) = StoreCatalogue.Live(paper);
            views.Add(new PurchasedPaperView(
                paper.Id, paper.Reference, live?.Title ?? title, paper.Exam, grades, await catalogue.SubjectsAsync(subjects, cancellationToken),
                live?.File.Pages ?? 0, paper.MarkingSchemeId is not null, h.Product, h.Order?.Reference, h.Entitlement.StartsAt,
                h.DownloadLimit, h.DownloadsUsed, live is not null));
        }

        return views;
    }
}

/// <summary>
/// A short-lived link to a paper the person bought: to view it in the browser, or to download it (counted against
/// the product's limit). The link lasts as long as the product allows (15 minutes by default).
/// </summary>
public sealed record IssuePurchaseLink(Guid PaperId, StoreFileMode Mode) : ICommand<FileLink>;

internal sealed class IssuePurchaseLinkHandler(StorePurchases purchases, IStorePapers papers, IFileLinkSigner signer, ICurrentUser user, IClock clock)
    : ICommandHandler<IssuePurchaseLink, FileLink>
{
    public async Task<Result<FileLink>> Handle(IssuePurchaseLink command, CancellationToken cancellationToken)
    {
        var me = user.RequiredUserId;
        if ((await purchases.HeldByAsync(me, cancellationToken)).FirstOrDefault(h => h.PaperId == command.PaperId) is not { } held)
        {
            return PurchaseErrors.NotHeld;
        }

        if ((await papers.FindAsync([command.PaperId], cancellationToken)).SingleOrDefault() is not { } paper
            || StorePurchases.LiveFile(paper) is not { } live)
        {
            return PurchaseErrors.NoFile;
        }

        if (command.Mode == StoreFileMode.Download && !held.CanDownload)
        {
            return PurchaseErrors.LimitReached;
        }

        var mode = command.Mode == StoreFileMode.Download ? FileAccessMode.Download : FileAccessMode.View;
        var ticket = new FileTicket(paper.Id, live.Version, me, mode, null, clock.UtcNow.AddMinutes(held.LinkMinutes), held.Entitlement.Id,
            Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(8)));
        return new FileLink(StorePurchases.Route + signer.Sign(ticket), ticket.ExpiresAt, mode, null);
    }
}

/// <summary>
/// Opens a link to a bought paper: a copy made on the server from the private master with the buyer's name, contact,
/// order number and the date on every page. Each opening is logged; downloads past the limit are refused.
/// </summary>
public sealed record OpenPurchasedFile(string Token) : ICommand<OpenedFile>;

internal sealed class OpenPurchasedFileHandler(
    IFileLinkSigner signer, StorePurchases purchases, IStorePapers papers, IStoreDownloadRepository downloads, IBuyerDetailsRepository buyers,
    IIdentityRepository identity, IFileStorage storage, IPdfDocuments pdfs, IRequestContext request, IClock clock)
    : ICommandHandler<OpenPurchasedFile, OpenedFile>
{
    public async Task<Result<OpenedFile>> Handle(OpenPurchasedFile command, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        if (signer.Verify(command.Token, now) is not { PurchaseId: { } purchaseId, UserId: { } userId } ticket)
        {
            return PurchaseErrors.LinkExpired;
        }

        // Checked again on opening: a refund or a used-up limit since the link was issued closes it.
        var held = (await purchases.HeldByAsync(userId, cancellationToken)).FirstOrDefault(h => h.Entitlement.Id == purchaseId);
        var download = ticket.Mode == FileAccessMode.Download;
        if (held is null || held.PaperId != ticket.ResourceId)
        {
            return PurchaseErrors.NotHeld;
        }

        if (download && !held.CanDownload)
        {
            return PurchaseErrors.LimitReached;
        }

        var paper = (await papers.FindAsync([ticket.ResourceId], cancellationToken)).SingleOrDefault();
        var version = paper?.Versions.FirstOrDefault(v => v.Number == ticket.Version);
        if (paper is not { TakenDownAt: null } || version?.File is not { } file)
        {
            return PurchaseErrors.NoFile;
        }

        await using var original = await storage.OpenReadAsync(file.Key, cancellationToken);
        var buyer = await identity.FindUserAsync(userId, cancellationToken);
        if (original is null || buyer is null)
        {
            return PurchaseErrors.NoFile;
        }

        // Abuse controls (P7.17): a link passed on and opened in several places is refused; odd patterns are flagged for staff.
        var linkId = LinkId(command.Token);
        var assessed = StoreDownloadPolicy.Assess(
            await downloads.AddressesAsync(linkId, cancellationToken), request.IpAddress, await downloads.OpenedSinceAsync(userId, now.AddHours(-1), cancellationToken));
        if (assessed.IsFailure)
        {
            return assessed.Error;
        }

        var phone = (await buyers.FindAsync(userId, cancellationToken))?.PhoneNumber;
        var content = pdfs.Watermark(original, null, StorePurchases.Mark(buyer.DisplayName, buyer.Email, phone, held.Order?.Reference, now, paper.Reference));
        downloads.Add(StoreDownload.Record(
            purchaseId, userId, paper.Id, held.Order?.Id, version.Number, download ? StoreFileMode.Download : StoreFileMode.View, request.IpAddress, now,
            linkId, assessed.Value));

        var name = $"{Path.GetFileNameWithoutExtension(file.Name)} ({held.Order?.Reference ?? paper.Reference}).pdf";
        return new OpenedFile(content, "application/pdf", name, download);
    }

    private static string LinkId(string token) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token)))[..StoreDownload.LinkIdLength];
}

// ---------------------------------------------------------------- staff

/// <summary>The downloads log for staff (P7.17): every opening of a bought paper, newest first; optionally only flagged ones.</summary>
public sealed record ListStoreDownloads(Guid? PaperId, Guid? UserId, bool FlaggedOnly, int Page = 1, int Size = PageRequest.DefaultSize)
    : IQuery<PagedResult<StoreDownloadView>>;

internal sealed class ListStoreDownloadsHandler(IStoreDownloadReader reader) : IQueryHandler<ListStoreDownloads, PagedResult<StoreDownloadView>>
{
    public async Task<Result<PagedResult<StoreDownloadView>>> Handle(ListStoreDownloads query, CancellationToken cancellationToken) =>
        await reader.SearchAsync(query.PaperId, query.UserId, query.FlaggedOnly, new PageRequest(query.Page, query.Size), cancellationToken);
}

/// <summary>The store's orders for staff (P7.17): papers, bundles and marking schemes, by reference, person or status.</summary>
public sealed record ListStoreSales(string? Search, OrderStatus? Status, int Page = 1, int Size = PageRequest.DefaultSize) : IQuery<PagedResult<OrderView>>;

internal sealed class ListStoreSalesHandler(IOrderReader reader, IPaymentProvider provider, IClock clock) : IQueryHandler<ListStoreSales, PagedResult<OrderView>>
{
    public async Task<Result<PagedResult<OrderView>>> Handle(ListStoreSales query, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var page = await reader.SearchAsync(
            string.IsNullOrWhiteSpace(query.Search) ? null : query.Search.Trim(), query.Status, now, new PageRequest(query.Page, query.Size), cancellationToken,
            storeOnly: true);
        return new PagedResult<OrderView>(page.Items.Select(o => OrderView.Of(o, now, provider)).ToList(), page.Page, page.Size, page.TotalItems);
    }
}

/// <summary>
/// Tells everyone who holds a bought paper (or marking scheme) when staff publish a revised edition of it: their next
/// view or download is the new edition.
/// </summary>
internal sealed class TellBuyersPaperRevised(
    IEntitlementRepository entitlements, IStorePapers papers, IIdentityRepository identity, ICommerceEmails emails, INotifier notifier, IClock clock,
    IPlatformConfiguration platform)
    : IDomainEventHandler<ResourcePublished>
{
    public async Task Handle(ResourcePublished domainEvent, CancellationToken cancellationToken)
    {
        if (domainEvent.Version <= 1)
        {
            return;
        }

        var holders = await entitlements.HoldersAsync(EntitlementCatalogue.StorePaper(domainEvent.ResourceId), clock.UtcNow, cancellationToken);
        if (holders.Count == 0 || (await papers.FindAsync([domainEvent.ResourceId], cancellationToken)).SingleOrDefault() is not { } paper)
        {
            return;
        }

        var text = (await platform.WordingsAsync(cancellationToken)).Of(
            NoticeTemplates.PaperRevised, ("paper", StorePurchases.LiveFile(paper)?.Title ?? paper.Title), ("reference", paper.Reference));
        foreach (var userId in holders)
        {
            if (await identity.FindUserAsync(userId, cancellationToken) is { } person)
            {
                await notifier.TellAsync(
                    domainEvent, "store.paper_revised", person.Id, NotificationTopic.Store, text.Title, text.Message, "/account/purchases",
                    ct => emails.SendSubscriptionNoticeAsync(
                        new EmailAddress(person.Email, person.DisplayName), text.Title, text.Email, null, "Open my purchases", "/account/purchases", ct),
                    cancellationToken);
            }
        }
    }
}
