using Phronesis.Domain.Common;

namespace Phronesis.Domain.Tests.Common;

public class MoneyTests
{
    [Fact]
    public void Adds_amounts_in_the_same_currency()
    {
        (Money.Kenyan(1500m) + Money.Kenyan(250.50m)).ShouldBe(Money.Kenyan(1750.50m));
    }

    [Fact]
    public void Refuses_to_combine_currencies()
    {
        Should.Throw<InvalidOperationException>(() => Money.Kenyan(1m) + Money.Of(1m, "USD"));
    }

    [Theory]
    [InlineData("kes")]
    [InlineData("KE")]
    [InlineData("KESX")]
    public void Rejects_invalid_currency_codes(string currency)
    {
        Should.Throw<ArgumentException>(() => Money.Of(1m, currency));
    }

    [Fact]
    public void Rejects_more_than_four_decimal_places()
    {
        Should.Throw<ArgumentException>(() => Money.Kenyan(1.00001m));
    }

    [Fact]
    public void Compares_and_multiplies()
    {
        (Money.Kenyan(200m) * 3).ShouldBe(Money.Kenyan(600m));
        (Money.Kenyan(5m) > Money.Kenyan(4m)).ShouldBeTrue();
        (Money.Kenyan(5m) <= Money.Kenyan(5m)).ShouldBeTrue();
    }

    [Fact]
    public void Formats_invariantly()
    {
        Money.Kenyan(12500m).ToString().ShouldBe("KES 12,500.00");
    }
}
