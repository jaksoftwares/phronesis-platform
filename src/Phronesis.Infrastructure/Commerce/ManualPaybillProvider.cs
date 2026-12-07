using Phronesis.Application.Commerce;
using Phronesis.Domain.Commerce;
using Phronesis.Domain.Common;

namespace Phronesis.Infrastructure.Commerce;

/// <summary>
/// Payments at launch (D-004): the payer pays the business's M-PESA Paybill with the invoice reference as the
/// account, then reports the M-PESA code, and finance confirms it against the Paybill statement. It sends nothing
/// to M-PESA, so it can't prompt a phone and receives no notices. Available once the Paybill number is set.
/// </summary>
internal sealed class ManualPaybillProvider(IPaybillSettings settings) : IPaymentProvider
{
    public const string ProviderName = "manual-paybill";

    public string Name => ProviderName;

    public bool IsAvailable => settings.PaybillNumber is not null;

    public bool TakesReportedPayments => true;

    public PaybillInstructions? InstructionsFor(Order order, DateTimeOffset at) =>
        settings.PaybillNumber is { } paybill && order.IsOpenAt(at) && order.Balance > 0
            ? new PaybillInstructions(paybill, order.Reference, order.Balance)
            : null;

    public Task<Result<PaymentRequested>> RequestAsync(Order order, string phone, DateTimeOffset at, CancellationToken cancellationToken) =>
        Task.FromResult(Result.Failure<PaymentRequested>(PaymentProviderErrors.RequestNotOffered));

    public Result<ProviderPayment> ReadNotice(ProviderNotice notice) => Result.Failure<ProviderPayment>(PaymentProviderErrors.NoticeNotAccepted);
}
