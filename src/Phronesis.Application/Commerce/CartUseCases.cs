using FluentValidation;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Administration;
using Phronesis.Application.Identity;
using Phronesis.Application.People;
using Phronesis.Domain.Commerce;
using Phronesis.Domain.Common;

namespace Phronesis.Application.Commerce;

public interface IStoreCartRepository
{
    Task<StoreCart?> FindAsync(Guid userId, CancellationToken cancellationToken);

    void Add(StoreCart cart);
}

public interface IBuyerDetailsRepository
{
    Task<BuyerDetails?> FindAsync(Guid userId, CancellationToken cancellationToken);

    void Add(BuyerDetails details);
}

/// <summary>A product in the cart, at today's price, and whether it can still be bought.</summary>
public sealed record CartLineView(
    Guid ProductId, string Slug, string Title, StoreProductKind Kind, int Papers, decimal Price, decimal PriceNow, bool SaleOn, bool Available,
    DateTimeOffset AddedAt);

/// <summary>A paper that two products in the cart both hold: it would be paid for twice.</summary>
public sealed record CartOverlap(Guid PaperId, IReadOnlyList<string> Products);

/// <summary>
/// The cart: its products, the total of those still on sale, papers held by more than one product, and whether
/// the buyer's details (phone and county) are on file, which checkout needs.
/// </summary>
public sealed record CartView(
    IReadOnlyList<CartLineView> Lines, decimal Total, string Currency, IReadOnlyList<CartOverlap> Overlaps, bool HasBuyerDetails)
{
    public bool CanCheckOut => HasBuyerDetails && Lines.Count > 0 && Lines.All(l => l.Available) && Overlaps.Count == 0;
}

/// <summary>
/// A buyer's details: name and email from the account, phone and county as saved. Until they are saved, the phone
/// and county the person gave on their guardian, teacher or learner profile are offered (<see cref="Saved"/> false).
/// </summary>
public sealed record BuyerDetailsView(string Name, string Email, string? PhoneNumber, int? CountyCode, bool Saved);

public static class CartErrors
{
    public static readonly Error ProductNotOnSale = Error.NotFound("store.product_not_on_sale", "This product isn't on sale.");

    public static readonly Error Empty = Error.Conflict("store.cart_empty", "Your cart is empty.");

    public static readonly Error BuyerDetailsNeeded = Error.Conflict(
        "store.buyer_details_needed", "Add your phone number and county before checking out. They are printed on your papers.");

    public static Error Unavailable(IEnumerable<string> titles) => Error.Conflict(
        "store.cart_item_unavailable", $"No longer on sale: {string.Join(", ", titles)}. Remove it from your cart to check out.");

    public static Error Overlap(IEnumerable<CartOverlap> overlaps) => Error.Conflict(
        "store.cart_overlap",
        $"Some papers are in more than one product ({string.Join("; ", overlaps.Select(o => string.Join(" and ", o.Products)).Distinct())}). Keep one of them so you don't pay twice.");
}

internal static class Carts
{
    public static async Task<StoreCart> MineAsync(IStoreCartRepository carts, Guid me, CancellationToken cancellationToken)
    {
        if (await carts.FindAsync(me, cancellationToken) is { } cart)
        {
            return cart;
        }

        cart = StoreCart.For(me);
        carts.Add(cart);
        return cart;
    }

    /// <summary>Papers that more than one of these products hold.</summary>
    public static IReadOnlyList<CartOverlap> OverlapsOf(IReadOnlyList<StoreProduct> products) =>
        products
            .SelectMany(p => p.PaperIds.Distinct().Select(paper => (paper, p.Title)))
            .GroupBy(x => x.paper)
            .Where(g => g.Count() > 1)
            .Select(g => new CartOverlap(g.Key, g.Select(x => x.Title).ToList()))
            .ToList();

