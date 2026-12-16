using Phronesis.Application.Abstractions;
using Phronesis.Application.Administration;
using Phronesis.Application.People;
using Phronesis.Domain.Commerce;
using Phronesis.Domain.Common;
using Phronesis.Domain.People;

namespace Phronesis.Application.Commerce;

public interface IFeeRepository
{
    void Add(Fee fee);

    Task<Fee?> FindAsync(FeeKind kind, CancellationToken cancellationToken);
}

/// <summary>A one-off fee as finance sees it; <paramref name="Price"/> is null until it is set.</summary>
public sealed record FeeView(FeeKind Kind, string Name, decimal? Price, string Currency, DateTimeOffset? ChangedAt);

public static class FeeErrors
{
    public static readonly Error NotSet = Error.Conflict("commerce.fee_not_set", "Phronesis hasn't set the onboarding fee yet. Please check back soon.");

    public static readonly Error NotAwaitingFee = Error.Conflict(
        "commerce.onboarding_fee_not_due", "The onboarding fee is for approved teachers who haven't paid it yet.");
}

/// <summary>Where an approved teacher stands with the onboarding fee, for their onboarding steps.</summary>
/// <param name="Amount">Null until finance sets the fee.</param>
/// <param name="OrderId">Their open invoice for it, if any (awaiting payment or being checked).</param>
public sealed record OnboardingFeeStatus(decimal? Amount, string Currency, Guid? OrderId);

/// <summary>Reads the onboarding fee and the teacher's open invoice for it.</summary>
public sealed class OnboardingFees(IFeeRepository fees, IOrderRepository orders, IClock clock)
{
    public async Task<OnboardingFeeStatus> ForAsync(Guid teacherUserId, CancellationToken cancellationToken)
    {
        var fee = await fees.FindAsync(FeeKind.TeacherOnboarding, cancellationToken);
        var open = fee is null ? null : await OpenOrderAsync(fee, teacherUserId, cancellationToken);
        return new OnboardingFeeStatus(fee?.Price, Plan.Currency, open?.Id);
    }

    internal async Task<Order?> OpenOrderAsync(Fee fee, Guid teacherUserId, CancellationToken cancellationToken) =>
        (await orders.OpenAsync(teacherUserId, teacherUserId, clock.UtcNow, cancellationToken))
            .FirstOrDefault(o => o.Items.Any(i => i.Type == OrderItemType.Fee && i.ReferenceId == fee.Id));
}

// ---------------------------------------------------------------- finance

public sealed record ListFees : IQuery<IReadOnlyList<FeeView>>;

internal sealed class ListFeesHandler(IFeeRepository fees) : IQueryHandler<ListFees, IReadOnlyList<FeeView>>
{
    public async Task<Result<IReadOnlyList<FeeView>>> Handle(ListFees query, CancellationToken cancellationToken)
    {
        var list = new List<FeeView>();
        foreach (var kind in Enum.GetValues<FeeKind>())
        {
            var fee = await fees.FindAsync(kind, cancellationToken);
            list.Add(new FeeView(kind, Fee.NameOf(kind), fee?.Price, Plan.Currency, fee?.ChangedAt));
        }

        return list;
    }
}

/// <summary>Finance sets a fee's price (P7.7). Invoices already issued keep theirs.</summary>
[Audited("fees.set_price")]
public sealed record SetFeePrice(FeeKind Kind, decimal Price) : ICommand<FeeView>;

internal sealed class SetFeePriceHandler(IFeeRepository fees, IAuditTrail audit, ICurrentUser user, IClock clock) : ICommandHandler<SetFeePrice, FeeView>
{
    public async Task<Result<FeeView>> Handle(SetFeePrice command, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var fee = await fees.FindAsync(command.Kind, cancellationToken);
        var before = fee?.Price;
        if (fee is null)
        {
            var created = Fee.Create(command.Kind, command.Price, user.RequiredUserId, now);
            if (created.IsFailure)
            {
                return created.Error;
            }

            fee = created.Value;
            fees.Add(fee);
        }
        else if (fee.SetPrice(command.Price, user.RequiredUserId, now) is { IsFailure: true } failed)
        {
            return failed.Error;
        }

        audit.Record("fees.set_price", nameof(Fee), command.Kind.ToString(), new { Price = before }, new { fee.Price });
        return new FeeView(fee.Kind, fee.Name, fee.Price, fee.Currency, fee.ChangedAt);
    }
}

// ---------------------------------------------------------------- teachers

/// <summary>
/// An approved teacher asks for the onboarding fee invoice (P7.7); paying it the usual way (P7.4) and finance
/// confirming it (P7.5) completes onboarding. An open invoice is returned rather than a second one.
/// </summary>
[Audited("orders.place")]
public sealed record PayOnboardingFee : ICommand<OrderView>;

internal sealed class PayOnboardingFeeHandler(
    IFeeRepository fees, OnboardingFees onboarding, ITeacherRepository teachers, IOrderRepository orders, IOrderReader reader,
    IPlatformConfiguration platform, IPaymentProvider provider, IUnitOfWork unitOfWork, IAuditTrail audit, ICurrentUser user, IClock clock)
    : ICommandHandler<PayOnboardingFee, OrderView>
{
    public async Task<Result<OrderView>> Handle(PayOnboardingFee command, CancellationToken cancellationToken)
    {
        var me = user.RequiredUserId;
        var now = clock.UtcNow;
        if (!provider.IsAvailable)
        {
            return OrderErrors.PaybillNotSet;
        }

        if (await teachers.FindProfileByUserAsync(me, cancellationToken) is not { Status: TeacherStatus.Verified or TeacherStatus.Onboarding, OnboardingFeePaidAt: null })
        {
            return FeeErrors.NotAwaitingFee;
        }

        if (await fees.FindAsync(FeeKind.TeacherOnboarding, cancellationToken) is not { } fee)
        {
            return FeeErrors.NotSet;
        }

        if (await onboarding.OpenOrderAsync(fee, me, cancellationToken) is { } open)
        {
            return OrderView.Of((await reader.FindAsync(open.Id, cancellationToken))!, now, provider);
        }

        var order = Order.ForFee(fee, me, await orders.NextInvoiceNumberAsync(cancellationToken), now, await platform.InvoiceValidityAsync(cancellationToken));
        orders.Add(order);
        audit.Record("orders.place", nameof(Order), order.Id.ToString(), after: new { order.Reference, Fee = fee.Kind, order.Total, order.DueAt });
        await unitOfWork.FlushAsync(cancellationToken);
        return OrderView.Of((await reader.FindAsync(order.Id, cancellationToken))!, now, provider);
    }
}
