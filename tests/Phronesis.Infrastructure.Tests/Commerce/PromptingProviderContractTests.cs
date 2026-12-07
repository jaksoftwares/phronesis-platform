using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Phronesis.Application.Commerce;
using Phronesis.Domain.Commerce;
using Phronesis.Domain.Common;

namespace Phronesis.Infrastructure.Tests.Commerce;

/// <summary>
/// Shows the contract fits a provider that prompts the payer's phone and confirms from signed notices, as Daraja
/// STK Push will: a test double with no M-PESA behind it. The real Daraja provider replaces it and must pass the
/// same tests.
/// </summary>
public sealed class PromptingProviderContractTests : PaymentProviderContract
{
    private static readonly byte[] Key = RandomNumberGenerator.GetBytes(32);

    protected override IPaymentProvider Create(string? paybill) => new PromptingProvider(paybill);

    protected override ProviderNotice? GenuineNotice(ProviderPayment payment)
    {
        var body = JsonSerializer.Serialize(payment);
        return new ProviderNotice(body, new Dictionary<string, string> { ["X-Signature"] = Sign(body) });
    }

    private static string Sign(string body) => Convert.ToHexString(HMACSHA256.HashData(Key, Encoding.UTF8.GetBytes(body)));

    private sealed class PromptingProvider(string? paybill) : IPaymentProvider
    {
        public string Name => "prompting-test";

        public bool IsAvailable => paybill is not null;

        public bool TakesReportedPayments => false;

        public PaybillInstructions? InstructionsFor(Order order, DateTimeOffset at) =>
            paybill is not null && order.IsOpenAt(at) && order.Balance > 0 ? new PaybillInstructions(paybill, order.Reference, order.Balance) : null;

        public Task<Result<PaymentRequested>> RequestAsync(Order order, string phone, DateTimeOffset at, CancellationToken cancellationToken) =>
            Task.FromResult(InstructionsFor(order, at) is { } pay
                ? Result.Success(new PaymentRequested(string.Create(CultureInfo.InvariantCulture, $"ws_CO_{at:yyyyMMddHHmmss}"), pay.Account, pay.Amount))
                : Result.Failure<PaymentRequested>(PaymentProviderErrors.NotOpen));

        public Result<ProviderPayment> ReadNotice(ProviderNotice notice) =>
            notice.Headers.TryGetValue("X-Signature", out var signature)
            && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(signature), Encoding.ASCII.GetBytes(Sign(notice.Body)))
            && JsonSerializer.Deserialize<ProviderPayment>(notice.Body) is { } payment
                ? payment
                : Result.Failure<ProviderPayment>(PaymentProviderErrors.NoticeNotAccepted);
    }
}