    public static async Task<CartView> ViewAsync(
        StoreCart? cart, IStoreProductRepository products, IBuyerDetailsRepository buyers, Guid me, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var lines = cart?.Lines ?? [];
        var found = (await products.FindManyAsync(lines.Select(l => l.ProductId), cancellationToken)).ToDictionary(p => p.Id);
        var shown = lines
            .Where(l => found.ContainsKey(l.ProductId))
            .Select(l => found[l.ProductId])
            .ToList();
        var views = lines
            .Where(l => found.ContainsKey(l.ProductId))
            .Select(l =>
            {
                var p = found[l.ProductId];
                return new CartLineView(
                    p.Id, p.Slug, p.Title, p.Kind, p.PaperIds.Count, p.Price, p.PriceAt(now), p.IsSaleOnAt(now), p.IsSold, l.AddedAt);
            })
            .ToList();
        return new CartView(
            views, views.Where(v => v.Available).Sum(v => v.PriceNow), StoreProduct.Currency,
            OverlapsOf(shown.Where(p => p.IsSold).ToList()), await buyers.FindAsync(me, cancellationToken) is not null);
    }
}

// ---------------------------------------------------------------- the cart

/// <summary>The signed-in person's cart.</summary>
public sealed record GetMyCart : IQuery<CartView>;

internal sealed class GetMyCartHandler(
    IStoreCartRepository carts, IStoreProductRepository products, IBuyerDetailsRepository buyers, ICurrentUser user, IClock clock)
    : IQueryHandler<GetMyCart, CartView>
{
    public async Task<Result<CartView>> Handle(GetMyCart query, CancellationToken cancellationToken)
    {
        var me = user.RequiredUserId;
        return await Carts.ViewAsync(await carts.FindAsync(me, cancellationToken), products, buyers, me, clock.UtcNow, cancellationToken);
    }
}

/// <summary>
/// Put products in the cart. Several at once lets a cart started before signing in be carried over; products no
/// longer on sale are skipped then, and refused only when none of them is.
/// </summary>
public sealed record AddToCart(IReadOnlyList<Guid> ProductIds) : ICommand<CartView>;

internal sealed class AddToCartValidator : AbstractValidator<AddToCart>
{
    public AddToCartValidator() =>
        RuleFor(c => c.ProductIds).NotEmpty().WithMessage("Choose a product.")
            .Must(ids => ids is null || ids.Count <= StoreCart.MaxLines).WithMessage($"Add up to {StoreCart.MaxLines} products at a time.");
}

internal sealed class AddToCartHandler(
    IStoreCartRepository carts, IStoreProductRepository products, IBuyerDetailsRepository buyers, IUnitOfWork unitOfWork, ICurrentUser user, IClock clock)
    : ICommandHandler<AddToCart, CartView>
{
    public async Task<Result<CartView>> Handle(AddToCart command, CancellationToken cancellationToken)
    {
        var me = user.RequiredUserId;
        var now = clock.UtcNow;
        var onSale = (await products.FindManyAsync(command.ProductIds.Distinct(), cancellationToken)).Where(p => p.IsSold).ToDictionary(p => p.Id);
        if (onSale.Count == 0)
        {
            return CartErrors.ProductNotOnSale;
        }

        var cart = await Carts.MineAsync(carts, me, cancellationToken);
        foreach (var id in command.ProductIds.Distinct().Where(onSale.ContainsKey))
        {
            var added = cart.Add(id, now);
            if (added.IsFailure)
            {
                return added.Error;
            }
        }

        await unitOfWork.FlushAsync(cancellationToken);
        return await Carts.ViewAsync(cart, products, buyers, me, now, cancellationToken);
    }
}

/// <summary>Take a product out of the cart. Taking out one that isn't there changes nothing.</summary>
public sealed record RemoveFromCart(Guid ProductId) : ICommand<CartView>;

