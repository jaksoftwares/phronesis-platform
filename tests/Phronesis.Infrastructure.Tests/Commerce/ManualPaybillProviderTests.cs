using Phronesis.Application.Commerce;
using Phronesis.Infrastructure.Commerce;

namespace Phronesis.Infrastructure.Tests.Commerce;

public sealed class ManualPaybillProviderTests : PaymentProviderContract
{
    private sealed class Settings(string? paybill) : IPaybillSettings
    {
        public string? PaybillNumber => paybill;

        public TimeSpan InvoiceValidity => TimeSpan.FromDays(3);
    }

    protected override IPaymentProvider Create(string? paybill) => new ManualPaybillProvider(new Settings(paybill));

    /// <summary>M-PESA tells Phronesis nothing; finance reads the Paybill statement instead.</summary>
    protected override ProviderNotice? GenuineNotice(ProviderPayment payment) => null;

    [Fact]
    public async Task Payers_report_payments_and_are_never_prompted()
    {
        var provider = Create(Paybill);

        (provider.Name, provider.TakesReportedPayments).ShouldBe(("manual-paybill", true));
        (await provider.RequestAsync(OpenOrder(), "+254712345678", Now, CancellationToken.None)).Error!.Code
            .ShouldBe("commerce.payment_request_not_offered");
    }
}
