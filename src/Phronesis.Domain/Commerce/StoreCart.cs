using Phronesis.Domain.Common;

namespace Phronesis.Domain.Commerce;

/// <summary>A product waiting in a cart, and when it was put there.</summary>
public sealed record StoreCartLine(Guid ProductId, DateTimeOffset AddedAt);

/// <summary>
/// A signed-in buyer's cart (P7.13): papers and bundles to pay for together on one invoice. Each product is in it
/// once (a paper is a file, not a quantity). Checking out empties it. It is kept on the server so it follows the
/// buyer between devices.
/// </summary>
public sealed class StoreCart : AggregateRoot
{
    public const int MaxLines = 30;

    private List<StoreCartLine> _lines = [];

    private StoreCart()
    {
    }

    public Guid UserId { get; private set; }

    /// <summary>In the order they were added.</summary>
    public IReadOnlyList<StoreCartLine> Lines => _lines.AsReadOnly();

    public static StoreCart For(Guid userId) =>
        userId == Guid.Empty ? throw new ArgumentException("A cart belongs to an account.", nameof(userId)) : new StoreCart { UserId = userId };

    public static readonly Error Full = Error.Conflict(
        "store.cart_full", $"A cart holds up to {MaxLines} products. Check out these first, or remove some.");

    /// <summary>Adds the product unless it is already there. Returns whether the cart changed.</summary>
    public Result<bool> Add(Guid productId, DateTimeOffset at)
    {
        if (_lines.Any(l => l.ProductId == productId))
        {
            return false;
        }

        if (_lines.Count >= MaxLines)
        {
            return Result.Failure<bool>(Full);
        }

        _lines = [.. _lines, new StoreCartLine(productId, at)];
        return true;
    }

    /// <summary>Takes the product out. Returns whether it was there.</summary>
    public bool Remove(Guid productId)
    {
        var kept = _lines.Where(l => l.ProductId != productId).ToList();
        if (kept.Count == _lines.Count)
        {
            return false;
        }

        _lines = kept;
        return true;
    }

    public void Clear() => _lines = [];
}

/// <summary>
/// What a buyer account needs beyond the sign-in (O-17): a phone number and county. Name and email come from the
/// account itself. The phone and email are printed on every purchased copy; the county is for sales reports.
/// </summary>
public sealed class BuyerDetails : AggregateRoot
{
    private BuyerDetails()
    {
    }

    public Guid UserId { get; private set; }

    /// <summary>In international form, e.g. <c>+254712345678</c>.</summary>
    public string PhoneNumber { get; private set; } = string.Empty;

    /// <summary>Official county code, 1 to 47 (checked against the county list by the caller).</summary>
    public int CountyCode { get; private set; }

    public static readonly Error InvalidPhone = new ValidationError(new Dictionary<string, string[]>
    {
        ["phoneNumber"] = ["Enter a Kenyan mobile number, e.g. 0712 345 678."],
    });

    public static Result<BuyerDetails> Create(Guid userId, string phoneNumber, int countyCode)
    {
        if (userId == Guid.Empty)
        {
            throw new ArgumentException("Buyer details belong to an account.", nameof(userId));
        }

        var details = new BuyerDetails { UserId = userId };
        var updated = details.Update(phoneNumber, countyCode);
        return updated.IsFailure ? Result.Failure<BuyerDetails>(updated.Error) : details;
    }

    public Result Update(string phoneNumber, int countyCode)
    {
        if (KenyanPhoneNumber.Normalize(phoneNumber) is not { } phone)
        {
            return Result.Failure(InvalidPhone);
        }

        PhoneNumber = phone;
        CountyCode = countyCode;
        return Result.Success();
    }
}

/// <summary>How a buyer opened a paper they bought.</summary>
public enum StoreFileMode
{
    /// <summary>Shown in the browser; not counted against the download limit.</summary>
    View,

    /// <summary>Saved to the device; counted against the download limit.</summary>
    Download,
}

/// <summary>
/// A record of a buyer opening a paper they bought (P7.15): which purchase, which version, how, when and from
/// where. Downloads are counted from these against the product's limit; staff use them to spot sharing (P7.17).
/// </summary>
/// <summary>Why an opening of a bought paper looks wrong (P7.17); staff see flagged openings in the downloads log.</summary>
public enum StoreDownloadConcern
{
    None,

    /// <summary>The link was opened from a different address than before: it may have been passed on.</summary>
    SharedLink,

    /// <summary>The buyer opened more papers in the last hour than a person reading them would.</summary>
    Burst,
}

/// <summary>
/// The abuse rules for links to bought papers (P7.17). A link opened from a second address is flagged; from a third,
/// it is refused (a phone moving between Wi-Fi and mobile data accounts for two). Many openings by one buyer within an
/// hour are flagged for staff; rate limits stop scripted downloading outright.
/// </summary>
public static class StoreDownloadPolicy
{
    public const int MaxLinkAddresses = 2;

    public const int BurstPerHour = 20;

    public static readonly Error LinkShared = Error.Forbidden(
        "store.link_shared", "This link was opened from too many places. Open the paper again from your purchases.");

    /// <summary>Whether this opening may go ahead and how it is flagged, given the addresses the link was opened from before.</summary>
    public static Result<StoreDownloadConcern> Assess(IReadOnlyCollection<string?> earlierAddresses, string? address, int openedInLastHour)
    {
        var addresses = earlierAddresses.Where(a => a is not null).Distinct(StringComparer.Ordinal).ToList();
        var isNew = address is not null && addresses.Count > 0 && !addresses.Contains(address, StringComparer.Ordinal);
        if (isNew && addresses.Count >= MaxLinkAddresses)
        {
            return LinkShared;
        }

        return isNew ? StoreDownloadConcern.SharedLink : openedInLastHour >= BurstPerHour ? StoreDownloadConcern.Burst : StoreDownloadConcern.None;
    }
}

public sealed class StoreDownload : Entity
{
    public const int MaxAddressLength = 64;

    public const int LinkIdLength = 32;

    private StoreDownload()
    {
    }

    /// <summary>The entitlement the paper is held under.</summary>
    public Guid PurchaseId { get; private set; }

    public Guid UserId { get; private set; }

    public Guid PaperId { get; private set; }

    /// <summary>The order the paper was bought on, if it was bought (staff can also grant one).</summary>
    public Guid? OrderId { get; private set; }

    public int Version { get; private set; }

    public StoreFileMode Mode { get; private set; }

    public DateTimeOffset At { get; private set; }

    public string? IpAddress { get; private set; }

    /// <summary>A fingerprint of the link that was opened (never the link itself), to tell when one link is used in several places.</summary>
    public string LinkId { get; private set; } = string.Empty;

    public StoreDownloadConcern Concern { get; private set; }

    public static StoreDownload Record(
        Guid purchaseId, Guid userId, Guid paperId, Guid? orderId, int version, StoreFileMode mode, string? ipAddress, DateTimeOffset at,
        string linkId = "", StoreDownloadConcern concern = StoreDownloadConcern.None) => new()
    {
        LinkId = linkId,
        Concern = concern,
        PurchaseId = purchaseId,
        UserId = userId,
        PaperId = paperId,
        OrderId = orderId,
        Version = version,
        Mode = mode,
        At = at,
        IpAddress = ipAddress is { Length: > MaxAddressLength } ? ipAddress[..MaxAddressLength] : ipAddress,
    };
}