internal sealed class RemoveFromCartHandler(
    IStoreCartRepository carts, IStoreProductRepository products, IBuyerDetailsRepository buyers, IUnitOfWork unitOfWork, ICurrentUser user, IClock clock)
    : ICommandHandler<RemoveFromCart, CartView>
{
    public async Task<Result<CartView>> Handle(RemoveFromCart command, CancellationToken cancellationToken)
    {
        var me = user.RequiredUserId;
        var cart = await carts.FindAsync(me, cancellationToken);
        if (cart?.Remove(command.ProductId) == true)
        {
            await unitOfWork.FlushAsync(cancellationToken);
        }

        return await Carts.ViewAsync(cart, products, buyers, me, clock.UtcNow, cancellationToken);
    }
}

// ---------------------------------------------------------------- buyer details

public sealed record GetMyBuyerDetails : IQuery<BuyerDetailsView>;

internal sealed class GetMyBuyerDetailsHandler(
    IBuyerDetailsRepository buyers, IIdentityRepository identity, IPeopleRepository people, ITeacherRepository teachers, ICurrentUser user)
    : IQueryHandler<GetMyBuyerDetails, BuyerDetailsView>
{
    public async Task<Result<BuyerDetailsView>> Handle(GetMyBuyerDetails query, CancellationToken cancellationToken)
    {
        var me = user.RequiredUserId;
        var account = await identity.FindUserAsync(me, cancellationToken)
                      ?? throw new InvalidOperationException("The signed-in account was not found.");
        if (await buyers.FindAsync(me, cancellationToken) is { } saved)
        {
            return new BuyerDetailsView(account.DisplayName, account.Email, saved.PhoneNumber, saved.CountyCode, true);
        }

        // Offer what the person already told Phronesis, so a guardian or teacher doesn't type it twice.
        if (await people.FindGuardianByUserAsync(me, cancellationToken) is { } guardian)
        {
            return new BuyerDetailsView(account.DisplayName, account.Email, guardian.PhoneNumber, guardian.CountyCode, false);
        }

        if (await teachers.FindProfileByUserAsync(me, cancellationToken) is { HasDetails: true } teacher)
        {
            return new BuyerDetailsView(account.DisplayName, account.Email, teacher.PhoneNumber, teacher.CountyCode, false);
        }

        var learner = await people.FindLearnerByUserAsync(me, cancellationToken);
        return new BuyerDetailsView(account.DisplayName, account.Email, null, learner?.CountyCode, false);
    }
}

/// <summary>Save the phone number and county a buyer account needs (O-17).</summary>
[Audited("store.buyer_details")]
public sealed record SaveMyBuyerDetails(string PhoneNumber, int CountyCode) : ICommand<BuyerDetailsView>;

internal sealed class SaveMyBuyerDetailsValidator : AbstractValidator<SaveMyBuyerDetails>
{
    public SaveMyBuyerDetailsValidator()
    {
        RuleFor(c => c.PhoneNumber).NotEmpty().WithMessage("Enter your phone number.");
        RuleFor(c => c.CountyCode).Must(c => Counties.Find(c) is not null).WithMessage("Choose your county.");
    }
}

internal sealed class SaveMyBuyerDetailsHandler(
    IBuyerDetailsRepository buyers, IIdentityRepository identity, IAuditTrail audit, ICurrentUser user)
    : ICommandHandler<SaveMyBuyerDetails, BuyerDetailsView>
{
    public async Task<Result<BuyerDetailsView>> Handle(SaveMyBuyerDetails command, CancellationToken cancellationToken)
    {
        var me = user.RequiredUserId;
        var account = await identity.FindUserAsync(me, cancellationToken)
                      ?? throw new InvalidOperationException("The signed-in account was not found.");
        var details = await buyers.FindAsync(me, cancellationToken);
        var before = details is null ? null : new { details.PhoneNumber, details.CountyCode };
        if (details is null)
        {
            var created = BuyerDetails.Create(me, command.PhoneNumber, command.CountyCode);
            if (created.IsFailure)
            {
                return created.Error;
            }

            details = created.Value;
            buyers.Add(details);
        }
        else if (details.Update(command.PhoneNumber, command.CountyCode) is { IsFailure: true } failed)
        {
            return failed.Error;
        }

        audit.Record("store.buyer_details", nameof(BuyerDetails), details.Id.ToString(), before, new { details.PhoneNumber, details.CountyCode });
        return new BuyerDetailsView(account.DisplayName, account.Email, details.PhoneNumber, details.CountyCode, true);
    }
}

