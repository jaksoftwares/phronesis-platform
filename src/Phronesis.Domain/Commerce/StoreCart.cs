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
public sealed class StoreDownload : Entity
{
    public const int MaxAddressLength = 64;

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

    public static StoreDownload Record(
        Guid purchaseId, Guid userId, Guid paperId, Guid? orderId, int version, StoreFileMode mode, string? ipAddress, DateTimeOffset at) => new()
    {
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
