using Phronesis.Application.Commerce;
using Phronesis.Domain.Commerce;

namespace Phronesis.Infrastructure.Tests.Commerce;

/// <summary>
/// What every <see cref="IPaymentProvider"/> must do (P7.9). The manual Paybill provider passes it today; a Daraja
/// STK Push provider derives from it too, supplying the notices M-PESA would send, and must pass unchanged.
/// </summary>
public abstract class PaymentProviderContract
{
    protected static readonly DateTimeOffset Now = new(2026, 12, 7, 9, 0, 0, TimeSpan.Zero);

    protected const string Paybill = "123456";

    private static readonly TimeSpan Validity = TimeSpan.FromDays(3);

    /// <summary>The provider under test, set up with <paramref name="paybill"/>; null means payments aren't set up.</summary>
    protected abstract IPaymentProvider Create(string? paybill);

    /// <summary>The notice the real provider would send for <paramref name="payment"/>, authenticated as it does; null if it sends none.</summary>
    protected abstract ProviderNotice? GenuineNotice(ProviderPayment payment);

    /// <summary>A notice in the provider's own format but not from it: tampered with, or unsigned.</summary>
    protected virtual ProviderNotice ForgedNotice(ProviderPayment payment) =>
        new($$"""{"code":"{{payment.Code}}","account":"{{payment.Account}}","amount":{{payment.Amount}}}""", new Dictionary<string, string>());

    protected static Order OpenOrder(long number = 10001)
    {
        var plan = Plan.Create("learner-month", PlanAudience.Learner, "Monthly", null, 8000, "P1M",
            [new PlanEntitlement(EntitlementCatalogue.ContentPremium, null, null)], 0).Value;
        plan.Offer(Now.AddDays(-1)).IsSuccess.ShouldBeTrue();
        return Order.ForPlan(plan, Guid.CreateVersion7(), Guid.CreateVersion7(), number, Now, Validity).Value;
    }

    [Fact]
    public void Takes_no_payments_until_set_up()
    {
        var provider = Create(paybill: null);

        provider.IsAvailable.ShouldBeFalse();
        provider.InstructionsFor(OpenOrder(), Now).ShouldBeNull();
    }

    [Fact]
    public void Has_a_stable_name() => Create(Paybill).Name.ShouldMatch("^[a-z0-9-]{3,40}$");

    [Fact]
    public void An_open_invoice_is_paid_to_the_paybill_with_its_reference_as_the_account()
    {
        var provider = Create(Paybill);

        provider.IsAvailable.ShouldBeTrue();
        provider.InstructionsFor(OpenOrder(), Now).ShouldBe(new PaybillInstructions(Paybill, "PHX-10001", 8000));
    }

    [Fact]
    public void After_a_part_payment_only_the_balance_is_asked_for()
    {
        var order = OpenOrder();
        order.PaymentReported(Now).IsSuccess.ShouldBeTrue();
        order.RecordPayment(3000, null, othersPending: false, Now, Validity).Value.ShouldBeFalse();

        Create(Paybill).InstructionsFor(order, Now)!.Amount.ShouldBe(5000);
    }

    [Fact]
    public void Nothing_is_asked_for_on_an_invoice_paid_cancelled_waiting_or_expired()
    {
        var provider = Create(Paybill);

        var paid = OpenOrder();
        paid.PaymentReported(Now).IsSuccess.ShouldBeTrue();
        paid.RecordPayment(8000, null, othersPending: false, Now, Validity).Value.ShouldBeTrue();
        provider.InstructionsFor(paid, Now).ShouldBeNull();

        var cancelled = OpenOrder();
        cancelled.Cancel(Now).IsSuccess.ShouldBeTrue();
        provider.InstructionsFor(cancelled, Now).ShouldBeNull();

        var waiting = OpenOrder();
        waiting.PaymentReported(Now).IsSuccess.ShouldBeTrue();
        provider.InstructionsFor(waiting, Now).ShouldBeNull("a payment is being checked");

        provider.InstructionsFor(OpenOrder(), Now + Validity).ShouldBeNull("expired");
    }

    [Fact]
    public async Task There_is_a_way_to_pay_an_open_invoice()
    {
        var provider = Create(Paybill);
        var prompt = await provider.RequestAsync(OpenOrder(), "+254712345678", Now, CancellationToken.None);

        (provider.TakesReportedPayments || prompt.IsSuccess).ShouldBeTrue("payers either report payments or are prompted on their phone");
        if (prompt.IsSuccess)
        {
            (prompt.Value.Account, prompt.Value.Amount).ShouldBe(("PHX-10001", 8000m));
            prompt.Value.RequestId.ShouldNotBeNullOrWhiteSpace();
        }
        else
        {
            prompt.Error!.Code.ShouldBe("commerce.payment_request_not_offered");
        }
    }

    [Fact]
    public async Task Never_prompts_for_an_invoice_that_is_not_open()
    {
        var paid = OpenOrder();
        paid.PaymentReported(Now).IsSuccess.ShouldBeTrue();
        paid.RecordPayment(8000, null, othersPending: false, Now, Validity).Value.ShouldBeTrue();

        var prompt = await Create(Paybill).RequestAsync(paid, "+254712345678", Now, CancellationToken.None);

        prompt.IsFailure.ShouldBeTrue();
        prompt.Error!.Code.ShouldBeOneOf("commerce.payment_request_not_offered", "commerce.order_not_payable");
    }

    [Fact]
    public void A_notice_not_from_the_provider_is_never_read_as_a_payment()
    {
        var payment = new ProviderPayment("SKL4ABCD12", "PHX-10001", 8000, "+254712345678", Now);

        var read = Create(Paybill).ReadNotice(ForgedNotice(payment));

        read.IsFailure.ShouldBeTrue();
        read.Error!.Code.ShouldBe("commerce.notice_not_accepted");
    }

    [Fact]
    public void A_genuine_notice_reads_as_the_payment_it_reports()
    {
        var payment = new ProviderPayment("SKL4ABCD12", "PHX-10001", 8000, "+254712345678", Now);
        if (GenuineNotice(payment) is not { } notice)
        {
            Create(Paybill).TakesReportedPayments.ShouldBeTrue("a provider that sends no notices relies on payers reporting payments");
            return;
        }

        Create(Paybill).ReadNotice(notice).Value.ShouldBe(payment);
    }
}