// ---------------------------------------------------------------- checkout

/// <summary>
/// Check out the cart (P7.13): one order and one invoice for everything in it, at today's prices, for the buyer or a
/// learner linked to them. Needs the buyer's details on file (O-17), every product still on sale with its papers
/// still sellable, and no paper in two products. The cart is emptied; the invoice opens with how to pay.
/// </summary>
[Audited("store.checkout")]
public sealed record CheckOutCart(Guid? ForLearnerId) : ICommand<OrderView>;

internal sealed class CheckOutCartHandler(
    IStoreCartRepository carts, IStoreProductRepository products, IBuyerDetailsRepository buyers, StoreCatalogue catalogue,
    IOrderRepository orders, IOrderReader reader, IGuardianLinkRepository links, IPlatformConfiguration platform, IPaymentProvider provider,
    IUnitOfWork unitOfWork, IAuditTrail audit, ICurrentUser user, IClock clock)
    : ICommandHandler<CheckOutCart, OrderView>
{
    public async Task<Result<OrderView>> Handle(CheckOutCart command, CancellationToken cancellationToken)
    {
        var me = user.RequiredUserId;
        var now = clock.UtcNow;
        if (!provider.IsAvailable)
        {
            return OrderErrors.PaybillNotSet;
        }

        if (await buyers.FindAsync(me, cancellationToken) is null)
        {
            return CartErrors.BuyerDetailsNeeded;
        }

        if (await carts.FindAsync(me, cancellationToken) is not { Lines.Count: > 0 } cart)
        {
            return CartErrors.Empty;
        }

        var forUser = me;
        if (command.ForLearnerId is { } learnerId)
        {
            if (await links.FindLearnerAsync(learnerId, cancellationToken) is not { } learner
                || (learner.UserId != me && !await links.ActiveLinkExistsAsync(learnerId, me, cancellationToken)))
            {
                return OrderErrors.NotYourLearner;
            }

            forUser = learner.UserId;
        }

        var found = (await products.FindManyAsync(cart.Lines.Select(l => l.ProductId), cancellationToken)).ToDictionary(p => p.Id);
        var bought = cart.Lines.Where(l => found.ContainsKey(l.ProductId)).Select(l => found[l.ProductId]).ToList();
        var unavailable = new List<string>();
        foreach (var product in bought)
        {
            // Papers can be withdrawn or lose their licence after listing; nothing is sold that couldn't be listed today.
            if (!product.IsSold || (await catalogue.ReadyToSellAsync(product, cancellationToken)).Count > 0)
            {
                unavailable.Add(product.Title);
            }
        }

        if (unavailable.Count > 0)
        {
            return CartErrors.Unavailable(unavailable);
        }

        if (Carts.OverlapsOf(bought) is { Count: > 0 } overlaps)
        {
            return CartErrors.Overlap(overlaps);
        }

        var order = Order.ForStoreProducts(bought, me, forUser, await orders.NextInvoiceNumberAsync(cancellationToken), now, await platform.InvoiceValidityAsync(cancellationToken));
        orders.Add(order);
        cart.Clear();
        audit.Record("store.checkout", nameof(Order), order.Id.ToString(), after: new
        {
            order.Reference,
            Products = order.Items.Select(i => new { i.Code, i.UnitPrice }).ToList(),
            order.Total,
            order.ForUserId,
            order.DueAt,
        });
        await unitOfWork.FlushAsync(cancellationToken);
        return OrderView.Of((await reader.FindAsync(order.Id, cancellationToken))!, now, provider);
    }
}
