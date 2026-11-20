using System.Globalization;

namespace Phronesis.Domain.Common;

/// <summary>
/// An amount in a specific ISO 4217 currency. Stored as <c>numeric(19,4)</c> plus a currency code.
/// Arithmetic across currencies is a programming error and throws.
/// </summary>
public sealed record Money
{
    public const string Kes = "KES";

    private Money(decimal amount, string currency)
    {
        Amount = amount;
        Currency = currency;
    }

    public decimal Amount { get; }

    public string Currency { get; }

    public static Money Zero(string currency = Kes) => Of(0m, currency);

    public static Money Of(decimal amount, string currency = Kes)
    {
        ArgumentNullException.ThrowIfNull(currency);
        if (currency.Length != 3 || !currency.All(char.IsAsciiLetterUpper))
        {
            throw new ArgumentException("Currency must be a three-letter upper-case ISO 4217 code.", nameof(currency));
        }

        if (decimal.Round(amount, 4) != amount)
        {
            throw new ArgumentException("Amounts carry at most four decimal places.", nameof(amount));
        }

        return new Money(amount, currency);
    }

    public static Money Kenyan(decimal amount) => Of(amount, Kes);

    public bool IsNegative => Amount < 0;

    public bool IsZero => Amount == 0;

    public Money Add(Money other) => Of(Amount + SameCurrency(other).Amount, Currency);

    public Money Subtract(Money other) => Of(Amount - SameCurrency(other).Amount, Currency);

    public Money Multiply(int quantity) => Of(Amount * quantity, Currency);

    public static Money operator +(Money left, Money right)
    {
        ArgumentNullException.ThrowIfNull(left);
        return left.Add(right);
    }

    public static Money operator -(Money left, Money right)
    {
        ArgumentNullException.ThrowIfNull(left);
        return left.Subtract(right);
    }

    public static Money operator *(Money left, int quantity)
    {
        ArgumentNullException.ThrowIfNull(left);
        return left.Multiply(quantity);
    }

    public static bool operator >(Money left, Money right)
    {
        ArgumentNullException.ThrowIfNull(left);
        return left.Amount > left.SameCurrency(right).Amount;
    }

    public static bool operator <(Money left, Money right)
    {
        ArgumentNullException.ThrowIfNull(left);
        return left.Amount < left.SameCurrency(right).Amount;
    }

    public static bool operator >=(Money left, Money right) => !(left < right);

    public static bool operator <=(Money left, Money right) => !(left > right);

    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"{Currency} {Amount:N2}");

    private Money SameCurrency(Money other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (other.Currency != Currency)
        {
            throw new InvalidOperationException($"Cannot combine {Currency} with {other.Currency}.");
        }

        return other;
    }
}
